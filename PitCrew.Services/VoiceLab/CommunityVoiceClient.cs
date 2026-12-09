using System.Net.Http.Headers;
using System.Text.Json;

namespace PitCrewSharp.Services.VoiceLab;

/// <summary>A voice someone shared from their Voice Lab (server: routes/community_voice_routes.py).</summary>
public sealed record CommunityVoice(int Id, string Language, string Name, string Description, string Maker, bool IsMine,
    string Status, string ReviewNote, long SizeBytes, int Lines, double Minutes, int Downloads);

/// <summary>
/// Sharing and finding community voices. Sharing needs an account and the maker's consent; what is shared waits for
/// review before others see it. A downloaded voice is imported like any Piper voice, under its own id
/// (<c>{locale}-community_{id}-medium</c>), so it shows in every coach's voice list.
/// </summary>
public sealed class CommunityVoiceClient
{
    /// <summary>The consent text the player agreed to; the server only takes versions it knows.</summary>
    public const string ConsentVersion = "2026-10-29";

    private readonly Func<string> _baseUrl;
    private readonly Func<string?> _token;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(20) };

    public string LastError { get; private set; } = "";

    public CommunityVoiceClient(Func<string> baseUrl, Func<string?> token)
    {
        _baseUrl = baseUrl;
        _token = token;
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, _baseUrl().TrimEnd('/') + path);
        var token = _token();
        if (!string.IsNullOrEmpty(token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    public async Task<List<CommunityVoice>> ListAsync(string? language = null, bool mine = false)
    {
        var path = mine ? "/api/community-voices/mine" : "/api/community-voices" + (language != null ? $"?language={language}" : "");
        var body = await GetJsonAsync(path);
        var list = new List<CommunityVoice>();
        if (body is not { } root || !root.TryGetProperty("voices", out var voices)) return list;
        foreach (var v in voices.EnumerateArray())
        {
            string S(string n) => v.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
            double D(string n) => v.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : 0;
            list.Add(new CommunityVoice((int)D("id"), S("language"), S("name"), S("description"), S("maker"),
                v.TryGetProperty("is_mine", out var m) && m.ValueKind == JsonValueKind.True, S("status"), S("review_note"),
                (long)D("size_bytes"), (int)D("lines"), D("minutes"), (int)D("downloads")));
        }
        return list;
    }

    /// <summary>Shared voices per language, for "these languages still wait for a voice".</summary>
    public async Task<Dictionary<string, int>> LanguagesAsync()
    {
        var result = new Dictionary<string, int>();
        var body = await GetJsonAsync("/api/community-voices/languages");
        if (body is { } root && root.TryGetProperty("languages", out var langs))
            foreach (var p in langs.EnumerateObject()) result[p.Name] = p.Value.GetInt32();
        return result;
    }

    private async Task<JsonElement?> GetJsonAsync(string path)
    {
        LastError = "";
        try
        {
            using var response = await Http.SendAsync(Request(HttpMethod.Get, path));
            if (!response.IsSuccessStatusCode)
            {
                LastError = $"HTTP {(int)response.StatusCode}";
                return null;
            }
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.Clone();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return null;
        }
    }

    /// <summary>Share an exported voice with its sample. Returns the new id, or null with <see cref="LastError"/>.</summary>
    public async Task<int?> ShareAsync(string onnxPath, string samplePath, string language, string name, string description,
        int lines, double minutes, IProgress<int>? progress = null)
    {
        LastError = "";
        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(name), "name");
            form.Add(new StringContent(description), "description");
            form.Add(new StringContent(language), "language");
            form.Add(new StringContent("yes"), "consent");
            form.Add(new StringContent(ConsentVersion), "consent_version");
            form.Add(new StringContent(lines.ToString()), "lines");
            form.Add(new StringContent(minutes.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)), "minutes");
            form.Add(new ProgressContent(File.OpenRead(onnxPath), progress), "model", "voice.onnx");
            form.Add(new ByteArrayContent(await File.ReadAllBytesAsync(onnxPath + ".json")), "config", "voice.onnx.json");
            form.Add(new ByteArrayContent(await File.ReadAllBytesAsync(samplePath)), "sample", "sample.wav");
            var request = Request(HttpMethod.Post, "/api/community-voices");
            request.Content = form;
            using var response = await Http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
            if (response.IsSuccessStatusCode && doc.RootElement.TryGetProperty("id", out var id)) return id.GetInt32();
            LastError = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() ?? "" : $"HTTP {(int)response.StatusCode}";
            return null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return null;
        }
    }

    public async Task<bool> DeleteAsync(int id)
    {
        try
        {
            using var response = await Http.SendAsync(Request(HttpMethod.Delete, $"/api/community-voices/{id}"));
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
    }

    /// <summary>The voice id a downloaded community voice gets in the voices folder.</summary>
    public static string LocalVoiceId(CommunityVoice voice) =>
        $"{VoiceLabService.Language(voice.Language).Locale}-community_{voice.Id}-medium";

    /// <summary>Download a voice's sample to play it (cached in the temp folder).</summary>
    public async Task<string?> DownloadSampleAsync(CommunityVoice voice)
    {
        var path = Path.Combine(Path.GetTempPath(), $"pitcrew-community-voice-{voice.Id}.wav");
        if (File.Exists(path)) return path;
        return await DownloadAsync($"/api/community-voices/{voice.Id}/sample", path) ? path : null;
    }

    /// <summary>Download model and config into <paramref name="folder"/> as {id}.onnx(.json); returns the .onnx path.</summary>
    public async Task<string?> DownloadVoiceAsync(CommunityVoice voice, string folder, IProgress<int>? progress = null)
    {
        Directory.CreateDirectory(folder);
        var onnx = Path.Combine(folder, LocalVoiceId(voice) + ".onnx");
        if (!await DownloadAsync($"/api/community-voices/{voice.Id}/config", onnx + ".json")) return null;
        if (!await DownloadAsync($"/api/community-voices/{voice.Id}/model", onnx, progress, voice.SizeBytes)) return null;
        // The name the voice lists itself under: its own, with its maker.
        try
        {
            var config = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(onnx + ".json"))!.AsObject();
            var meta = config["pitcrew"] as System.Text.Json.Nodes.JsonObject ?? new System.Text.Json.Nodes.JsonObject();
            meta["name"] = voice.Maker.Length > 0 ? $"{voice.Name} ({voice.Maker})" : voice.Name;
            meta["community_id"] = voice.Id;
            config["pitcrew"] = meta;
            await File.WriteAllTextAsync(onnx + ".json", config.ToJsonString());
        }
        catch { }
        return onnx;
    }

    private async Task<bool> DownloadAsync(string path, string target, IProgress<int>? progress = null, long size = 0)
    {
        LastError = "";
        try
        {
            using var response = await Http.SendAsync(Request(HttpMethod.Get, path), HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
            {
                LastError = $"HTTP {(int)response.StatusCode}";
                return false;
            }
            var total = response.Content.Headers.ContentLength ?? size;
            await using var source = await response.Content.ReadAsStreamAsync();
            await using (var file = File.Create(target + ".part"))
            {
                var buffer = new byte[1 << 16];
                long done = 0;
                int read;
                while ((read = await source.ReadAsync(buffer)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read));
                    done += read;
                    if (total > 0) progress?.Report((int)(done * 100 / total));
                }
            }
            File.Move(target + ".part", target, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            try { File.Delete(target + ".part"); } catch { }
            return false;
        }
    }

    /// <summary>A file upload that reports how far it is.</summary>
    private sealed class ProgressContent : HttpContent
    {
        private readonly Stream _stream;
        private readonly IProgress<int>? _progress;

        public ProgressContent(Stream stream, IProgress<int>? progress)
        {
            _stream = stream;
            _progress = progress;
            Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }

        protected override async Task SerializeToStreamAsync(Stream target, System.Net.TransportContext? context)
        {
            var buffer = new byte[1 << 16];
            long done = 0;
            int read;
            while ((read = await _stream.ReadAsync(buffer)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read));
                done += read;
                _progress?.Report((int)(done * 100 / Math.Max(1, _stream.Length)));
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _stream.Length;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _stream.Dispose();
            base.Dispose(disposing);
        }
    }
}
