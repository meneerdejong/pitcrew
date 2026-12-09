using Avalonia.Controls;
using Avalonia.Threading;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private readonly TextBlock _radioStatus = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBlock _noteKey = new();
    private readonly TextBlock _talkRouteHint = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBox _radioText = InputBox();
    private readonly TextBlock _gameChatKey = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private Avalonia.Controls.Control? _gameChatRow;
    private readonly TextBlock _radioAnswer = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private Control RadioControls()
    {
        var download = AsyncButton("ui.talkback.download", async token =>
        {
            if (_host.OfflineMode) return;
            Task<bool>? downloading = null;
            if (!_host.UseProfile(token, h => downloading = h.DownloadSpeechModelAsync(new Progress<double>(p => { if (Current(token)) _radioStatus.Text = L.Get("ui.talkback.downloading", (int)(p * 100)); }), token))) return;
            var result = await downloading!;
            if (Current(token)) { if (!result) _radioStatus.Text = L.Get("ui.talkback.failed", ""); else RefreshRadioStatus(); }
        });
        _translations.Add(() => download.Content = L.Get("ui.talkback.download", (int)Math.Round(SpeechRecognizer.ModelFor(L.Lang).DownloadBytes / 1_000_000.0)));
        var bind = Button("x.bind", () =>
        {
            var token = _profile;
            _host.UseProfile(token, h => h.Voice.Ptt.StartKeyCapture((name, code) => Dispatcher.UIThread.Post(() =>
            {
                if (!Current(token) || string.IsNullOrEmpty(name)) return;
                _host.UpdateSettings(token, s => s.VoiceNoteKey = name); _noteKey.Text = name;
            })));
            SetStatus(L.Get("ui.ptt.press_key"));
        });
        var open = AsyncButton("x.voice_notes_open", async token =>
        {
            string? folder = null;
            if (!_host.UseProfile(token, h => folder = h.VoiceNoteFolder) || folder == null || _host.OfflineMode) return;
            Directory.CreateDirectory(folder); await Launcher.LaunchUriAsync(new Uri(Path.GetFullPath(folder) + Path.DirectorySeparatorChar));
        });
        var textTest = Button("x.send", () =>
        {
            var text = _radioText.Text ?? "";
            _host.UseProfile(_profile, h => _radioAnswer.Text = h.SubmitRadioText(text) ?? L.Get("x.waiting_for_coaching"));
        }); textTest.Name = "radio_text_send";
        var choices = new List<Choice> { new("chat", () => UiLabel("ui.talk_route.chat")),
            new("coaches", () => UiLabel("ui.talk_route.coaches")), new("note", () => UiLabel("ui.talk_route.note")) };
        // The game's chat needs an X server with XTest (games under Proton draw through Xwayland)
        if (PitCrewSharp.Services.Desktop.LinuxDesktopHost.GameChatAvailable) choices.Add(new("game", () => UiLabel("ui.talk_route.game")));
        var chooseKey = Button("ui.game_chat.choose", () =>
        {
            _gameChatKey.Text = L.Get("ui.game_chat.press");
            var token = _profile;
            void Down(object? sender, Avalonia.Input.KeyEventArgs e)
            {
                var name = GameChatKeyName(e);
                if (name == null && e.Key != Avalonia.Input.Key.Escape) return;
                e.Handled = true;
                RemoveHandler(KeyDownEvent, Down);
                if (name != null && Current(token)) UpdatePreferences(s => s.GameChatKey = name);
                RefreshRadioStatus();
            }
            AddHandler(KeyDownEvent, Down, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        });
        _gameChatRow = Row(_gameChatKey, chooseKey);
        var route = Choices(choices, id =>
        {
            UpdatePreferences(s => { s.TalkRoute = id; s.TalkBackEnabled = id == "coaches"; });
            RefreshRadioStatus();
        });
        route.Name = "talk_route";
        _profileRefresh.Add(() => { _radioText.Text = ""; _radioAnswer.Text = ""; _noteKey.Text = _host.Settings.VoiceNoteKey; Select(route, _host.Settings.TalkRoute); RefreshRadioStatus(); });
        _translations.Add(RefreshRadioStatus);
        return Section("x.voice_notes_header",
            Check("x.voice_notes_use_ptt", () => _host.Settings.VoiceNoteUsePtt, v => UpdatePreferences(s => s.VoiceNoteUsePtt = v)),
            Row(Label("x.key"), _noteKey, bind), open,
            Label("ui.talk_route.title"), route, _talkRouteHint, _gameChatRow,
            download, _radioStatus,
            Check("ui.voicenote.wake_word", () => _host.Settings.WakeWordEnabled, v => UpdatePreferences(s => s.WakeWordEnabled = v)),
            Label("ui.voicenote.wake_word_hint"), Label("x.text"), _radioText, textTest, _radioAnswer);
    }
    /// <summary>The key as X names it: one printable character as itself, function keys and a few others by name. Null for the rest.</summary>
    private static string? GameChatKeyName(Avalonia.Input.KeyEventArgs e)
    {
        if (e.KeySymbol is { Length: 1 } symbol && !char.IsControl(symbol[0]) && symbol[0] != ' ') return symbol;
        var key = e.Key.ToString();
        if (key.Length is 2 or 3 && key[0] == 'F' && int.TryParse(key[1..], out int f) && f is >= 1 and <= 24) return key;
        return e.Key switch
        {
            Avalonia.Input.Key.Enter => "Return", Avalonia.Input.Key.Tab => "Tab", Avalonia.Input.Key.Space => "space",
            Avalonia.Input.Key.Insert => "Insert", Avalonia.Input.Key.Home => "Home", Avalonia.Input.Key.End => "End",
            Avalonia.Input.Key.PageUp => "Prior", Avalonia.Input.Key.PageDown => "Next", _ => null,
        };
    }
    private void RefreshRadioStatus()
    {
        _talkRouteHint.Text = L.Get(_host.Settings.TalkRoute switch
        { "chat" => "ui.talk_route.chat_hint", "note" => "x.voice_notes_hint", "game" => "ui.talk_route.game_hint", _ => "x.talkback_hint" });
        var key = _host.Settings.GameChatKey;
        _gameChatKey.Text = key.Length == 0 ? L.Get("ui.game_chat.key_none") : L.Get("ui.game_chat.key", key.Length == 1 ? key.ToUpperInvariant() : key);
        if (_gameChatRow != null) _gameChatRow.IsVisible = _host.Settings.TalkRoute == "game";
        if (_host.WakeWordListening) _radioStatus.Text = L.Get("ui.voicenote.wake_word_listening");
        else if (_host.SpeechModelReady) _radioStatus.Text = L.Get("ui.talkback.installed", (int)Math.Round(SpeechRecognizer.ModelFor(L.Lang).DownloadBytes / 1_000_000.0));
        else _radioStatus.Text = L.Get("ui.voicenote.wake_word_needs_talkback");
    }
}
