using System.Windows.Threading;
using PitCrewSharp.Core.Strategy;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Ai;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// The AI coaches' tools in the app (Docs/PLAN-AI-COACHING.md, step 2): one CoachTools over the local database, with the
/// live session as the app sees it: the session being recorded, Carlo's plan, the race field and what the coaches said.
/// Jack's Analyse button and the coaches' reports after a session use them. Nothing here speaks while driving.
/// </summary>
public partial class MainWindow
{
    private AppCoachLive? _coachLive;
    private CoachTools? _coachTools;

    private AppCoachLive CoachLive => _coachLive ??= new AppCoachLive(this);

    /// <summary>
    /// The tools, made on first use. They keep the store, so they follow it when a login opens another driver's database
    /// (their caches are kept per database).
    /// </summary>
    private CoachTools AiCoachTools => _coachTools ??= new CoachTools(_localStore, CoachLive);

    /// <summary>At start: the coaches' lines of the session (for the coach_log tool), the AI's cost line in the AI tab, and the
    /// Codex check again on coming back to that tab.</summary>
    private void StartAiCoachTools()
    {
        _coachingEngine.OnCoachMessage += (_, e) => CoachLive.Record(e.Persona, e.Message);
        _aiChatService.Usage.Changed += () => Dispatcher.BeginInvoke(ShowAiUsage);
        LocalizationService.Instance.LanguageChanged += _ => Dispatcher.BeginInvoke(ShowAiUsage);
        ShowAiUsage();
        // Codex installed or logged in from a terminal while PitCrew was open: it was only checked when Codex was picked in
        // the list, so "not installed" stayed (24 October). Now also when the AI tab shows, and when PitCrew is back in front
        // with that tab showing.
        TabContent2.IsVisibleChanged += (_, e) => { if (e.NewValue is true) RecheckCodex(); };
        Activated += (_, _) => RecheckCodex();
    }

    /// <summary>
    /// The AI tab's cost line: requests and tokens since PitCrew started, every provider and purpose (chat, Analyse, reports,
    /// calm-moment lines). Tokens, not money: prices differ per model; the provider's bill is the truth.
    /// </summary>
    private void ShowAiUsage()
    {
        var usage = _aiChatService.Usage;
        var culture = System.Globalization.CultureInfo.GetCultureInfo(LocalizationService.Instance.CurrentLanguage);
        AiUsageText.Text = usage.Requests == 0
            ? L.Get("ui.ai.usage_none")
            : L.Get("ui.ai.usage", usage.Requests.ToString("N0", culture), usage.TokensIn.ToString("N0", culture), usage.TokensOut.ToString("N0", culture));
    }

    /// <summary>
    /// Jack's analysis for the Analyse button: from the driver summary the button always gave, with the tools to look
    /// things up in the latest session on the chosen track (all tracks: the live session, or the latest one). The AI tab's
    /// trained profile goes along as context; the track guide he reads himself (track_guide).
    /// </summary>
    private async Task<string> AnalyzeWithJackAsync(string? track, string dataSummary)
    {
        int session = track == null ? 0 : await Task.Run(() => AiCoachTools.LatestSessionOn(track));
        var reply = await _aiChatService.ChatWithToolsAsync("Jack",
            L.Get("chat.analyze_data_prompt", dataSummary) + "\n\n" + CoachTools.PlanInstruction,
            AiCoachTools.For("Jack", session), context: _trainedContext.GetValueOrDefault("Jack"));
        if (!reply.Failed && CoachTools.PlannedFocus(reply.Calls) is { Count: > 0 } plan) SaveFocusPlan(plan);
        LogAction("DirectAnalysis", $"{_aiChatService.Provider} {_aiChatService.Model}, session {(session > 0 ? session : "latest")}: "
            + $"{reply.Rounds} rounds, tools {string.Join(" ", reply.Calls.Select(c => c.Failed ? c.Name + "(failed)" : c.Name))}"
            + (reply.Unbacked.Count > 0 ? $", number guard left out {string.Join(" ", reply.Unbacked)}" : "")
            + (reply.Failed ? ", failed" : ""));
        return reply.Text;
    }

    /// <summary>
    /// The coaches' AI lines in calm moments (layer 2) on or off, as the AI tab says: Jack's and Carlo's through the engine,
    /// Fred and Ed's in the commentary's quiet spells. Only with the switch on and a provider set, and not with Codex or
    /// Antigravity (a new process per question is too slow for a line on a straight).
    /// </summary>
    private void ApplyCalmMoments()
    {
        bool on = _aiChatService.CalmLines && _aiChatService.IsConfigured && !AiModelCatalog.IsCli(_aiChatService.Provider);
        if (on && _coachingEngine.Calm == null)
        {
            var calm = new CalmMoments(AskCalmLineAsync);
            calm.Log += m => AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] CalmMoments: {m}{Environment.NewLine}");
            _coachingEngine.Calm = calm;
        }
        else if (!on) _coachingEngine.Calm = null;
        if (on && _coachingEngine.Commentary.AiColour == null)
        {
            _coachingEngine.Commentary.AiLog -= LogAiColour;
            _coachingEngine.Commentary.AiLog += LogAiColour;
            _coachingEngine.Commentary.AiColour = (persona, facts, ct) =>
                AskCalmLineAsync(new CalmMoments.Request(persona, CalmMoments.ColourQuestion(facts, persona)), ct);
        }
        else if (!on) _coachingEngine.Commentary.AiColour = null;
        LogAction("CalmMoments", on ? $"on ({_aiChatService.Provider} {_aiChatService.Model})" : "off");
    }

    private static void LogAiColour(string m) => AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] CalmMoments: {m}{Environment.NewLine}");

    /// <summary>
    /// A calm-moment line from the AI: the facts in the question, no tools (one fast request), a short answer, the number guard
    /// on, and nothing kept in the coach's chat history. The question is in English, so the language comes last, where a small
    /// model still follows it, and SpokenLineCheck reads the answer. Null when it failed, the guard left nothing or the check
    /// refused it: then the coach stays quiet (Fred and Ed fall back to a line of their own).
    /// </summary>
    private async Task<string?> AskCalmLineAsync(CalmMoments.Request request, CancellationToken ct)
    {
        string language = LocalizationService.Instance.CurrentLanguage;
        var reply = await _aiChatService.ChatWithToolsAsync(request.Coach,
            request.Question + "\n\n" + AiChatService.LanguageInstruction(language), Array.Empty<AiTool>(),
            answerTokens: 120, ct: ct, remember: false);
        if (reply.Failed)
        {
            AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] CalmMoments: {request.Coach}: {reply.Text}{Environment.NewLine}");
            return null;
        }
        if (SpokenLineCheck.Refuse(reply.Text, language, L.Get("ui.jack.corner"), request.Lap) is { } why)
        {
            AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] CalmMoments: {request.Coach}: not said, {why}: {reply.Text}{Environment.NewLine}");
            return null;
        }
        return reply.Text;
    }

    private int _codexStatusCheck;
    private DateTime _codexCheckedAt;
    private string? _codexStatusLogged;

    /// <summary>
    /// The line under the provider for Codex or Antigravity: installed and logged in, or what to do (codex login status, agy
    /// usage, in the background; PitCrew never reads the login itself). A newer check, or another provider chosen meanwhile,
    /// wins. <paramref name="again"/>: a check on coming back (RecheckCodex), without "Checking…" in between.
    /// </summary>
    private async void ShowCodexStatus(bool again = false)
    {
        int check = ++_codexStatusCheck;
        _codexCheckedAt = DateTime.UtcNow;
        var provider = GetSelectedAiProvider();
        string keys = provider == AiModelCatalog.Antigravity ? "ui.ai.antigravity_" : "ui.ai.codex_";
        if (!again) AiProviderHint.Text = L.Get(keys + "checking");
        AiProviderHint.Visibility = System.Windows.Visibility.Visible;
        var state = provider == AiModelCatalog.Antigravity
            ? await AntigravityCli.StatusAsync(_aiChatService.AntigravityPath)
            : await CodexCli.StatusAsync(_aiChatService.CodexPath);
        if (check != _codexStatusCheck || GetSelectedAiProvider() != provider) return;
        AiProviderHint.Text = L.Get(keys + (!state.Installed ? "not_installed" : !state.LoggedIn ? "not_logged_in" : "ready"));
        string status = !state.Installed ? "not installed" : state.LoggedIn ? "logged in" : "not logged in";
        if (!again || status != _codexStatusLogged) LogAction(provider == AiModelCatalog.Antigravity ? "AntigravityStatus" : "CodexStatus", status);
        _codexStatusLogged = status;
    }

    /// <summary>Codex or Antigravity checked again when the AI tab is in view with it picked (at most every few seconds: a
    /// window can be activated several times in a row).</summary>
    private void RecheckCodex()
    {
        if (!TabContent2.IsVisible || !AiModelCatalog.IsCli(GetSelectedAiProvider())) return;
        if ((DateTime.UtcNow - _codexCheckedAt).TotalSeconds < CodexRecheckSeconds) return;
        ShowCodexStatus(again: true);
    }

    private const double CodexRecheckSeconds = 3;

    /// <summary>
    /// Jack's plan for the next session from a debrief (the Analyse button, a coach report): kept, and its first point becomes
    /// his focus corner the next time with this car on this track (Docs/PLAN-AI-COACHING.md part 4). The database writer is
    /// the UI thread's.
    /// </summary>
    private void SaveFocusPlan(IReadOnlyList<FocusPoint> plan) => Dispatcher.BeginInvoke(() =>
    {
        var notSaved = _localStore.SaveCoachFocusPlan(plan);
        LogAction("FocusPlan", $"session {plan[0].SessionId}: {string.Join(", ", plan.Select(p => $"T{p.Corner} {p.Aspect}"))}"
            + (notSaved == null ? ", saved" : $", not saved: {notSaved}"));
    });

    /// <summary>
    /// The live session for the tools. The telemetry timer changes Carlo's plan and the race field on the UI thread, and
    /// the tools run on a worker, so those are read on the UI thread (briefly: a copy).
    /// </summary>
    private sealed class AppCoachLive : ICoachLive
    {
        /// <summary>About two races' worth of lines; the tool shows the last 15 by default.</summary>
        private const int MaxLines = 80;
        private static readonly TimeSpan UiWait = TimeSpan.FromSeconds(2);

        private readonly MainWindow _window;
        private readonly List<CoachLine> _lines = new();
        private int _linesSession;

        public AppCoachLive(MainWindow window) => _window = window;

        public int SessionId => _window._currentSessionId;

        public StrategySnapshot? Strategy => OnUi(() => _window._coachingEngine.Engineer?.LatestSnapshot);

        public IReadOnlyList<ParticipantTracker.Driver> Field =>
            OnUi(() => _window._participantTracker.HasField ? _window._participantTracker.Field.ToList() : null)
            ?? (IReadOnlyList<ParticipantTracker.Driver>)Array.Empty<ParticipantTracker.Driver>();

        public float? GapBetween(string ahead, string behind) => OnUi(() => _window._participantTracker.GapBetween(ahead, behind));

        public IReadOnlyList<CoachLine> RecentLines
        {
            // The log of the session being driven only: after it ended there is no live log
            get { lock (_lines) return _linesSession == SessionId ? _lines.ToList() : new List<CoachLine>(); }
        }

        /// <summary>A line as the coaching engine sends it; a new session starts a new log.</summary>
        public void Record(string coach, string text)
        {
            lock (_lines)
            {
                int session = SessionId;
                if (session != _linesSession)
                {
                    _lines.Clear();
                    _linesSession = session;
                }
                _lines.Add(new CoachLine(DateTime.Now, coach, text));
                if (_lines.Count > MaxLines) _lines.RemoveAt(0);
            }
        }

        private T? OnUi<T>(Func<T> read)
        {
            var dispatcher = _window.Dispatcher;
            if (dispatcher.CheckAccess()) return read();
            try
            {
                return dispatcher.Invoke(read, DispatcherPriority.Send, CancellationToken.None, UiWait);
            }
            catch (TimeoutException)
            {
                return default;   // the UI is busy: the tool says it has no live data rather than wait
            }
        }
    }
}
