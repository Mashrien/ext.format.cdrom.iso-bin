using System.Buffers.Binary;

namespace Mnx.Optical;

/// <summary>Seekable logical data view; raw-sector EDC/ECC is generated on writes.</summary>
internal sealed class SectorStream : Stream {
    private readonly Stream _file;
    private readonly DiscLayout _layout;
    private readonly Action _check;
    private readonly bool _writable;
    private long _length;
    private long _position;
    private readonly byte[] _sector;
    internal SectorStream(Stream file, DiscLayout layout, Action check, bool writable = false) {
        _file = file;
        _layout = layout;
        _check = check;
        _writable = writable;
        long bytes = layout.DataLength < 0 ? file.Length - layout.StartOffset : layout.DataLength;
        if (bytes < 0 || bytes % layout.SectorSize != 0 || layout.StartOffset > file.Length - bytes) {
            throw new InvalidDataException("Invalid data track extent.");
            }
        _length = bytes / layout.SectorSize * 2048;
        _sector = new byte[layout.SectorSize];
        }
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => _writable;
    public override long Length => _length;
    public override long Position { get => _position; set => _position = value >= 0 ? value : throw new IOException("Negative position."); }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer) {
        int completed = 0;
        while (!buffer.IsEmpty && _position < _length) {
            _check();
            long block = _position / 2048;
            int within = (int)(_position % 2048);
            int count = Math.Min(buffer.Length, 2048 - within);
            ReadSector(block);
            _sector.AsSpan(_layout.PayloadOffset + within, count).CopyTo(buffer);
            _position += count;
            completed += count;
            buffer = buffer[count..];
            }
        return completed;
        }
    private void ReadSector(long block) {
        _file.Position = _layout.StartOffset + block * _layout.SectorSize;
        _file.ReadExactly(_sector);
        if (_layout.SectorSize == 2352 && (!_sector.AsSpan(0, 12).SequenceEqual(CdSector.Sync)
            || _sector[15] != (_layout.PayloadOffset == 16 ? 1 : 2))) {
            throw new InvalidDataException("Invalid raw CD sector sync or mode.");
            }
        if (_layout.PayloadOffset is 8 or 24) {
            int header = _layout.PayloadOffset - 8;
            if (!_sector.AsSpan(header, 4).SequenceEqual(_sector.AsSpan(header + 4, 4)) || (_sector[header + 2] & 0x20) != 0) {
                throw new NotSupportedException("Mode2 Form2 or inconsistent XA sectors cannot be used as an ISO filesystem.");
                }
            }
        }
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer) {
        if (!_writable) { throw new NotSupportedException(); }
        while (!buffer.IsEmpty) {
            _check();
            long block = _position / 2048;
            int within = (int)(_position % 2048);
            int count = Math.Min(buffer.Length, 2048 - within);
            if (block * 2048 < _length) {
                ReadSector(block);
                }
            else {
                Array.Clear(_sector);
                }
            buffer[..count].CopyTo(_sector.AsSpan(_layout.PayloadOffset + within));
            CdSector.Complete(_sector, _layout.PayloadOffset, block);
            _file.Position = _layout.StartOffset + block * _layout.SectorSize;
            _file.Write(_sector);
            _position += count;
            _length = Math.Max(_length, (block + 1) * 2048);
            buffer = buffer[count..];
            }
        }
    public override long Seek(long offset, SeekOrigin origin) {
        Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => checked(Position + offset), SeekOrigin.End => checked(Length + offset), _ => throw new ArgumentOutOfRangeException() };
        return Position;
        }
    public override void SetLength(long value) {
        if (!_writable || value < 0 || value % 2048 != 0) { throw new NotSupportedException(); }
        // Write every newly allocated raw sector so headers and error codes are valid.
        long saved = Position;
        Position = _length;
        byte[] zero = new byte[2048];
        while (_length < value) { Write(zero); }
        _file.SetLength(_layout.StartOffset + value / 2048 * _layout.SectorSize);
        _length = value;
        Position = saved;
        }
    public override void Flush() => _file.Flush();

    internal void CopyRawTo(Stream output, Action check) {
        _file.Position = _layout.StartOffset;
        Streams.CopyExactly(_file, output, _length / 2048 * _layout.SectorSize, check);
        }
    }

internal static class CdSector {
    internal static ReadOnlySpan<byte> Sync => [0, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 0];
    private static readonly uint[] EdcTable = CreateEdcTable();
    private static readonly byte[] Forward = new byte[256];
    private static readonly byte[] Backward = new byte[256];
    static CdSector() {
        for (int value = 0; value < 256; value++) {
            int next = (value << 1) ^ ((value & 128) != 0 ? 0x11D : 0);
            Forward[value] = (byte)next;
            Backward[value ^ next] = (byte)value;
            }
        }
    private static uint[] CreateEdcTable() {
        uint[] table = new uint[256];
        for (uint index = 0; index < 256; index++) {
            uint value = index;
            for (int bit = 0; bit < 8; bit++) {
                value = (value >> 1) ^ ((value & 1) != 0 ? 0xD8018001U : 0);
                }
            table[index] = value;
            }
        return table;
        }
    internal static void Complete(Span<byte> sector, int payloadOffset, long block) {
        if (payloadOffset == 0) { return; }
        Span<byte> full = stackalloc byte[2352];
        if (sector.Length == 2336) {
            sector.CopyTo(full[16..]);
            }
        else { sector.CopyTo(full); }
        Sync.CopyTo(full);
        long absolute = block + 150;
        if (absolute >= 100 * 60 * 75) { throw new NotSupportedException("Raw CD sectors exceed the 99-minute address range."); }
        full[12] = Bcd((int)(absolute / (60 * 75)));
        full[13] = Bcd((int)(absolute / 75 % 60));
        full[14] = Bcd((int)(absolute % 75));
        bool mode1 = payloadOffset == 16;
        full[15] = mode1 ? (byte)1 : (byte)2;
        if (!mode1) {
            full[18] = (byte)((full[18] & ~0x20) | 0x08);
            full.Slice(16, 4).CopyTo(full.Slice(20, 4));
            }
        int edcStart = mode1 ? 0 : 16;
        int edcLength = mode1 ? 2064 : 2056;
        uint checksum = 0;
        foreach (byte value in full.Slice(edcStart, edcLength)) {
            checksum = (checksum >> 8) ^ EdcTable[(checksum ^ value) & 255];
            }
        BinaryPrimitives.WriteUInt32LittleEndian(full.Slice(edcStart + edcLength, 4), checksum);
        if (mode1) { full.Slice(2068, 8).Clear(); }
        Span<byte> address = stackalloc byte[4];
        full.Slice(12, 4).CopyTo(address);
        if (!mode1) { full.Slice(12, 4).Clear(); }
        Ecc(full[12..], 86, 24, 2, 86, full.Slice(2076, 172));
        Ecc(full[12..], 52, 43, 86, 88, full.Slice(2248, 104));
        address.CopyTo(full.Slice(12, 4));
        if (sector.Length == 2336) { full[16..].CopyTo(sector); }
        else { full.CopyTo(sector); }
        }
    private static byte Bcd(int value) => (byte)((value / 10) * 16 + value % 10);
    private static void Ecc(ReadOnlySpan<byte> source, int majorCount, int minorCount, int majorMultiplier, int minorIncrement, Span<byte> destination) {
        int size = majorCount * minorCount;
        for (int major = 0; major < majorCount; major++) {
            int index = (major >> 1) * majorMultiplier + (major & 1);
            byte first = 0;
            byte second = 0;
            for (int minor = 0; minor < minorCount; minor++) {
                byte value = source[index];
                index = (index + minorIncrement) % size;
                first ^= value;
                second ^= value;
                first = Forward[first];
                }
            first = Backward[Forward[first] ^ second];
            destination[major] = first;
            destination[major + majorCount] = (byte)(first ^ second);
            }
        }
    }
