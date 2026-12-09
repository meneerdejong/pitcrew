using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// The coaches' reports on a session from the local database, for when the server has none: not logged in, or a session
/// not uploaded (yet). Written in March, never wired in until 17 October 2026; the dashboard's coach tabs said "log in for
/// advice" instead.
///
/// <list type="number">
/// <item>PostSessionAnalyzer measures the session from the local telemetry;</item>
/// <item>CoachReportFormatter writes it up per coach (Jack, Carlo, Fred and Ed, Max), in the app's language, with the
///   coach's knowledge (knowledge_base/analyzed, shipped with the app);</item>
/// <item>with an AI provider set (Settings > AI), the coach puts that into his own words; without one the write-up is the
///   report.</item>
/// </list>
/// A report is made once per session, coach and language and kept for the run of the app (an AI call costs money).
///
/// Also local: the driver ratings (safety and XP) of a session, once per session (<see cref="RecordSessionRatings"/>),
/// the fallback the dashboard shows when the server's ratings cannot be had; and Carlo's setup advice with the
/// community's setup for the track and car (<see cref="SetupAdviceAsync"/>). The server's own analysis comes first
/// wherever there is one (MainWindow).
/// </summary>
public class OfflineCoachingService
{
    private readonly PostSessionAnalyzer _analyzer;
    private readonly CoachReportFormatter _formatter;
    private readonly KnowledgeBase _knowledgeBase;
    private readonly AiChatService _aiChat;
    private readonly LocalRatingCalculator _ratingCalculator;
    private readonly LocalBenchmarkEngine _benchmarkEngine;
    private readonly LocalSetupAdvisor _setupAdvisor = new();

    // per session and language: the analysis holds texts in the language it was made in (wheel labels, tyre diagnoses)
    private readonly Dictionary<(long Session, string Lang), SessionAnalysis> _analyses = new();
    private readonly Dictionary<(long Session, string Persona, string Lang), CoachingResult> _reports = new();
    private readonly object _lock = new();

    public OfflineCoachingService(
        LocalTelemetryStore store,
        AiChatService aiChat,
        string? knowledgeBaseDir = null,
        PitCrewApiClient? apiClient = null)
    {
        _aiChat = aiChat;
        _knowledgeBase = new KnowledgeBase();
        _knowledgeBase.Initialize(knowledgeBaseDir ?? AppDomain.CurrentDomain.BaseDirectory);
        _knowledgeBase.LoadAll();

        // Never follow the UI writer into a later profile while an analysis/rating task is queued.
        _store = LocalTelemetryStore.OpenForReading(store.GetDatabasePath());
        _analyzer = new PostSessionAnalyzer(_store);
        _formatter = new CoachReportFormatter(_knowledgeBase);
        _ratingCalculator = new LocalRatingCalculator(_store);
        _benchmarkEngine = new LocalBenchmarkEngine(_store, apiClient);
    }

    /// <summary>
    /// The AI coaches' tools (CoachTools): with them and a provider set, a coach's report looks things up in the session
    /// instead of only rewording the write-up. Null: the write-up alone goes to the AI, as before.
    /// </summary>
    public Ai.CoachTools? Tools { get; set; }

    /// <summary>
    /// Jack's plan for the next session from a debrief (plan_next_session), for the app to save (on its UI thread, where the
    /// database writer lives): Jack opens the next session here with its first point.
    /// </summary>
    public Action<IReadOnlyList<Ai.FocusPoint>>? FocusPlanned { get; set; }

    /// <summary>Every AI reply a report got (session, coach, reply), for tools/ai-eval: the tool calls, the guard, the plan.</summary>
    public Action<long, string, Ai.AiToolReply>? ToolReplied { get; set; }

    /// <summary>The API client (for the community benchmarks), after a login or logout.</summary>
    public void SetApiClient(PitCrewApiClient? client) => _benchmarkEngine.SetApiClient(client);

    /// <summary>Knowledge topics loaded (0: the knowledge files were not found next to the app).</summary>
    public int KnowledgeTopics => _knowledgeBase.LoadedCount;

    /// <summary>The measured session, once per session (it reads the whole session's telemetry).</summary>
    private async Task<SessionAnalysis> AnalysisAsync(long sessionId)
    {
        var key = (sessionId, LocalizationService.Instance.CurrentLanguage);
        lock (_lock)
            if (_analyses.TryGetValue(key, out var cached)) return cached;
        var analysis = await Task.Run(() => _analyzer.AnalyzeSession(sessionId));
        lock (_lock) _analyses[key] = analysis;
        return analysis;
    }

    /// <summary>
    /// A coach's report on a session ("Jack", "Carlo", "Fred"). With <paramref name="useAi"/> and a provider
    /// set, in the coach's own words; else the written-up data.
    /// </summary>
    public async Task<CoachingResult> ReportAsync(long sessionId, string persona, bool useAi = true)
    {
        string lang = LocalizationService.Instance.CurrentLanguage;
        bool ai = useAi && _aiChat.IsConfigured;
        lock (_lock)
            if (_reports.TryGetValue((sessionId, persona, lang), out var cached) && (cached.Source != "local_data_only" || !ai))
                return cached;

        CoachingResult result;
        try
        {
            var analysis = await AnalysisAsync(sessionId);
            if (!analysis.HasData)
                return new CoachingResult { Persona = persona, Source = "none", Text = L.Get("coaching.no_telemetry_data") };

            var report = _formatter.FormatForPersona(persona, analysis);
            if (ai && Tools?.For(persona, (int)sessionId) is { Count: > 0 } tools)
            {
                // The coach starts from PitCrew's own write-up and looks deeper where it helps (laps compared, corners,
                // tyres, earlier sessions), on this session (Docs/PLAN-AI-COACHING.md, step 2)
                // Jack ends his debrief with a plan for next time (plan_next_session)
                string question = L.Get("coaching.analyze_session_prompt", report.Summary);
                if (tools.Any(t => t.Name == "plan_next_session")) question += "\n\n" + Ai.CoachTools.PlanInstruction;
                var reply = await _aiChat.ChatWithToolsAsync(persona, question, tools);
                ToolReplied?.Invoke(sessionId, persona, reply);
                result = new CoachingResult
                {
                    Persona = persona, Source = $"local+{_aiChat.Provider}+tools", Text = reply.Text, RawData = report.Summary,
                };
                // Nothing left after the number guard: PitCrew's own write-up, which holds only measured numbers
                if (reply.Failed && reply.Unbacked.Count > 0)
                    return new CoachingResult { Persona = persona, Source = "local_data_only", Text = report.Summary, RawData = report.Summary };
                // A provider that failed (no credit, offline) may work on the next try: not kept
                if (reply.Failed) return result;
                if (Ai.CoachTools.PlannedFocus(reply.Calls) is { Count: > 0 } plan) FocusPlanned?.Invoke(plan);
            }
            else if (ai)
            {
                // The data is in the message. The track guide is Jack's knowledge (owner, 17 Oct 2026): only he gets it.
                string text = await _aiChat.ChatAsync(persona, L.Get("coaching.analyze_session_prompt", report.Summary),
                    raceContext: persona.Equals("jack", StringComparison.OrdinalIgnoreCase)
                        ? PitCrewSharp.Core.Coaching.TrackGuides.ContextFor(analysis.Track)
                        : null);
                result = new CoachingResult { Persona = persona, Source = $"local+{_aiChat.Provider}", Text = text, RawData = report.Summary };
            }
            else
            {
                result = new CoachingResult { Persona = persona, Source = "local_data_only", Text = report.Summary, RawData = report.Summary };
            }
        }
        catch (Exception ex)
        {
            return new CoachingResult { Persona = persona, Source = "error", Text = L.Get("coaching.analysis_error", ex.Message) };
        }
        lock (_lock) _reports[(sessionId, persona, lang)] = result;
        return result;
    }

    /// <summary>Where the reports come from now, for a line under them.</summary>
    public string AnalysisMode => _aiChat.IsConfigured
        ? L.Get("coaching.mode_local", _aiChat.Provider)
        : L.Get("coaching.mode_data_only");

    /// <summary>
    /// The session in the local driver ratings (safety rating and XP), once: a session already in the rating history is
    /// left alone, so calling this again (a restart, the same session ended twice) does not count it twice. False when
    /// it was counted before or has no data. Reads the session's telemetry: call it off the UI thread.
    /// </summary>
    public bool RecordSessionRatings(long sessionId)
    {
        // One at a time: the session that ends while the catch-up below runs must not be counted by both
        lock (_ratingsLock) return RecordSessionRatings(sessionId, _ratingCalculator.GetRatingHistory().Select(h => h.SessionId).ToHashSet());
    }

    private readonly object _ratingsLock = new();
    private readonly LocalTelemetryStore _store;

    private bool RecordSessionRatings(long sessionId, HashSet<long> counted)
    {
        try
        {
            if (counted.Contains(sessionId)) return false;
            var analysis = _analyzer.AnalyzeSession(sessionId);
            lock (_lock) _analyses[(sessionId, LocalizationService.Instance.CurrentLanguage)] = analysis;
            if (!analysis.HasData || analysis.ValidLaps.Count == 0) return false;
            float sr = _ratingCalculator.CalculateSessionSafetyRating(analysis);
            var (xp, _) = _ratingCalculator.CalculateSessionXp(analysis);
            _ratingCalculator.UpdateDriverRatings(sessionId, analysis, sr, xp);
            counted.Add(sessionId);
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[OfflineCoaching] ratings of session {sessionId}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// The sessions driven before the local ratings were kept (they were never written until 17 October 2026), in the order
    /// driven (the safety rating is a moving average), after <paramref name="afterSessionId"/>, the session being recorded
    /// left out. Returns how many were counted and the last session looked at, to start after it next time (a session
    /// with nothing to count, BeamNG free roam say, is then not measured again every start). Reads with its own
    /// connections: for a background thread.
    /// </summary>
    public (int Counted, long LastChecked) CatchUpRatings(long afterSessionId, long currentSessionId, CancellationToken ct)
    {
        var ids = new List<long>();
        using (var conn = _store.CreateReadConnection())
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id FROM sessions WHERE id > $after ORDER BY id";
            cmd.Parameters.AddWithValue("$after", afterSessionId);
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetInt64(0));
        }
        int counted = 0;
        long last = afterSessionId;
        foreach (var id in ids)
        {
            if (ct.IsCancellationRequested || id == currentSessionId) break;   // the one being driven: not yet, nor after it
            lock (_ratingsLock)
                if (RecordSessionRatings(id, _ratingCalculator.GetRatingHistory().Select(h => h.SessionId).ToHashSet())) counted++;
            last = id;
            // Analyses drop from the cache: hundreds of sessions are not kept in memory
            lock (_lock) foreach (var key in _analyses.Keys.Where(k => k.Session == id).ToList()) _analyses.Remove(key);
        }
        return (counted, last);
    }

    /// <summary>
    /// Carlo's setup advice for a session from the local data, measured against the community's setups for this track
    /// and car when the server has them (LocalBenchmarkEngine; without a connection the advice is the car's own).
    /// </summary>
    public async Task<SetupAdviceResult?> SetupAdviceAsync(long sessionId)
    {
        var analysis = await AnalysisAsync(sessionId);
        if (!analysis.HasData) return null;
        CommunitySetupBenchmark? community = null;
        try
        {
            if (!string.IsNullOrEmpty(analysis.Track) && !string.IsNullOrEmpty(analysis.Car))
                community = (await _benchmarkEngine.GetMergedBenchmarkAsync(analysis.Track, analysis.Car, analysis.GameName ?? "")).CommunitySetup;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[OfflineCoaching] benchmark: {ex.Message}");
        }
        return _setupAdvisor.Diagnose(analysis, community);
    }

    /// <summary>
    /// Carlo's drawing of the car for a session: its setup, what the car did with it, and what his advice would change
    /// (null when the session holds no data or nothing to draw).
    /// </summary>
    public async Task<CarSetupPicture?> CarPictureAsync(long sessionId)
    {
        var analysis = await AnalysisAsync(sessionId);
        if (!analysis.HasData) return null;
        var picture = CarSetupPicture.Build(analysis, await SetupAdviceAsync(sessionId));
        return picture.HasAnything ? picture : null;
    }
}

/// <summary>
/// Result of a coaching analysis for a single persona.
/// </summary>
public class CoachingResult
{
    /// <summary>Coach persona name.</summary>
    public string Persona { get; set; } = "";

    /// <summary>Source of the analysis: "local+{provider}", "local_data_only", "none", "error".</summary>
    public string Source { get; set; } = "";

    /// <summary>The coaching text (AI-generated or formatted data).</summary>
    public string Text { get; set; } = "";

    /// <summary>Raw formatted data (available when using AI, for fallback display).</summary>
    public string RawData { get; set; } = "";
}
