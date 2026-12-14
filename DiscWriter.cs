using System.Buffers.Binary;
using System.Text;

namespace Mnx.Optical;

internal static class DiscWriter {
    private sealed class Node(string path, bool directory, Member? member = null) {
        internal readonly string Path = path;
        internal readonly bool Directory = directory;
        internal readonly Member? Member = member;
        internal Node? Parent;
        internal List<Node> Children = [];
        internal byte[] PrimaryName = [];
        internal byte[] JolietName = [];
        internal uint Extent;
        internal uint PrimaryExtent;
        internal uint JolietExtent;
        internal uint PrimaryLength;
        internal uint JolietLength;
        internal ushort Number;
        internal byte[] Date = NewDate();
        }

    internal static void Write(FileStream output, IReadOnlyList<Member> members, DiscLayout layout, IsoImage? original, Action check) {
        if (original is not null) {
            // Copy the original logical volume before appending. Unchanged file extents
            // and old metadata remain at their original LBAs, including unallocated data.
            original.Data.CopyRawTo(output, check);
            }
        using SectorStream data = new SectorStream(output, layout with { StartOffset = 0, DataLength = -1 }, check, true);
        if (original is null) { data.SetLength(20 * 2048); }
        Node root = Tree(members);
        List<Node> directories = [];
        Queue<Node> pending = new();
        pending.Enqueue(root);
        while (pending.TryDequeue(out Node? directory)) {
            if (directories.Count == ushort.MaxValue) { throw new NotSupportedException("ISO path tables support at most 65535 directories."); }
            directory.Number = (ushort)(directories.Count + 1);
            directories.Add(directory);
            NameChildren(directory);
            foreach (Node child in directory.Children.Where(child => child.Directory)) { pending.Enqueue(child); }
            }
        uint next = checked((uint)(data.Length / 2048));
        bool addJoliet = original is not null && !original.Descriptors.Any(descriptor => descriptor.Bytes[0] == 2);
        uint newTerminator = addJoliet ? (uint)original!.Descriptors[^1].Block + 1 : 0;
        if (addJoliet) { next = Math.Max(next, newTerminator + 1); }
        foreach (Node node in Flatten(root).Where(node => !node.Directory)) {
            check();
            Member member = node.Member!;
            if (member.Length > uint.MaxValue) { throw new NotSupportedException("Files exceeding 4 GiB require unsupported ISO multi-extent records."); }
            bool retained = original is not null && original.MemberIndex.TryGetValue(node.Path, out Member? previous) && ReferenceEquals(previous, member);
            if (retained && addJoliet) {
                IsoImage.IsoRecord previousRecord = original!.Records[node.Path];
                if (previousRecord.Extent <= newTerminator && previousRecord.Extent + Blocks(previousRecord.Length) > newTerminator) { retained = false; }
                }
            if (retained) {
                IsoImage.IsoRecord record = original!.Records[node.Path];
                node.Extent = record.Extent;
                node.Date = record.Date;
                }
            else {
                node.Extent = next;
                data.Position = (long)next * 2048;
                using Stream input = member.OpenRead();
                Streams.CopyExactly(input, data, member.Length, check);
                if (input.ReadByte() != -1) { throw new IOException("Input grew during image creation."); }
                next += Blocks(member.Length);
                data.SetLength((long)next * 2048);
                }
            }
        foreach (Node directory in directories) {
            check();
            if (original is not null && original.Records.TryGetValue(directory.Path, out IsoImage.IsoRecord record)) { directory.Date = record.Date; }
            directory.PrimaryLength = DirectoryLength(directory, false);
            directory.JolietLength = DirectoryLength(directory, true);
            directory.PrimaryExtent = next;
            next += directory.PrimaryLength / 2048;
            directory.JolietExtent = next;
            next += directory.JolietLength / 2048;
            }
        byte[] primaryLittle = PathTable(directories, false, false);
        byte[] primaryBig = PathTable(directories, false, true);
        byte[] jolietLittle = PathTable(directories, true, false);
        byte[] jolietBig = PathTable(directories, true, true);
        uint primaryLittleBlock = next; next += Blocks(primaryLittle.Length);
        uint primaryBigBlock = next; next += Blocks(primaryBig.Length);
        uint jolietLittleBlock = next; next += Blocks(jolietLittle.Length);
        uint jolietBigBlock = next; next += Blocks(jolietBig.Length);
        data.SetLength((long)next * 2048);
        foreach (Node directory in directories) {
            check();
            WriteDirectory(data, directory, false);
            WriteDirectory(data, directory, true);
            }
        WriteAt(data, primaryLittleBlock, primaryLittle);
        WriteAt(data, primaryBigBlock, primaryBig);
        WriteAt(data, jolietLittleBlock, jolietLittle);
        WriteAt(data, jolietBigBlock, jolietBig);
        if (original is null) {
            WriteAt(data, 16, Descriptor(root, null, false, next, primaryLittleBlock, primaryBigBlock, primaryLittle.Length));
            WriteAt(data, 17, Descriptor(root, null, true, next, jolietLittleBlock, jolietBigBlock, jolietLittle.Length));
            byte[] terminator = new byte[2048];
            terminator[0] = 255; "CD001"u8.CopyTo(terminator.AsSpan(1)); terminator[6] = 1;
            WriteAt(data, 18, terminator);
            }
        else {
            foreach ((int block, byte[] bytes) in original.Descriptors) {
                if (bytes[0] is 1 or 2) {
                    bool joliet = bytes[0] == 2;
                    WriteAt(data, (uint)block, Descriptor(root, bytes, joliet, next,
                        joliet ? jolietLittleBlock : primaryLittleBlock, joliet ? jolietBigBlock : primaryBigBlock,
                        joliet ? jolietLittle.Length : primaryLittle.Length));
                    }
                }
            if (addJoliet) {
                WriteAt(data, newTerminator - 1, Descriptor(root, null, true, next, jolietLittleBlock, jolietBigBlock, jolietLittle.Length));
                WriteAt(data, newTerminator, original.Descriptors[^1].Bytes);
                }
            }
        check();
        }

    private static Node Tree(IReadOnlyList<Member> members) {
        Node root = new Node("", true);
        Dictionary<string, Node> nodes = new(StringComparer.Ordinal) { [""] = root };
        foreach (Member member in members.OrderBy(member => member.Path.Count(character => character == '/')).ThenBy(member => member.Path, StringComparer.Ordinal)) {
            string[] parts = member.Path.Split('/');
            Node parent = root;
            string path = "";
            for (int index = 0; index < parts.Length; index++) {
                if (parts[index].Length > 64 || parts[index].Any(char.IsSurrogate) || parts[index].Any(character => character is '*' or '/' or ':' or ';' or '?' or '\\')) {
                    throw new NotSupportedException("Joliet names must contain at most 64 UCS-2 characters without reserved punctuation.");
                    }
                path = path.Length == 0 ? parts[index] : path + "/" + parts[index];
                if (!nodes.TryGetValue(path, out Node? current)) {
                    current = new Node(path, index < parts.Length - 1 || member.IsDirectory, index == parts.Length - 1 ? member : null) { Parent = parent };
                    nodes.Add(path, current);
                    parent.Children.Add(current);
                    }
                else if (index == parts.Length - 1 && current.Directory != member.IsDirectory) { throw new IOException("File/directory name conflict."); }
                parent = current;
                }
            }
        return root;
        }
    private static IEnumerable<Node> Flatten(Node root) {
        Stack<Node> pending = new(); pending.Push(root);
        while (pending.TryPop(out Node? node)) { yield return node; foreach (Node child in node.Children) { pending.Push(child); } }
        }
    private static void NameChildren(Node parent) {
        HashSet<string> used = new(StringComparer.Ordinal);
        foreach (Node child in parent.Children.OrderBy(child => child.Path, StringComparer.Ordinal)) {
            string name = child.Path[(child.Path.LastIndexOf('/') + 1)..];
            child.JolietName = Encoding.BigEndianUnicode.GetBytes(name + (child.Directory ? "" : ";1"));
            string stem = new string(name.ToUpperInvariant().Select(character => character is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '.' ? character : '_').ToArray());
            stem = stem.Trim('.');
            if (stem.Length == 0) { stem = "FILE"; }
            stem = stem[..Math.Min(28, stem.Length)];
            string alias = stem;
            for (int suffix = 1; !used.Add(alias); suffix++) {
                string number = "_" + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                alias = stem[..Math.Min(stem.Length, 28 - number.Length)] + number;
                }
            child.PrimaryName = Encoding.ASCII.GetBytes(alias + (child.Directory ? "" : ";1"));
            }
        parent.Children.Sort((left, right) => string.CompareOrdinal(Encoding.BigEndianUnicode.GetString(left.JolietName), Encoding.BigEndianUnicode.GetString(right.JolietName)));
        }
    private static uint DirectoryLength(Node directory, bool joliet) {
        int position = 68;
        foreach (Node child in directory.Children) {
            int size = RecordLength((joliet ? child.JolietName : child.PrimaryName).Length);
            if (position % 2048 + size > 2048) { position += 2048 - position % 2048; }
            position += size;
            }
        return Blocks(position) * 2048;
        }
    private static void WriteDirectory(SectorStream output, Node directory, bool joliet) {
        uint length = joliet ? directory.JolietLength : directory.PrimaryLength;
        if (length > 64 * 1024 * 1024) { throw new IOException("Directory metadata limit exceeded."); }
        byte[] bytes = new byte[length];
        int offset = Record(directory, [0], joliet).Length;
        Record(directory, [0], joliet).CopyTo(bytes, 0);
        byte[] parent = Record(directory.Parent ?? directory, [1], joliet);
        parent.CopyTo(bytes, offset); offset += parent.Length;
        IEnumerable<Node> children = directory.Children.OrderBy(child => Convert.ToHexString(joliet ? child.JolietName : child.PrimaryName), StringComparer.Ordinal);
        foreach (Node child in children) {
            byte[] record = Record(child, joliet ? child.JolietName : child.PrimaryName, joliet);
            if (offset % 2048 + record.Length > 2048) { offset += 2048 - offset % 2048; }
            record.CopyTo(bytes, offset); offset += record.Length;
            }
        WriteAt(output, joliet ? directory.JolietExtent : directory.PrimaryExtent, bytes);
        }
    private static int RecordLength(int nameLength) => 33 + nameLength + ((nameLength & 1) == 0 ? 1 : 0);
    private static byte[] Record(Node node, byte[] name, bool joliet) {
        byte[] record = new byte[RecordLength(name.Length)];
        record[0] = checked((byte)record.Length);
        PutBoth32(record.AsSpan(2), node.Directory ? (joliet ? node.JolietExtent : node.PrimaryExtent) : node.Extent);
        PutBoth32(record.AsSpan(10), node.Directory ? (joliet ? node.JolietLength : node.PrimaryLength) : checked((uint)node.Member!.Length));
        node.Date.CopyTo(record, 18); record[25] = node.Directory ? (byte)2 : (byte)0;
        PutBoth16(record.AsSpan(28), 1); record[32] = checked((byte)name.Length); name.CopyTo(record, 33);
        return record;
        }
    private static byte[] PathTable(List<Node> directories, bool joliet, bool big) {
        using MemoryStream output = new();
        foreach (Node directory in directories) {
            byte[] name = directory.Parent is null ? [0] : (joliet ? directory.JolietName : directory.PrimaryName);
            byte[] record = new byte[8 + name.Length + (name.Length & 1)];
            record[0] = checked((byte)name.Length);
            uint extent = joliet ? directory.JolietExtent : directory.PrimaryExtent;
            ushort parent = directory.Parent?.Number ?? 1;
            if (big) { BinaryPrimitives.WriteUInt32BigEndian(record.AsSpan(2), extent); BinaryPrimitives.WriteUInt16BigEndian(record.AsSpan(6), parent); }
            else { BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(2), extent); BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(6), parent); }
            name.CopyTo(record, 8); output.Write(record);
            }
        return output.ToArray();
        }
    private static byte[] Descriptor(Node root, byte[]? previous, bool joliet, uint blocks, uint little, uint big, int tableLength) {
        byte[] bytes = previous?.ToArray() ?? new byte[2048];
        if (previous is null) {
            bytes[0] = joliet ? (byte)2 : (byte)1; "CD001"u8.CopyTo(bytes.AsSpan(1)); bytes[6] = 1;
            bytes.AsSpan(8, 72).Fill(32);
            bytes.AsSpan(190, 623).Fill(32);
            Encoding.ASCII.GetBytes("MNX_DATA").CopyTo(bytes, 40);
            if (joliet) { bytes.AsSpan(8, 64).Clear(); Encoding.BigEndianUnicode.GetBytes("MNX_DATA").CopyTo(bytes, 40); "%/E"u8.CopyTo(bytes.AsSpan(88)); }
            PutBoth16(bytes.AsSpan(120), 1); PutBoth16(bytes.AsSpan(124), 1); PutBoth16(bytes.AsSpan(128), 2048);
            bytes[881] = 1;
            for (int time = 813; time < 881; time += 17) { bytes.AsSpan(time, 16).Fill((byte)'0'); }
            }
        PutBoth32(bytes.AsSpan(80), blocks); PutBoth32(bytes.AsSpan(132), checked((uint)tableLength));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(140), little); bytes.AsSpan(144, 4).Clear();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(148), big); bytes.AsSpan(152, 4).Clear();
        Record(root, [0], joliet).CopyTo(bytes, 156);
        string now = DateTime.UtcNow.ToString("yyyyMMddHHmmss00", System.Globalization.CultureInfo.InvariantCulture);
        Encoding.ASCII.GetBytes(now).CopyTo(bytes, 830); bytes[846] = 0;
        return bytes;
        }
    private static byte[] NewDate() {
        DateTime now = DateTime.UtcNow;
        return [(byte)(now.Year - 1900), (byte)now.Month, (byte)now.Day, (byte)now.Hour, (byte)now.Minute, (byte)now.Second, 0];
        }
    private static uint Blocks(long bytes) => checked((uint)((bytes + 2047) / 2048));
    private static void WriteAt(Stream output, uint block, byte[] bytes) { output.Position = (long)block * 2048; output.Write(bytes); }
    private static void PutBoth32(Span<byte> destination, uint value) { BinaryPrimitives.WriteUInt32LittleEndian(destination, value); BinaryPrimitives.WriteUInt32BigEndian(destination[4..], value); }
    private static void PutBoth16(Span<byte> destination, ushort value) { BinaryPrimitives.WriteUInt16LittleEndian(destination, value); BinaryPrimitives.WriteUInt16BigEndian(destination[2..], value); }
    }
