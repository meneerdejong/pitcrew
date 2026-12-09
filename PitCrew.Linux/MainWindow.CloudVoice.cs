using Avalonia.Controls;
using Avalonia.Media;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

/// <summary>The TTS engine of the AI page, as on Windows: Piper in the app, ElevenLabs, or an own API. Everything saves itself after a pause in typing.</summary>
public sealed partial class MainWindow
{
    private Control CloudVoiceSection()
    {
        var status = new TextBlock { Name = "tts_status", Foreground = Brush.Parse("#4ECDC4"), TextWrapping = TextWrapping.Wrap };
        void Status(CancellationToken token, string text) { if (Current(token)) status.Text = text; }
        var elevenPanel = new StackPanel { Spacing = 6, IsVisible = false };
        var customPanel = new StackPanel { Spacing = 6, IsVisible = false };
        Func<CancellationToken, Task>? loadCustomVoices = null;
        void Panels(string id) { elevenPanel.IsVisible = id == "elevenlabs"; customPanel.IsVisible = id == "customapi"; status.Text = ""; }

        var engine = Choices(new[] { ("piper", "x.piper_local"), ("elevenlabs", ""), ("customapi", "x.custom_api") }
            .Select(c => new Choice(c.Item1, () => c.Item2.Length == 0 ? "ElevenLabs" : L.Get(c.Item2))), id =>
        {
            Panels(id);
            _ = Guarded(token => UpdateAiAsync(token, ai => ai.TtsProvider = id));
            if (id == "customapi" && loadCustomVoices != null) _ = Guarded(loadCustomVoices);
        });
        engine.Name = "tts_engine";

        // ElevenLabs
        var elevenKey = InputBox(password: true); elevenKey.Name = "tts_elevenlabs_key";
        var voiceBoxes = LinuxDesktopHost.CloudCoaches.Select(coach => (Coach: coach, Box: new ComboBox { Name = "tts_elevenlabs_voice_" + coach, MinWidth = 240 })).ToList();
        var loadingVoices = false;
        async Task LoadVoices(CancellationToken token)
        {
            Status(token, L.Get("ui.coach.elevenlabs_loading"));
            var voices = await _host.GetElevenLabsVoicesAsync(token);
            if (!Current(token)) return;
            loadingVoices = true;
            foreach (var (coach, box) in voiceBoxes)
            {
                var choices = new[] { new Choice("", () => "—") }.Concat(voices.Select(v => new Choice(v.VoiceId, () => $"{v.Name} ({v.Category})"))).ToList();
                box.ItemsSource = choices;
                box.SelectedItem = choices.FirstOrDefault(c => c.Id == _host.Ai.ElevenLabsVoices.GetValueOrDefault(coach, "")) ?? choices[0];
            }
            loadingVoices = false;
            status.Text = voices.Count == 0 ? L.Get("ui.coach.elevenlabs_no_voices") : L.Get("ui.coach.elevenlabs_loaded", voices.Count);
        }
        async Task SaveElevenKey(CancellationToken token)
        {
            var key = elevenKey.Text ?? "";
            if (key == _host.Ai.ElevenLabsApiKey) return;
            await UpdateAiAsync(token, ai => ai.ElevenLabsApiKey = key);
            if (key.Length > 0) await LoadVoices(token); else Status(token, "");
        }
        foreach (var (coach, box) in voiceBoxes)
            box.SelectionChanged += (_, _) =>
            {
                if (!CanEdit || loadingVoices || box.SelectedItem is not Choice voice) return;
                _ = Guarded(async token =>
                {
                    await UpdateAiAsync(token, ai => { if (voice.Id.Length > 0) ai.ElevenLabsVoices[coach] = voice.Id; else ai.ElevenLabsVoices.Remove(coach); });
                    Status(token, L.Get("ui.coach.elevenlabs_voice_saved", coach));
                });
            };
        elevenPanel.Children.Add(Label("x.elevenlabs_api_key"));
        elevenPanel.Children.Add(elevenKey);
        elevenPanel.Children.Add(Label("x.elevenlabs_voice"));
        foreach (var (coach, box) in voiceBoxes) elevenPanel.Children.Add(Row(new TextBlock { Text = coach, MinWidth = 60 }, box));
        var testEleven = AsyncButton("x.test", async token =>
        {
            Status(token, L.Get("ui.coach.elevenlabs_test"));
            Status(token, await _host.TestCloudVoiceAsync(token) ?? "");
        });
        testEleven.Name = "tts_elevenlabs_test";
        elevenPanel.Children.Add(testEleven);

        // Own API
        var preset = Choices(new[] { ("huggingface", "x.huggingface_inference_api"), ("openai", "x.openai_compatible"), ("custom", "x.manual_2") }
            .Select(c => new Choice(c.Item1, () => L.Get(c.Item2))), _ => { });
        preset.Name = "tts_custom_preset";
        var url = InputBox(); url.Name = "tts_custom_url";
        var key = InputBox(password: true); key.Name = "tts_custom_key";
        var model = InputBox(); model.Name = "tts_custom_model"; 
        var customVoices = LinuxDesktopHost.CloudCoaches.Select(coach =>
        {
            var box = InputBox(); box.Name = "tts_custom_voice_" + coach;
            return (Coach: coach, Box: box);
        }).ToList();
        var customLists = LinuxDesktopHost.CloudCoaches.Select(coach =>
            (Coach: coach, Box: new ComboBox { Name = "tts_custom_list_" + coach, MinWidth = 160 })).ToList();
        void Hints() { model.Watermark = L.Get("x.e_g_humeai_tada_3b_ml"); foreach (var (_, box) in customVoices) box.Watermark = L.Get("x.e_g_alloy_speaker_01_etc"); }
        Hints(); _translations.Add(Hints);
        string Preset() => (preset.SelectedItem as Choice)?.Id ?? "huggingface";
        var filling = false;
        var customRequest = 0;
        loadCustomVoices = async token =>
        {
            var request = ++customRequest;
            var (kind, form, secret) = (Preset(), (url.Text ?? "").Trim(), key.Text ?? "");
            if (_host.OfflineMode) return;
            var voices = await CustomApiTtsService.GetVoicesAsync(kind, form, secret, token);
            if (!Current(token) || request != customRequest || kind != Preset() || form != (url.Text ?? "").Trim() || secret != (key.Text ?? "")) return;
            filling = true;
            try
            {
                foreach (var (coach, box) in customLists)
                {
                    var choices = new[] { new Choice("", () => "—") }.Concat(voices.Select(v => new Choice(v, () => v))).ToList();
                    if (box.ItemsSource is IEnumerable<Choice> old && old.Select(c => c.Id).SequenceEqual(choices.Select(c => c.Id))) continue;
                    var wasOpen = box.IsDropDownOpen;
                    box.ItemsSource = choices;
                    var current = customVoices.First(v => v.Coach == coach).Box.Text?.Trim() ?? "";
                    box.SelectedItem = choices.FirstOrDefault(c => c.Id == current) ?? choices[0];
                    if (wasOpen && voices.Count > 0) box.IsDropDownOpen = true;
                }
            }
            finally { filling = false; }
        };
        foreach (var (coach, box) in customLists)
        {
            box.SelectionChanged += (_, _) =>
            {
                if (!CanEdit || filling || box.SelectedItem is not Choice { Id.Length: > 0 } voice) return;
                customVoices.First(v => v.Coach == coach).Box.Text = voice.Id;
            };
            box.DropDownOpened += (_, _) => { if (CanEdit && box.ItemCount <= 1 && loadCustomVoices != null) _ = Guarded(loadCustomVoices); };
        }
        void ClearCustomLists()
        {
            customRequest++;
            var wasFilling = filling;
            filling = true;
            try { foreach (var (_, box) in customLists) box.ItemsSource = null; }
            finally { filling = wasFilling; }
        }
        async Task SaveCustom(CancellationToken token)
        {
            var (kind, form, secret, name) = (Preset(), url.Text ?? "", key.Text ?? "", (model.Text ?? "").Trim());
            var resolved = CustomApiTtsService.ResolveFormUrl(kind, form, name);
            var voices = customVoices.Where(v => !string.IsNullOrWhiteSpace(v.Box.Text)).ToDictionary(v => v.Coach, v => v.Box.Text!.Trim());
            await UpdateAiAsync(token, ai =>
            {
                ai.CustomTtsPreset = kind; ai.CustomTtsApiUrl = resolved; ai.CustomTtsApiKey = secret; ai.CustomTtsModel = name;
                ai.CustomTtsVoices = voices;
            });
            Status(token, L.Get("ui.coach.customapi_saved"));
            if (loadCustomVoices != null) _ = Guarded(loadCustomVoices);
        }
        // One save a second after the last key, as on Windows; a window that closes sooner flushes.
        var pending = 0; Func<CancellationToken, Task>? unsaved = null;
        void SaveSoon(TextBox box, Func<CancellationToken, Task> save) => box.TextChanged += (_, _) =>
        {
            if (!CanEdit || filling) return;
            var mine = ++pending; unsaved = save;
            _ = Guarded(async token =>
            {
                await Task.Delay(1000, token);
                if (mine == pending && unsaved != null) { unsaved = null; await save(token); }
            });
        };
        SaveSoon(elevenKey, SaveElevenKey);
        url.TextChanged += (_, _) => { if (CanEdit && !filling) ClearCustomLists(); };
        key.TextChanged += (_, _) => { if (CanEdit && !filling) ClearCustomLists(); };
        foreach (var box in new[] { url, key, model }.Concat(customVoices.Select(v => v.Box))) SaveSoon(box, SaveCustom);
        _editFlushers.Add(async token => { if (unsaved is { } save) { unsaved = null; pending++; await save(token); } });
        preset.SelectionChanged += (_, _) =>
        {
            if (!CanEdit || filling || preset.SelectedItem is not Choice { Id: var id }) return;
            ClearCustomLists();
            if (id == "huggingface") url.Text = "https://router.huggingface.co/hf-inference/models/";
            else if (id == "openai" && (string.IsNullOrEmpty(url.Text) || url.Text.Contains("huggingface"))) url.Text = "http://localhost:8000";
            _ = Guarded(SaveCustom);
        };
        customPanel.Children.Add(Label("x.preset")); customPanel.Children.Add(preset);
        customPanel.Children.Add(Label("ui.tts.api_url")); customPanel.Children.Add(url);
        customPanel.Children.Add(Label("x.api_key_2")); customPanel.Children.Add(key);
        customPanel.Children.Add(Label("x.model")); customPanel.Children.Add(model);
        customPanel.Children.Add(Label("x.voice_speaker_optional_per_coach"));
        foreach (var (coach, box) in customVoices)
            customPanel.Children.Add(Row(new TextBlock { Text = coach, MinWidth = 60 }, box, customLists.First(v => v.Coach == coach).Box));
        var testCustom = AsyncButton("x.test", async token =>
        {
            await SaveCustom(token);
            Status(token, L.Get("ui.coach.customapi_test"));
            Status(token, await _host.TestCloudVoiceAsync(token) ?? L.Get("ui.coach.customapi_test_success"));
        });
        testCustom.Name = "tts_custom_test";
        var testConnection = AsyncButton("x.test_connection", async token =>
        {
            Status(token, L.Get("ui.coach.customapi_test_conn"));
            var (success, message) = await _host.TestCustomVoiceAsync(token, url.Text ?? "", key.Text ?? "", (model.Text ?? "").Trim(), Preset());
            Status(token, (success ? "✅ " : "⚠ ") + message);
        });
        testConnection.Name = "tts_custom_test_connection";
        customPanel.Children.Add(Row(testCustom, testConnection));

        void Refresh()
        {
            ClearCustomLists();
            filling = true;
            var ai = _host.Ai;
            Select(engine, ai.TtsProvider); Panels(ai.TtsProvider);
            elevenKey.Text = ai.ElevenLabsApiKey;
            Select(preset, ai.CustomTtsPreset);
            url.Text = ai.CustomTtsApiUrl; key.Text = ai.CustomTtsApiKey; model.Text = ai.CustomTtsModel;
            foreach (var (coach, box) in customVoices) box.Text = ai.CustomTtsVoices.GetValueOrDefault(coach, "");
            foreach (var (_, box) in voiceBoxes) box.ItemsSource = null;
            filling = false;
            if (ai.TtsProvider == "elevenlabs" && ai.ElevenLabsApiKey.Length > 0) _ = Guarded(LoadVoices);
            if (ai.TtsProvider == "customapi" && loadCustomVoices != null) _ = Guarded(loadCustomVoices);
        }
        _profileRefresh.Add(Refresh);
        return Section("x.tts_engine", engine, elevenPanel, customPanel, status, Label("x.piper_settings_are_under_coach_settings"));
    }
}
