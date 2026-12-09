using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Services.Desktop;

int count = 0;
void Check(bool pass, string name)
{ if (!pass) throw new Exception("FAIL " + name); Console.WriteLine("PASS " + name); count++; }
var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
var installed = new Version(0, 8, 6);
using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var spki = signer.ExportSubjectPublicKeyInfo();
var keyId = Convert.ToHexStringLower(SHA256.HashData(spki));
var keys = new Dictionary<string, byte[]> { [keyId] = spki };
byte[] Metadata(string version = "0.8.7", string platform = "linux-x64", long? expiry = null, long size = 8) =>
    JsonSerializer.SerializeToUtf8Bytes(new { schema = 1, platform, version, sha256 = new string('a', 64), size, expires = expiry ?? now.AddHours(1).ToUnixTimeSeconds(), keyId });
byte[] Sign(byte[] payload, ECDsa? key = null) => (key ?? signer).SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
string Envelope(byte[] metadata, byte[] signature) => JsonSerializer.Serialize(new { metadata = Convert.ToBase64String(metadata), signature = Convert.ToBase64String(signature) });
var metadata = Metadata(); var signature = Sign(metadata); var envelope = Envelope(metadata, signature);
async Task<LinuxSignedChannelOffer?> Run(string body, IReadOnlyDictionary<string, byte[]>? trusted = null,
    Version? version = null, DateTimeOffset? at = null, HttpStatusCode status = HttpStatusCode.OK,
    TimeSpan? timeout = null, CancellationToken cancellation = default)
{
    using var client = new HttpClient(new Wire(Encoding.UTF8.GetBytes(body)) { Status = status }) { Timeout = Timeout.InfiniteTimeSpan };
    return await LinuxSignedChannel.CheckAsync(client, trusted ?? keys, version ?? installed, () => at ?? now,
        timeout ?? TimeSpan.FromSeconds(2), cancellation);
}
var offer = await Run(envelope);
Check(offer != null && offer.Release.Version == new Version(0, 8, 7) && offer.Release.Size == 8, "signed exact metadata is accepted");
Check(offer!.DownloadUri.AbsoluteUri == "https://pit.pitcrewdrive.nl/downloads/PitCrew-0.8.7-linux-x64.tar.gz", "archive URL is derived from verified version");
Check(offer.Revalidate(keys, now, installed) != null, "original signed bytes can be revalidated");
Check(offer.Revalidate(keys, now.AddHours(1), installed) == null, "revalidation refuses an expired offer");
Check(offer.Revalidate(keys, now, new Version(0, 8, 7)) == null, "revalidation refuses an already installed version");
Check(offer.Revalidate(new Dictionary<string, byte[]>(), now, installed) == null, "revalidation rejects a removed key");
var advancingClock = 0;
using (var client = new HttpClient(new Wire(Encoding.UTF8.GetBytes(envelope))))
    Check(await LinuxSignedChannel.CheckAsync(client, keys, installed, () => ++advancingClock == 1 ? now : now.AddHours(1), TimeSpan.FromSeconds(2), default) == null && advancingClock == 2,
        "expiry reached during verification is rejected before returning");
var capture = new Wire(Encoding.UTF8.GetBytes(envelope));
using (var client = new HttpClient(capture))
    Check(await LinuxSignedChannel.CheckAsync(client, keys, installed, () => now, TimeSpan.FromSeconds(2), default) != null &&
        capture.Count == 1 && capture.Uri == LinuxSignedChannel.TestContractEndpoint && capture.Method == HttpMethod.Get && capture.Authorization == null,
        "the test contract makes exactly one anonymous request to the fixed endpoint");
var noKey = new Wire(Encoding.UTF8.GetBytes(envelope));
using (var client = new HttpClient(noKey))
    Check(await LinuxSignedChannel.CheckAsync(client, new Dictionary<string, byte[]>(), installed, () => now, TimeSpan.FromSeconds(2), default) == null && noKey.Count == 0,
        "an empty trust store refuses before any network request");
Check(await Run(envelope, new Dictionary<string, byte[]> { [keyId] = other.ExportSubjectPublicKeyInfo() }) == null, "substituted public key is refused");
Check(await Run(Envelope(metadata, Sign(metadata, other))) == null, "signature by another key is refused");
var otherSpki = other.ExportSubjectPublicKeyInfo();
var otherId = Convert.ToHexStringLower(SHA256.HashData(otherSpki));
async Task<bool> ChangedDuringRequest(Dictionary<string, byte[]> mutable, Action change)
{
    var held = new HeldWire(Encoding.UTF8.GetBytes(envelope));
    using var client = new HttpClient(held);
    var pending = LinuxSignedChannel.CheckAsync(client, mutable, installed, () => now, TimeSpan.FromSeconds(2), default);
    await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));
    change(); held.Continue.TrySetResult();
    return await pending == null;
}
var added = new Dictionary<string, byte[]> { [otherId] = otherSpki };
Check(await ChangedDuringRequest(added, () => added[keyId] = spki), "key added during request cannot authorize old response");
var removed = new Dictionary<string, byte[]> { [keyId] = spki };
Check(await ChangedDuringRequest(removed, () => removed.Remove(keyId)), "key removed during request cannot authorize old response");
var replaced = new Dictionary<string, byte[]> { [keyId] = spki };
Check(await ChangedDuringRequest(replaced, () => replaced[keyId] = otherSpki), "key replaced during request cannot authorize old response");
var bytesMutated = spki.ToArray(); var mutatedKeys = new Dictionary<string, byte[]> { [keyId] = bytesMutated };
Check(await ChangedDuringRequest(mutatedKeys, () => Array.Clear(bytesMutated)), "in-place key bytes mutated during request cannot authorize old response");
var tooMany = Enumerable.Range(0, 17).ToDictionary(i => i.ToString("x64"), _ => spki);
var invalidKeys = new Dictionary<string, byte[]> { [keyId] = null! };
var boundedWire = new Wire(Encoding.UTF8.GetBytes(envelope));
using (var client = new HttpClient(boundedWire))
{
    Check(await LinuxSignedChannel.CheckAsync(client, tooMany, installed, () => now, TimeSpan.FromSeconds(2), default) == null && boundedWire.Count == 0,
        "oversized trust set is rejected before network access");
    Check(await LinuxSignedChannel.CheckAsync(client, invalidKeys, installed, () => now, TimeSpan.FromSeconds(2), default) == null && boundedWire.Count == 0,
        "invalid trust entry is rejected before network access");
    Check(await LinuxSignedChannel.CheckAsync(client, new BrokenKeys(), installed, () => now, TimeSpan.FromSeconds(2), default) == null && boundedWire.Count == 0,
        "concurrent trust-set enumeration failure is refused");
}

var innerDuplicate = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(metadata).Replace("\"schema\":1", "\"schema\":1,\"schema\":1"));
Check(await Run(Envelope(innerDuplicate, Sign(innerDuplicate))) == null, "duplicate signed metadata fields are refused even with a valid signature");
var innerUnknown = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(metadata).Replace("\"schema\":1", "\"schema\":1,\"download_url\":\"https://evil.invalid\""));
Check(await Run(Envelope(innerUnknown, Sign(innerUnknown))) == null, "an unsigned-destination field is refused inside signed metadata");
var altered = metadata.ToArray(); altered[Array.IndexOf(altered, (byte)'7')] = (byte)'8';
Check(await Run(Envelope(altered, signature)) == null, "changed signed bytes are refused");
Check(await Run(Envelope(Metadata(platform: "windows"), Sign(Metadata(platform: "windows")))) == null, "wrong platform is refused even with valid signature");
Check(await Run(Envelope(Metadata(expiry: now.ToUnixTimeSeconds()), Sign(Metadata(expiry: now.ToUnixTimeSeconds())))) == null, "expiry boundary is refused");
Check(await Run(Envelope(Metadata(size: LinuxSignedRelease.MaximumPackageBytes + 1), Sign(Metadata(size: LinuxSignedRelease.MaximumPackageBytes + 1)))) == null, "signed oversized package is refused");
Check(await Run(envelope, version: new Version(0, 8, 7)) == null && await Run(envelope, version: new Version(0, 8, 8)) == null, "same version and downgrade are refused");
Check(await Run("{}") == null && await Run("{broken") == null, "missing and malformed envelopes are refused");
Check(await Run(envelope.Replace("\"metadata\":", "\"metadata\":\"AA==\",\"metadata\":")) == null, "duplicate envelope fields are refused");
Check(await Run(envelope[..^1] + ",\"url\":\"https://evil.invalid\"}") == null, "unsigned extra fields are refused");
Check(await Run(envelope.Replace("\"signature\":\"", "\"signature\":\" ")) == null, "noncanonical base64 whitespace is refused");
Check(await Run(Envelope(metadata, signature[..^1])) == null, "short signature is refused");
var huge = new string('x', LinuxSignedChannel.MaximumEnvelopeBytes + 1);
var advertised = new Wire(Encoding.UTF8.GetBytes(huge));
using (var client = new HttpClient(advertised))
    Check(await LinuxSignedChannel.CheckAsync(client, keys, installed, () => now, TimeSpan.FromSeconds(2), default) == null && advertised.BytesRead == 0,
        "advertised oversized envelope is refused before reading");
var unadvertised = new Wire(Encoding.UTF8.GetBytes(huge)) { UnknownLength = true };
using (var client = new HttpClient(unadvertised))
    Check(await LinuxSignedChannel.CheckAsync(client, keys, installed, () => now, TimeSpan.FromSeconds(2), default) == null &&
        unadvertised.BytesRead <= LinuxSignedChannel.MaximumEnvelopeBytes + 1, "unadvertised body is read only to the size limit plus one");
var badLength = new Wire(Encoding.UTF8.GetBytes(envelope)) { ClaimedLength = Encoding.UTF8.GetByteCount(envelope) + 1 };
using (var client = new HttpClient(badLength))
    Check(await LinuxSignedChannel.CheckAsync(client, keys, installed, () => now, TimeSpan.FromSeconds(2), default) == null, "a truncated declared body is refused");
var redirect = new Wire(Encoding.UTF8.GetBytes(envelope)) { Status = HttpStatusCode.Redirect };
using (var client = new HttpClient(redirect))
    Check(await LinuxSignedChannel.CheckAsync(client, keys, installed, () => now, TimeSpan.FromSeconds(2), default) == null && redirect.Count == 1, "redirect response is not accepted or retried");
Check(await Run(envelope, status: HttpStatusCode.PartialContent) == null, "partial-content status is refused");
var switched = new Wire(Encoding.UTF8.GetBytes(envelope)) { FinalUri = "https://other.invalid/" };
using (var client = new HttpClient(switched))
    Check(await LinuxSignedChannel.CheckAsync(client, keys, installed, () => now, TimeSpan.FromSeconds(2), default) == null, "unexpected final response URL is refused");
var blocked = new Wire(Encoding.UTF8.GetBytes(envelope)) { StallBody = true };
using (var client = new HttpClient(blocked))
    Check(await LinuxSignedChannel.CheckAsync(client, keys, installed, () => now, TimeSpan.FromMilliseconds(100), default) == null, "deadline covers a stalled response body");
var headers = new Wire(Encoding.UTF8.GetBytes(envelope)) { StallHeaders = true };
using (var client = new HttpClient(headers))
    Check(await LinuxSignedChannel.CheckAsync(client, keys, installed, () => now, TimeSpan.FromMilliseconds(100), default) == null, "deadline covers stalled response headers");
using (var cancellation = new CancellationTokenSource())
using (var client = new HttpClient(new Wire(Encoding.UTF8.GetBytes(envelope)) { StallBody = true }))
{
    cancellation.CancelAfter(100);
    try { await LinuxSignedChannel.CheckAsync(client, keys, installed, () => now, TimeSpan.FromSeconds(2), cancellation.Token); throw new Exception("cancellation ignored"); }
    catch (OperationCanceledException) { Check(true, "caller cancellation propagates"); }
}
using (var cancellation = new CancellationTokenSource())
using (var handler = new CancelResponseWire())
using (var client = new HttpClient(handler))
{
    var pending = LinuxSignedChannel.CheckAsync(client, keys, installed, () => now, TimeSpan.FromSeconds(2), cancellation.Token);
    await handler.Entered.Task.WaitAsync(TimeSpan.FromSeconds(1)); cancellation.Cancel();
    try { await pending; throw new Exception("cancellation with HTTP error ignored"); }
    catch (OperationCanceledException) { Check(true, "cancellation propagates if handler returns an HTTP error"); }
}
using (var cancellation = new CancellationTokenSource())
using (var body = new CancelEofBody())
using (var client = new HttpClient(new CancelBodyWire(body)))
{
    var pending = LinuxSignedChannel.CheckAsync(client, keys, installed, () => now, TimeSpan.FromSeconds(2), cancellation.Token);
    await body.Entered.Task.WaitAsync(TimeSpan.FromSeconds(1)); cancellation.Cancel();
    try { await pending; throw new Exception("cancellation with EOF ignored"); }
    catch (OperationCanceledException) { Check(true, "cancellation propagates if response body returns EOF"); }
}
Console.WriteLine($"{count} passed; synthetic HTTP and temporary in-memory keys only");

sealed class CancelResponseWire : HttpMessageHandler
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Entered.TrySetResult();
        try { await Task.Delay(Timeout.Infinite, token); } catch (OperationCanceledException) { }
        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request };
    }
}

sealed class CancelBodyWire(CancelEofBody body) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StreamContent(body) });
}

sealed class CancelEofBody : Stream
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        Entered.TrySetResult();
        try { await Task.Delay(Timeout.Infinite, token); } catch (OperationCanceledException) { }
        return 0;
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

sealed class HeldWire(byte[] bytes) : HttpMessageHandler
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Started.TrySetResult(); await Continue.Task.WaitAsync(token);
        return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(bytes) };
    }
}

sealed class BrokenKeys : IReadOnlyDictionary<string, byte[]>
{
    public int Count => 1;
    public IEnumerable<string> Keys => throw new InvalidOperationException();
    public IEnumerable<byte[]> Values => throw new InvalidOperationException();
    public byte[] this[string key] => throw new InvalidOperationException();
    public bool ContainsKey(string key) => throw new InvalidOperationException();
    public bool TryGetValue(string key, out byte[] value) => throw new InvalidOperationException();
    public IEnumerator<KeyValuePair<string, byte[]>> GetEnumerator() => throw new InvalidOperationException();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

sealed class Wire(byte[] bytes) : HttpMessageHandler
{
    public int Count, BytesRead;
    public bool UnknownLength, StallBody, StallHeaders;
    public long? ClaimedLength;
    public string? FinalUri, Uri;
    public HttpMethod? Method;
    public string? Authorization;
    public HttpStatusCode Status = HttpStatusCode.OK;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Count++; Uri = request.RequestUri?.AbsoluteUri; Method = request.Method; Authorization = request.Headers.Authorization?.ToString();
        if (StallHeaders) await Task.Delay(Timeout.Infinite, token);
        var content = new StreamContent(new WireStream(bytes, n => BytesRead += n, StallBody));
        if (!UnknownLength) content.Headers.ContentLength = ClaimedLength ?? bytes.Length;
        return new HttpResponseMessage(Status) { RequestMessage = FinalUri == null ? request : new HttpRequestMessage(HttpMethod.Get, FinalUri), Content = content };
    }
}

sealed class WireStream(byte[] bytes, Action<int> read, bool stall) : Stream
{
    private int _position;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (stall) await Task.Delay(Timeout.Infinite, cancellationToken);
        var n = Math.Min(buffer.Length, bytes.Length - _position);
        bytes.AsMemory(_position, n).CopyTo(buffer); _position += n; read(n); return n;
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
