using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokeVoiceSlidersAsync(Action<string, bool> check)
    {
        var voices = _pages.Values.Select(p => FindNamed(p, "voice_speed_Carlo")).First(c => c != null)!.GetVisualAncestors().OfType<ScrollViewer>().First();
        var speed = (Slider)FindNamed(voices, "voice_speed_Carlo")!; var pitch = (Slider)FindNamed(voices, "voice_pitch_Carlo")!;
        check("voice_sliders_show_the_windows_defaults", Math.Abs(speed.Value - 110) < 0.5 && Math.Abs(pitch.Value - 100) < 0.5);
        speed.Value = 90; pitch.Value = 125;
        for (var wait = 0; wait < 200 && _host.Settings.CoachPitches.GetValueOrDefault("Carlo") != 1.25f; wait++) await Task.Delay(20);
        check("voice_sliders_save_themselves", _host.Settings.CoachSpeeds.GetValueOrDefault("Carlo") == 0.9f && _host.Settings.CoachPitches.GetValueOrDefault("Carlo") == 1.25f);
        check("voice_sliders_reach_the_voice", _host.Tts.Voices["Carlo"].Speed == 0.9f && _host.Tts.Voices["Carlo"].Pitch == 1.25f);
        speed.Value = 110; pitch.Value = 100;
        await Task.Delay(450);
    }

    private async Task SmokeCloudVoiceAsync(Action<string, bool> check)
    {
        var page = _pages["ai"];
        T Find<T>(string name) where T : Control => (T)FindNamed(page, name)!;
        async Task Settle() { await Task.Delay(120); await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background); }
        var engine = Find<ComboBox>("tts_engine");
        var elevenKey = Find<TextBox>("tts_elevenlabs_key");
        var url = Find<TextBox>("tts_custom_url");
        check("cloud_ui_starts_on_the_voice_in_the_app", _host.Ai.TtsProvider == "piper" && !elevenKey.GetVisualParent<Panel>()!.IsVisible && !url.GetVisualParent<Panel>()!.IsVisible);
        Select(engine, "elevenlabs"); await Settle();
        check("cloud_ui_elevenlabs_opens_its_panel", _host.Ai.TtsProvider == "elevenlabs" && elevenKey.GetVisualParent<Panel>()!.IsVisible && !url.GetVisualParent<Panel>()!.IsVisible);
        Select(engine, "customapi"); await Settle();
        check("cloud_ui_own_api_opens_its_panel", _host.Ai.TtsProvider == "customapi" && !elevenKey.GetVisualParent<Panel>()!.IsVisible && url.GetVisualParent<Panel>()!.IsVisible);
        Select(Find<ComboBox>("tts_custom_preset"), "openai"); await Settle();
        check("cloud_ui_openai_fills_a_local_url", url.Text == "http://localhost:8000" && _host.Ai.CustomTtsApiUrl == "http://localhost:8000/v1/audio/speech");
        Find<TextBox>("tts_custom_voice_Fred").Text = " nova ";
        Find<TextBox>("tts_custom_model").Text = "model-one";
        url.Text = "http://127.0.0.1:9";
        await Task.Delay(1300); await Settle();
        check("cloud_ui_form_saves_itself", _host.Ai.CustomTtsApiUrl == "http://127.0.0.1:9/v1/audio/speech" && _host.Ai.CustomTtsModel == "model-one" && _host.Ai.CustomTtsVoices.GetValueOrDefault("Fred") == "nova");
        check("cloud_ui_own_api_stays_off_the_coaches_offline", (_host.Tts.ExternalVoice == null) == _host.OfflineMode);
        Select(engine, "piper"); await Settle();
        await UpdateAiAsync(_profile, ai => { ai.CustomTtsApiUrl = ""; ai.CustomTtsModel = ""; ai.CustomTtsPreset = "huggingface"; ai.CustomTtsVoices = new(); });
        check("cloud_ui_back_to_the_voice_in_the_app", _host.Ai.TtsProvider == "piper" && _host.Tts.ExternalVoice == null);
    }
}
