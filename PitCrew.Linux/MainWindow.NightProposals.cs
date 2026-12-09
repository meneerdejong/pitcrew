using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private NightProposalStore? _nightProposalFixture;
    private Control NightProposalsPanel()
    {
        var rows = new StackPanel { Name = "night_proposals", Spacing = 6 };
        var notice = new TextBlock { Name = "night_proposals_status", TextWrapping = TextWrapping.Wrap };
        var folder = new NightProposalStore();
        var profileLabel = new TextBlock { Text = L.Get("ui.coach.night_profile_id"), TextWrapping = TextWrapping.Wrap };
        var profileCode = new TextBox { Name = "night_profile_id", IsReadOnly = true };
        Action? retryExport = null;
        var retry = Button("ui.coach.night_export_retry", () => retryExport?.Invoke());
        var profileInfo = new StackPanel { Children = { profileLabel, profileCode }, IsVisible = false };
        TextBlock Line(string text, string color = "#c0ffffff", bool bold = false) => new()
        { Text = text, Foreground = Brush.Parse(color), FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal, TextWrapping = TextWrapping.Wrap, FontSize = 11 };
        void Render()
        {
            rows.Children.Clear(); notice.Text = ""; profileInfo.IsVisible = false; profileCode.Text = "";
            var token = _profile; var store = _host.OfflineMode && _nightProposalFixture != null ? _nightProposalFixture : folder;
            var nights = store.All(); Dictionary<string, LinuxNightProposals.Decision>? decisions = null;
            bool exportDirty = false;
            try
            {
                if (!_host.UseProfile(token, h =>
                {
                    decisions = LinuxNightProposals.Read(h.Store);
                    profileCode.Text = LinuxNightProposalExport.ProfileId(h.Store) ?? "";
                    exportDirty = LinuxNightProposalExport.IsDirty(h.Store, store);
                })) return;
                profileInfo.IsVisible = !string.IsNullOrEmpty(profileCode.Text);
                profileLabel.Text = L.Get("ui.coach.night_profile_id");
                if (exportDirty) notice.Text = L.Get("ui.coach.night_export_failed");
            }
            catch (Exception ex) { notice.Text = L.Get("ui.coach.save_error", ex.Message); return; }
            if (nights.Count == 0) { rows.Children.Add(Line(L.Get("ui.coach.proposals_none", store.ProposalsFolder))); return; }
            foreach (var night in nights)
            {
                var content = new StackPanel { Spacing = 5 };
                if (night.Debrief.Length > 0) content.Children.Add(Line(night.Debrief));
                if (night.Points.Count > 0) content.Children.Add(Line(L.Get("ui.coach.proposals_points"), "#4ecdc4", true));
                foreach (var p in night.Points) content.Children.Add(Line($"• {p.Game} · {p.Track} · {p.Car}: {p.Point}" + (p.Why.Length > 0 ? $" ({p.Why})" : "")));
                if (night.Texts.Count > 0) content.Children.Add(Line(L.Get("ui.coach.proposals_texts"), "#4ecdc4", true));
                foreach (var proposal in night.Texts)
                {
                    var card = new StackPanel { Spacing = 3 };
                    card.Children.Add(Line($"{proposal.Coach} · {proposal.Trigger} ({proposal.Lang.ToUpperInvariant()})", "#ffffff", true));
                    card.Children.Add(Line(L.Get("ui.coach.proposal_now") + ": " + proposal.Current, "#80ffffff"));
                    card.Children.Add(Line(L.Get("ui.coach.proposal_new") + ": " + proposal.Proposed));
                    if (proposal.Why.Length > 0) card.Children.Add(Line(L.Get("ui.coach.proposal_why") + ": " + proposal.Why, "#80ffffff"));
                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    decisions!.TryGetValue(proposal.Id, out var decision);
                    void Action(string label, string name, Func<LocalTelemetryStore, ResponseManager, bool> act)
                    {
                        var button = new Button { Name = name, Content = L.Get(label), Padding = new Thickness(10, 3), FontSize = 10 };
                        button.Click += (_, _) =>
                        {
                            if (!Current(token) || token != _profile) return;
                            if (_coachTextHasDraft?.Invoke(proposal.Coach, proposal.Lang, proposal.Trigger) == true)
                            { notice.Text = L.Get("ui.coach.save_error", L.Get("x.response_templates")); return; }
                            try
                            {
                                bool completed = false, exportFailed = false;
                                if (!_host.UseProfile(token, h =>
                                {
                                    var result = LinuxNightProposalExport.Decide(h.Store, store, () => act(h.Store, h.Responses));
                                    completed = result.Completed; exportFailed = completed && !result.Exported;
                                })) return;
                                if (!completed) { notice.Text = L.Get("ui.coach.proposal_gone"); return; }
                                _coachTextRefresh?.Invoke(); Render();
                                if (exportFailed) notice.Text = L.Get("ui.coach.night_export_failed");
                            }
                            catch (Exception ex) { notice.Text = L.Get("ui.coach.save_error", ex.Message); }
                        };
                        actions.Children.Add(button);
                    }
                    switch (decision?.Status)
                    {
                        case "taken":
                            actions.Children.Add(Line(L.Get("ui.coach.proposal_taken", decision.When.ToLocalTime().ToString("g", L.Culture)), "#4ecdc4"));
                            Action("ui.coach.proposal_undo", "night_undo", (s, r) => LinuxNightProposals.Undo(s, r, proposal)); break;
                        case "left":
                            actions.Children.Add(Line(L.Get("ui.coach.proposal_left"), "#80ffffff"));
                            Action("ui.coach.proposal_take", "night_take", (s, r) => LinuxNightProposals.Take(s, r, proposal) != ""); break;
                        case "gone": actions.Children.Add(Line(L.Get("ui.coach.proposal_gone"), "#ffd166")); break;
                        case "refused": actions.Children.Add(Line(L.Get("ui.coach.proposal_refused"), "#ffd166")); break;
                        default:
                            Action("ui.coach.proposal_take", "night_take", (s, r) => LinuxNightProposals.Take(s, r, proposal) != "");
                            Action("ui.coach.proposal_leave", "night_leave", (s, _) => LinuxNightProposals.Leave(s, proposal) == "left"); break;
                    }
                    card.Children.Add(actions);
                    content.Children.Add(new Border { Child = card, Background = Brush.Parse("#18ffffff"), CornerRadius = new CornerRadius(3), Padding = new Thickness(8, 6), Margin = new Thickness(0, 3) });
                }
                if (night.Observations.Count > 0) content.Children.Add(Line(L.Get("ui.coach.proposals_observations"), "#80ffffff", true));
                foreach (var observation in night.Observations) content.Children.Add(Line("• " + observation, "#80ffffff"));
                rows.Children.Add(new Expander { Header = L.Get("ui.coach.proposals_night", night.DateLabel(L.Culture)), Content = content, IsExpanded = rows.Children.Count == 0 });
            }
        }
        retryExport = () =>
        {
            var token = _profile;
            try
            {
                string? id = null;
                var destination = _host.OfflineMode && _nightProposalFixture != null ? _nightProposalFixture : folder;
                if (!_host.UseProfile(token, h => id = LinuxNightProposalExport.Export(h.Store, destination))) return;
                Render();
                notice.Text = L.Get(id == null ? "ui.coach.night_export_failed" : "ui.coach.night_export_ok");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Data.SQLite.SQLiteException)
            {
                System.Diagnostics.Debug.WriteLine("Night decision export: " + error.Message);
                Render(); notice.Text = L.Get("ui.coach.night_export_failed");
            }
        };
        var refresh = Button("x.refresh_2", Render); refresh.Name = "night_refresh";
        _profileRefresh.Add(Render); _translations.Add(Render);
        return Section("x.night_proposals", Label("ui.coach.proposals_intro"), profileInfo, retry, refresh, notice, rows);
    }
}
