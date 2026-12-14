namespace Mnx.Optical;

internal sealed class ArchiveSession : IDisposable {
    internal FileStream File { get; }
    internal DiscLayout Layout { get; }
    internal IsoImage Image { get; }
    internal ArchiveView View { get; }
    internal Dictionary<string, Member> Index { get; } = new(StringComparer.Ordinal);

    internal ArchiveSession(string path, Action check, DiscLayout? knownLayout = null) {
        ArchivePaths.CheckFile(path);
        Layout = knownLayout is null ? DiscLayout.Open(path) : knownLayout with { DataPath = path, DataLength = -1, NewCuePath = null };
        ArchivePaths.CheckFile(Layout.DataPath);
        File = new FileStream(Layout.DataPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        try {
            SectorStream data = new SectorStream(File, Layout, check);
            Image = new IsoImage(data, check);
            View = new ArchiveView(Image.Members, Layout.CanRewrite && Image.CanRewrite);
            foreach (Member member in View.Members) {
                check();
                if (!Index.TryAdd(member.Path, member)) { throw new InvalidDataException("Duplicate image entry."); }
                }
            }
        catch { File.Dispose(); throw; }
        }
    internal Member Find(string? path) {
        return Index.TryGetValue(ArchivePaths.Entry(path), out Member? member) ? member
            : throw new FileNotFoundException("Image member does not exist: " + path);
        }
    internal PluginResponse Listing() {
        return new PluginResponse {
            ArchiveVersion = Layout.Version,
            AvailableActions = View.CanRewrite ? NativeExports.AllActions : NativeExports.ReadActions,
            Entries = Index.Values.Select(member => new PluginEntry(member.Path, member.Length, member.IsDirectory)).ToArray()
            };
        }
    public void Dispose() => File.Dispose();
    }
