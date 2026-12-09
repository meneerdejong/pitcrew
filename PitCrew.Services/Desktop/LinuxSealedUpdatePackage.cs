using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PitCrewSharp.Services.Desktop;

/// <summary>
/// An authenticated copy of a ready handoff held in a kernel-sealed anonymous memfd. This is an
/// unconnected consumer primitive, not permission to install. The caller must supply independently
/// trusted keys and clock, an install lock, durable antirollback state and a resource policy. The
/// returned bytes cannot be written or resized through another descriptor while the seals hold;
/// privileged actors, process memory, key suppliers and whole-system rollback are not protected.
/// The memfd consumes memory/swap until disposed and is not durable across process exit.
/// </summary>
internal sealed class LinuxSealedUpdatePackage : IDisposable
{
    private const uint MemfdCloseOnExec = 0x1, MemfdAllowSealing = 0x2;
    private const int DuplicateCloseOnExec = 1030, AddSeals = 1033, GetSeals = 1034;
    private const int RequiredSeals = 1 | 2 | 4 | 8; // SEAL, SHRINK, GROW, WRITE

    [DllImport("libc", EntryPoint = "memfd_create", SetLastError = true)]
    private static extern int MemfdCreate([MarshalAs(UnmanagedType.LPUTF8Str)] string name, uint flags);
    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int Fcntl(SafeFileHandle fd, int command, int argument);
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    private readonly FileStream _package;
    private readonly LinuxSignedChannelOffer _offer;
    private readonly SafeFileHandle _anchor;
    private LinuxSealedUpdatePackage(FileStream package, LinuxSignedChannelOffer offer)
    {
        // Establish the private anchor before exposing the FileStream to callers. Accessing
        // FileStream.SafeFileHandle later could interfere with concurrent buffered reads.
        int fd = Fcntl(package.SafeFileHandle, DuplicateCloseOnExec, 0);
        if (fd < 0) throw new IOException("Cannot anchor sealed update snapshot", new Win32Exception(Marshal.GetLastPInvokeError()));
        _anchor = new SafeFileHandle((IntPtr)fd, true);
        (_package, _offer) = (package, offer);
    }

    /// <summary>Read-only, seekable and initially positioned at zero; valid until disposed.</summary>
    public Stream Package => _package;
    public LinuxSignedRelease Release => _offer.Release;

    /// <summary>
    /// Rechecks current metadata only. Call under the caller's installation/trust lock immediately
    /// before publication; it does not supply durable antirollback or authorize installation.
    /// </summary>
    public bool Revalidate(IReadOnlyDictionary<string, byte[]> keys, DateTimeOffset now, Version installed) =>
        _offer.Revalidate(keys, now, installed) != null;

    public void Dispose() { try { _package.Dispose(); } finally { _anchor.Dispose(); } }

    // A dup shares its file offset; reopening via proc provides an independent description so a
    // concurrent reader cannot move the extractor's position. Compare device/inode and seals
    // before handing it off; a missing or unsuitable proc mount fails closed. DangerousAddRef
    // keeps the original FD alive through reopening even if the owner disposes concurrently.
    internal FileStream OpenForExtraction()
    {
        var original = _anchor;
        bool held = false;
        try
        {
            original.DangerousAddRef(ref held);
            int fd = Open("/proc/self/fd/" + original.DangerousGetHandle().ToString(), 0x80000 | 0x800); // CLOEXEC | NONBLOCK, read-only
            if (fd < 0) throw new IOException("Cannot reopen the sealed snapshot", new Win32Exception(Marshal.GetLastPInvokeError()));
            var reopened = new SafeFileHandle((IntPtr)fd, true);
            try
            {
                var seals = Fcntl(reopened, GetSeals, 0);
                if (seals < 0 || (seals & RequiredSeals) != RequiredSeals || !NativeStore.SameRegularFile(original, reopened))
                    throw new IOException("Reopened snapshot is not the original sealed file");
                return new FileStream(reopened, FileAccess.Read, 81920, isAsync: false);
            }
            catch { reopened.Dispose(); throw; }
        }
        finally { if (held) original.DangerousRelease(); }
    }

    /// <summary>
    /// Opens a ready pair from a previously trusted root and copies at most the authenticated size
    /// into a memfd, then seals it before authenticating its bytes. The explicit maximum is a caller
    /// budget, not proof that memory/swap is available: concurrent consumers and extraction also need
    /// a resource policy. Runs off the UI thread; blocking filesystem operations and uncooperative
    /// sources cannot be interrupted. Caller must hold root live until this method finishes.
    /// </summary>
    public static Task<LinuxSealedUpdatePackage> OpenAsync(NativeStore.Root root, string ready,
        Func<IReadOnlyDictionary<string, byte[]>> trustedKeys, Func<DateTimeOffset> clock,
        Func<Version> installedVersion, long maximumSnapshotBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(root); ArgumentNullException.ThrowIfNull(ready);
        ArgumentNullException.ThrowIfNull(trustedKeys); ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(installedVersion);
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException();
        if (maximumSnapshotBytes is <= 0 or > LinuxSignedRelease.MaximumPackageBytes)
            throw new ArgumentOutOfRangeException(nameof(maximumSnapshotBytes));
        return Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var ownRoot = root.Duplicate();
            using var directory = ownRoot.OpenReady(ready);
            directory.CheckOnlyPair();
            byte[] receipt;
            using (var file = directory.OpenFile("receipt.bin"))
            using (var output = new MemoryStream())
            {
                var buffer = new byte[2048];
                while (true)
                {
                    int read = await file.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length,
                        LinuxSignedChannel.MaximumEnvelopeBytes + 1 - (int)output.Length)), cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (read == 0) break;
                    output.Write(buffer, 0, read);
                    if (output.Length > LinuxSignedChannel.MaximumEnvelopeBytes) throw new InvalidDataException("Receipt is too large");
                }
                receipt = output.ToArray();
            }
            if (!LinuxSignedChannel.TryDecodeEnvelope(receipt, out var metadata, out var signature))
                throw new InvalidDataException("Receipt is invalid");
            var suppliedKeys = trustedKeys();
            var initialKeys = suppliedKeys == null ? null : LinuxSignedChannel.SnapshotKeys(suppliedKeys);
            cancellationToken.ThrowIfCancellationRequested();
            var offer = initialKeys == null ? null : LinuxSignedChannelOffer.Verify(metadata, signature, initialKeys, clock(), installedVersion());
            if (offer == null) throw new InvalidDataException("Receipt is not currently trusted");
            if (offer.Release.Size > maximumSnapshotBytes) throw new IOException("Signed package exceeds caller's snapshot budget");
            cancellationToken.ThrowIfCancellationRequested();

            int fd = MemfdCreate("pitcrew-update", MemfdCloseOnExec | MemfdAllowSealing);
            if (fd < 0) throw new IOException("Cannot create anonymous update snapshot", new Win32Exception(Marshal.GetLastPInvokeError()));
            using var handle = new SafeFileHandle((IntPtr)fd, true);
            FileStream? readonlyStream = null;
            try
            {
                using (var writer = new FileStream(handle, FileAccess.ReadWrite, 81920, isAsync: false))
                using (var source = directory.OpenFile("package.bin"))
                {
                    var buffer = new byte[81920]; long total = 0;
                    while (true)
                    {
                        int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, offer.Release.Size + 1 - total)), cancellationToken).ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (read == 0) break;
                        total += read;
                        if (total > offer.Release.Size) throw new InvalidDataException("Package exceeds signed size");
                        await writer.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }
                    if (total != offer.Release.Size) throw new InvalidDataException("Package is incomplete");
                    await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Fcntl(handle, AddSeals, RequiredSeals) != 0)
                        throw new IOException("Cannot seal update snapshot", new Win32Exception(Marshal.GetLastPInvokeError()));
                    var seals = Fcntl(handle, GetSeals, 0);
                    if (seals < 0 || (seals & RequiredSeals) != RequiredSeals)
                        throw new IOException("Update snapshot seals are missing");
                    int duplicate = Fcntl(handle, DuplicateCloseOnExec, 0);
                    if (duplicate < 0) throw new IOException("Cannot duplicate update snapshot", new Win32Exception(Marshal.GetLastPInvokeError()));
                    var readonlyHandle = new SafeFileHandle((IntPtr)duplicate, true);
                    try { readonlyStream = new FileStream(readonlyHandle, FileAccess.Read, 81920, isAsync: false); }
                    catch { readonlyHandle.Dispose(); throw; }
                }
                readonlyStream.Position = 0;
                using var inputReceipt = new MemoryStream(receipt, writable: false);
                var verified = await LinuxSignedUpdateReceipt.AuthenticateAsync(inputReceipt, readonlyStream,
                    trustedKeys, clock, installedVersion, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (verified == null || verified.Release.Version != offer.Release.Version || verified.Release.Sha256 != offer.Release.Sha256)
                    throw new InvalidDataException("Sealed package is not authenticated");
                readonlyStream.Position = 0;
                var result = new LinuxSealedUpdatePackage(readonlyStream, offer);
                readonlyStream = null;
                return result;
            }
            finally { readonlyStream?.Dispose(); }
        }, CancellationToken.None);
    }
}
