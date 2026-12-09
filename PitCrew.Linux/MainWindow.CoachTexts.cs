using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Func<string, string, string, bool>? _coachTextHasDraft;
    private Action? _coachTextRefresh;
    private sealed class CoachTextDrafts
    {
        private readonly Dictionary<string, Dictionary<(string Coach, string Language, string Trigger), string>> _profiles = new(StringComparer.Ordinal);
        public Dictionary<(string Coach, string Language, string Trigger), string> For(string profile) =>
            _profiles.TryGetValue(profile, out var entries) ? entries : _profiles[profile] = new();
    }
    private Control CoachResponseTemplates()
    {
        var coach = new ComboBox { Name = "coach_text_persona", ItemsSource = new[] { "Jack", "Carlo", "Fred" }, MinWidth = 120 };
        var language = new ComboBox { Name = "coach_text_language", ItemsSource = new[] { "nl", "en", "de", "fr", "es", "it", "pl", "ko", "ru", "pt", "ja" }, MinWidth = 80 };
        var trigger = new ComboBox { Name = "coach_text_trigger", MinWidth = 260 };
        var editor = new TextBox { Name = "coach_text_editor", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 120 };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#a0ffffff") };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        var draftStore = new CoachTextDrafts(); var errorStore = new CoachTextDrafts();
        var drafts = draftStore.For(_host.ProfileDirectory);
        var errors = errorStore.For(_host.ProfileDirectory);
        (string Coach, string Language, string Trigger)? selected = null;
        CancellationToken owner = _profile; bool changing = false, dirty = false;
        void Save()
        {
            timer.Stop();
            if (!dirty || selected is not { } key || !Current(owner)) return;
            var text = editor.Text ?? ""; drafts[key] = text;
            try
            {
                bool accepted = false;
                if (!_host.UseProfile(owner, h => accepted = LinuxCoachTexts.Set(h.Store, h.Responses, key.Coach, key.Language, key.Trigger, text.Replace("\r", "").Split('\n').ToList()))) return;
                if (!accepted) { status.Text = errors[key] = L.Get("ui.coach.responses_refused", key.Trigger); return; }
                dirty = false; drafts.Remove(key); errors.Remove(key); status.Text = L.Get("ui.coach.saved_local");
            }
            catch (Exception ex) { status.Text = errors[key] = L.Get("ui.coach.save_error", ex.Message); }
        }
        void Load()
        {
            changing = true;
            try
            {
                var name = coach.SelectedItem as string ?? "Jack"; var lang = language.SelectedItem as string ?? "en";
                var options = _host.Responses.GetTriggerTypes(name); var previous = trigger.SelectedItem as string;
                trigger.ItemsSource = options;
                trigger.SelectedItem = previous != null && options.Contains(previous) ? previous : options.FirstOrDefault();
                if (trigger.SelectedItem is not string category) { selected = null; editor.Text = ""; return; }
                var key = (name, lang, category); selected = key;
                var lines = _host.Responses.UserTexts(lang, name, category) ?? _host.Responses.DefaultTexts(lang, name, category) ?? _host.Responses.DefaultTexts("en", name, category) ?? [];
                editor.Text = drafts.GetValueOrDefault(key, string.Join("\n", lines)); dirty = drafts.ContainsKey(key);
                var allowed = _host.Responses.AllowedPlaceholders(name, category).Select(n => "{" + n + "}");
                note.Text = L.Get("ui.coach.response_values", string.Join(", ", allowed)); status.Text = dirty ? errors.GetValueOrDefault(key, "") : "";
            }
            finally { changing = false; }
        }
        _coachTextHasDraft = (name, lang, category) => drafts.ContainsKey((name, lang, category));
        _coachTextRefresh = () => { if (!dirty) Load(); };
        void SelectionChanged() { if (changing || _refreshing) return; Save(); Load(); }
        coach.SelectionChanged += (_, _) => SelectionChanged();
        language.SelectionChanged += (_, _) => SelectionChanged();
        trigger.SelectionChanged += (_, _) => SelectionChanged();
        editor.PropertyChanged += (_, e) => { if (!changing && CanEdit && e.Property == TextBox.TextProperty && selected is { } key) { dirty = true; drafts[key] = editor.Text ?? ""; timer.Stop(); timer.Start(); } };
        editor.LostFocus += (_, _) => Save(); timer.Tick += (_, _) => Save();
        _editFlushers.Add(token =>
        {
            if (token == owner)
            {
                Save();
                if (dirty || drafts.Count > 0) throw new InvalidOperationException(L.Get("ui.coach.responses_refused", selected?.Trigger ?? ""));
            }
            return Task.CompletedTask;
        });
        _profileRefresh.Add(() =>
        {
            timer.Stop(); drafts = draftStore.For(_host.ProfileDirectory); errors = errorStore.For(_host.ProfileDirectory); dirty = false; owner = _profile; changing = true;
            coach.SelectedItem = "Jack"; language.SelectedItem = _host.Settings.Language; changing = false; Load();
        });
        _translations.Add(() => { if (!dirty) Load(); });
        CoachReviewBatch? review = null;
        var reviewPreview = new TextBlock { Name = "coach_review_preview", TextWrapping = TextWrapping.Wrap };
        var reviewStatus = new TextBlock { Name = "coach_review_status", TextWrapping = TextWrapping.Wrap };
        var sendReview = AsyncButton("ui.coach.review_send", async token =>
        {
            if (review == null) return;
            var result = await _host.SubmitCoachReviewAsync(token, review.Id);
            if (!Current(token)) return;
            reviewStatus.Text = result.Success ? L.Get("ui.coach.responses_submitted", result.Submitted)
                : L.Get(result.Reason switch { "unsupported" => "ui.coach.review_unsupported", "unavailable" => "ui.coach.review_unavailable", _ => "ui.coach.review_failed" });
            if (result.Success) { review = null; reviewPreview.Text = ""; }
        });
        sendReview.Name = "coach_review_send";
        var prepareReview = Button("ui.coach.review_prepare", () =>
        {
            Save();
            if (dirty || drafts.Count > 0) { reviewStatus.Text = L.Get("ui.coach.responses_refused", selected?.Trigger ?? ""); return; }
            if (!_host.Api.IsLoggedIn || _host.OfflineMode) { reviewStatus.Text = L.Get("ui.coach.login_to_sync"); return; }
            review = _host.PrepareCoachReview(owner);
            reviewPreview.Text = review == null ? "" : string.Join("\n", review.Lines.Select(x => $"{x.Coach} · {x.Language} · {x.Trigger}: {x.Text}"));
            reviewStatus.Text = L.Get(review == null ? "ui.coach.review_none" : "ui.coach.review_preview");
        });
        prepareReview.Name = "coach_review_prepare";
        var cancelReview = Button("ui.coach.review_cancel", () =>
        {
            if (review == null) return;
            if (!_host.CancelCoachReviewPreview(owner, review.Id)) { reviewStatus.Text = L.Get("ui.coach.review_cannot_cancel"); return; }
            review = null; reviewPreview.Text = ""; reviewStatus.Text = L.Get("ui.coach.review_cancelled");
        });
        cancelReview.Name = "coach_review_cancel";
        _profileRefresh.Add(() => { review = null; reviewPreview.Text = ""; reviewStatus.Text = ""; });
        var reset = Button("x.reset_to_default", () =>
        {
            if (selected is not { } key) return;
            var defaults = _host.Responses.DefaultTexts(key.Language, key.Coach, key.Trigger) ?? _host.Responses.DefaultTexts("en", key.Coach, key.Trigger) ?? [];
            editor.Text = string.Join("\n", defaults); Save();
        });
        return Section("x.response_templates", Label("ui.coach.response_help"), Row(coach, language, trigger), note, editor, reset, status,
            prepareReview, reviewStatus, new ScrollViewer { Content = reviewPreview, MaxHeight = 250, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto }, Row(sendReview, cancelReview));
    }
}
