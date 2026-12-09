using System.Security.Cryptography;

namespace PitCrewSharp.Services.Desktop;

/// <summary>
/// A past verification of metadata and the bytes read from one package stream. It does not retain
/// or freeze that stream and is not an installation capability; later use must independently verify
/// the exact stable bytes under the installer's lock and freshly check trust, time and version.
/// </summary>
public sealed class LinuxSignedReceiptVerification
{
    private LinuxSignedReceiptVerification(LinuxSignedRelease release) => Release = release;
    public LinuxSignedRelease Release { get; }
    internal static LinuxSignedReceiptVerification Create(LinuxSignedRelease release) => new(release);
}

/// <summary>
/// Re-authenticates an untrusted, portable signed-update receipt and package after a restart.
/// This component does not write files, install an update, persist anti-rollback state, establish
/// trust or freeze a verified stream. Callers must provision trust independently, use a trusted
/// clock and guard the exact bytes and state through any later use. A return value is a snapshot,
/// not an authorization to install. Receipt contents must never be used as a source of keys.
/// </summary>
public static class LinuxSignedUpdateReceipt
{
    /// <summary>Export the original signed metadata and signature, not the caller's trust set.</summary>
    public static byte[] Export(LinuxSignedChannelOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        return offer.ExportReceipt();
    }

    /// <summary>
    /// Authenticate complete receipt and package streams from their starting positions. A package
    /// must be seekable and positioned at zero. This consumes the streams but never closes them.
    /// A missing/invalid signature, unsuitable current trust/version, expiry or changed package returns null.
    /// Trust, time and version are checked before and after I/O; an intermediate change that is
    /// reversed before the final snapshot is not detected. They must be guarded through later use.
    /// Cancellation from the caller propagates; a deadline or invalid/unreadable data returns null.
    /// Streams must honor cancellation; the caller must enforce its own idle-read policy if needed.
    /// </summary>
    public static Task<LinuxSignedReceiptVerification?> AuthenticateAsync(Stream receipt, Stream package,
        Func<IReadOnlyDictionary<string, byte[]>> trustedKeys, Func<DateTimeOffset> clock,
        Func<Version> installedVersion, CancellationToken cancellationToken = default) =>
        AuthenticateAsync(receipt, package, trustedKeys, clock, installedVersion, TimeSpan.FromHours(2), cancellationToken);

    internal static async Task<LinuxSignedReceiptVerification?> AuthenticateAsync(Stream receipt, Stream package,
        Func<IReadOnlyDictionary<string, byte[]>> trustedKeys, Func<DateTimeOffset> clock,
        Func<Version> installedVersion, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt); ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(trustedKeys); ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(installedVersion);
        cancellationToken.ThrowIfCancellationRequested();
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromHours(2) || !receipt.CanRead || !package.CanRead ||
            !package.CanSeek) return null;
        try
        {
            if (package.Position != 0) return null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            var keys = trustedKeys();
            var initialKeys = keys == null ? null : LinuxSignedChannel.SnapshotKeys(keys);
            deadline.Token.ThrowIfCancellationRequested();
            if (initialKeys == null) return null;
            using var output = new MemoryStream();
            var buffer = new byte[2048];
            while (true)
            {
                var read = await receipt.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length,
                    LinuxSignedChannel.MaximumEnvelopeBytes + 1 - (int)output.Length)), deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                if (read == 0) break;
                output.Write(buffer, 0, read);
                if (output.Length > LinuxSignedChannel.MaximumEnvelopeBytes) return null;
            }
            deadline.Token.ThrowIfCancellationRequested();
            var decoded = LinuxSignedChannel.TryDecodeEnvelope(output.ToArray(), out var metadata, out var signature);
            deadline.Token.ThrowIfCancellationRequested();
            if (!decoded) return null;
            var offer = LinuxSignedChannelOffer.Verify(metadata, signature, initialKeys, clock(), installedVersion());
            deadline.Token.ThrowIfCancellationRequested();
            if (offer == null) return null;
            var validPackage = await LinuxSignedRelease.VerifyPackageAsync(offer.Release, package, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (!validPackage) return null;
            var latestKeys = trustedKeys();
            var finalKeys = latestKeys == null ? null : LinuxSignedChannel.SnapshotKeys(latestKeys);
            deadline.Token.ThrowIfCancellationRequested();
            if (finalKeys == null) return null;
            var verified = offer.Revalidate(finalKeys, clock(), installedVersion());
            deadline.Token.ThrowIfCancellationRequested();
            return verified == null ? null : LinuxSignedReceiptVerification.Create(verified);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or OperationCanceledException or ArgumentException or
                                      InvalidOperationException or NotSupportedException or KeyNotFoundException or
                                      UnauthorizedAccessException or CryptographicException or HttpRequestException)
        { cancellationToken.ThrowIfCancellationRequested(); return null; }
    }
}
