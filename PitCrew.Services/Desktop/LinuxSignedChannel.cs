using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace PitCrewSharp.Services.Desktop;

/// <summary>
/// A signed metadata response, authenticated only against the keys and time supplied by its caller.
/// Package bytes, durable anti-rollback state and any installation are outside this type. Retain and
/// revalidate the original signed bytes immediately before use; an offer does not expire itself.
/// </summary>
public sealed class LinuxSignedChannelOffer
{
    private readonly byte[] _metadata, _signature;
    private LinuxSignedChannelOffer(byte[] metadata, byte[] signature, LinuxSignedRelease release)
        => (_metadata, _signature, Release) = (metadata, signature, release);

    public LinuxSignedRelease Release { get; }
    // This address is derived solely from a version that passed signature and strict syntax checks.
    public Uri DownloadUri => new($"https://pit.pitcrewdrive.nl/downloads/PitCrew-{Release.Version.ToString(3)}-linux-x64.tar.gz");

    // Receipt contents are not a trust anchor. They retain the exact signed bytes so another
    // process can independently revalidate them with its own trusted key set and clock.
    internal byte[] ExportReceipt() => JsonSerializer.SerializeToUtf8Bytes(new
    { metadata = Convert.ToBase64String(_metadata), signature = Convert.ToBase64String(_signature) });

    internal static LinuxSignedChannelOffer? Verify(byte[] metadata, byte[] signature,
        IReadOnlyDictionary<string, byte[]> keys, DateTimeOffset now, Version installed)
    {
        var signedBytes = metadata.ToArray();
        var signatureBytes = signature.ToArray();
        var release = LinuxSignedRelease.VerifyMetadata(signedBytes, signatureBytes, keys, now, installed);
        return release == null ? null : new(signedBytes, signatureBytes, release);
    }

    /// <summary>Recheck the original bytes against the current trust set, clock and version.</summary>
    public LinuxSignedRelease? Revalidate(IReadOnlyDictionary<string, byte[]> keys, DateTimeOffset now, Version installed) =>
        LinuxSignedRelease.VerifyMetadata(_metadata, _signature, keys, now, installed);
}

/// <summary>
/// Proposed, not deployed, signed Linux channel. This component is not connected to the app.
/// The proposed endpoint returns exactly {"metadata":"BASE64","signature":"BASE64"}; metadata
/// is the original UTF-8 byte sequence signed with a pinned P-256 key, and signature is 64-byte
/// IEEE P1363. Both strings use canonical standard base64. There is no unsigned-channel fallback.
/// A trusted clock, provisioned keys, version/hash history, publication and installation remain
/// independent requirements. The endpoint and envelope are a test contract, not a server claim.
/// </summary>
public static class LinuxSignedChannel
{
    public const string TestContractEndpoint = "https://api.pitcrewdrive.nl/api/update/linux-x64/signed-v1";
    internal const int MaximumEnvelopeBytes = 8192;

    public static async Task<LinuxSignedChannelOffer?> CheckAsync(IReadOnlyDictionary<string, byte[]> trustedKeys,
        Version installedVersion, Func<DateTimeOffset> clock, CancellationToken cancellationToken = default)
    {
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        return await CheckAsync(client, trustedKeys, installedVersion, clock, TimeSpan.FromSeconds(10), cancellationToken);
    }

    // Only test fixtures may inject a client. The production entry point above disables redirects and cookies.
    internal static async Task<LinuxSignedChannelOffer?> CheckAsync(HttpClient client, IReadOnlyDictionary<string, byte[]> trustedKeys,
        Version installedVersion, Func<DateTimeOffset> clock, TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            client == null || trustedKeys == null || installedVersion == null || clock == null ||
            timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(1)) return null;
        try
        {
            // A caller may change trust while awaiting the server. Require the same metadata to
            // verify against independent, bounded snapshots taken before and after the request.
            // This does not attest uninterrupted trust; the caller must revalidate before use.
            var initialKeys = SnapshotKeys(trustedKeys);
            cancellationToken.ThrowIfCancellationRequested();
            if (initialKeys == null) return null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, TestContractEndpoint);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri?.AbsoluteUri != TestContractEndpoint)
                return null;
            var expected = response.Content.Headers.ContentLength;
            if (expected is <= 0 or > MaximumEnvelopeBytes) return null;
            await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var output = new MemoryStream();
            var buffer = new byte[2048];
            while (true)
            {
                int read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, MaximumEnvelopeBytes + 1 - (int)output.Length)), deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                if (read == 0) break;
                output.Write(buffer, 0, read);
                if (output.Length > MaximumEnvelopeBytes || (expected.HasValue && output.Length > expected.Value)) return null;
            }
            if (output.Length == 0 || (expected.HasValue && output.Length != expected.Value)) return null;
            deadline.Token.ThrowIfCancellationRequested();
            var decoded = TryDecodeEnvelope(output.ToArray(), out var metadata, out var signature);
            deadline.Token.ThrowIfCancellationRequested();
            if (!decoded) return null;
            var now = clock();
            var offer = LinuxSignedChannelOffer.Verify(metadata, signature, initialKeys, now, installedVersion);
            deadline.Token.ThrowIfCancellationRequested();
            if (offer == null) return null;
            var currentKeys = SnapshotKeys(trustedKeys);
            deadline.Token.ThrowIfCancellationRequested();
            if (currentKeys == null) return null;
            var valid = offer.Revalidate(currentKeys, clock(), installedVersion);
            deadline.Token.ThrowIfCancellationRequested();
            return valid == null ? null : offer;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
        { cancellationToken.ThrowIfCancellationRequested(); return null; }
    }

    // Shared by the network channel and restart receipts. Parsing never reserializes signed bytes.
    internal static bool TryDecodeEnvelope(ReadOnlyMemory<byte> bytes, out byte[] metadata, out byte[] signature)
    {
        metadata = []; signature = [];
        if (bytes.Length is 0 or > MaximumEnvelopeBytes) return false;
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            var fields = document.RootElement.EnumerateObject().ToArray();
            if (fields.Length != 2 || fields.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != 2 ||
                fields.Any(x => x.Name is not ("metadata" or "signature") || x.Value.ValueKind != JsonValueKind.String)) return false;
            var decodedMetadata = Decode(document.RootElement.GetProperty("metadata").GetString(), LinuxSignedRelease.MaximumMetadataBytes);
            var decodedSignature = Decode(document.RootElement.GetProperty("signature").GetString(), 64);
            if (decodedMetadata == null || decodedSignature is not { Length: 64 }) return false;
            metadata = decodedMetadata; signature = decodedSignature; return true;
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or ArgumentException)
        { return false; }
    }

    internal static Dictionary<string, byte[]>? SnapshotKeys(IReadOnlyDictionary<string, byte[]> keys)
    {
        if (keys.Count is 0 or > 16) return null;
        var copy = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var entry in keys)
        {
            if (copy.Count >= 16 || entry.Key == null || entry.Key.Length != 64 ||
                entry.Key.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) ||
                entry.Value == null || entry.Value.Length is 0 or > 1024) return null;
            copy.Add(entry.Key, entry.Value.ToArray());
        }
        return copy.Count == 0 ? null : copy;
    }

    private static byte[]? Decode(string? text, int maximum)
    {
        if (string.IsNullOrEmpty(text) || text.Length > ((maximum + 2) / 3) * 4) return null;
        var result = Convert.FromBase64String(text);
        return result.Length is > 0 && result.Length <= maximum && Convert.ToBase64String(result) == text ? result : null;
    }
}
