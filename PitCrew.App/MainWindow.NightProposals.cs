using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;
using IOPath = System.IO.Path;

namespace PitCrewSharp.App;

/// <summary>
/// Coach settings > Proposals: what the night's agent proposed for the coaches' lines (<see cref="NightProposalStore"/>),
/// with a button per proposal. Taking one puts the new wording in the user's own lines of that coach and language
/// (MainWindow.CoachTexts), the way an edit in the Response templates does; Undo puts the lines before it back. The
/// decisions are kept per profile under a ui_ key, so they stay on this PC.
/// </summary>
public partial class MainWindow
{
    private readonly NightProposalStore _nightProposals = new();

    private const string NightDecisionsKey = "ui_night_proposal_decisions";

    private static readonly SolidColorBrush ProposalDim = new(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush ProposalText = new(Color.FromArgb(0xE0, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush ProposalTeal = new(Color.FromRgb(78, 205, 196));
    private static readonly SolidColorBrush ProposalAmber = new(Color.FromRgb(255, 209, 102));
    private static readonly SolidColorBrush ProposalRed = new(Color.FromRgb(0xE6, 0x39, 0x46));

    private Dictionary<string, NightDecision> ReadNightDecisions()
    {
        var json = _localStore.GetCoachSetting(NightDecisionsKey);
        if (string.IsNullOrEmpty(json)) return new();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, NightDecision>>(json) ?? new();
        }
        catch (JsonException ex)
        {
            LogAction("NightProposalsError", ex.Message);
            return new();
        }
    }

    private void SaveNightDecisions(Dictionary<string, NightDecision> decisions)
    {
        _localStore.SaveCoachSetting(NightDecisionsKey, decisions.Count == 0 ? "" : JsonSerializer.Serialize(decisions));
        ExportNightDecisions(decisions);
    }

    /// <summary>
    /// The decisions next to the proposals (proposals\besluiten.json), so the night can see what was taken. Best effort:
    /// the folder may be read-only or gone, and the app's own copy is what counts.
    /// </summary>
    private void ExportNightDecisions(Dictionary<string, NightDecision> decisions)
    {
        if (!_nightProposals.Available) return;
        try
        {
            var path = IOPath.Combine(_nightProposals.ProposalsFolder, "besluiten.json");
            var export = decisions.ToDictionary(d => d.Key, d => new { status = d.Value.Status, when = d.Value.When.ToString("o") });
            File.WriteAllText(path, JsonSerializer.Serialize(export, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogAction("NightProposalsError", $"besluiten.json: {ex.Message}");
        }
    }

    /// <summary>How many proposals wait for a decision: shown on the sub-tab's button.</summary>
    private int OpenNightProposals(IReadOnlyList<NightProposalSet>? nights = null, Dictionary<string, NightDecision>? decisions = null)
    {
        nights ??= _nightProposals.All();
        decisions ??= ReadNightDecisions();
        return nights.Sum(n => n.Texts.Count(t => !decisions.ContainsKey(t.Id)));
    }

    private void UpdateNightProposalsTabLabel(int? open = null)
    {
        if (CoachSubProposals == null) return;
        int n = open ?? OpenNightProposals();
        CoachSubProposals.Content = n > 0 ? L.Get("x.night_proposals_count", n) : L.Get("x.night_proposals");
    }

    private static string ProposalPersona(string coach) => coach.ToLowerInvariant();

    /// <summary>The list: per night the debrief, the points for the next sessions and the proposals with their buttons.</summary>
    private void RenderNightProposals()
    {
        if (CoachProposalsContainer == null) return;
        CoachProposalsContainer.Children.Clear();
        var nights = _nightProposals.All();
        var decisions = ReadNightDecisions();
        UpdateNightProposalsTabLabel(OpenNightProposals(nights, decisions));
        if (nights.Count == 0)
        {
            CoachProposalsContainer.Children.Add(new TextBlock
            {
                Text = L.Get("ui.coach.proposals_none", _nightProposals.ProposalsFolder),
                Foreground = ProposalDim,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 0)
            });
            FitSettingsHeightAfterLayout();
            return;
        }

        var culture = CultureInfo.GetCultureInfo(LocalizationService.Instance.CurrentLanguage switch { "en" => "en-GB", var l => l });
        bool first = true;
        foreach (var night in nights)
        {
            CoachProposalsContainer.Children.Add(new TextBlock
            {
                Text = L.Get("ui.coach.proposals_night", night.DateLabel(culture)),
                Foreground = ProposalRed,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, first ? 4 : 16, 0, 4)
            });
            // Older nights fold away: their debrief and points were read when they were new
            var body = new StackPanel { Visibility = first ? Visibility.Visible : Visibility.Collapsed };
            if (!first)
            {
                int open = night.Texts.Count(t => !decisions.ContainsKey(t.Id));
                var toggle = new TextBlock
                {
                    Text = "▸  " + L.Get("ui.coach.proposals_fold", night.Texts.Count, open),
                    Foreground = ProposalTeal,
                    FontSize = 11,
                    Cursor = Cursors.Hand,
                    Margin = new Thickness(0, 0, 0, 4)
                };
                toggle.MouseLeftButtonUp += (_, _) =>
                {
                    bool nowOpen = body.Visibility != Visibility.Visible;
                    body.Visibility = nowOpen ? Visibility.Visible : Visibility.Collapsed;
                    toggle.Text = (nowOpen ? "▾  " : "▸  ") + L.Get("ui.coach.proposals_fold", night.Texts.Count, open);
                    FitSettingsHeightAfterLayout();
                };
                CoachProposalsContainer.Children.Add(toggle);
            }
            if (night.Debrief.Length > 0)
                body.Children.Add(new TextBlock
                {
                    Text = night.Debrief,
                    Foreground = ProposalText,
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 8)
                });
            if (night.Points.Count > 0)
            {
                body.Children.Add(Label(L.Get("ui.coach.proposals_points"), ProposalTeal, FontWeights.SemiBold));
                foreach (var p in night.Points)
                    body.Children.Add(new TextBlock
                    {
                        Text = $"• {p.Game} · {p.Track} · {p.Car}: {p.Point}" + (p.Why.Length > 0 ? $" ({p.Why})" : ""),
                        Foreground = ProposalText,
                        FontSize = 11,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(8, 1, 0, 1)
                    });
            }
            if (night.Texts.Count > 0)
            {
                body.Children.Add(Label(L.Get("ui.coach.proposals_texts"), ProposalTeal, FontWeights.SemiBold, 8));
                foreach (var proposal in night.Texts)
                    body.Children.Add(BuildNightProposal(proposal, decisions.GetValueOrDefault(proposal.Id)));
            }
            if (night.Observations.Count > 0)
            {
                body.Children.Add(Label(L.Get("ui.coach.proposals_observations"), ProposalDim, FontWeights.Normal, 8));
                foreach (var o in night.Observations)
                    body.Children.Add(new TextBlock
                    {
                        Text = "• " + o,
                        Foreground = ProposalDim,
                        FontSize = 10,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(8, 1, 0, 1)
                    });
            }
            CoachProposalsContainer.Children.Add(body);
            first = false;
        }
        FitSettingsHeightAfterLayout();

        static TextBlock Label(string text, Brush brush, FontWeight weight, double top = 0) => new()
        {
            Text = text, Foreground = brush, FontSize = 11, FontWeight = weight, Margin = new Thickness(0, top, 0, 2)
        };
    }

    /// <summary>One proposal: coach and trigger, the line now, the proposal, why; then the buttons or the decision.</summary>
    private Border BuildNightProposal(NightProposal proposal, NightDecision? decision)
    {
        var block = new StackPanel();
        var header = new TextBlock
        {
            Text = $"{proposal.Coach} · {ReadableTrigger(proposal.Trigger)} ({proposal.Lang.ToUpperInvariant()})",
            ToolTip = proposal.Trigger,
            Foreground = ProposalText,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
        };
        block.Children.Add(header);
        block.Children.Add(Row(L.Get("ui.coach.proposal_now"), proposal.Current, ProposalDim));
        block.Children.Add(Row(L.Get("ui.coach.proposal_new"), proposal.Proposed, ProposalText));
        if (proposal.Why.Length > 0) block.Children.Add(Row(L.Get("ui.coach.proposal_why"), proposal.Why, ProposalDim));

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        switch (decision?.Status)
        {
            case "taken":
                actions.Children.Add(Status(L.Get("ui.coach.proposal_taken", decision.When.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)), ProposalTeal));
                actions.Children.Add(ActionButton(L.Get("ui.coach.proposal_undo"), ProposalAmber, () => UndoNightProposal(proposal)));
                break;
            case "left":
                actions.Children.Add(Status(L.Get("ui.coach.proposal_left"), ProposalDim));
                actions.Children.Add(ActionButton(L.Get("ui.coach.proposal_take"), ProposalTeal, () => TakeNightProposal(proposal)));
                break;
            case "gone":
                actions.Children.Add(Status(L.Get("ui.coach.proposal_gone"), ProposalAmber));
                break;
            case "refused":
                actions.Children.Add(Status(L.Get("ui.coach.proposal_refused"), ProposalAmber));
                break;
            default:
                actions.Children.Add(ActionButton(L.Get("ui.coach.proposal_take"), ProposalTeal, () => TakeNightProposal(proposal), bold: true));
                actions.Children.Add(ActionButton(L.Get("ui.coach.proposal_leave"), ProposalDim, () => LeaveNightProposal(proposal)));
                break;
        }
        block.Children.Add(actions);

        return new Border
        {
            Child = block,
            Background = new SolidColorBrush(Color.FromArgb(decision == null ? (byte)0x18 : (byte)0x0C, 0xFF, 0xFF, 0xFF)),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 3, 0, 3),
        };

        static Grid Row(string label, string text, Brush brush)
        {
            var grid = new Grid { Margin = new Thickness(0, 1, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var l = new TextBlock { Text = label, Foreground = ProposalDim, FontSize = 10 };
            var t = new TextBlock { Text = text, Foreground = brush, FontSize = 11, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(t, 1);
            grid.Children.Add(l);
            grid.Children.Add(t);
            return grid;
        }

        static TextBlock Status(string text, Brush brush) => new()
        {
            Text = text, Foreground = brush, FontSize = 10, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0)
        };

        static Button ActionButton(string text, Brush brush, Action onClick, bool bold = false)
        {
            var button = new Button
            {
                Content = text,
                Background = new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF)),
                Foreground = brush,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(10, 3, 10, 3),
                FontSize = 10,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                Cursor = Cursors.Hand,
                Margin = new Thickness(0, 0, 6, 0),
            };
            button.Click += (_, _) => onClick();
            return button;
        }
    }

    /// <summary>
    /// The proposal into the user's own lines of that coach and language: the quoted line replaced, the trigger's other
    /// lines kept. The lines before it go with the decision, for Undo.
    /// </summary>
    private void TakeNightProposal(NightProposal proposal)
    {
        var decisions = ReadNightDecisions();
        var persona = ProposalPersona(proposal.Coach);
        var edits = ReadUserCoachTexts(persona).GetValueOrDefault(proposal.Lang) ?? new();
        var own = edits.GetValueOrDefault(proposal.Trigger);
        var lines = own ?? _responseManager.DefaultTexts(proposal.Lang, proposal.Coach, proposal.Trigger) ?? new List<string>();
        var applied = NightProposalStore.Apply(lines, proposal.Current, proposal.Proposed);
        string status;
        if (applied == null)
        {
            status = "gone";
        }
        else
        {
            edits[proposal.Trigger] = applied;
            var refused = SaveUserCoachTexts(persona, proposal.Lang, edits);
            status = refused.Contains(proposal.Trigger) ? "refused" : "taken";
            if (status == "taken")
                _localStore.SaveCustomResponse(proposal.Coach, proposal.Trigger, proposal.Lang, proposal.Proposed);
        }
        decisions[proposal.Id] = new NightDecision { Status = status, When = DateTime.UtcNow, PreviousOwn = status == "taken" ? own?.ToList() : null };
        SaveNightDecisions(decisions);
        LogAction("NightProposal", $"{status}: {proposal.Coach}/{proposal.Lang}/{proposal.Trigger} \"{proposal.Proposed}\"");
        CoachBeheerStatus.Text = status == "taken" ? L.Get("ui.coach.saved_local") : "";
        RenderNightProposals();
    }

    private void LeaveNightProposal(NightProposal proposal)
    {
        var decisions = ReadNightDecisions();
        decisions[proposal.Id] = new NightDecision { Status = "left", When = DateTime.UtcNow };
        SaveNightDecisions(decisions);
        LogAction("NightProposal", $"left: {proposal.Coach}/{proposal.Lang}/{proposal.Trigger}");
        RenderNightProposals();
    }

    /// <summary>The lines before the proposal was taken back in place; the proposal is open again.</summary>
    private void UndoNightProposal(NightProposal proposal)
    {
        var decisions = ReadNightDecisions();
        if (!decisions.TryGetValue(proposal.Id, out var decision) || decision.Status != "taken") return;
        var persona = ProposalPersona(proposal.Coach);
        var edits = ReadUserCoachTexts(persona).GetValueOrDefault(proposal.Lang) ?? new();
        if (decision.PreviousOwn == null) edits.Remove(proposal.Trigger);
        else edits[proposal.Trigger] = decision.PreviousOwn;
        SaveUserCoachTexts(persona, proposal.Lang, edits);
        decisions.Remove(proposal.Id);
        SaveNightDecisions(decisions);
        LogAction("NightProposal", $"undone: {proposal.Coach}/{proposal.Lang}/{proposal.Trigger}");
        CoachBeheerStatus.Text = L.Get("ui.coach.saved_local");
        RenderNightProposals();
    }
}
