using System.Collections.Concurrent;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NAudio.Wave;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Generic custom API TTS service. Supports HuggingFace Inference API,
/// OpenAI-compatible TTS endpoints (Kokoro-FastAPI and the like), and fully custom configurations.
/// As <see cref="IExternalVoice"/> it makes the coaches' lines for TtsService (each coach his own voice on the server);
/// <see cref="SpeakAsync"/> is the Test button.
/// </summary>
public class CustomApiTtsService : IExternalVoice, IDisposable
{
    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(60) };
    private string _apiUrl = "";
    private string _apiKey = "";
    private string _model = "";
    private string _preset = "huggingface"; // "huggingface", "openai", "custom"
    private string _cachePath = "";
    private bool _isSpeaking;
    private IWavePlayer? _waveOut;
    private readonly object _lock = new();

    /// <summary>A line during a drive that takes longer than this is late news: the coach says it with his own voice.</summary>
    private static readonly TimeSpan LineTimeout = TimeSpan.FromSeconds(8);

    /// <summary>The coaches in the order a voice is borrowed: a coach without his own voice speaks with the first one set.</summary>
    public static readonly string[] Coaches = { "Jack", "Carlo", "Fred" };

    /// <summary>Per-coach voice/speaker parameter (read by the speech thread while the settings change it)</summary>
    public ConcurrentDictionary<string, string> CoachVoices { get; } = new();

    /// <summary>Whether currently playing audio</summary>
    public bool IsSpeaking => _isSpeaking;

    /// <summary>Audio output device number (-1 = default)</summary>
    public int DeviceNumber { get; set; } = -1;

    /// <summary>Volume 0.0 to 2.0 (a gain, see VoiceOutput)</summary>
    public float Volume { get; set; } = 0.8f;

    public string LastError { get; private set; } = "";

    public event EventHandler<string>? OnSpeak;
    public event EventHandler<string>? OnError;

    /// <summary>Known API presets with URL templates and request formats</summary>
    public static readonly Dictionary<string, TtsApiPreset> Presets = new()
    {
        ["huggingface"] = new TtsApiPreset
        {
            Name = "HuggingFace Inference API",
            UrlTemplate = "https://router.huggingface.co/hf-inference/models/{model}",
            AuthHeader = "Authorization",
            AuthPrefix = "Bearer ",
            BuildRequest = (text, model, voice, speed) => JsonSerializer.Serialize(new { inputs = text }),
            ContentType = "application/json",
            SupportsVoice = false
        },
        ["openai"] = new TtsApiPreset
        {
            Name = "OpenAI-compatible",
            UrlTemplate = "{base}/v1/audio/speech",
            AuthHeader = "Authorization",
            AuthPrefix = "Bearer ",
            // WAV: played as it comes, no decoding of an mp3 before every line. Speed: Fred's excitement, Carlo's pace.
            BuildRequest = (text, model, voice, speed) => JsonSerializer.Serialize(new
            {
                model = string.IsNullOrEmpty(model) ? "tts-1" : model,
                input = text,
                voice = string.IsNullOrEmpty(voice) ? "alloy" : voice,
                response_format = "wav",
                speed = Math.Clamp(MathF.Round(speed, 2), 0.25f, 4f)
            }),
            ContentType = "application/json",
            SupportsVoice = true
        },
        ["custom"] = new TtsApiPreset
        {
            Name = "Custom",
            UrlTemplate = "",
            AuthHeader = "Authorization",
            AuthPrefix = "Bearer ",
            BuildRequest = (text, model, voice, speed) => JsonSerializer.Serialize(new { text, model, voice }),
            ContentType = "application/json",
            SupportsVoice = true
        }
    };

    public void Configure(string apiUrl, string apiKey, string model, string preset)
    {
        _apiUrl = apiUrl;
        _apiKey = apiKey;
        _model = model;
        _preset = preset;
        _cachePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PitCrew", "tts_cache_custom");
        Directory.CreateDirectory(_cachePath);
    }

    public bool IsConfigured => !string.IsNullOrEmpty(_apiUrl);

    /// <summary>The coach's voice on the server: his own, else the first one set (one voice for all), else the server's default.</summary>
    public string VoiceFor(string coach)
    {
        if (CoachVoices.TryGetValue(coach, out var own) && own.Length > 0) return own;
        foreach (var other in Coaches)
            if (CoachVoices.TryGetValue(other, out var voice) && voice.Length > 0) return voice;
        return "";
    }

    public string Key(string coach) => IsConfigured ? $"custom:{_apiUrl}|{_model}|{VoiceFor(coach)}" : "";

    /// <summary>
    /// Resolve the final API URL from template + model
    /// </summary>
    private string ResolveUrl()
    {
        var preset = Presets.GetValueOrDefault(_preset, Presets["custom"]);
        var url = string.IsNullOrEmpty(_apiUrl) ? preset.UrlTemplate : _apiUrl;
        return url
            .Replace("{model}", Uri.EscapeDataString(_model))
            .Replace("{base}", _apiUrl.TrimEnd('/'));
    }

    /// <summary>The URL to call from what the settings form holds: the model on HuggingFace's base, /v1/audio/speech on an OpenAI-style server.</summary>
    public static string ResolveFormUrl(string preset, string url, string model)
    {
        url = url.Trim();
        if (preset == "huggingface" && model.Length > 0) return "https://router.huggingface.co/hf-inference/models/" + model;
        if (preset != "openai") return url;
        url = url.TrimEnd('/');
        return url.EndsWith("/v1/audio/speech") ? url : url + "/v1/audio/speech";
    }

    /// <summary>Discover voices only for OpenAI-style servers that expose the optional voices endpoint.</summary>
    public static async Task<List<string>> GetVoicesAsync(string preset, string url, string apiKey, CancellationToken ct = default)
    {
        var empty = new List<string>();
        if (preset != "openai" || string.IsNullOrWhiteSpace(url)) return empty;
        var speech = ResolveFormUrl(preset, url, "");
        if (!Uri.TryCreate(speech, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !uri.AbsolutePath.EndsWith("/v1/audio/speech", StringComparison.OrdinalIgnoreCase) ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0) return empty;
        var voiceUri = new UriBuilder(uri) { Path = uri.AbsolutePath[..^"speech".Length] + "voices" }.Uri;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Get, voiceUri);
        if (!string.IsNullOrEmpty(apiKey)) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey);
        try
        {
            using var response = await client.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode) return empty;
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (!root.TryGetProperty("voices", out var voices) && !root.TryGetProperty("data", out voices)) return empty;
                root = voices;
            }
            if (root.ValueKind != JsonValueKind.Array) return empty;
            return root.EnumerateArray().Select(item => item.ValueKind switch
                {
                    JsonValueKind.String => item.GetString(),
                    JsonValueKind.Object when item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String => id.GetString(),
                    _ => null
                }).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!.Trim())
                .Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            return empty;
        }
    }

    /// <summary>
    /// Test the API connection with a short phrase
    /// </summary>
    public async Task<(bool Success, string Message)> TestConnectionAsync()
    {
        if (!IsConfigured)
            return (false, L.Get("tts.api_url_not_configured"));

        try
        {
            var response = await _client.SendAsync(BuildRequest("Test.", VoiceFor("Jack"), 1f));
            if (response.IsSuccessStatusCode)
            {
                var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
                return (true, L.Get("tts.connection_ok", response.StatusCode, contentType));
            }

            var error = await response.Content.ReadAsStringAsync();
            return (false, L.Get("tts.error_status", (int)response.StatusCode, error[..Math.Min(150, error.Length)]));
        }
        catch (Exception ex)
        {
            return (false, L.Get("tts.connection_error", ex.Message));
        }
    }

    private HttpRequestMessage BuildRequest(string text, string voice, float speed)
    {
        var preset = Presets.GetValueOrDefault(_preset, Presets["custom"]);
        var request = new HttpRequestMessage(HttpMethod.Post, ResolveUrl());
        if (!string.IsNullOrEmpty(_apiKey))
            request.Headers.TryAddWithoutValidation(preset.AuthHeader, $"{preset.AuthPrefix}{_apiKey}");
        request.Content = new StringContent(preset.BuildRequest(text, _model, voice, speed), Encoding.UTF8, preset.ContentType);
        return request;
    }

    /// <summary>
    /// A coach's line as a WAV (TtsService), from the cache or the server; null when the server fails or takes too long
    /// (<see cref="LastError"/> says why).
    /// </summary>
    public async Task<byte[]?> RenderWavAsync(string text, string coach, float speed, CancellationToken ct)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(text)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(LineTimeout);
        try
        {
            var path = await RenderFileAsync(text, VoiceFor(coach), speed, timeout.Token);
            if (path == null) return null;
            var wav = await File.ReadAllBytesAsync(path, CancellationToken.None);
            // Also fix files cached before streaming WAV support was added.
            NormalizeStreamingWav(wav);
            return wav;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            LastError = $"no answer within {LineTimeout.TotalSeconds:F0} s";
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// The WAV file of a line in the cache, asked of the server when it is not there yet; null with <see cref="LastError"/>
    /// when the server gave no usable audio.
    /// </summary>
    private async Task<string?> RenderFileAsync(string text, string voice, float speed, CancellationToken ct)
    {
        var cacheFile = Path.Combine(_cachePath, ComputeCacheKey(text, _apiUrl, _model, voice, speed) + ".wav");
        if (File.Exists(cacheFile)) return cacheFile;

        var response = await _client.SendAsync(BuildRequest(text, voice, speed), ct);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(ct);
            LastError = $"{(int)response.StatusCode}: {error[..Math.Min(100, error.Length)]}";
            return null;
        }

        var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
        var audioBytes = await ExtractAudioBytesAsync(response, contentType, ct);
        if (audioBytes == null || audioBytes.Length == 0)
        {
            LastError = "no audio in the answer";
            return null;
        }

        var wav = ToWav(audioBytes, cacheFile);
        if (wav == null)
        {
            LastError = $"audio PitCrew cannot play ({(contentType.Length > 0 ? contentType : "unknown type")}): ask for wav or mp3";
            return null;
        }
        await File.WriteAllBytesAsync(cacheFile, wav, CancellationToken.None);
        return cacheFile;
    }

    /// <summary>The audio as a WAV: a WAV as it is, an mp3 decoded; null for anything else (flac, ogg, opus).</summary>
    private static byte[]? ToWav(byte[] audio, string cacheFile)
    {
        if (audio.Length > 12 && Encoding.ASCII.GetString(audio, 0, 4) == "RIFF" && Encoding.ASCII.GetString(audio, 8, 4) == "WAVE")
        {
            NormalizeStreamingWav(audio);
            return audio;
        }
        bool mp3 = audio.Length > 3 && (Encoding.ASCII.GetString(audio, 0, 3) == "ID3" || audio[0] == 0xFF && (audio[1] & 0xE0) == 0xE0);
        if (!mp3) return null;

        var mp3File = cacheFile + ".mp3";
        try
        {
            File.WriteAllBytes(mp3File, audio);
            using var reader = AudioDevices.OpenMp3(mp3File);
            using var ms = new MemoryStream();
            using (var writer = new WaveFileWriter(ms, reader.WaveFormat)) reader.CopyTo(writer);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
        finally
        {
            try { File.Delete(mp3File); } catch { }
        }
    }

    /// <summary>Streaming servers can use unknown RIFF/data lengths. The complete buffered answer has real lengths.</summary>
    private static void NormalizeStreamingWav(byte[] wav)
    {
        if (wav.Length < 20 || !wav.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !wav.AsSpan(8, 4).SequenceEqual("WAVE"u8)) return;

        var riffUnknown = BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(4, 4)) == uint.MaxValue;
        int offset = 12;
        while (offset <= wav.Length - 8)
        {
            var chunk = wav.AsSpan(offset, 4);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(offset + 4, 4));
            if (chunk.SequenceEqual("data"u8))
            {
                if (size == uint.MaxValue)
                    BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(offset + 4, 4), (uint)(wav.Length - offset - 8));
                else if (size > wav.Length - offset - 8)
                    return;
                if (riffUnknown)
                    BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4, 4), (uint)(wav.Length - 8));
                return;
            }
            long next = (long)offset + 8 + size + (size & 1);
            if (next > wav.Length) return;
            offset = (int)next;
        }
    }

    /// <summary>
    /// Generate and play speech for a coach (the Test button)
    /// </summary>
    public async Task SpeakAsync(string text, string coachName, bool interrupt = false)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(text)) return;

        if (interrupt) Stop();

        try
        {
            _isSpeaking = true;
            OnSpeak?.Invoke(this, text);

            var file = await RenderFileAsync(text, VoiceFor(coachName), 1f, CancellationToken.None);
            if (file == null)
            {
                OnError?.Invoke(this, L.Get("tts.custom_tts_error", "", LastError));
                return;
            }
            await PlayAudioAsync(file);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CustomTTS] Error: {ex.Message}");
            OnError?.Invoke(this, ex.Message);
        }
        finally
        {
            _isSpeaking = false;
        }
    }

    /// <summary>
    /// Extract audio bytes from response, handling both binary and JSON+base64
    /// </summary>
    private static async Task<byte[]?> ExtractAudioBytesAsync(HttpResponseMessage response, string contentType, CancellationToken ct)
    {
        if (contentType.StartsWith("audio/"))
        {
            // Direct binary audio response
            return await response.Content.ReadAsByteArrayAsync(ct);
        }

        if (contentType.Contains("json"))
        {
            // JSON response — look for base64-encoded audio
            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            // Try common JSON field names for audio data
            if (root.ValueKind == JsonValueKind.Object)
                foreach (var fieldName in new[] { "audio", "audio_data", "data", "output", "result" })
                {
                    if (root.TryGetProperty(fieldName, out var audioField))
                    {
                        if (audioField.ValueKind == JsonValueKind.String)
                        {
                            var base64 = audioField.GetString();
                            if (!string.IsNullOrEmpty(base64))
                                return Convert.FromBase64String(base64);
                        }
                        // Array of floats → convert to 16-bit PCM WAV
                        if (audioField.ValueKind == JsonValueKind.Array)
                        {
                            return ConvertFloatArrayToWav(audioField);
                        }
                    }
                }

            // HuggingFace sometimes returns array at root level
            if (root.ValueKind == JsonValueKind.Array)
            {
                return ConvertFloatArrayToWav(root);
            }
        }

        // Fallback: treat as raw bytes
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>
    /// Convert a JSON array of floats to a 16-bit PCM WAV file
    /// </summary>
    private static byte[] ConvertFloatArrayToWav(JsonElement array)
    {
        var samples = new List<float>();
        foreach (var item in array.EnumerateArray())
        {
            if (item.TryGetSingle(out var val))
                samples.Add(val);
        }

        if (samples.Count == 0) return Array.Empty<byte>();

        // Create WAV in memory (16-bit PCM, 22050 Hz, mono)
        using var ms = new MemoryStream();
        var format = new WaveFormat(22050, 16, 1);
        using (var writer = new WaveFileWriter(ms, format))
        {
            foreach (var sample in samples)
                writer.WriteSample(Math.Clamp(sample, -1.0f, 1.0f));
        }

        return ms.ToArray();
    }

    private async Task PlayAudioAsync(string filePath)
    {
        var tcs = new TaskCompletionSource();

        lock (_lock)
        {
            _waveOut?.Stop();
            _waveOut?.Dispose();

            var reader = new WaveFileReader(filePath);
            _waveOut = AudioDevices.CreateOutput(DeviceNumber);
            _waveOut.Init(VoiceOutput.Boost(reader.ToSampleProvider(), Volume));
            VoiceOutput.ResetMixer(_waveOut);
            _waveOut.PlaybackStopped += (s, e) =>
            {
                reader.Dispose();
                tcs.TrySetResult();
            };
            _waveOut.Play();
        }

        await tcs.Task;
    }

    public void Stop()
    {
        lock (_lock)
        {
            _waveOut?.Stop();
            _isSpeaking = false;
        }
    }

    private static string ComputeCacheKey(string text, string url, string model, string voice, float speed)
    {
        var input = $"{url}:{model}:{voice}:{speed:F2}:{text}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash)[..16].ToLower();
    }

    public void Dispose()
    {
        _waveOut?.Dispose();
        _client.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Describes how to format requests for a known TTS API
/// </summary>
public class TtsApiPreset
{
    public string Name { get; set; } = "";
    public string UrlTemplate { get; set; } = "";
    public string AuthHeader { get; set; } = "Authorization";
    public string AuthPrefix { get; set; } = "Bearer ";
    /// <summary>(text, model, voice, speed) → the request body</summary>
    public Func<string, string, string, float, string> BuildRequest { get; set; } = (t, m, v, s) => t;
    public string ContentType { get; set; } = "application/json";
    public bool SupportsVoice { get; set; }
}
