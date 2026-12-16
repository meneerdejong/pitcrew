using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using PitCrewSharp.Core.Timing;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private readonly TextBox _aiKey = InputBox(password: true), _aiModel = InputBox(), _ollamaUrl = InputBox();
    private readonly TextBox _chatInput = InputBox(multiline: true);
    private readonly TextBlock _chatResult = new() { TextWrapping = TextWrapping.Wrap };
    private TextBlock _storedKeyLabel = null!;
    private ComboBox _provider = null!, _chatCoach = null!;
    private bool _aiDirty;
    private long _aiSaveGeneration;
    private long _aiEditRevision;
    private readonly SemaphoreSlim _aiEdits = new(1, 1);
    private readonly Dictionary<string, string> _providerKeyDrafts = new(StringComparer.Ordinal);
    private string _draftProvider = "none";
    private async Task<bool> UpdateAiAsync(CancellationToken token, Action<AiChatService> change)
    {
        await _aiEdits.WaitAsync(token);
        try { return await _host.UpdateAiSettingsAsync(token, change); }
        finally { _aiEdits.Release(); }
    }
    private Control SettingsPage()
    {
        var languages = new[] { ("en","english"), ("nl","dutch"), ("de","german"), ("fr","french"), ("es","spanish"),
            ("it","italian"), ("pl","polish"), ("ko","korean"), ("ru","russian"), ("pt","portuguese"), ("ja","japanese") };
        var language = Choices(languages.Select(l => new Choice(l.Item1, () => L.Get("ui.lang." + l.Item2))), id => UpdatePreferences(s => s.Language = id));
        language.Name = "settings_language";
        _translations.Add(() => { var old = _refreshing; _refreshing = true; Select(language, _host.Settings.Language); _refreshing = old; });
        var game = Choices(Services.Desktop.LinuxDesktopHost.SupportedGames.Select(g => new Choice(g, () => g == "Auto" ? L.Get("x.auto_detected_game") : g)), id => UpdatePreferences(s => s.Game = id));
        game.Name = "settings_game";
        var mode = Choices(new[] { "Auto", "Race", "Drift", "Destruction", "Rally" }.Select(m => new Choice(m,
            () => L.Get(m == "Auto" ? "ui.drift.mode_auto" : "ui.drift.mode_" + m.ToLowerInvariant()))), id => UpdatePreferences(s => s.HudMode = id));
        var deltaModes = new[] { (DeltaMode.SessionBest, "x.delta_mode_session_best"), (DeltaMode.PersonalBest, "x.delta_mode_personal_best"),
            (DeltaMode.LastLap, "x.delta_mode_last_lap"), (DeltaMode.Optimal, "x.delta_mode_optimal"), (DeltaMode.OtherPlayer, "x.delta_mode_other_player") };
        var delta = Choices(deltaModes.Select(item => new Choice(item.Item1.ToString(), () => L.Get(item.Item2))), id =>
        { if (Enum.TryParse<DeltaMode>(id, out var selected)) _host.SetDeltaMode(_profile, selected); });
        delta.Name = "settings_delta_mode";
        var textSize = TextSizeChoice();
        _profileRefresh.Add(() => { Select(language, _host.Settings.Language); Select(game, _host.Settings.Game); Select(mode, _host.Settings.HudMode); Select(delta, _host.SelectedDeltaMode.ToString()); });
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 14 };
        var general = Section("x.settings", Label("x.language"), language, Label("x.mode"), mode, Label("x.lap_delta_mode"), delta, Button("ui.delta.select_player", () => Navigate("community")),
            Label("ui.settings.text_size"), textSize, Label("ui.settings.text_size_tooltip"),
            Check("x.always_on_top", () => _host.Settings.AlwaysOnTop, value => { Topmost = value; UpdatePreferences(s => s.AlwaysOnTop = value); }),
            Check("x.auto_sync_during_session", () => _host.Settings.AutoSync, value => UpdatePreferences(s => s.AutoSync = value)),
            ReportBugButton(), DebugTools(), LinuxSignedUpdatesSection(), Label("ui.linux.unsigned_heading"), LinuxUpdatesSection(),
            Label("ui.about.licence"));
        columns.Children.Add(general);
        var integrations = Stack(Section("ui.linux.integrations", Label("ui.linux.integrations_hint"), Label("x.game_connection"), game,
            Check("ui.replay.viewing", () => _host.Engine.ReplayViewingOverride, value => _host.SetReplayViewing(value)),
            Label("ui.replay.viewing_hint")), IntegrationControls());
        Grid.SetColumn(integrations, 1); columns.Children.Add(integrations);
        return Scroll(columns);
    }
    private Control AiPage()
    {
        _storedKeyLabel = Label("ui.ai.key_stored");
        var providers = new[] { "none", "openai", "anthropic", "gemini", "openrouter", "ollama", "codex", "antigravity" };
        _provider = Choices(providers.Select(p => new Choice(p, () => p switch { "none" => L.Get("ui.ai.provider_none"), "ollama" => L.Get("ui.ai.provider_local"), "codex" => L.Get("ui.ai.provider_codex"), "antigravity" => L.Get("ui.ai.provider_antigravity"), _ => p })), id =>
        {
            if (!string.IsNullOrEmpty(_aiKey.Text)) _providerKeyDrafts[_draftProvider] = _aiKey.Text;
            _draftProvider = id; _aiKey.Text = _providerKeyDrafts.GetValueOrDefault(id, "");
            _aiModel.Text = AiModelCatalog.DefaultModel(id); _aiDirty = true; _ = Guarded(token => SaveAiFormAsync());
        });
        _provider.Name = "ai_provider"; _aiKey.Name = "ai_key"; _aiModel.Name = "ai_model";
        foreach (var box in new[] { _aiKey, _aiModel, _ollamaUrl })
        {
            box.TextChanged += (_, _) => { if (CanEdit) { _aiDirty = true; _aiEditRevision++; } };
            box.LostFocus += (_, _) => { if (CanEdit) _ = Guarded(token => SaveAiFormAsync()); };
        }
        var models = new ComboBox { MinWidth = 240 };
        models.SelectionChanged += (_, _) => { if (CanEdit && models.SelectedItem is string id) { _aiModel.Text = id; _ = Guarded(token => SaveAiFormAsync()); } };
        var refresh = AsyncButton("x.refresh", async token =>
        {
            if (_host.OfflineMode) return;
            var p = (_provider.SelectedItem as Choice)?.Id ?? "none";
            var values = await _host.FetchAiModelsAsync(token, p, _aiKey.Text, _ollamaUrl.Text, token);
            if (Current(token)) { models.ItemsSource = values; SetStatus(L.Get("ui.ai.models_loaded", values.Count)); }
        });
        _chatCoach = Choices(new[] { "Jack", "Carlo", "Fred" }.Select(c => new Choice(c, () => c)), _ => { });
        _chatCoach.SelectedIndex = 0;
        var send = AsyncButton("x.send", async token =>
        {
            if (_host.OfflineMode || string.IsNullOrWhiteSpace(_chatInput.Text)) return;
            await SaveAiFormAsync();
            if (!Current(token)) return;
            var question = _chatInput.Text; var coach = (_chatCoach.SelectedItem as Choice)?.Id ?? "Jack";
            var answer = await _host.ChatAsync(token, coach, question!);
            if (Current(token)) { _chatResult.Text += "\n\n" + coach + "\n" + answer; _chatInput.Text = ""; }
        }); send.Name = "ai_send";
        _profileRefresh.Add(() =>
        {
            _aiDirty = false; _aiSaveGeneration++; _aiKey.Text = "";
            _providerKeyDrafts.Clear(); _draftProvider = _host.Ai.Provider;
            _storedKeyLabel.IsVisible = _host.Ai.HasApiKey;
            Select(_provider, _host.Ai.Provider); _aiModel.Text = _host.Ai.Model; _ollamaUrl.Text = _host.Ai.OllamaUrl;
            _chatInput.Text = ""; _chatResult.Text = ""; models.ItemsSource = null;
        });
        return Scroll(Stack(Section("x.ai_settings", Label("x.ai_provider"), _provider, Label("x.api_key"), _aiKey,
            _storedKeyLabel, Label("ui.ai.model"), Row(_aiModel, models, refresh), Label("ui.linux.ollama_url"), _ollamaUrl,
            Check("ui.ai.calm_lines", () => _host.Ai.CalmLines, v => _ = Guarded(token => UpdateAiAsync(token, ai => ai.CalmLines = v))),
            Label("ui.ai.calm_lines_hint"), Check("ui.ai.talkback_ai", () => _host.Ai.TalkBackAi, v => _ = Guarded(token => UpdateAiAsync(token, ai => ai.TalkBackAi = v)))),
            CloudVoiceSection(), Section("x.ai", _chatCoach, _chatInput, send, _chatResult)));
    }
    private async Task SaveAiFormAsync()
    {
        if (!CanEdit || !_aiDirty) return;
        var token = _profile; var generation = ++_aiSaveGeneration; var revision = _aiEditRevision;
        var provider = (_provider.SelectedItem as Choice)?.Id ?? "none";
        var key = _aiKey.Text; var model = _aiModel.Text;
        if (!string.IsNullOrEmpty(key)) _providerKeyDrafts[provider] = key;
        var url = _ollamaUrl.Text;
        await UpdateAiAsync(token, ai => ai.Configure(provider, string.IsNullOrEmpty(key) ? null : key, url, provider == "ollama" ? model : null, model));
        if (Current(token) && generation == _aiSaveGeneration && revision == _aiEditRevision) { _aiKey.Text = ""; _aiDirty = false; _storedKeyLabel.IsVisible = _host.Ai.HasApiKey; SetStatus(L.Get("ui.ai.settings_saved", provider)); }
    }
    private Control CommunityPage()
    {
        Control Link(string key, string path) => AsyncButton(key, async token =>
        {
            if (_host.OfflineMode || !Current(token)) return;
            await Launcher.LaunchUriAsync(new Uri("https://pitcrewdrive.nl/" + path));
        });
        return Scroll(Stack(CommunityDriversSection(), Section("x.community", Link("x.community", "community.html"), Link("x.leaderboard", "leaderboard.html"),
            Link("x.betting", "betting.html"), Link("x.quiz", "quiz.html")),
            Section("x.paintbooth", AsyncButton("x.paintbooth", async token =>
            {
                if (_host.OfflineMode || !Current(token)) return;
                var url = _integrations.StartPaintBooth(typeof(MainWindow).Assembly);
                await Launcher.LaunchUriAsync(new Uri(url));
            }), Link("x.gallery", "gallery.html")),
            Section("x.open_website", Link("x.website_label", ""))));
    }
}
