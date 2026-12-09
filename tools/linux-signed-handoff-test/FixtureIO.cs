using System.Runtime.InteropServices;
using System.Text;

// Isolated fixture paths and publication experiment, never used by the application.
internal static class FixtureIO
{
    private const string Marker = "pitcrew-signed-handoff-test-v1\n";
    internal static readonly byte[] Committed = "pitcrew-handoff-committed-v1\n"u8.ToArray();
    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)] private static extern int Mkdir(string path, uint mode);
    [DllImport("libc", EntryPoint = "link", SetLastError = true)] private static extern int Link(string source, string dest);
    [DllImport("libc", EntryPoint = "open", SetLastError = true)] private static extern int Open(string path, int flags);
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)] private static extern int Fsync(int fd);
    [DllImport("libc", EntryPoint = "close", SetLastError = true)] private static extern int Close(int fd);

    internal static string PrepareParent()
    {
        var parent = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "pitcrew-signed-handoff-test"));
        for (var directory = new DirectoryInfo(parent); directory != null; directory = directory.Parent)
        {
            if (directory.LinkTarget != null || directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Fixture path may not traverse a symbolic link");
            if (directory.Exists && (File.GetUnixFileMode(directory.FullName) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                throw new IOException("Fixture path may not traverse a shared writable directory");
        }
        var existed = Directory.Exists(parent);
        Directory.CreateDirectory(parent);
        if (!existed) File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else if ((File.GetUnixFileMode(parent) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                 UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
            throw new IOException("Existing fixture parent must already be private");
        return parent;
    }
    internal static string NewDirectory(string parent)
    {
        for (int i = 0; i < 10; i++)
        {
            var path = Path.Combine(parent, Guid.NewGuid().ToString("N"));
            if (Mkdir(path, 0x1c0) == 0) return path;
            int error = Marshal.GetLastWin32Error();
            if (error != 17) throw new IOException("Cannot create fixture directory", new System.ComponentModel.Win32Exception(error));
        }
        throw new IOException("Cannot allocate fixture directory");
    }
    internal static void MarkScratch(string root) => Write(Path.Combine(root, "fixture-marker"), Encoding.UTF8.GetBytes(Marker));
    internal static string ChildScratch(string parent, string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("Invalid fixture identity");
        var root = Path.Combine(parent, id); var dir = new DirectoryInfo(root);
        if (!dir.Exists || dir.LinkTarget != null || (dir.Attributes & FileAttributes.ReparsePoint) != 0 ||
            (File.GetUnixFileMode(root) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
             UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0)
            throw new IOException("Invalid fixture root");
        if (Encoding.UTF8.GetString(Read(Path.Combine(root, "fixture-marker"), 128)) != Marker) throw new IOException("Invalid fixture marker");
        return root;
    }
    internal static string ChildPath(string parent, string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("Invalid fixture identity");
        var parentDir = new DirectoryInfo(parent);
        if (!parentDir.Exists || parentDir.LinkTarget != null || (parentDir.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Invalid fixture parent directory");
        var path = Path.Combine(parent, id); var dir = new DirectoryInfo(path);
        if (!dir.Exists || dir.LinkTarget != null || (dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Invalid fixture subdirectory");
        return path;
    }
    internal static void Write(string path, byte[] bytes)
    {
        using var output = new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
            Share = FileShare.None, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
        output.Write(bytes); output.Flush(true);
    }
    internal static byte[] Read(string path, int limit)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget != null || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length <= 0 || info.Length > limit)
            throw new IOException("Invalid fixture file");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var output = new MemoryStream();
        var buffer = new byte[Math.Min(limit + 1, 8192)];
        while (true)
        {
            int count = input.Read(buffer, 0, Math.Min(buffer.Length, limit + 1 - (int)output.Length));
            if (count == 0) break;
            output.Write(buffer, 0, count);
            if (output.Length > limit) throw new IOException("Fixture file exceeds its limit");
        }
        if (output.Length == 0) throw new IOException("Invalid fixture file");
        return output.ToArray();
    }
    internal static void Sync(string path)
    {
        int fd = Open(path, 0x10000 | 0x80000); // O_DIRECTORY | O_CLOEXEC
        if (fd < 0) throw new IOException("Cannot open fixture directory");
        try { if (Fsync(fd) != 0) throw new IOException("Cannot sync fixture directory"); }
        finally { Close(fd); }
    }
    internal static void Commit(string handoff, string phase)
    {
        // The directory can be observed earlier, but is never usable without this exact marker.
        var temp = Path.Combine(handoff, ".commit-" + Guid.NewGuid().ToString("N"));
        try
        {
            Write(temp, Committed);
            if (phase == "before-link") Environment.Exit(73);
            if (Link(temp, Path.Combine(handoff, "committed")) != 0) throw new IOException("Commit marker already exists or cannot be published");
            File.Delete(temp);
            if (phase == "after-link") Environment.Exit(73);
            Sync(handoff);
            if (phase == "after-sync") Environment.Exit(73);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
