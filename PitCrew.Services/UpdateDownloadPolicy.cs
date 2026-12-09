using System.Security.Cryptography;

namespace PitCrewSharp.Services;

/// <summary>The updater never sends an account token, accepts only PitCrew HTTPS, and verifies the release hash.</summary>
public static class UpdateDownloadPolicy
{
    public static bool IsTrustedUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo)
        && (uri.Host.Equals("pit.pitcrewdrive.nl", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("pitcrewdrive.nl", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("api.pitcrewdrive.nl", StringComparison.OrdinalIgnoreCase));

    public static bool IsSha256(string? value) => value?.Length == 64 && value.All(Uri.IsHexDigit);

    public static string NewInstallerPath(string directory) => Path.Combine(directory, $"PitCrew-{Guid.NewGuid():N}.msi");

    public static async Task<string?> DownloadVerifiedAsync(HttpClient client, string url, string? expectedSha256,
        string directory, Action<int>? progress = null, CancellationToken token = default, TimeSpan? stallTimeout = null)
    {
        if (!IsTrustedUrl(url) || !IsSha256(expectedSha256)) return null;
        client.DefaultRequestHeaders.Authorization = null;
        string? path = null;
        bool verified = false;
        try
        {
            for (int redirects = 0; redirects <= 3; redirects++)
            {
                if (!IsTrustedUrl(url)) return null;
                using var headersTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                headersTimeout.CancelAfter(stallTimeout ?? TimeSpan.FromSeconds(30));
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, headersTimeout.Token);
                headersTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
                if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
                {
                    url = new Uri(new Uri(url), location).AbsoluteUri;
                    continue;
                }
                response.EnsureSuccessStatusCode();
                if (!IsTrustedUrl(response.RequestMessage?.RequestUri?.AbsoluteUri ?? url)) return null;
                Directory.CreateDirectory(directory);
                path = NewInstallerPath(directory);
                var length = response.Content.Headers.ContentLength;
                const long maxBytes = 1536L * 1024 * 1024;
                if (length > maxBytes) return null;
                await using (var input = await response.Content.ReadAsStreamAsync(token))
                await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    long total = 0;
                    int read;
                    while (true)
                    {
                        using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                        readTimeout.CancelAfter(stallTimeout ?? TimeSpan.FromSeconds(30));
                        read = await input.ReadAsync(buffer, readTimeout.Token);
                        if (read == 0) break;
                        total += read;
                        if (total > maxBytes) throw new IOException("Installer exceeds the download limit");
                        await output.WriteAsync(buffer.AsMemory(0, read), token);
                        if (length > 0) progress?.Invoke((int)(100 * total / length.Value));
                    }
                }
                verified = await MatchesSha256Async(path, expectedSha256!, token);
                return verified ? path : null;
            }
            return null;
        }
        finally
        {
            if (!verified && path != null) try { File.Delete(path); } catch (IOException) { }
        }
    }

    public static async Task<bool> MatchesSha256Async(string path, string expected, CancellationToken token = default)
    {
        if (!IsSha256(expected)) return false;
        await using var stream = File.OpenRead(path);
        var actual = await SHA256.HashDataAsync(stream, token);
        return CryptographicOperations.FixedTimeEquals(actual, Convert.FromHexString(expected));
    }
}
