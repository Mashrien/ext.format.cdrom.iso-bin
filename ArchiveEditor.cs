using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mnx.Optical;

internal static class ArchiveEditor {
    internal static PluginResponse Apply(PluginRequest request, string target, Action check) {
        // Serialize MNX writers across processes. The original stays readable until rename.
        string identity = OperatingSystem.IsWindows() ? target.ToUpperInvariant() : target;
        string name = "mnx-optical-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        using Mutex writer = new Mutex(false, name);
        try {
            while (!writer.WaitOne(100)) {
                check();
                }
            }
        catch (AbandonedMutexException) {
            // A failed writer left its original in place. This caller now owns the mutex.
            }
        try {
            check();
            return Rebuild(request, target, check);
            }
        finally {
            writer.ReleaseMutex();
            }
        }

    private static PluginResponse Rebuild(PluginRequest request, string target, Action check) {
        bool creating = request.Operation == "create";
        FileAttributes? attributes = ArchivePaths.Inspect(target);
        bool existed = attributes.HasValue;
        if (creating) {
            ArchivePaths.CheckOutput(target, request.Overwrite);
            }
        else {
            ArchivePaths.CheckFile(target);
            }
        long originalSize = existed ? new FileInfo(target).Length : 0;
        DateTime originalTime = existed ? File.GetLastWriteTimeUtc(target) : default;
        using ArchiveSession? original = creating ? null : new ArchiveSession(target, check);
        if (original != null && !original.View.CanRewrite) {
            throw new NotSupportedException("Editing this image would lose signature, filesystem metadata or unsupported records. The original can be opened for reading.");
            }
        DiscLayout layout = original?.Layout ?? DiscLayout.ForNew(target);
        string dataTarget = layout.DataPath;
        bool dataExisted = File.Exists(dataTarget);
        long dataOriginalSize = dataExisted ? new FileInfo(dataTarget).Length : 0;
        DateTime dataOriginalTime = dataExisted ? File.GetLastWriteTimeUtc(dataTarget) : default;
        Dictionary<string, Member> members = original == null ? new(StringComparer.Ordinal) : new(original.Index, StringComparer.Ordinal);
        switch (request.Operation) {
            case "create":
            case "add":
                AddSources(members, request, dataTarget, check);
                break;
            case "delete":
                Delete(members, request, check);
                break;
            case "replace":
                Replace(members, request, dataTarget);
                break;
            }

        ValidateTree(members, check);
        using PendingFile stage = new PendingFile(dataTarget);
        List<Member> ordered = members.Values.OrderBy(member => member.Path, StringComparer.Ordinal).ToList();
        DiscWriter.Write(stage.Output, ordered, layout, original?.Image, check);
        if (dataExisted && !OperatingSystem.IsWindows()) {
            File.SetUnixFileMode(stage.Output.SafeFileHandle, File.GetUnixFileMode(dataTarget));
            }
        stage.Finish();
        // All retained members are now in the staging file. Release our source
        // handle before asking Windows to replace the destination.
        original?.Dispose();

        PluginResponse listing;
        using (ArchiveSession rebuilt = new ArchiveSession(stage.Name, check, layout)) {
            if (!rebuilt.View.CanRewrite) {
                throw new InvalidDataException("The rebuilt image failed its format check.");
                }
            foreach (Member expected in ordered) {
                Member actual = rebuilt.Find(expected.Path);
                if (actual.Length != expected.Length || actual.IsDirectory != expected.IsDirectory) {
                    throw new InvalidDataException("The rebuilt catalogue disagrees with the requested contents: " + expected.Path);
                    }
                }
            listing = rebuilt.Listing();
            if (JsonSerializer.SerializeToUtf8Bytes(listing, PluginJson.Default.PluginResponse).Length > PluginProtocol.MaxMessageBytes) {
                throw new InvalidDataException("The rebuilt catalogue exceeds the host message limit.");
                }
            }
        check();
        if (existed && (new FileInfo(target).Length != originalSize || File.GetLastWriteTimeUtc(target) != originalTime)) {
            throw new IOException("The archive changed during the rebuild.");
            }
        if (dataExisted && (new FileInfo(dataTarget).Length != dataOriginalSize || File.GetLastWriteTimeUtc(dataTarget) != dataOriginalTime)) {
            throw new IOException("The data image changed during the rebuild.");
            }
        if (layout.NewCuePath is not null) {
            using PendingFile descriptor = new PendingFile(target);
            byte[] cue = Encoding.UTF8.GetBytes("FILE \"" + Path.GetFileName(dataTarget) + "\" BINARY\r\n  TRACK 01 MODE1/2352\r\n    INDEX 01 00:00:00\r\n");
            descriptor.Output.Write(cue);
            descriptor.Finish();
            check();
            stage.Commit(false);
            try { descriptor.Commit(existed); }
            catch { File.Delete(dataTarget); throw; }
            }
        else { stage.Commit(dataExisted); }
        return listing;
        }

    private static void AddSources(Dictionary<string, Member> members, PluginRequest request, string archivePath, Action check) {
        string folder = string.IsNullOrEmpty(request.Folder) ? "" : ArchivePaths.Entry(request.Folder) + "/";
        Stack<(string Path, string Name)> pending = new();
        foreach (string value in request.Sources ?? []) {
            string path = ArchivePaths.AbsoluteFile(value);
            pending.Push((path, folder + Path.GetFileName(path)));
            }
        while (pending.TryPop(out (string Path, string Name) current)) {
            check();
            string name = ArchivePaths.Entry(current.Name);
            if (name != current.Name || ArchivePaths.DiskComparer.Equals(current.Path, archivePath)) {
                throw new IOException("Invalid input path or attempted self-inclusion: " + current.Path);
                }
            FileAttributes attributes = ArchivePaths.Inspect(current.Path) ?? throw new FileNotFoundException(current.Path);
            if ((attributes & (FileAttributes.Device | FileAttributes.ReparsePoint)) != 0) {
                throw new IOException("Links and devices cannot be added.");
                }
            if (attributes.HasFlag(FileAttributes.Directory)) {
                if (members.TryGetValue(name, out Member? old) && !old.IsDirectory) {
                    throw new IOException("A file occupies the directory: " + name);
                    }
                members[name] = new Member(name, 0, () => Stream.Null, true);
                foreach (string child in Directory.EnumerateFileSystemEntries(current.Path)) {
                    check();
                    pending.Push((child, name + "/" + Path.GetFileName(child)));
                    if (pending.Count > PluginProtocol.MaxEntries) {
                        throw new IOException("Too many inputs for one operation.");
                        }
                    }
                }
            else if (!members.TryAdd(name, DiskMember(name, current.Path, archivePath))) {
                throw new IOException("The entry already exists: " + name);
                }
            if (members.Count > PluginProtocol.MaxEntries) {
                throw new IOException("Too many entries for MNXArchiver.");
                }
            }
        }

    private static Member DiskMember(string name, string source, string archivePath) {
        if (ArchivePaths.DiskComparer.Equals(source, archivePath)) {
            throw new IOException("An archive cannot be an input to its own edit.");
            }
        ArchivePaths.CheckFile(source);
        if (File.Exists(archivePath) && ArchivePaths.HasSameFileIdentity(source, archivePath)) {
            throw new IOException("An archive cannot include its own hard link.");
            }
        FileInfo input = new FileInfo(source);
        long size = input.Length;
        DateTime written = input.LastWriteTimeUtc;
        return new Member(name, size, () => {
            ArchivePaths.CheckFile(source);
            FileStream stream = File.OpenRead(source);
            if (stream.Length != size || File.GetLastWriteTimeUtc(source) != written) {
                stream.Dispose();
                throw new IOException("The input file changed: " + source);
                }
            return stream;
            });
        }

    private static void Replace(Dictionary<string, Member> members, PluginRequest request, string archivePath) {
        string name = ArchivePaths.Entry(request.EntryPath);
        if (request.Sources?.Length != 1 || !members.TryGetValue(name, out Member? old) || old.IsDirectory) {
            throw new IOException("Replace requires an existing member and one source file.");
            }
        Member replacement = DiskMember(name, ArchivePaths.AbsoluteFile(request.Sources[0]), archivePath);
        members[name] = replacement;
        }

    private static void Delete(Dictionary<string, Member> members, PluginRequest request, Action check) {
        HashSet<string> selected = new(StringComparer.Ordinal);
        foreach (string item in request.EntryPaths ?? []) {
            check();
            string name = ArchivePaths.Entry(item);
            if (!members.ContainsKey(name)) {
                throw new FileNotFoundException("An entry to delete is missing: " + name);
                }
            selected.Add(name);
            }
        foreach (string path in members.Keys.ToArray()) {
            check();
            string parent = path;
            while (parent.Length > 0) {
                if (selected.Contains(parent)) {
                    members.Remove(path);
                    break;
                    }
                int slash = parent.LastIndexOf('/');
                if (slash < 0) { break; }
                parent = parent[..slash];
                }
            }
        }

    private static void ValidateTree(Dictionary<string, Member> entries, Action check) {
        HashSet<string> paths = new(entries.Keys, StringComparer.Ordinal);
        foreach (Member member in entries.Values) {
            check();
            string path = member.Path;
            for (int slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1)) {
                string parent = path[..slash];
                if (entries.TryGetValue(parent, out Member? other) && !other.IsDirectory) {
                    throw new IOException("A file occupies the directory: " + parent);
                    }
                paths.Add(parent);
                }
            if (paths.Count > PluginProtocol.MaxEntries) {
                throw new IOException("The folder tree exceeds the host listing limit.");
                }
            }
        }
    }
