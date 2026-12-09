using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PitCrewSharp.Services.Desktop;

/// <summary>A non-cooperating guard returned or threw after publishing; inspect rather than delete the destination.</summary>
public sealed class LinuxSignedPublicationUncertainException : IOException
{
    public LinuxSignedPublicationUncertainException(Exception? inner = null)
        : base("The publication guard failed after the update file was moved; its outcome requires reconciliation", inner) { }
}

/// <summary>
/// Manual signed-package download; never installs a package.
/// The caller supplies a current trust set, clock, installed version and a cooperating profile
/// publication guard. Profile, trusted-key and installed-version changes must cooperate with the
/// same guard for its last revalidation and move to be serialized with those changes. This does not
/// establish trusted keys, durable anti-rollback state, a trustworthy clock, or ensure a published
/// file remains unchanged. A future installer must independently verify the exact stable bytes it
/// uses. The guard must invoke its action at most once synchronously and return true exactly when
/// it invoked the action successfully. The cancellation-aware guard overload passes the linked
/// caller cancellation and total deadline token; the guard must honor it while waiting. It cannot
/// interrupt a callback or filesystem operation already running. The compatibility overload's
/// guard receives no token and therefore cannot be forced to honor the total deadline.
/// </summary>
public static class LinuxSignedPackageDownload
{
    // Test-contract limits, not a decision about release infrastructure or user bandwidth.
    private static readonly TimeSpan TotalLimit = TimeSpan.FromHours(2), HeaderLimit = TimeSpan.FromSeconds(30), ReadLimit = TimeSpan.FromSeconds(30);

    public static Task<string> DownloadAsync(LinuxSignedChannelOffer offer, string directory,
        Func<IReadOnlyDictionary<string, byte[]>> trustedKeys, Func<DateTimeOffset> clock, Func<Version> installedVersion,
        Func<Action, bool> publish, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publish);
        return DownloadAsync(offer, directory, trustedKeys, clock, installedVersion,
            (action, _) => publish(action), progress, cancellationToken);
    }

    public static Task<string> DownloadAsync(LinuxSignedChannelOffer offer, string directory,
        Func<IReadOnlyDictionary<string, byte[]>> trustedKeys, Func<DateTimeOffset> clock, Func<Version> installedVersion,
        Func<Action, CancellationToken, bool> publish, IProgress<int>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            return await DownloadAsync(offer, directory, trustedKeys, clock, installedVersion, publish, client,
                TotalLimit, HeaderLimit, ReadLimit, progress, cancellationToken);
        }, cancellationToken);

    // Only test fixtures can supply an HTTP client or alternate deadlines.
    internal static async Task<string> DownloadAsync(LinuxSignedChannelOffer offer, string directory,
        Func<IReadOnlyDictionary<string, byte[]>> trustedKeys, Func<DateTimeOffset> clock, Func<Version> installedVersion,
        Func<Action, bool> publish, HttpClient client, TimeSpan totalLimit, TimeSpan headerLimit, TimeSpan readLimit,
        IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(publish);
        return await DownloadAsync(offer, directory, trustedKeys, clock, installedVersion,
            (action, _) => publish(action), client, totalLimit, headerLimit, readLimit, progress, cancellationToken);
    }

    internal static async Task<string> DownloadAsync(LinuxSignedChannelOffer offer, string directory,
        Func<IReadOnlyDictionary<string, byte[]>> trustedKeys, Func<DateTimeOffset> clock, Func<Version> installedVersion,
        Func<Action, CancellationToken, bool> publish, HttpClient client, TimeSpan totalLimit, TimeSpan headerLimit, TimeSpan readLimit,
        IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentNullException.ThrowIfNull(trustedKeys);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(installedVersion);
        ArgumentNullException.ThrowIfNull(publish);
        ArgumentNullException.ThrowIfNull(client);
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException();
        if (string.IsNullOrEmpty(directory)) throw new DirectoryNotFoundException();
        // The public overload schedules work on another thread; a relative path could be
        // reinterpreted if the process working directory changed before that task began.
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("An absolute directory is required", nameof(directory));
        var absoluteDirectory = Path.GetFullPath(directory);
        if (!Directory.Exists(absoluteDirectory)) throw new DirectoryNotFoundException();
        if (totalLimit <= TimeSpan.Zero || totalLimit > TimeSpan.FromHours(2) || headerLimit <= TimeSpan.Zero ||
            headerLimit > totalLimit || readLimit <= TimeSpan.Zero || readLimit > totalLimit)
            throw new ArgumentOutOfRangeException(nameof(totalLimit));
        cancellationToken.ThrowIfCancellationRequested();
        using var totalDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        totalDeadline.CancelAfter(totalLimit);

        LinuxSignedRelease Validate()
        {
            totalDeadline.Token.ThrowIfCancellationRequested();
            try
            {
                return offer.Revalidate(trustedKeys(), clock(), installedVersion())
                    ?? throw new InvalidDataException("Signed offer is no longer valid");
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or KeyNotFoundException)
            { throw new InvalidDataException("Signed offer cannot be revalidated", error); }
        }

        var release = Validate();
        var uri = offer.DownloadUri;
        var filename = $"PitCrew-{release.Version.ToString(3)}-linux-x64.tar.gz";
        var destination = Path.Combine(absoluteDirectory, filename);
        // File.Exists excludes dangling links; reject those too. The final no-overwrite move is
        // still authoritative when another process creates the path during a download.
        if (File.Exists(destination) || Directory.Exists(destination) || new FileInfo(destination).LinkTarget != null)
            throw new IOException("The update file already exists");
        var temporary = Path.Combine(absoluteDirectory, ".pitcrew-signed-download-" + Guid.NewGuid().ToString("N") + ".tmp");
        bool completed = false, invoked = false, moved = false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var headerDeadline = CancellationTokenSource.CreateLinkedTokenSource(totalDeadline.Token);
            headerDeadline.CancelAfter(headerLimit);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerDeadline.Token);
            headerDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
            if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri?.AbsoluteUri != uri.AbsoluteUri)
                throw new IOException("The update server did not return the requested package");
            var expected = response.Content.Headers.ContentLength;
            if (expected.HasValue && expected.Value != release.Size) throw new InvalidDataException("Package length differs from signed metadata");
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(totalDeadline.Token))
            await using (var output = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            {
                var buffer = new byte[81920]; long total = 0; int lastProgress = -1;
                while (true)
                {
                    using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(totalDeadline.Token);
                    readDeadline.CancelAfter(readLimit);
                    int read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, release.Size + 1 - total)), readDeadline.Token);
                    if (read == 0) break;
                    total += read;
                    if (total > release.Size) throw new InvalidDataException("Package exceeds signed length");
                    digest.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), totalDeadline.Token);
                    int value = (int)(100 * total / release.Size);
                    if (value != lastProgress) { lastProgress = value; progress?.Report(value); }
                }
                if (total != release.Size || !CryptographicOperations.FixedTimeEquals(digest.GetHashAndReset(), Convert.FromHexString(release.Sha256)))
                    throw new InvalidDataException("Package differs from signed metadata");
                await output.FlushAsync(totalDeadline.Token);
                LinuxDurability.FlushFile(output);
            }
            Validate();
            totalDeadline.Token.ThrowIfCancellationRequested();
            bool accepted;
            try
            {
                accepted = publish(() =>
                {
                    if (invoked) throw new InvalidOperationException("The publication guard invoked its action twice");
                    invoked = true;
                    totalDeadline.Token.ThrowIfCancellationRequested();
                    Validate(); // Recheck inside the caller's profile guard, immediately before the move.
                    totalDeadline.Token.ThrowIfCancellationRequested();
                    File.Move(temporary, destination, overwrite: false);
                    moved = true;
                }, totalDeadline.Token);
            }
            catch (Exception error) when (moved)
            { throw new LinuxSignedPublicationUncertainException(error); }
            if (moved && !accepted) throw new LinuxSignedPublicationUncertainException();
            if (!accepted) throw new OperationCanceledException("The profile publication guard refused the download");
            if (!invoked || !moved) throw new InvalidOperationException("The publication guard did not complete its action");
            completed = true;
            return destination;
        }
        finally
        {
            if (!completed) try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
