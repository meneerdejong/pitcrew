using System.Net;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

/// <summary>ElevenLabs and an own TTS API through the real host against a fake endpoint on localhost. No real service and no real key.</summary>
internal static class DesktopCloudVoiceTests
{
    private const string FakeKey = "synthetic-tts-key";

    private sealed class Login : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("{\"success\":true,\"token\":\"synthetic\",\"username\":\"Driver\",\"user_id\":1}", Encoding.UTF8, "application/json") });
    }

    private sealed class Fake : IDisposable
    {
        private readonly HttpListener _listener = new();
        public string Url { get; }
        public int Status = 200;
        public bool StreamingWav;
        public readonly List<(string Path, string? Key, string? Auth, string Body)> Calls = new();

        public Fake()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            Url = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(Url + "/"); _listener.Start();
            _ = Task.Run(Serve);
        }

        private async Task Serve()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); } catch { return; }
                var path = context.Request.Url!.PathAndQuery;
                using var reader = new StreamReader(context.Request.InputStream);
                var body = await reader.ReadToEndAsync();
                lock (Calls) Calls.Add((path, context.Request.Headers["xi-api-key"], context.Request.Headers["Authorization"], body));
                context.Response.StatusCode = Status;
                var (bytes, type) = path.StartsWith("/v1/audio/voices")
                    ? (Encoding.UTF8.GetBytes("""{"voices":[{"id":"bm_george"},{"id":"am_michael"},{"id":"bm_george"}]}"""), "application/json")
                    : path.StartsWith("/v1/voices")
                    ? (Encoding.UTF8.GetBytes("""{"voices":[{"voice_id":"v1","name":"Ann","category":"premade"},{"voice_id":"v2","name":"Bob","category":"cloned"}]}"""), "application/json")
                    : path.StartsWith("/v1/text-to-speech") ? (new byte[4800], "application/octet-stream") : (StreamingWav ? StreamingWavBytes() : Wav(), "audio/wav");
                if (Status != 200) (bytes, type) = (Encoding.UTF8.GetBytes("refused by the fake"), "text/plain");
                context.Response.ContentType = type;
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        }

        public List<(string Path, string? Key, string? Auth, string Body)> Seen() { lock (Calls) return Calls.ToList(); }
        public void Dispose() { _listener.Stop(); _listener.Close(); }
    }

    private static byte[] Wav()
    {
        using var ms = new MemoryStream();
        using (var writer = new NAudio.Wave.WaveFileWriter(ms, new NAudio.Wave.WaveFormat(24000, 16, 1))) writer.Write(new byte[4800], 0, 4800);
        return ms.ToArray();
    }

    private static byte[] StreamingWavBytes()
    {
        var wav = Wav();
        // Insert a metadata chunk before data, like Kokoro does; offsets cannot be hard-coded.
        var dataOffset = Encoding.ASCII.GetString(wav).IndexOf("data", StringComparison.Ordinal);
        var result = new byte[wav.Length + 12];
        wav.AsSpan(0, dataOffset).CopyTo(result);
        Encoding.ASCII.GetBytes("LIST\x04\0\0\0INFO").CopyTo(result, dataOffset);
        wav.AsSpan(dataOffset).CopyTo(result.AsSpan(dataOffset + 12));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), uint.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(dataOffset + 16, 4), uint.MaxValue);
        return result;
    }

    private static LinuxDesktopHost Host(string root, bool offline = false) => new(root, offline: offline, apiFactory: () => new PitCrewApiClient(new Login()) { BaseUrl = "http://127.0.0.1:9" },
        retentionDelay: TimeSpan.FromHours(1), autoChampionshipSync: false);

    public static async Task Run(string root, Action<string, bool, string?> report)
    {
        void check(string name, bool okay, string? detail = null) => report(name, okay, detail);
        LocalizationService.Instance.SetLanguage("en");
        check("cloud_url_openai_gets_the_speech_path", CustomApiTtsService.ResolveFormUrl("openai", " http://x:8000/ ", "") == "http://x:8000/v1/audio/speech");
        check("cloud_url_openai_keeps_a_full_path", CustomApiTtsService.ResolveFormUrl("openai", "http://x/v1/audio/speech", "") == "http://x/v1/audio/speech");
        check("cloud_url_huggingface_takes_the_model", CustomApiTtsService.ResolveFormUrl("huggingface", "ignored", "org/model") == "https://router.huggingface.co/hf-inference/models/org/model");
        check("cloud_url_custom_stays_as_typed", CustomApiTtsService.ResolveFormUrl("custom", " http://x/tts ", "m") == "http://x/tts");

        var dir = Path.Combine(root, "cloud-voice-" + Guid.NewGuid().ToString("N"));
        using var fake = new Fake();
        var available = await CustomApiTtsService.GetVoicesAsync("openai", fake.Url + "/v1/audio/speech", FakeKey);
        check("cloud_custom_discovers_server_voice_ids", available.SequenceEqual(new[] { "am_michael", "bm_george" }));
        check("cloud_custom_voice_discovery_uses_server_and_key", fake.Seen().Last().Path == "/v1/audio/voices" && fake.Seen().Last().Auth == "Bearer " + FakeKey);
        var beforeUnsupported = fake.Seen().Count;
        check("cloud_custom_does_not_probe_other_presets", (await CustomApiTtsService.GetVoicesAsync("custom", fake.Url, "")).Count == 0 && fake.Seen().Count == beforeUnsupported);
        fake.Status = 404;
        check("cloud_custom_voice_discovery_tolerates_missing_endpoint", (await CustomApiTtsService.GetVoicesAsync("openai", fake.Url, "")).Count == 0);
        fake.Status = 200;
        using (var external = new CustomApiTtsService())
        {
            external.Configure(CustomApiTtsService.ResolveFormUrl("openai", fake.Url, "kokoro"), "", "kokoro", "openai");
            var cache = Path.Combine(dir, "streaming-wav-cache");
            Directory.CreateDirectory(cache);
            typeof(CustomApiTtsService).GetField("_cachePath", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(external, cache);
            fake.StreamingWav = true;
            bool Plays(byte[]? wav)
            {
                if (wav == null) return false;
                try
                {
                    using var reader = new NAudio.Wave.WaveFileReader(new MemoryStream(wav));
                    var samples = new byte[4800];
                    return reader.Read(samples, 0, samples.Length) == samples.Length && reader.Read(samples, 0, samples.Length) == 0;
                }
                catch { return false; }
            }
            var first = await external.RenderWavAsync("Streaming WAV.", "Jack", 1f, default);
            check("cloud_streaming_wav_plays_from_memory", Plays(first));
            var cacheFile = Directory.GetFiles(cache).Single();
            File.WriteAllBytes(cacheFile, StreamingWavBytes()); // a file cached by an older PitCrew
            var streamingCalls = fake.Seen().Count;
            var cached = await external.RenderWavAsync("Streaming WAV.", "Jack", 1f, default);
            check("cloud_existing_streaming_wav_cache_plays_without_another_request", Plays(cached) && fake.Seen().Count == streamingCalls);
            fake.StreamingWav = false;
            check("cloud_standard_wav_still_plays", Plays(await external.RenderWavAsync("Ordinary WAV.", "Jack", 1f, default)));
        }
        var host = Host(dir);
        try
        {
            await host.LoginAsync("Driver", "synthetic");
            var token = host.ProfileToken;
            check("cloud_default_is_the_voice_in_the_app", host.Tts.ExternalVoice == null && host.Ai.TtsProvider == "piper");

            host.ElevenLabs.BaseUrl = fake.Url;
            await host.UpdateAiSettingsAsync(token, ai => ai.TtsProvider = "elevenlabs");
            check("cloud_no_key_keeps_the_voice_in_the_app", host.Tts.ExternalVoice == null);
            await host.UpdateAiSettingsAsync(token, ai => ai.ElevenLabsApiKey = FakeKey);
            check("cloud_key_puts_elevenlabs_on_the_coaches", ReferenceEquals(host.Tts.ExternalVoice, host.ElevenLabs));
            var voices = await host.GetElevenLabsVoicesAsync(token);
            check("cloud_elevenlabs_lists_the_voices", voices.Count == 2 && voices[1].Name == "Bob" && voices[1].Category == "cloned");
            check("cloud_elevenlabs_sends_the_key_header", fake.Seen().Last().Key == FakeKey);
            check("cloud_no_voice_chosen_is_named", (await host.TestCloudVoiceAsync(token))?.Contains("Jack") == true);
            await host.UpdateAiSettingsAsync(token, ai => ai.ElevenLabsVoices["Jack"] = "v2");
            check("cloud_voice_reaches_the_service", host.ElevenLabs.VoiceFor("Jack") == "v2" && host.ElevenLabs.VoiceFor("Fred") == "v2" && host.Tts.ExternalVoice!.Key("Carlo") == "elevenlabs:v2");
            var before = fake.Seen().Count;
            var error = await host.TestCloudVoiceAsync(token);
            var spoken = fake.Seen().Skip(before).ToList();
            check("cloud_elevenlabs_test_renders_each_coach", error == null && spoken.Count == 3 && spoken.All(c => c.Path.StartsWith("/v1/text-to-speech/v2?output_format=pcm_24000") && c.Key == FakeKey), error ?? spoken.Count.ToString());
            check("cloud_elevenlabs_line_is_a_wav", await host.ElevenLabs.RenderWavAsync("A line for the fake.", "Jack", 1f, default) is { Length: > 44 } wav && Encoding.ASCII.GetString(wav, 0, 4) == "RIFF");

            fake.Status = 401;
            var refused = await host.ElevenLabs.RenderWavAsync("A line that is not cached.", "Jack", 1f, default);
            check("cloud_refusal_gives_no_audio_and_a_reason", refused == null && host.ElevenLabs.LastError.StartsWith("401"), host.ElevenLabs.LastError);
            await host.UpdateAiSettingsAsync(token, ai => ai.ElevenLabsVoices["Fred"] = "v9");
            check("cloud_refusal_names_the_coach_in_the_test", (await host.TestCloudVoiceAsync(token))?.Contains("Fred: 401") == true);
            fake.Status = 200;

            var url = CustomApiTtsService.ResolveFormUrl("openai", fake.Url, "");
            await host.UpdateAiSettingsAsync(token, ai =>
            {
                ai.TtsProvider = "customapi"; ai.CustomTtsPreset = "openai"; ai.CustomTtsApiUrl = url; ai.CustomTtsApiKey = FakeKey; ai.CustomTtsModel = "m1";
                ai.CustomTtsVoices = new() { ["Jack"] = "alloy", ["Fred"] = "nova" };
            });
            check("cloud_own_api_goes_on_the_coaches", ReferenceEquals(host.Tts.ExternalVoice, host.CustomApi));
            before = fake.Seen().Count;
            error = await host.TestCloudVoiceAsync(token);
            spoken = fake.Seen().Skip(before).ToList();
            check("cloud_own_api_test_calls_the_server", error == null && spoken.Count == 3 && spoken.All(c => c.Path == "/v1/audio/speech" && c.Auth == "Bearer " + FakeKey), error ?? spoken.Count.ToString());
            using (var json = JsonDocument.Parse(spoken.Last().Body))
                check("cloud_own_api_sends_model_voice_and_speed", json.RootElement.GetProperty("model").GetString() == "m1" && json.RootElement.GetProperty("voice").GetString() == "nova" && json.RootElement.GetProperty("response_format").GetString() == "wav" && json.RootElement.GetProperty("speed").GetSingle() > 1f, spoken.Last().Body);
            var (reachable, _) = await host.TestCustomVoiceAsync(token, fake.Url, FakeKey, "m1", "openai");
            check("cloud_connection_test_reaches_the_fake", reachable);
            fake.Status = 500;
            var (down, message) = await host.TestCustomVoiceAsync(token, fake.Url + "/other", FakeKey, "m1", "openai");
            check("cloud_connection_test_reports_a_failure", !down && message.Length > 0, message);
            fake.Status = 200;

            await host.SaveAiSettingsAsync();
            var stored = Directory.EnumerateFiles(dir, "ai_settings.json", SearchOption.AllDirectories).Select(File.ReadAllText).ToList();
            check("cloud_settings_are_saved_in_the_profile", stored.Count > 0 && stored.Any(t => t.Contains(fake.Url)));
            check("cloud_key_is_not_on_disk_in_plain_text", stored.All(t => !t.Contains(FakeKey)));
            var logFiles = Directory.EnumerateFiles(dir, "*.log", SearchOption.AllDirectories).Select(File.ReadAllText);
            check("cloud_key_is_not_in_a_log", logFiles.All(t => !t.Contains(FakeKey)));
        }
        finally { await host.DisposeAsync(); }

        var again = Host(dir);
        try
        {
            await again.StartAsync();
            check("cloud_voice_comes_back_after_a_restart", again.Ai.TtsProvider == "customapi" && ReferenceEquals(again.Tts.ExternalVoice, again.CustomApi) && again.CustomApi.VoiceFor("Fred") == "nova", again.Ai.TtsProvider);
            await again.LogoutAsync();
            check("cloud_logout_clears_the_voice_and_the_key", again.Tts.ExternalVoice == null && !again.CustomApi.IsConfigured && !again.ElevenLabs.IsConfigured);
        }
        finally { await again.DisposeAsync(); }

        await using var offline = Host(dir + "-off", offline: true);
        await offline.UpdateAiSettingsAsync(offline.ProfileToken, ai => { ai.TtsProvider = "elevenlabs"; ai.ElevenLabsApiKey = FakeKey; ai.ElevenLabsVoices["Jack"] = "v1"; });
        offline.ElevenLabs.BaseUrl = fake.Url;
        var calls = fake.Seen().Count;
        check("cloud_offline_stays_off_the_network", offline.Tts.ExternalVoice == null && (await offline.GetElevenLabsVoicesAsync(offline.ProfileToken)).Count == 0 && !(await offline.TestCustomVoiceAsync(offline.ProfileToken, fake.Url, "", "", "custom")).Success && fake.Seen().Count == calls);

        foreach (var language in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
        {
            LocalizationService.Instance.SetLanguage(language);
            check("cloud_label_in_" + language, L.Get("ui.tts.api_url") != "ui.tts.api_url");
        }
        LocalizationService.Instance.SetLanguage("en");
    }
}
