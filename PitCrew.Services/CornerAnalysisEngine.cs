using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Analyzes corner data and generates coaching feedback
/// </summary>
public class CornerAnalysisEngine
{
    private readonly LocalTelemetryStore _store;
    private readonly ResponseManager _responseManager;
    
    // Analysis state
    private List<CornerAnalysis> _currentAnalysis = new();
    private List<int> _focusCorners = new();  // Top 3 corners needing work
    private Dictionary<int, float> _baselineTimes = new();
    private bool _analysisReady;
    
    public event EventHandler<string>? OnAnalysisMessage;
    public event EventHandler<List<CornerAnalysis>>? OnAnalysisComplete;

    public bool AnalysisReady => _analysisReady;
    public List<int> FocusCorners => _focusCorners;
    public List<CornerAnalysis> CurrentAnalysis => _currentAnalysis;

    public CornerAnalysisEngine(LocalTelemetryStore store, ResponseManager responseManager)
    {
        _store = store;
        _responseManager = responseManager;
    }

    /// <summary>
    /// Analyze corner data after learning laps complete
    /// </summary>
    public void AnalyzeCorners(TrackLayout track, string playerName)
    {
        _currentAnalysis.Clear();
        _focusCorners.Clear();
        _baselineTimes.Clear();
        
        foreach (var corner in track.Corners)
        {
            var passes = _store.GetCornerPasses(corner.CornerNumber, 3);
            if (passes.Count == 0) continue;
            
            var analysis = new CornerAnalysis
            {
                CornerNumber = corner.CornerNumber,
                AverageTime = passes.Average(p => p.CornerTime),
                BestTime = passes.Min(p => p.CornerTime),
                WorstTime = passes.Max(p => p.CornerTime),
                TimeVariance = CalculateVariance(passes.Select(p => p.CornerTime)),
                AverageBrakePoint = passes.Average(p => p.BrakePointDistance),
                BrakePointVariance = CalculateVariance(passes.Select(p => p.BrakePointDistance)),
                ScreenshotIds = passes.Where(p => p.ScreenshotBrakeId != null)
                                     .Select(p => p.ScreenshotBrakeId!)
                                     .ToList()
            };
            
            // Find optimal brake point from fastest pass
            var fastestPass = passes.OrderBy(p => p.CornerTime).First();
            analysis.OptimalBrakePoint = fastestPass.BrakePointDistance;
            analysis.BrakePointDelta = analysis.AverageBrakePoint - analysis.OptimalBrakePoint;
            analysis.TimeLostVsBest = analysis.AverageTime - analysis.BestTime;

            // Best lap reference data (speed + gear)
            analysis.BestLapEntrySpeed = fastestPass.EntrySpeed;
            analysis.BestLapMinSpeed = fastestPass.MinSpeed;
            analysis.BestLapExitSpeed = fastestPass.ExitSpeed;
            analysis.BestLapApexGear = fastestPass.ApexGear;

            // Determine primary issue and suggestion
            AnalyzeIssue(analysis, passes);

            // Supplementary gear analysis
            AnalyzeGear(analysis, passes);

            // Exit speed trend
            AnalyzeExitSpeedTrend(analysis, passes);
            
            _currentAnalysis.Add(analysis);
            _baselineTimes[corner.CornerNumber] = analysis.AverageTime;
        }
        
        // Identify top 3 corners with most time loss
        _focusCorners = _currentAnalysis
            .OrderByDescending(a => a.TimeLostVsBest)
            .Take(3)
            .Select(a => a.CornerNumber)
            .ToList();
        
        _analysisReady = true;
        
        // Generate coaching message
        GenerateInitialFeedback(playerName);
        
        OnAnalysisComplete?.Invoke(this, _currentAnalysis);
    }

    /// <summary>
    /// Analyze the issue for a corner and generate suggestion.
    /// Priority: braking consistency → braking point → trail braking → throttle → speed variance → coasting.
    /// Thresholds tuned from motorsport telemetry analysis research.
    /// </summary>
    private void AnalyzeIssue(CornerAnalysis analysis, List<CornerPassData> passes)
    {
        // === 1. Brake point consistency (StdDev thresholds from research) ===
        if (analysis.BrakePointVariance > 20f) // >20m = very inconsistent (beginner)
        {
            analysis.PrimaryIssue = "Very inconsistent braking";
            analysis.Suggestion = L.Get("corner.suggestion.brake_consistency_very");
            return;
        }
        if (analysis.BrakePointVariance > 10f) // >10m = inconsistent (intermediate)
        {
            analysis.PrimaryIssue = "Inconsistent braking";
            analysis.Suggestion = L.Get("corner.suggestion.brake_consistency");
            return;
        }

        // === 2. Braking too early (with estimated time cost) ===
        if (analysis.BrakePointDelta < -20f) // >20m early = significant
        {
            float estTimeLoss = Math.Abs(analysis.BrakePointDelta) * 0.015f; // ~0.015s per meter at typical speeds
            analysis.PrimaryIssue = "Braking too early";
            analysis.Suggestion = L.Get("corner.suggestion.braking_early_major",
                $"{Math.Abs(analysis.BrakePointDelta):F0}", $"{estTimeLoss:F2}");
            return;
        }
        if (analysis.BrakePointDelta < -10f)
        {
            analysis.PrimaryIssue = "Braking too early";
            analysis.Suggestion = L.Get("corner.suggestion.braking_early_minor",
                $"{Math.Abs(analysis.BrakePointDelta):F0}");
            return;
        }

        // === 3. Trail braking ===
        var trailBrakingUsage = passes.Count(p => p.TrailBraking) / (float)passes.Count;
        if (trailBrakingUsage < 0.2f) // Less than 20% of passes had trail braking
        {
            analysis.PrimaryIssue = "No trail braking";
            analysis.Suggestion = L.Get("corner.suggestion.no_trail_braking");
            return;
        }
        if (trailBrakingUsage < 0.5f) // Less than 50% = minimal
        {
            analysis.PrimaryIssue = "Minimal trail braking";
            analysis.Suggestion = L.Get("corner.suggestion.minimal_trail_braking");
            return;
        }

        // === 4. Throttle application timing ===
        var avgThrottleOnApex = passes.Average(p => p.ThrottleOnApex);
        if (avgThrottleOnApex < 0.10f)
        {
            analysis.PrimaryIssue = "Very late throttle application";
            analysis.Suggestion = L.Get("corner.suggestion.very_late_throttle");
            return;
        }
        if (avgThrottleOnApex < 0.25f)
        {
            analysis.PrimaryIssue = "Late throttle application";
            analysis.Suggestion = L.Get("corner.suggestion.late_throttle");
            return;
        }

        // === 5. Minimum speed variance ===
        var speedVariance = CalculateVariance(passes.Select(p => p.MinSpeed));
        if (speedVariance > 8f) // >8 km/h StdDev = very inconsistent
        {
            analysis.PrimaryIssue = "Very inconsistent corner speed";
            analysis.Suggestion = L.Get("corner.suggestion.speed_very_inconsistent");
            return;
        }
        if (speedVariance > 4f)
        {
            analysis.PrimaryIssue = "Inconsistent corner speed";
            analysis.Suggestion = L.Get("corner.suggestion.speed_inconsistent");
            return;
        }

        // === 6. Check for over-braking (very low min speed vs entry speed) ===
        var avgEntrySpeed = passes.Average(p => p.EntrySpeed);
        var avgMinSpeed = passes.Average(p => p.MinSpeed);
        if (avgEntrySpeed > 0 && avgMinSpeed / avgEntrySpeed < 0.35f && avgMinSpeed * 3.6f < 60)
        {
            analysis.PrimaryIssue = "Over-braking";
            analysis.Suggestion = L.Get("corner.suggestion.over_braking");
            return;
        }

        // === Default: corner technique is good ===
        analysis.PrimaryIssue = "Good technique";
        analysis.Suggestion = L.Get("corner.suggestion.good_technique");
    }

    /// <summary>
    /// Generate initial coaching feedback after analysis
    /// </summary>
    private void GenerateInitialFeedback(string playerName)
    {
        if (_focusCorners.Count == 0) return;
        
        var messages = new List<string>();
        
        // Opening message
        var name = string.IsNullOrEmpty(playerName) ? "driver" : playerName;
        messages.Add(L.Get("corner.coaching.analyzed_laps", name));

        // Focus corners
        var cornerList = string.Join(", ", _focusCorners.Take(2).Select(c => L.Get("corner.coaching.corner_label", c)));
        var lastCorner = _focusCorners.Count > 2 ? L.Get("corner.coaching.and_corner", _focusCorners[2]) : "";
        messages.Add(L.Get("corner.coaching.focus_corners", cornerList + lastCorner));

        // Specific advice for first focus corner
        var firstAnalysis = _currentAnalysis.FirstOrDefault(a => a.CornerNumber == _focusCorners[0]);
        if (firstAnalysis != null)
        {
            messages.Add(L.Get("corner.coaching.in_corner", firstAnalysis.CornerNumber, firstAnalysis.Suggestion));
        }
        
        foreach (var msg in messages)
        {
            OnAnalysisMessage?.Invoke(this, msg);
        }
    }

    /// <summary>
    /// Supplementary gear analysis: compare current gear usage to the fastest pass.
    /// Only flags mismatch if 2+ consecutive passes use the wrong gear.
    /// </summary>
    private void AnalyzeGear(CornerAnalysis analysis, List<CornerPassData> passes)
    {
        if (analysis.BestLapApexGear <= 0 || passes.Count < 2) return;

        // Find mode apex gear (most common) from recent passes, ignoring 0 (unknown/neutral)
        var validGears = passes.Where(p => p.ApexGear > 0).Select(p => p.ApexGear).ToList();
        if (validGears.Count < 2) return;

        int modeGear = validGears.GroupBy(g => g).OrderByDescending(g => g.Count()).First().Key;
        int bestGear = analysis.BestLapApexGear;

        if (modeGear == bestGear) return;

        // Check that at least the last 2 passes used the wrong gear (not a one-off)
        var recentGears = passes.Take(2).Where(p => p.ApexGear > 0).Select(p => p.ApexGear).ToList();
        if (recentGears.Count < 2 || recentGears.Any(g => g == bestGear)) return;

        analysis.GearMismatch = true;
        if (modeGear > bestGear)
        {
            analysis.GearAdvice = "Wrong gear (too high)";
        }
        else
        {
            analysis.GearAdvice = "Wrong gear (too low)";
        }
    }

    /// <summary>
    /// Calculate exit speed trend over recent passes using simple linear regression.
    /// Also computes delta vs best exit speed.
    /// </summary>
    private void AnalyzeExitSpeedTrend(CornerAnalysis analysis, List<CornerPassData> passes)
    {
        if (passes.Count < 3) return;

        // Take up to 8 most recent passes (already ordered by recency)
        var recent = passes.Take(8).Reverse().ToList(); // oldest first for regression

        // Exit speed delta vs best pass
        float avgExitSpeed = recent.Average(p => p.ExitSpeed);
        analysis.ExitSpeedDeltaVsBest = (avgExitSpeed - analysis.BestLapExitSpeed) * 3.6f; // convert to km/h

        // Linear regression: y = exit speed, x = sequential index
        if (recent.Count >= 3)
        {
            float n = recent.Count;
            float sumX = 0, sumY = 0, sumXY = 0, sumX2 = 0;
            for (int i = 0; i < recent.Count; i++)
            {
                float x = i;
                float y = recent[i].ExitSpeed * 3.6f; // km/h
                sumX += x;
                sumY += y;
                sumXY += x * y;
                sumX2 += x * x;
            }
            float slope = (n * sumXY - sumX * sumY) / (n * sumX2 - sumX * sumX);
            analysis.ExitSpeedTrend = slope; // km/h per lap, positive = improving
        }
    }

    private float CalculateVariance(IEnumerable<float> values)
    {
        var list = values.ToList();
        if (list.Count < 2) return 0;
        var avg = list.Average();
        return (float)Math.Sqrt(list.Sum(v => Math.Pow(v - avg, 2)) / list.Count);
    }
}
