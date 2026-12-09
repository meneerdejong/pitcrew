using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using PitCrewSharp.Services.Desktop;

// The test alone opens its disposable root by path; product code has no path-based opener.
internal static class FixtureRoot
{
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    internal static SafeFileHandle OpenHandle(string path)
    {
        var full = Path.GetFullPath(path);
        if (Path.GetDirectoryName(full) != "/tmp" ||
            !Regex.IsMatch(Path.GetFileName(full), @"\Apitcrew-handoff-csharp-[A-Za-z0-9]+\z", RegexOptions.CultureInvariant))
            throw new ArgumentException("Only the private /tmp fixture root is supported.");
        var fd = OpenPath(full, 0x10000 | 0x20000 | 0x80000); // O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC
        if (fd < 0) throw new IOException("Cannot open test root", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
        return new SafeFileHandle((IntPtr)fd, ownsHandle: true);
    }

    internal static NativeStore.Root Open(string path)
    {
        using var original = OpenHandle(path);
        return NativeStore.Root.OpenTrustedRoot(original);
    }
}
