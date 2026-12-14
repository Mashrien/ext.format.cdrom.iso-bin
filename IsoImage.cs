using System.Buffers.Binary;
using System.Text;

namespace Mnx.Optical;

internal sealed class IsoImage {
    internal SectorStream Data { get; }
    internal List<Member> Members { get; } = [];
    internal Dictionary<string, Member> MemberIndex { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, IsoRecord> Records { get; } = new(StringComparer.Ordinal);
    internal List<(int Block, byte[] Bytes)> Descriptors { get; } = [];
    internal bool CanRewrite { get; private set; } = true;
    internal uint VolumeBlocks { get; private set; }
    internal readonly record struct IsoRecord(uint Extent, uint Length, byte[] Date);
    private static readonly Encoding Joliet = new UnicodeEncoding(true, false, true);

    internal IsoImage(SectorStream data, Action check) {
        Data = data;
        byte[]? primary = null;
        byte[]? supplementary = null;
        bool terminated = false;
        byte[] block = new byte[2048];
        for (int index = 0; index < 16; index++) {
            ReadBlock(index, block);
            if (block.AsSpan().IndexOfAnyExcept((byte)0) >= 0) {
                CanRewrite = false; // Preserve hybrid boot/system areas by refusing filesystem mutation.
                }
            }
        for (int index = 16; index < 80; index++) {
            check();
            ReadBlock(index, block);
            if (!block.AsSpan(1, 5).SequenceEqual("CD001"u8) || block[6] != 1) {
                throw new InvalidDataException("Invalid ISO9660 volume descriptor.");
                }
            byte[] descriptor = block.ToArray();
            Descriptors.Add((index, descriptor));
            if (block[0] == 255) { terminated = true; break; }
            if (block[0] == 1) {
                if (primary is not null) { CanRewrite = false; }
                primary ??= descriptor;
                }
            else if (block[0] == 2 && block.AsSpan(88, 2).SequenceEqual("%/"u8) && block[90] is 0x40 or 0x43 or 0x45) {
                if (supplementary is not null) { CanRewrite = false; }
                supplementary = descriptor;
                }
            else { CanRewrite = false; }
            }
        if (!terminated || primary is null) { throw new InvalidDataException("ISO9660 PVD or terminator is missing."); }
        VolumeBlocks = Both32(primary.AsSpan(80, 8));
        if (VolumeBlocks < 18 || (long)VolumeBlocks * 2048 > data.Length || Both16(primary.AsSpan(128, 4)) != 2048
            || Both16(primary.AsSpan(120, 4)) != 1 || Both16(primary.AsSpan(124, 4)) != 1) {
            throw new NotSupportedException("Only single-volume ISO9660 with 2048-byte logical blocks is supported.");
            }
        // UDF bridge descriptors must never be left pointing at an obsolete tree.
        for (int index = Descriptors[^1].Block + 1; index < Math.Min(80, VolumeBlocks); index++) {
            ReadBlock(index, block);
            if (block.AsSpan(1, 5).SequenceEqual("BEA01"u8) || block.AsSpan(1, 5).SequenceEqual("NSR02"u8)
                || block.AsSpan(1, 5).SequenceEqual("NSR03"u8)) { CanRewrite = false; }
            }
        byte[] chosen = supplementary ?? primary;
        if (Both32(chosen.AsSpan(80, 8)) != VolumeBlocks || Both16(chosen.AsSpan(128, 4)) != 2048) {
            throw new InvalidDataException("Joliet and primary volume geometry disagree.");
            }
        ReadTree(chosen.AsSpan(156, 34), supplementary is not null, check);
        if (supplementary is not null) { ReadTree(primary.AsSpan(156, 34), false, check, false); }
        foreach (Member member in Members) { MemberIndex.Add(member.Path, member); }
        }

    private void ReadTree(ReadOnlySpan<byte> root, bool joliet, Action check, bool collect = true) {
        uint rootExtent = Both32(root.Slice(2, 8));
        uint rootLength = Both32(root.Slice(10, 8));
        Queue<(string Path, uint Extent, uint Length)> pending = new();
        pending.Enqueue(("", rootExtent, rootLength));
        HashSet<uint> directories = [];
        long metadataBytes = 0;
        int entryCount = 0;
        byte[] block = new byte[2048];
        while (pending.TryDequeue(out (string Path, uint Extent, uint Length) directory)) {
            check();
            if (!directories.Add(directory.Extent) || directory.Length == 0 || directory.Length % 2048 != 0
                || (metadataBytes += directory.Length) > 64 * 1024 * 1024) {
                throw new InvalidDataException("Cyclic, oversized or invalid ISO directory extent.");
                }
            RequireRange(directory.Extent, directory.Length);
            for (uint position = 0; position < directory.Length; position += 2048) {
                check();
                ReadBlock(directory.Extent + position / 2048, block);
                int offset = 0;
                while (offset < 2048 && block[offset] != 0) {
                    int length = block[offset];
                    if (length < 34 || length > 2048 - offset) { throw new InvalidDataException("Invalid ISO directory record length."); }
                    ReadOnlySpan<byte> record = block.AsSpan(offset, length);
                    offset += length;
                    int nameLength = record[32];
                    int systemStart = 33 + nameLength + ((nameLength & 1) == 0 ? 1 : 0);
                    if (nameLength < 1 || systemStart > length || record[1] != 0 || record[26] != 0 || record[27] != 0
                        || Both16(record.Slice(28, 4)) != 1 || (record[25] & 0x80) != 0) {
                        throw new NotSupportedException("Extended attributes, interleaved, multivolume or multi-extent ISO records are unsupported.");
                        }
                    if (record[25] is not (0 or 2) || record[systemStart..].IndexOfAnyExcept((byte)0) >= 0) {
                        CanRewrite = false; // SUSP/Rock Ridge and nonordinary record metadata are retained read-only.
                        }
                    uint extent = Both32(record.Slice(2, 8));
                    uint size = Both32(record.Slice(10, 8));
                    RequireRange(extent, size);
                    if (nameLength == 1 && record[33] is 0 or 1) { continue; }
                    ReadOnlySpan<byte> encodedName = record.Slice(33, nameLength);
                    string name = joliet ? Joliet.GetString(encodedName) : Encoding.ASCII.GetString(encodedName);
                    int version = name.LastIndexOf(';');
                    if (version >= 0) {
                        if (!int.TryParse(name[(version + 1)..], out int number) || number < 1) {
                            throw new InvalidDataException("Invalid ISO file version suffix.");
                            }
                        if (number != 1) { CanRewrite = false; }
                        name = name[..version];
                        }
                    if (name.EndsWith('.')) { name = name[..^1]; }
                    string path = directory.Path.Length == 0 ? name : directory.Path + "/" + name;
                    ArchivePaths.ValidateEntryPath(path);
                    bool isDirectory = (record[25] & 2) != 0;
                    if (++entryCount > PluginProtocol.MaxEntries || (collect && !Records.TryAdd(path, new IsoRecord(extent, size, record.Slice(18, 7).ToArray())))) {
                        throw new InvalidDataException("Duplicate ISO entry or entry-count limit exceeded.");
                        }
                    if (isDirectory) {
                        if (collect) { Members.Add(new Member(path, 0, () => Stream.Null, true)); }
                        pending.Enqueue((path, extent, size));
                        }
                    else {
                        if (collect) { Members.Add(new Member(path, size, () => new SliceStream(Data, (long)extent * 2048, size))); }
                        }
                    }
                }
            }
        }

    private void RequireRange(uint extent, uint length) {
        if ((long)extent * 2048 > (long)VolumeBlocks * 2048 - length) {
            throw new InvalidDataException("ISO extent exceeds its declared volume.");
            }
        }
    private void ReadBlock(long index, byte[] block) {
        Data.Position = checked(index * 2048);
        Data.ReadExactly(block);
        }
    internal static uint Both32(ReadOnlySpan<byte> value) {
        uint result = BinaryPrimitives.ReadUInt32LittleEndian(value);
        if (result != BinaryPrimitives.ReadUInt32BigEndian(value[4..])) { throw new InvalidDataException("ISO endian copies disagree."); }
        return result;
        }
    internal static ushort Both16(ReadOnlySpan<byte> value) {
        ushort result = BinaryPrimitives.ReadUInt16LittleEndian(value);
        if (result != BinaryPrimitives.ReadUInt16BigEndian(value[2..])) { throw new InvalidDataException("ISO endian copies disagree."); }
        return result;
        }
    }
