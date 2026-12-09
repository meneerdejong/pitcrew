using System.Net.Http;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PitCrewSharp.Services.Desktop;

public enum LinuxUpdateState { Unknown, Current, Available }
public sealed record LinuxUpdateResult(LinuxUpdateState State, string? Latest = null, string? DownloadUrl = null, string? Sha256 = null);

// A late metadata response must not replace a newer check or a download already in progress.
public sealed class LinuxUpdateCheckOrder
{
    private long _generation;
    public long Begin() => Interlocked.Increment(ref _generation);
    public void Invalidate() => Interlocked.Increment(ref _generation);
    public bool IsCurrent(long generation) => Interlocked.Read(ref _generation) == generation;
}

// The view runs these transitions on its UI thread. A pending check may finish while the user
// chooses a folder or downloads, but it must never re-enable another check or replace progress.
public sealed class LinuxUpdateInteraction
{
    private readonly LinuxUpdateCheckOrder _order = new();
    private bool _checking, _downloading;
    public bool CanCheck => !_checking && !_downloading;
    public bool TryBeginCheck(out long generation)
    {
        generation = 0;
        if (!CanCheck) return false;
        _checking = true; generation = _order.Begin(); return true;
    }
    public bool CanApplyCheck(long generation) => !_downloading && _order.IsCurrent(generation);
    public void EndCheck() => _checking = false;
    public bool TryBeginDownload()
    {
        if (_downloading) return false;
        _downloading = true; _order.Invalidate(); return true;
    }
    public void EndDownload() => _downloading = false;
    public void Invalidate() => _order.Invalidate();
}

/// <summary>Checks the separate Linux x64 update channel and supports an explicit download; it never installs a package.</summary>
public static class LinuxUpdateCheck
{
    public static string CurrentVersion() => FormatVersion(typeof(LinuxUpdateCheck).Assembly.GetName().Version);
    private static string FormatVersion(Version? version) => version == null || version.Build < 0
        ? "0.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";

    public static Task<LinuxUpdateResult> CheckAsync(HttpClient client, string baseUrl, string current, CancellationToken token) =>
        CheckAsync(client, baseUrl, current, TimeSpan.FromSeconds(10), token);

    // Test the complete response deadline without making the fixture wait for the production timeout.
    internal static async Task<LinuxUpdateResult> CheckAsync(HttpClient client, string baseUrl, string current, TimeSpan timeout, CancellationToken token)
    {
        var unknown = new LinuxUpdateResult(LinuxUpdateState.Unknown);
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return unknown;
        if (!ValidVersion(current, out var installed)) return unknown;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/api/update/linux-x64");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode) return unknown;
            const int maximumBytes = 16 * 1024;
            if (response.Content.Headers.ContentLength is > maximumBytes) return unknown;
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var payload = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maximumBytes + 1 - (int)payload.Length)), deadline.Token);
                if (read == 0) break;
                payload.Write(buffer, 0, read);
                if (payload.Length > maximumBytes) return unknown;
            }
            using var doc = JsonDocument.Parse(payload.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return unknown;
            var names = new HashSet<string>(StringComparer.Ordinal);
            if (root.EnumerateObject().Any(property => !names.Add(property.Name))) return unknown;
            if (!root.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True
                || !root.TryGetProperty("platform", out var platform) || platform.ValueKind != JsonValueKind.String || platform.GetString() != "linux-x64"
                || !root.TryGetProperty("available", out var available) || available.ValueKind != JsonValueKind.True
                || !root.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.String || !ValidVersion(v.GetString(), out var latest)
                || !root.TryGetProperty("download_url", out var u) || u.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("sha256", out var sha) || sha.ValueKind != JsonValueKind.String) return unknown;
            var version = v.GetString()!; var digest = sha.GetString()!;
            var expectedUrl = $"https://pit.pitcrewdrive.nl/downloads/PitCrew-{version}-linux-x64.tar.gz";
            if (!string.Equals(u.GetString(), expectedUrl, StringComparison.Ordinal) || digest.Length != 64 || !digest.All(Uri.IsHexDigit)) return unknown;
            return new(latest > installed ? LinuxUpdateState.Available : LinuxUpdateState.Current, version, expectedUrl, digest);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException or ArgumentException or FormatException or InvalidOperationException)
        { return unknown; }
    }

    private static bool ValidVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrEmpty(text)) return false;
        var parts = text.Split('.');
        if (parts.Length != 3 || parts.Any(p => p.Length is < 1 or > 9 || (p.Length > 1 && p[0] == '0') || p.Any(c => c < '0' || c > '9'))) return false;
        if (!Version.TryParse(text, out var parsed) || parsed.Build < 0 || parsed.Revision >= 0) return false;
        version = parsed; return true;
    }

    /// <summary>Download into a user-selected directory. A file only appears under its final name after its hash matches.</summary>
    public static Task<string> DownloadAsync(LinuxUpdateResult release, string directory, Func<Action, bool> publish, IProgress<int>? progress = null,
        CancellationToken cancellationToken = default) => Task.Run(() => DownloadAsync(release, directory,
            new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }, publish, progress, cancellationToken), cancellationToken);

    // Handler injection is intentionally limited to the fixture. Production always disables redirects and cookies.
    internal static async Task<string> DownloadAsync(LinuxUpdateResult release, string directory, HttpMessageHandler handler,
        Func<Action, bool> publish, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        ArgumentNullException.ThrowIfNull(publish);
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            release.State != LinuxUpdateState.Available || !ValidVersion(release.Latest, out _) ||
            release.DownloadUrl != $"https://pit.pitcrewdrive.nl/downloads/PitCrew-{release.Latest}-linux-x64.tar.gz" ||
            release.Sha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit))
            throw new ArgumentException("Invalid Linux release metadata", nameof(release));
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException();
        cancellationToken.ThrowIfCancellationRequested();
        var destination = Path.Combine(directory, $"PitCrew-{release.Latest}-linux-x64.tar.gz");
        if (File.Exists(destination) || Directory.Exists(destination)) throw new IOException("The update file already exists");
        var temporary = Path.Combine(directory, ".pitcrew-download-" + Guid.NewGuid().ToString("N") + ".tmp");
        var completed = false;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, release.DownloadUrl);
            using var headersDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            headersDeadline.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headersDeadline.Token);
            headersDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
            if (!response.IsSuccessStatusCode || response.RequestMessage?.RequestUri?.AbsoluteUri != release.DownloadUrl)
                throw new IOException("The update server did not return the requested package");
            const long maximumBytes = 1536L * 1024 * 1024;
            var expectedLength = response.Content.Headers.ContentLength;
            if (expectedLength is <= 0 or > maximumBytes) throw new IOException("Invalid update package size");
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var target = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            {
                var buffer = new byte[81920]; long total = 0; var lastProgress = -1;
                while (true)
                {
                    using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    readDeadline.CancelAfter(TimeSpan.FromSeconds(30));
                    var read = await source.ReadAsync(buffer, readDeadline.Token);
                    if (read == 0) break;
                    total += read;
                    if (total > maximumBytes || (expectedLength.HasValue && total > expectedLength.Value)) throw new IOException("Update package exceeds its expected size");
                    sha.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    if (expectedLength is > 0)
                    {
                        var value = (int)(100 * total / expectedLength.Value);
                        if (value != lastProgress) { lastProgress = value; progress?.Report(value); }
                    }
                }
                if (total == 0 || (expectedLength.HasValue && total != expectedLength.Value)) throw new IOException("Incomplete update package");
                if (!CryptographicOperations.FixedTimeEquals(sha.GetHashAndReset(), Convert.FromHexString(hash)))
                    throw new IOException("Update package checksum does not match");
                await target.FlushAsync(cancellationToken);
                LinuxDurability.FlushFile(target);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // The host serializes this final move with a profile switch. A rejected publication leaves no final file.
            if (!publish(() => File.Move(temporary, destination, overwrite: false)))
                throw new OperationCanceledException(cancellationToken);
            completed = true;
            return destination;
        }
        finally
        {
            if (!completed) try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
