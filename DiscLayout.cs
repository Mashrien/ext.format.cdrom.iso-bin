using System.Text;

namespace Mnx.Optical;

/// <summary>Maps one identified data track to 2048-byte logical filesystem blocks.</summary>
internal sealed record DiscLayout(string DataPath, int SectorSize, int PayloadOffset, long StartOffset = 0,
    long DataLength = -1, bool CanRewrite = true, string Version = "1.0", string? NewCuePath = null) {
    internal static DiscLayout Open(string path) {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension == ".cue") {
            return ReadCue(path);
            }
        if (extension is ".bin" or ".img") {
            string descriptor = Path.ChangeExtension(path, ".ccd");
            if (File.Exists(descriptor)) {
                throw new NotSupportedException("This raw image has CloneCD metadata. Open its .ccd descriptor with the CloneCD provider.");
                }
            string cue = Path.ChangeExtension(path, ".cue");
            if (File.Exists(cue)) {
                DiscLayout layout = ReadCue(cue);
                if (!ArchivePaths.DiskComparer.Equals(layout.DataPath, path)) {
                    throw new InvalidDataException("The companion CUE references another data file.");
                    }
                return layout;
                }
            }
        ArchivePaths.CheckFile(path);
        using FileStream input = File.OpenRead(path);
        Span<byte> signature = stackalloc byte[7];
        foreach ((int size, int offset, string version) in new[] { (2048, 0, "1.0"), (2352, 16, "2.0"), (2352, 24, "3.0"), (2336, 8, "4.0") }) {
            long position = 16L * size + offset;
            if (input.Length % size != 0 || input.Length < position + 7) {
                continue;
                }
            input.Position = position;
            input.ReadExactly(signature);
            if (signature.Slice(1, 5).SequenceEqual("CD001"u8) && signature[6] == 1) {
                return new DiscLayout(path, size, offset, Version: version);
                }
            }
        throw new InvalidDataException("No ISO9660 signature exists in a supported 2048/2336/2352-byte sector profile.");
        }

    internal static DiscLayout ForNew(string path) {
        return Path.GetExtension(path).ToLowerInvariant() switch {
            ".iso" or ".img" => new DiscLayout(path, 2048, 0),
            ".bin" => new DiscLayout(path, 2352, 16, Version: "2.0"),
            ".cue" => new DiscLayout(Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path)
                + "." + Guid.NewGuid().ToString("N") + ".bin"), 2352, 16, Version: "5.0", NewCuePath: path),
            _ => throw new NotSupportedException("Create an .iso, .img, .bin, or .cue data image.")
            };
        }

    private static DiscLayout ReadCue(string path) {
        ArchivePaths.CheckFile(path);
        if (new FileInfo(path).Length > 1024 * 1024) {
            throw new InvalidDataException("The CUE descriptor is too large.");
            }
        string? file = null;
        string? mode = null;
        int index = -1;
        bool extra = false;
        foreach (string sourceLine in File.ReadLines(path, new UTF8Encoding(false, true))) {
            string line = sourceLine.Trim();
            if (line.Length == 0 || line.StartsWith("REM ", StringComparison.OrdinalIgnoreCase)) {
                if (line.Contains("SESSION", StringComparison.OrdinalIgnoreCase)) {
                    throw new NotSupportedException("Multisession CUE images are unsupported.");
                    }
                continue;
                }
            if (line.StartsWith("FILE ", StringComparison.OrdinalIgnoreCase)) {
                if (file is not null || !line.EndsWith(" BINARY", StringComparison.OrdinalIgnoreCase)) {
                    throw new NotSupportedException("Only one BINARY file is supported in a CUE image.");
                    }
                string name = line[5..^7].Trim().Trim('"');
                ArchivePaths.ValidateEntryPath(name);
                if (name.Contains('/')) {
                    throw new InvalidDataException("A CUE companion must be in the descriptor directory.");
                    }
                file = Path.Combine(Path.GetDirectoryName(path)!, name);
                }
            else if (line.StartsWith("TRACK ", StringComparison.OrdinalIgnoreCase)) {
                string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (mode is not null || fields.Length != 3 || fields[1] != "01") {
                    throw new NotSupportedException("Only a single track numbered 01 is supported.");
                    }
                mode = fields[2].ToUpperInvariant();
                }
            else if (line.StartsWith("INDEX ", StringComparison.OrdinalIgnoreCase)) {
                string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 3 || fields[1] != "01" || index >= 0) {
                    throw new NotSupportedException("CUE pregap and multiple-index layouts are unsupported.");
                    }
                string[] time = fields[2].Split(':');
                if (time.Length != 3 || !int.TryParse(time[0], out int minutes) || !int.TryParse(time[1], out int seconds)
                    || !int.TryParse(time[2], out int frames) || minutes is < 0 or > 99 || seconds is < 0 or > 59 || frames is < 0 or > 74) {
                    throw new InvalidDataException("Invalid CUE index timestamp.");
                    }
                index = (minutes * 60 + seconds) * 75 + frames;
                }
            else if (line.StartsWith("TITLE ", StringComparison.OrdinalIgnoreCase) || line.StartsWith("PERFORMER ", StringComparison.OrdinalIgnoreCase)) {
                // These strings remain untouched when replacing the backing data file.
                }
            else {
                extra = true;
                }
            }
        if (file is null || mode is null || index < 0) {
            throw new InvalidDataException("CUE requires FILE, TRACK, and INDEX 01 records.");
            }
        ArchivePaths.CheckFile(file);
        (int size, int offset) = mode switch {
            "MODE1/2048" => (2048, 0), "MODE1/2352" => (2352, 16),
            "MODE2/2352" => (2352, 24), "MODE2/2336" => (2336, 8),
            _ => throw new NotSupportedException("Only Mode1 or Mode2 Form1 data tracks are supported.")
            };
        long start = (long)index * size;
        long length = new FileInfo(file).Length - start;
        if (length <= 0 || length % size != 0) {
            throw new InvalidDataException("CUE data length is inconsistent with its sector profile.");
            }
        return new DiscLayout(file, size, offset, start, length, !extra && index == 0, "5.0");
        }
    }
