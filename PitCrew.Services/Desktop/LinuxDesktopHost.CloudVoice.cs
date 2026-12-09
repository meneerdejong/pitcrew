using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

/// <summary>The coaches on a cloud voice (ElevenLabs, or an own TTS API), as Windows does it in MainWindow.xaml.cs. The settings live in the profile's AI settings.</summary>
public sealed partial class LinuxDesktopHost
{
    public static readonly string[] CloudCoaches = { "Jack", "Carlo", "Fred" };

    public ElevenLabsTtsService ElevenLabs { get; } = new();
    public CustomApiTtsService CustomApi { get; } = new();

    /// <summary>The cloud services filled from the open profile, and the chosen one on the coaches. Offline, or with no key or URL, they keep their voices in the app.</summary>
    private void ApplyCloudVoices()
    {
        ElevenLabs.Configure(Ai.ElevenLabsApiKey);
        ElevenLabs.CoachVoices.Clear();
        foreach (var (coach, voice) in Ai.ElevenLabsVoices) ElevenLabs.CoachVoices[coach] = voice;
        CustomApi.Configure(Ai.CustomTtsApiUrl, Ai.CustomTtsApiKey, Ai.CustomTtsModel, Ai.CustomTtsPreset);
        CustomApi.CoachVoices.Clear();
        foreach (var (coach, voice) in Ai.CustomTtsVoices) CustomApi.CoachVoices[coach] = voice;
        Tts.ExternalVoice = OfflineMode ? null : Ai.TtsProvider switch
        {
            "customapi" when CustomApi.IsConfigured => CustomApi,
            "elevenlabs" when ElevenLabs.IsConfigured => ElevenLabs,
            _ => null,
        };
    }

    /// <summary>The voices on the ElevenLabs account; empty when the key is wrong, the server is away, or the app is offline.</summary>
    public Task<List<ElevenLabsVoice>> GetElevenLabsVoicesAsync(CancellationToken expectedProfile)
    {
        if (OfflineMode) return Task.FromResult(new List<ElevenLabsVoice>());
        ElevenLabsTtsService? service = null;
        return UseProfile(expectedProfile, host => service = host.ElevenLabs) ? service!.GetVoicesAsync() : Task.FromResult(new List<ElevenLabsVoice>());
    }

    /// <summary>The connection check of the own API, with what is in the form now and not yet saved.</summary>
    public async Task<(bool Success, string Message)> TestCustomVoiceAsync(CancellationToken expectedProfile, string url, string key, string model, string preset)
    {
        if (OfflineMode) return (false, L.Get("ui.voicelab.community_offline"));
        using var probe = new CustomApiTtsService();
        probe.Configure(CustomApiTtsService.ResolveFormUrl(preset, url, model), key, model, preset);
        return await probe.TestConnectionAsync();
    }

    /// <summary>Each coach says the test line through the chosen cloud voice. An error names the coach, where the drive itself would quietly fall back on the voice in the app.</summary>
    public async Task<string?> TestCloudVoiceAsync(CancellationToken expectedProfile)
    {
        foreach (var coach in CloudCoaches)
        {
            IExternalVoice? voice = null; var speed = 1f;
            if (!UseProfile(expectedProfile, host => { voice = host.Tts.ExternalVoice; speed = host.Tts.Voices.TryGetValue(coach, out var own) ? own.Speed : 1f; })) return null;
            if (voice == null || voice.Key(coach).Length == 0) return L.Get("ui.lang.error", coach + ": " + L.Get("ui.coach.elevenlabs_no_voices"));
            var line = TestLine(coach);
            if (await voice.RenderWavAsync(line, coach, speed, expectedProfile) == null) return L.Get("ui.lang.error", coach + ": " + voice.LastError);
            UseProfile(expectedProfile, host => host.Tts.Speak(line, coach));
        }
        return null;
    }

    private static string TestLine(string coach) => coach switch
    {
        "Carlo" => L.Get("ui.voice.test_carlo"),
        "Fred" => L.Get("ui.voice.test_fred"),
        _ => L.Get("ui.voice.test_jack"),
    };
}
