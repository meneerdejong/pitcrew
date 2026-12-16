using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private readonly List<Action> _voiceLists = new();
    private readonly Dictionary<string, TextBox> _promptEditors = new();
    private readonly ProgressBar _micLevel = new() { Minimum = 0, Maximum = 1, Height = 14, Width = 260 };
    private readonly TextBlock _pttLabel = new();
    private readonly TextBlock _soundWarning = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Foreground = Red, FontWeight = Avalonia.Media.FontWeight.Bold, IsVisible = false, Margin = new Thickness(12, 8) };
    /// <summary>A coach's speed or pitch, 50 to 150%, as on Windows; kept by itself a moment after the slider stops.</summary>
    private Control VoiceSlider(string key, string name, Func<float> read, Action<Services.Desktop.LinuxDesktopSettings, float> write)
    {
        var slider = new Slider { Name = name, Minimum = 50, Maximum = 150, Width = 220 };
        var percent = new TextBlock { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        var profile = _profile; var dirty = false;
        void Save()
        {
            timer.Stop();
            if (!dirty) return;
            var value = (float)Math.Round(slider.Value) / 100f;
            if (_host.UpdateSettings(profile, s => write(s, value))) dirty = false;
        }
        timer.Tick += (_, _) => TryAction(Save);
        _editFlushers.Add(token => { if (token == profile) Save(); return Task.CompletedTask; });
        slider.PropertyChanged += (_, e) =>
        {
            if (e.Property != Slider.ValueProperty) return;
            percent.Text = $"{(int)Math.Round(slider.Value)}%";
            if (!CanEdit) return;
            profile = _profile; dirty = true;
            timer.Stop(); timer.Start();
        };
        void Show() { var old = _refreshing; _refreshing = true; slider.Value = Math.Clamp(read() * 100, 50, 150); percent.Text = $"{(int)Math.Round(slider.Value)}%"; _refreshing = old; }
        Show(); _profileRefresh.Add(Show);
        return Row(new TextBlock { MinWidth = 60, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Text = L.Get(key) }, slider, percent);
    }
    private Control SoundPage()
    {
        ComboBox? output = null, input = null;
        output = Choices([new Choice("-1", () => L.Get("ui.linux.default_device"))], id => { if (int.TryParse(id, out var device)) UpdatePreferences(s => { s.OutputDevice = device; s.OutputDeviceName = device < 0 ? "" : (output?.SelectedItem as Choice)?.ToString() ?? ""; }); });
        input = Choices([new Choice("-1", () => L.Get("ui.linux.default_device"))], id => { if (int.TryParse(id, out var device)) UpdatePreferences(s => { s.InputDevice = device; s.InputDeviceName = device < 0 ? "" : (input?.SelectedItem as Choice)?.ToString() ?? ""; }); });
        var volume = new Slider { Minimum = 0, Maximum = 2, Width = 280 };
        var volumeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        var volumeProfile = _profile; var volumeDraft = _host.Settings.Volume; var volumeDirty = false;
        void SaveVolume()
        {
            volumeTimer.Stop();
            if (!volumeDirty) return;
            if (_host.UpdateSettings(volumeProfile, s => s.Volume = volumeDraft)) volumeDirty = false;
        }
        volumeTimer.Tick += (_, _) => TryAction(SaveVolume);
        _editFlushers.Add(token => { if (token == volumeProfile) SaveVolume(); return Task.CompletedTask; });
        volume.PropertyChanged += (_, e) =>
        {
            if (!CanEdit || e.Property != Slider.ValueProperty) return;
            volumeProfile = _profile; volumeDraft = (float)volume.Value; volumeDirty = true;
            TryAction(() => _host.UseProfile(volumeProfile, h => h.Tts.Volume = volumeDraft));
            volumeTimer.Stop(); volumeTimer.Start();
        };
        void Devices()
        {
            var old = _refreshing; _refreshing = true;
            try
            {
                var outputs = _host.Voice.Playback.GetOutputDevices();
                output.ItemsSource = new[] { new Choice("-1", () => L.Get("ui.linux.default_device")) }.Concat(outputs.Where(d => d.DeviceIndex >= 0).Select(d => new Choice(d.DeviceIndex.ToString(), () => d.Name))).ToArray();
                input.ItemsSource = new[] { new Choice("-1", () => L.Get("ui.linux.default_device")) }.Concat(_host.Voice.Capture.GetInputDevices().Select(d => new Choice(d.DeviceIndex.ToString(), () => d.Name))).ToArray();
                Select(output, _host.Settings.OutputDevice.ToString()); Select(input, _host.Settings.InputDevice.ToString());
            }
            catch (Exception ex) { SetStatus(ex.Message); }
            finally { _refreshing = old; }
        }
        var deviceRefresh = Button("x.refresh", Devices); deviceRefresh.Name = "audio_devices_refresh";
        var key = Button("x.bind", () =>
        {
            var token = _profile;
            SetStatus(L.Get("ui.ptt.press_key"));
            _host.UseProfile(token, h => h.Voice.Ptt.StartKeyCapture((name, code) => Dispatcher.UIThread.Post(() =>
            {
                if (!Current(token) || string.IsNullOrEmpty(name)) return;
                _host.UpdateSettings(token, s => s.PushToTalkKey = name); _pttLabel.Text = name; SetStatus(L.Get("ui.ptt.key_set", name));
            })));
        });
        var wheel = Button("x.wheel", () =>
        {
            var token = _profile; PushToTalkService? ptt = null; var count = 0;
            if (!_host.UseProfile(token, h => { ptt = h.Voice.Ptt; count = ptt.GetJoystickDevices().Count; })) return;
            if (count == 0) { SetStatus(L.Get("ui.ptt.no_joystick")); return; }
            SetStatus(L.Get("ui.ptt.press_button"));
            _host.UseProfile(token, h => h.Voice.Ptt.StartJoystickCapture((button, guid, name) => Dispatcher.UIThread.Post(() =>
            {
                if (!Current(token) || button < 0) return;
                _host.UpdateSettings(token, s => { s.PushToTalkButton = button; s.PushToTalkDevice = guid; s.PushToTalkDeviceName = name; });
                SetStatus(L.Get("ui.ptt.joystick_set", button + 1, name));
            })));
        });
        var cancel = Button("x.cancel", () => _host.UseProfile(_profile, h => h.Voice.Ptt.StopCapture()));
        var mode = Choices(new[] { ("ptt", "x.push_to_talk"), ("openmic", "x.open_mic"), ("mute", "x.mute") }.Select(v => new Choice(v.Item1, () => L.Get(v.Item2))), id => UpdatePreferences(s => s.VoiceMode = id));
        mode.Name = "voice_audio_mode";
        var micTest = Button("ui.voice.test_mic", () => { if (!_host.OfflineMode) _host.UseProfile(_profile, h => h.Voice.Capture.StartTest()); });
        var micStop = Button("ui.voice.stop_test", () => _host.UseProfile(_profile, h => h.Voice.Capture.StopTest()));
        var outTest = Button("x.test_3", () => { if (!_host.OfflineMode) _host.UseProfile(_profile, h => h.Voice.Playback.TestOutput()); });
        _profileRefresh.Add(() => { volumeTimer.Stop(); volumeDirty = false; volume.Value = _host.Settings.Volume; _pttLabel.Text = _host.Settings.PushToTalkKey;
            Select(mode, _host.Voice.CurrentAudioMode switch { AudioMode.OpenMic => "openmic", AudioMode.Mute => "mute", _ => "ptt" });
            Select(input, _host.Settings.InputDevice.ToString()); Select(output, _host.Settings.OutputDevice.ToString()); if (!_host.OfflineMode) Devices(); });
        _soundWarning.Text = L.Get("ui.sound.stalled"); _soundWarning.Name = "sound_stalled_warning";
        _translations.Add(() => _soundWarning.Text = L.Get("ui.sound.stalled"));
        return Scroll(Stack(_soundWarning, Section("x.tts_settings", Check("x.voice_coach_tts", () => _host.Settings.VoicesEnabled, v => UpdatePreferences(s => s.VoicesEnabled = v)),
                Label("x.tts_volume"), volume, Label("x.tts_audio_output"), output, deviceRefresh, GameDuckControls()),
            Section("x.voice_chat_audio", Label("x.microphone"), input, Row(micTest, micStop, _micLevel), Row(outTest), Label("x.mode_2"), mode),
            Section("x.push_to_talk_2", Row(_pttLabel, key, wheel, cancel), Label("ui.linux.ptt_focus")), RadioControls()));
    }
    private Control CoachesPage()
    {
        var panel = Stack();
        foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
        {
            var enabled = Check(coach switch { "Jack" => "x.jack_driving_coach", "Carlo" => "x.carlo_race_engineer_2", _ => "x.fred_commentator" },
                () => coach == "Jack" ? _host.Settings.JackEnabled : coach == "Carlo" ? _host.Settings.CarloEnabled : _host.Settings.FredEnabled,
                value => UpdatePreferences(s => { if (coach == "Jack") s.JackEnabled = value; else if (coach == "Carlo") s.CarloEnabled = value; else s.FredEnabled = value; }));
            var voice = new ComboBox { MinWidth = 310,
                ItemTemplate = new FuncDataTemplate<VoiceListItem>((item, _) => new TextBlock { Text = item?.DisplayName ?? "" }) };
            var prompt = InputBox(multiline: true); var dirty = false; long revision = 0;
            _promptEditors[coach] = prompt;
            async Task FlushPrompt(CancellationToken token)
            {
                if (!dirty || !Current(token)) return;
                var savedRevision = revision;
                if (_host.SetCoachPrompt(token, coach, prompt.Text ?? "")) { await UpdateAiAsync(token, ai => { }); if (savedRevision == revision) dirty = false; }
            }
            _editFlushers.Add(FlushPrompt);
            prompt.TextChanged += (_, _) => { if (CanEdit) { dirty = true; revision++; } };
            prompt.LostFocus += (_, _) =>
            {
                if (CanEdit) _ = Guarded(FlushPrompt);
            };
            void Voices()
            {
                var old = _refreshing; _refreshing = true;
                try
                {
                    var available = _host.Voices.GetVoicesForLanguage(_host.Settings.Language);
                    voice.ItemsSource = available;
                    var selected = _host.Settings.CoachVoices.GetValueOrDefault(coach) ?? TtsService.DefaultVoiceFor(coach);
                    if (selected.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)) selected = Path.GetFileNameWithoutExtension(selected);
                    voice.SelectedItem = available.FirstOrDefault(v => v.Info.Id == selected);
                }
                finally { _refreshing = old; }
            }
            _voiceLists.Add(Voices);
            _translations.Add(() =>
            {
                Voices();
                if (!dirty) { var old = _refreshing; _refreshing = true; prompt.Text = _host.Ai.GetPrompt(coach, _host.Settings.Language); _refreshing = old; }
            });
            voice.SelectionChanged += (_, _) =>
            {
                if (CanEdit && voice.SelectedItem is VoiceListItem v && v.IsInstalled)
                    UpdatePreferences(s => s.CoachVoices[coach] = v.Info.Id);
            };
            var download = AsyncButton("ui.lang.download_voice", async token =>
            {
                if (_host.OfflineMode || voice.SelectedItem is not VoiceListItem v) return;
                var success = await _host.Voices.DownloadVoiceAsync(v.Info.Id, new Progress<int>(n => { if (Current(token)) SetStatus(L.Get("ui.coach.downloading_voice_progress", n)); }), token);
                if (!Current(token)) return;
                if (success) { UpdatePreferences(s => s.CoachVoices[coach] = v.Info.Id); Voices(); }
                else SetStatus(_host.Voices.LastError);
            });
            var test = Button("x.test_voice", () => { if (!_host.OfflineMode) _host.UseProfile(_profile, h => h.Tts.Speak(L.Get("ui.lang.switched", h.Settings.Language), coach, true)); });
            var reset = Button("x.reset_to_default", () =>
            {
                if (!_host.SetCoachPrompt(_profile, coach, "")) return;
                prompt.Text = _host.Ai.GetDefaultPrompt(coach, _host.Settings.Language); dirty = false;
                _ = Guarded(token => UpdateAiAsync(token, ai => { }));
            });
            _profileRefresh.Add(() => { prompt.Text = _host.Ai.GetPrompt(coach, _host.Settings.Language); dirty = false; Voices(); });
            panel.Children.Add(Section(coach switch { "Jack" => "x.jack_driving_coach", "Carlo" => "x.carlo_race_engineer_2", _ => "x.fred_commentator" },
                enabled, Label("x.tts_voice"), voice, Row(download, test),
                VoiceSlider("x.speed", "voice_speed_" + coach, () => _host.Settings.CoachSpeeds.GetValueOrDefault(coach, coach == "Carlo" ? 1.1f : coach == "Fred" ? 1.2f : 1f), (s, v) => s.CoachSpeeds[coach] = v),
                VoiceSlider("x.pitch", "voice_pitch_" + coach, () => _host.Settings.CoachPitches.GetValueOrDefault(coach, 1f), (s, v) => s.CoachPitches[coach] = v),
                Label("x.system_prompt"), prompt, reset));
        }
        panel.Children.Add(CoachResponseTemplates());
        panel.Children.Add(NightProposalsPanel());
        panel.Children.Add(Section("x.spotter", Check("x.spotter_spoken", () => _host.Settings.SpotterEnabled, value => UpdatePreferences(s => s.SpotterEnabled = value)),
            Check("x.carlo_spotter_glow", () => _host.Settings.SpotterGlow, value => UpdatePreferences(s => s.SpotterGlow = value))));
        panel.Children.Add(Section("x.custom_voice", AsyncButton("x.select_onnx_file", async token =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = L.Get("ui.lang.select_voice_file"), AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("ONNX") { Patterns = ["*.onnx"] }] });
            if (!Current(token) || files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
            if (_host.Voices.ImportVoice(path, out var id)) { foreach (var update in _voiceLists) update(); SetStatus(L.Get("ui.lang.voice_imported", id)); }
            else SetStatus(_host.Voices.LastError);
        })));
        return Scroll(panel);
    }
}
