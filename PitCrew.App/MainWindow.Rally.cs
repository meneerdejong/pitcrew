using System;
using System.Globalization;
using System.Windows.Media;

using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Rally;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Rally-modus. De RallyStageTracker (Core) houdt de proef bij; hier: de frames uit de telemetrie
/// (DiRT Rally 2.0 en Richard Burns Rally timen zelf, BeamNG niet), je beste eerdere run op de proef
/// als referentie, de HUD, Jack, en de uitslag bewaren.
/// </summary>
public partial class MainWindow
{
    private RallyStageTracker? _rallyTracker;
    private int _rallySessionId;
    private DateTime _rallyLastTick;
    private string _rallyGame = "", _rallyTrack = "", _rallyCar = "";
    private DateTime _rallyStageStartedUtc;
    private string _rallyFlash = "";
    private DateTime _rallyFlashUntil;
    private Brush? _rallyFlashBrush;
    // DiRT Rally 2.0 geeft geen schade door: dan niet "auto in orde" beweren.
    private bool _rallyShowsCondition = true;

    private static readonly Brush RallyFaster = new SolidColorBrush(Color.FromRgb(0x4E, 0xCD, 0xC4));
    private static readonly Brush RallySlower = new SolidColorBrush(Color.FromRgb(0xE6, 0x39, 0x46));
    private static readonly Brush RallyWarn = new SolidColorBrush(Color.FromRgb(0xFF, 0x8C, 0x42));
    private static readonly Brush RallyNeutral = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));

    private void UpdateRally(TelemetryData t, bool active)
    {
        if (_rallyTracker != null && (!active || _currentSessionId != _rallySessionId))
            EndRallySession();
        if (!active || _currentSessionId <= 0 || t.GameState != GameState.IngamePlaying
            || t.ViewingOtherCar || !_liveFilter.Live || _liveFilter.Teleport)
        {
            _rallyLastTick = default;
            return;
        }
        // A single repeated UDP/shared-memory sample is not a pause: the next fresh timestamp spans it.
        if (!_liveFilter.Fresh) return;
        if (_rallyTracker == null) StartRallySession(t);

        float dt = _rallyLastTick == default ? 0f : (float)(t.Timestamp - _rallyLastTick).TotalSeconds;
        _rallyLastTick = t.Timestamp;
        _rallyTrack = string.IsNullOrEmpty(t.TrackVariation) ? t.TrackName : $"{t.TrackName} {t.TrackVariation}";
        _rallyCar = t.CarName;

        bool gameTimed = _memoryReader is IRallyStageSource { TimesStages: true };
        _rallyShowsCondition = _memoryReader is not IRallyStageSource { ReportsDamage: false };
        var damage = (_memoryReader as IVehicleStateSource)?.Damage;
        var (condition, area) = RallyStageTracker.ConditionOf(t, damage);
        var frame = new RallyFrame(
            dt,
            t.SpeedKph,
            gameTimed ? t.CurrentLapTime : float.NaN,
            gameTimed ? t.LapDistance : float.NaN,
            gameTimed && t.TrackLength > 0 ? t.TrackLength : float.NaN,
            gameTimed && t.LapsCompleted >= 1,
            gameTimed && t.LastLapTime > 0 ? t.LastLapTime : float.NaN,
            t.LastCollisionMagnitude,
            condition,
            area,
            (_memoryReader as IRallyCodriverSource)?.Recoveries ?? 0);
        _rallyTracker!.Update(frame);
        UpdateRallyPanel();
    }

    /// <summary>De laatste notitie van de navigator (BeamNG-rallymissie), anders leeg.</summary>
    private string Pacenote() => (_memoryReader as IRallyCodriverSource)?.LastPacenote ?? "";

    private void StartRallySession(TelemetryData t)
    {
        _rallyTracker = new RallyStageTracker
        {
            CollisionThreshold = _currentGameType == "BNG" ? 300f : 500f,
        };
        _rallyTracker.Event += OnRallyEvent;
        _rallySessionId = _currentSessionId;
        _rallyGame = _memoryReader.GameName;
        _rallyLastTick = default;
        ResetRallyPanel();
        LogAction("RallySessionStart", $"{_rallyGame} / {t.TrackName}");
    }

    private void EndRallySession()
    {
        if (_rallyTracker == null) return;
        _rallyTracker.Event -= OnRallyEvent;
        _rallyTracker = null;
        LogAction("RallySessionEnd", _rallyTrack);
    }

    private void OnRallyEvent(object? sender, RallyEvent e)
    {
        var tr = _rallyTracker;
        if (tr == null) return;
        var culture = CultureInfo.CurrentCulture;
        switch (e.Kind)
        {
            case RallyEventKind.StageStarted:
                _rallyStageStartedUtc = DateTime.UtcNow;
                RallyReference? reference = null;
                try
                {
                    var best = _localStore.GetBestRallyStage(_rallyGame, _rallyTrack);
                    if (best != null)
                        reference = new RallyReference(best.Splits, (float)best.StageTime, (float)best.StageLength);
                }
                catch (Exception ex)
                {
                    LogAction("RallyReferenceError", ex.Message);
                }
                tr.Reference = reference;
                LogAction("RallyStageStart", $"{_rallyTrack} referentie={(reference == null ? "geen" : reference.FinishTime.ToString("F2", CultureInfo.InvariantCulture))}" +
                                             (_memoryReader is RbrUdpReader rbr ? $" dempers={rbr.DamperReading}" : ""));
                break;

            case RallyEventKind.Split:
                if (!float.IsNaN(e.Delta))
                    FlashRally(L.Get("ui.rally.split", e.Value.ToString("0", culture), FormatDelta(e.Delta)),
                        e.Delta <= 0 ? RallyFaster : RallySlower);
                break;

            case RallyEventKind.StageFinished:
                FinishRallyStage(tr);
                break;

            case RallyEventKind.StageAbandoned:
                LogAction("RallyStageAbandoned", $"{e.Value:F0} m");
                break;

            case RallyEventKind.BackOnTheRoad:
                LogAction("RallyOff", $"{e.Value:F1} s stil, {tr.Distance:F0} m, notitie '{Pacenote()}'");
                break;

            case RallyEventKind.Recovered:
                LogAction("RallyRecovered", $"{e.Value:F0}e keer, {tr.Distance:F0} m, notitie '{Pacenote()}'");
                break;

            case RallyEventKind.Hit:
                FlashRally(L.Get("ui.rally.hit", e.Value.ToString("0", culture)), RallyWarn);
                break;

            case RallyEventKind.ConditionWorse:
                FlashRally(ConditionLabel(tr.Condition, tr.ConditionArea), tr.Condition == CarCondition.Critical ? RallySlower : RallyWarn);
                LogAction("RallyCondition", $"{tr.Condition} {tr.ConditionArea}");
                break;
        }
        try
        {
            _coachingEngine.OnRallyEvent(e, tr, Pacenote());
        }
        catch (Exception ex)
        {
            LogAction("RallyCoachError", ex.Message);
        }
    }

    private void FinishRallyStage(RallyStageTracker tr)
    {
        var s = tr.Stats;
        var culture = CultureInfo.CurrentCulture;
        LogAction("RallyStageFinished", $"{_rallyTrack} tijd={s.Time:F2} afstand={s.Distance:F0} klappen={s.Hits} " +
                                        $"staat={s.WorstCondition} verschil={s.DeltaToBest:F2} game={s.GameTimed} compleet={s.Complete} " +
                                        $"uitstapjes={s.Offs} slechtste km={s.WorstSectorKm} ({s.WorstSectorLoss:F1} s)" +
                                        (_memoryReader is RbrUdpReader rbr ? $" dempers={rbr.DamperReading}" : ""));
        try
        {
            _localStore.SaveRallyStage(new RallyStageRecord
            {
                SessionId = _currentSessionId,
                GameName = _rallyGame,
                TrackName = _rallyTrack,
                CarName = _rallyCar,
                StageTime = s.Time,
                Distance = s.Distance,
                StageLength = float.IsNaN(s.Length) ? double.NaN : s.Length,
                AverageSpeedKmh = s.AverageSpeedKmh,
                TopSpeedKmh = s.TopSpeedKmh,
                Hits = s.Hits,
                WorstCondition = (int)s.WorstCondition,
                GameTimed = s.GameTimed,
                // Halverwege erbij gekomen: de eerste tussentijden ontbreken (NaN, en dat kan JSON niet),
                // dus geen tussentijden; de eindtijd klopt wel.
                Splits = s.Complete ? s.Splits : Array.Empty<float>(),
                StartedAtUtc = _rallyStageStartedUtc == default ? DateTime.UtcNow : _rallyStageStartedUtc,
            });
        }
        catch (Exception ex)
        {
            LogAction("RallyStageSaveError", ex.Message);
        }
        _ = UploadModeRunsAsync();

        string summary = L.Get("ui.rally.stage_done", FormatStageTime(s.Time),
            (s.Distance / 1000f).ToString("0.0", culture), s.AverageSpeedKmh.ToString("0", culture), s.Hits);
        if (!float.IsNaN(s.DeltaToBest))
            summary += " " + (s.DeltaToBest < 0
                ? L.Get("ui.rally.new_best", FormatDelta(s.DeltaToBest))
                : L.Get("ui.rally.to_best", FormatDelta(s.DeltaToBest)));
        ShowChat(summary);
    }

    private void FlashRally(string text, Brush brush)
    {
        _rallyFlash = text;
        _rallyFlashBrush = brush;
        _rallyFlashUntil = DateTime.Now.AddSeconds(3);
    }

    // ─── HUD ──────────────────────────────────────────────────────────────

    private void ResetRallyPanel()
    {
        _rallyFlash = "";
        RallyTimeText.Text = FormatStageTime(0);
        RallyTimeText.Foreground = RallyNeutral;
        RallyProgressFill.Width = 0;
        RallyDistanceText.Text = "";
        RallyDeltaText.Text = "";
        RallySplitText.Text = "";
        RallyConditionText.Text = "";
        MiniRallyTimeText.Text = FormatStageTime(0);
        MiniRallyTimeText.Foreground = RallyNeutral;
        MiniRallyDeltaText.Text = "";
        MiniRallyProgressFill.Width = 0;
        MiniRallyDistanceText.Text = "";
        MiniRallyConditionText.Text = "";
    }

    private void UpdateRallyPanel()
    {
        var tr = _rallyTracker;
        if (tr == null) return;
        var culture = CultureInfo.CurrentCulture;

        // Tijd: wit tijdens de proef, grijs ervoor, na de finish de eindtijd in de kleur van het verschil.
        RallyTimeText.Text = FormatStageTime(tr.Time);
        RallyTimeText.Foreground = tr.Phase switch
        {
            RallyStageTracker.State.Running => Brushes.White,
            RallyStageTracker.State.Finished => float.IsNaN(tr.Stats.DeltaToBest) ? Brushes.White
                : tr.Stats.DeltaToBest <= 0 ? RallyFaster : RallySlower,
            _ => RallyNeutral,
        };

        float progress = tr.Progress;
        RallyProgressFill.Width = float.IsNaN(progress) ? 0 : 130 * progress;
        MiniRallyProgressFill.Width = float.IsNaN(progress) ? 0 : MiniBlockWidth * progress;
        string km(float m) => (m / 1000f).ToString("0.0", culture);
        RallyDistanceText.Text = tr.Phase == RallyStageTracker.State.Waiting && tr.Distance <= 0 ? L.Get("ui.rally.waiting")
            : float.IsNaN(tr.Length) ? L.Get("ui.rally.distance", km(tr.Distance))
            : L.Get("ui.rally.distance_of", km(tr.Distance), km(tr.Length));

        float delta = tr.Phase == RallyStageTracker.State.Finished ? tr.Stats.DeltaToBest : tr.LiveDelta;
        RallyDeltaText.Text = float.IsNaN(delta) ? "" : FormatDelta(delta);
        RallyDeltaText.Foreground = delta <= 0 ? RallyFaster : RallySlower;
        RallySplitText.Text = tr.Splits.Count > 0 && !float.IsNaN(tr.LastSplitDelta)
            ? L.Get("ui.rally.split_short", tr.Splits.Count, FormatDelta(tr.LastSplitDelta)) : "";

        bool flash = DateTime.Now < _rallyFlashUntil;
        RallyConditionText.Text = flash ? _rallyFlash : _rallyShowsCondition ? ConditionLabel(tr.Condition, tr.ConditionArea) : "";
        RallyConditionText.Foreground = flash && _rallyFlashBrush != null ? _rallyFlashBrush
            : tr.Condition switch { CarCondition.Critical => RallySlower, CarCondition.Damaged => RallyWarn, _ => RallyFaster };

        MiniRallyTimeText.Text = RallyTimeText.Text;
        MiniRallyTimeText.Foreground = RallyTimeText.Foreground;
        MiniRallyDeltaText.Text = RallyDeltaText.Text;
        MiniRallyDeltaText.Foreground = RallyDeltaText.Foreground;
        MiniRallyDistanceText.Text = RallyDistanceText.Text;
        MiniRallyConditionText.Text = RallyConditionText.Text;
        MiniRallyConditionText.Foreground = RallyConditionText.Foreground;
    }

    private static string ConditionLabel(CarCondition condition, ConditionArea area) => condition == CarCondition.Good
        ? L.Get("ui.rally.condition_ok")
        : L.Get(condition == CarCondition.Critical ? "ui.rally.condition_critical" : "ui.rally.condition_damaged",
            L.Get("ui.rally.area_" + area.ToString().ToLowerInvariant()));

    /// <summary>1:23.4 (of 12:03.4).</summary>
    private static string FormatStageTime(float seconds)
    {
        if (float.IsNaN(seconds) || seconds < 0) seconds = 0;
        int minutes = (int)(seconds / 60);
        float rest = seconds - minutes * 60;
        return $"{minutes}:{rest.ToString("00.0", CultureInfo.InvariantCulture)}";
    }

    private static string FormatDelta(float seconds) =>
        (seconds >= 0 ? "+" : "−") + MathF.Abs(seconds).ToString("0.00", CultureInfo.InvariantCulture);
}
