using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PitCrewSharp.Services.Desktop;

/// <summary>Flush managed buffers and propagate the Linux fsync result for the actual file descriptor.</summary>
internal static class LinuxDurability
{
    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int FSync(SafeFileHandle handle);

    internal static void FlushFile(FileStream file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        // Do not call Flush(true) first: some .NET Unix runtimes swallow a failed fsync and
        // a later successful fsync cannot retroactively establish the earlier result.
        file.Flush();
        if (FSync(file.SafeFileHandle) != 0)
            throw new IOException("File sync failed", new Win32Exception(Marshal.GetLastPInvokeError()));
    }
}
