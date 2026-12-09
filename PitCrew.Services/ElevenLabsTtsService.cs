using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NAudio.Wave;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// ElevenLabs cloud TTS service. As <see cref="IExternalVoice"/> it makes the coaches' lines for TtsService (each coach his
/// own ElevenLabs voice); <see cref="SpeakAsync"/> is the Test button. Supports caching and per-coach voice assignment.
/// </summary>
public class ElevenLabsTtsService : IExternalVoice, IDisposable
{
    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromSeconds(30) };
    private string _apiKey = "";
    private string _cachePath = "";
    private bool _isSpeaking;
    private IWavePlayer? _waveOut;
    private readonly object _lock = new();

    /// <summary>Raw 16-bit PCM at 24 kHz: no mp3 to decode before every line, and on every ElevenLabs plan.</summary>
    private const int SampleRate = 24000;
    private const string Model = "eleven_multilingual_v2";

    /// <summary>A line during a drive that takes longer than this is late news: the coach says it with his own voice.</summary>
    private static readonly TimeSpan LineTimeout = TimeSpan.FromSeconds(8);

    /// <summary>The coaches in the order a voice is borrowed: a coach without his own voice speaks with the first one set.</summary>
    public static readonly string[] Coaches = { "Jack", "Carlo", "Fred" };

    /// <summary>Per-coach ElevenLabs voice ID mapping (read by the speech thread while the settings change it)</summary>
    public ConcurrentDictionary<string, string> CoachVoices { get; } = new();

    /// <summary>Whether currently playing audio</summary>
    public bool IsSpeaking => _isSpeaking;

    /// <summary>Audio output device number (-1 = default)</summary>
    public int DeviceNumber { get; set; } = -1;

    /// <summary>Volume 0.0 to 2.0 (a gain, see VoiceOutput)</summary>
    public float Volume { get; set; } = 0.8f;

    /// <summary>The API's address (a test server in the tools).</summary>
    public string BaseUrl { get; set; } = "https://api.elevenlabs.io";

    public string LastError { get; private set; } = "";

    public event EventHandler<string>? OnSpeak;
    public event EventHandler<string>? OnError;

    public void Configure(string apiKey)
    {
        _apiKey = apiKey;
        _cachePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PitCrew", "tts_cache");
        Directory.CreateDirectory(_cachePath);
    }

    public bool IsConfigured => !string.IsNullOrEmpty(_apiKey);

    /// <summary>The coach's voice ID: his own, else the first one set (one voice for all), else "" (no voice chosen yet).</summary>
    public string VoiceFor(string coach)
    {
        if (CoachVoices.TryGetValue(coach, out var own) && own.Length > 0) return own;
        foreach (var other in Coaches)
            if (CoachVoices.TryGetValue(other, out var voice) && voice.Length > 0) return voice;
        return "";
    }

    /// <summary>"" without a key or a voice: the coach speaks with his voice in the app.</summary>
    public string Key(string coach) => IsConfigured && VoiceFor(coach) is { Length: > 0 } voice ? $"elevenlabs:{voice}" : "";

    /// <summary>
    /// Fetch available voices from ElevenLabs API
    /// </summary>
    public async Task<List<ElevenLabsVoice>> GetVoicesAsync()
    {
        if (!IsConfigured) return new();

        try
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v1/voices");
            request.Headers.Add("xi-api-key", _apiKey);

            var response = await _client.SendAsync(request);
            if (!response.IsSuccessStatusCode)
                return new();

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var voices = new List<ElevenLabsVoice>();

            foreach (var voice in doc.RootElement.GetProperty("voices").EnumerateArray())
            {
                voices.Add(new ElevenLabsVoice
                {
                    VoiceId = voice.GetProperty("voice_id").GetString() ?? "",
                    Name = voice.GetProperty("name").GetString() ?? "",
                    Category = voice.TryGetProperty("category", out var cat) ? cat.GetString() ?? "" : "",
                    PreviewUrl = voice.TryGetProperty("preview_url", out var url) ? url.GetString() : null
                });
            }

            return voices;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ElevenLabs] Error fetching voices: {ex.Message}");
            return new();
        }
    }

    /// <summary>
    /// A coach's line as a WAV (TtsService), from the cache or ElevenLabs; null when it fails or takes too long
    /// (<see cref="LastError"/> says why).
    /// </summary>
    public async Task<byte[]?> RenderWavAsync(string text, string coach, float speed, CancellationToken ct)
    {
        var voiceId = VoiceFor(coach);
        if (!IsConfigured || voiceId.Length == 0 || string.IsNullOrWhiteSpace(text)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(LineTimeout);
        try
        {
            var path = await RenderFileAsync(text, voiceId, speed, timeout.Token);
            return path == null ? null : await File.ReadAllBytesAsync(path, CancellationToken.None);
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

    /// <summary>The WAV file of a line in the cache, asked of ElevenLabs when it is not there yet.</summary>
    private async Task<string?> RenderFileAsync(string text, string voiceId, float speed, CancellationToken ct)
    {
        // ElevenLabs takes 0.7 to 1.2: Fred's excitement is rounded into that
        float elevenSpeed = Math.Clamp(MathF.Round(speed, 2), 0.7f, 1.2f);
        var cacheFile = Path.Combine(_cachePath, ComputeCacheKey(text, voiceId, elevenSpeed) + ".wav");
        if (File.Exists(cacheFile)) return cacheFile;

        var requestBody = new
        {
            text,
            model_id = Model,
            voice_settings = new { stability = 0.5, similarity_boost = 0.75, speed = elevenSpeed }
        };
        var request = new HttpRequestMessage(HttpMethod.Post,
            $"{BaseUrl}/v1/text-to-speech/{Uri.EscapeDataString(voiceId)}?output_format=pcm_{SampleRate}");
        request.Headers.Add("xi-api-key", _apiKey);
        request.Content = new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json");

        var response = await _client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(ct);
            LastError = $"{(int)response.StatusCode}: {error[..Math.Min(100, error.Length)]}";
            return null;
        }

        var pcm = await response.Content.ReadAsByteArrayAsync(ct);
        if (pcm.Length < 2)
        {
            LastError = "no audio in the answer";
            return null;
        }
        using var ms = new MemoryStream();
        using (var writer = new WaveFileWriter(ms, new WaveFormat(SampleRate, 16, 1)))
            writer.Write(pcm, 0, pcm.Length & ~1);
        await File.WriteAllBytesAsync(cacheFile, ms.ToArray(), CancellationToken.None);
        return cacheFile;
    }

    /// <summary>
    /// Generate and play speech for a coach (the Test button)
    /// </summary>
    public async Task SpeakAsync(string text, string coachName, bool interrupt = false)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(text)) return;

        var voiceId = VoiceFor(coachName);
        if (string.IsNullOrEmpty(voiceId))
        {
            System.Diagnostics.Debug.WriteLine($"[ElevenLabs] No voice configured for {coachName}");
            return;
        }

        if (interrupt) Stop();

        try
        {
            _isSpeaking = true;
            OnSpeak?.Invoke(this, text);

            var file = await RenderFileAsync(text, voiceId, 1f, CancellationToken.None);
            if (file == null)
            {
                OnError?.Invoke(this, L.Get("ui.tts.elevenlabs_error", "", LastError));
                return;
            }
            await PlayAudioAsync(file);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ElevenLabs] Error: {ex.Message}");
            OnError?.Invoke(this, ex.Message);
        }
        finally
        {
            _isSpeaking = false;
        }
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

    private static string ComputeCacheKey(string text, string voiceId, float speed)
    {
        var input = $"{voiceId}:{Model}:pcm{SampleRate}:{speed:F2}:{text}";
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

public class ElevenLabsVoice
{
    public string VoiceId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public string? PreviewUrl { get; set; }
}
