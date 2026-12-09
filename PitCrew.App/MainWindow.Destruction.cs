using System;
using System.Globalization;
using System.Windows.Media;

using PitCrewSharp.Core.Destruction;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Destructie-modus (monstertrucks in BeamNG). De DestructionScorer (Core) telt; hier zit de run
/// eromheen (net als bij drift: één run per sessie van de app), de HUD en Jack. De frames komen
/// uit de BeamNG-koppeling (PCB3); zonder die koppeling zegt het paneel dat het BeamNG nodig heeft.
/// </summary>
public partial class MainWindow
{
    private DestructionScorer? _destructionScorer;
    private DestructionRunRecord? _destructionRun;
    private string _trickText = "";
    private DateTime _trickUntil;
    private Brush? _trickBrush;
    private bool _destructionHasData;
    private bool _destructionOldModWarned;

    private static readonly Brush TrickBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xD9, 0x3D));
    private static readonly Brush TrickLostBrush = new SolidColorBrush(Color.FromRgb(0xE6, 0x39, 0x46));
    private static readonly Brush TrickSmashBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x8C, 0x42));
    private static readonly Brush TrickComboBrush = new SolidColorBrush(Color.FromRgb(0x4E, 0xCD, 0xC4));

    private void UpdateDestruction(TelemetryData t, bool active)
    {
        if (_destructionRun != null && (!active || _currentSessionId != _destructionRun.SessionId))
            FinishDestructionRun();
        if (!active || _currentSessionId <= 0 || t.GameState != GameState.IngamePlaying
            || t.ViewingOtherCar || !_liveFilter.Recordable) return;

        if (_destructionRun == null) StartDestructionRun(t);
        var frame = (_memoryReader as IVehicleStateSource)?.Stunt;
        _destructionHasData = frame != null;
        if (frame is { } f) _destructionScorer!.Update(f);
        WarnOldBeamNGMod();
        UpdateDestructionPanel();
    }

    /// <summary>
    /// A BeamNG mod older than PCB6 cannot tell the damage done to other cars: say so once, or the player drives over a row
    /// of cars and sees only their own damage count (2026-10-06). The app updates the mod itself once the game is closed.
    /// </summary>
    private void WarnOldBeamNGMod()
    {
        if (_destructionOldModWarned || _memoryReader is not BeamNGUdpReader bng) return;
        if (bng.ProtocolVersion is <= 0 or >= 6) return;
        _destructionOldModWarned = true;
        LogAction("DestructionOldMod", $"PCB{bng.ProtocolVersion}");
        ShowChat(L.Get("ui.destruction.old_mod"));
    }

    private void StartDestructionRun(TelemetryData t)
    {
        if (_destructionScorer == null)
        {
            _destructionScorer = new DestructionScorer();
            _destructionScorer.Event += OnStuntEvent;
        }
        _destructionScorer.Reset();
        _destructionRun = new DestructionRunRecord
        {
            SessionId = _currentSessionId,
            GameName = _memoryReader.GameName,
            TrackName = string.IsNullOrEmpty(t.TrackVariation) ? t.TrackName : $"{t.TrackName} {t.TrackVariation}",
            CarName = t.CarName,
            StartedAtUtc = DateTime.UtcNow,
        };
        ResetDestructionPanel();
        LogAction("DestructionRunStart", $"{_destructionRun.GameName} / {_destructionRun.TrackName} / {_destructionRun.CarName}");
    }

    private void OnStuntEvent(object? sender, StuntEvent e)
    {
        var culture = CultureInfo.CurrentCulture;
        string points = e.Points.ToString("N0", culture);
        switch (e.Kind)
        {
            case StuntEventKind.ComboBanked:
                ShowTrick(L.Get("ui.stunt.combo_banked", points), TrickComboBrush);
                break;
            case StuntEventKind.NewBestCombo:
                ShowTrick(L.Get("ui.stunt.new_best_combo", points), TrickComboBrush);
                break;
            case StuntEventKind.ComboLost:
                ShowTrick(L.Get("ui.stunt.combo_lost", points), TrickLostBrush);
                break;
            case StuntEventKind.CrashLanding:
                ShowTrick(L.Get("ui.stunt.crash_landing"), TrickLostBrush);
                break;
            case StuntEventKind.Rollover:
                ShowTrick(L.Get("ui.stunt.rollover", points), TrickSmashBrush);
                break;
            case StuntEventKind.PartLost:
                ShowTrick(L.Get("ui.stunt.part_lost", string.IsNullOrEmpty(e.Text) ? L.Get("ui.drift.part") : e.Text, points),
                    TrickSmashBrush);
                break;
            case StuntEventKind.Crush:
                ShowTrick(L.Get("ui.stunt.crush", points), TrickSmashBrush);
                break;
            case StuntEventKind.Wreck:
                ShowTrick(L.Get("ui.stunt.wreck", points), TrickLostBrush);
                break;
            default:
                ShowTrick($"{TrickName(e)}  +{points}", TrickBrush);
                break;
        }
        LogAction("Stunt" + e.Kind, $"punten={e.Points:F0} x{e.Multiplier:0.#} waarde={e.Value:0.##} {e.Text}");
        MiniStuntFx(e.Kind);
        try
        {
            _coachingEngine.OnStuntEvent(e);
        }
        catch (Exception ex)
        {
            LogAction("StuntCoachError", ex.Message);
        }
    }

    /// <summary>"BACKFLIP ×2", "WHEELIE 2,4 s", "BIG AIR 1,8 s" in de taal van de app.</summary>
    private static string TrickName(StuntEvent e)
    {
        var culture = CultureInfo.CurrentCulture;
        string name = L.Get("ui.stunt." + e.Kind.ToString().ToLowerInvariant());
        return e.Kind switch
        {
            StuntEventKind.Backflip or StuntEventKind.Frontflip or StuntEventKind.BarrelRoll or StuntEventKind.AirSpin
                => e.Value >= 2 ? $"{name} ×{e.Value:0}" : name,
            StuntEventKind.Jump or StuntEventKind.BigAir or StuntEventKind.Wheelie or StuntEventKind.NoseWheelie
                or StuntEventKind.TwoWheels => $"{name} {e.Value.ToString("0.0", culture)} s",
            _ => name,
        };
    }

    private void ShowTrick(string text, Brush brush)
    {
        _trickText = text;
        _trickBrush = brush;
        _trickUntil = DateTime.Now.AddSeconds(2.5);
    }

    // ─── HUD ──────────────────────────────────────────────────────────────

    private void ResetDestructionPanel()
    {
        _trickText = "";
        DestructionScoreText.Text = "0";
        StyleScoreText.Text = "0";
        ComboText.Text = "";
        TrickText.Text = "";
        DestructionMeterFill.Width = 0;
        DestructionMeterText.Text = "0%";
        ResetMiniDestruction();
    }

    private void UpdateDestructionPanel()
    {
        var s = _destructionScorer;
        if (s == null) return;
        var culture = CultureInfo.CurrentCulture;

        float meter = Math.Clamp(s.DestructionMeter, 0f, 1f);
        DestructionMeterFill.Width = 130 * meter;
        DestructionMeterText.Text = L.Get("ui.destruction.meter", (meter * 100f).ToString("0", culture));

        DestructionScoreText.Text = s.Stats.DestructionPoints.ToString("N0", culture);
        // Stijl: wat al binnen is, plus de lopende combo erachter.
        StyleScoreText.Text = s.Stats.StylePoints.ToString("N0", culture);
        ComboText.Text = s.ComboActive
            ? $"×{s.ComboMultiplier.ToString("0.#", culture)} {s.ComboPoints.ToString("N0", culture)}"
            : s.InAir ? L.Get("ui.stunt.in_air", s.AirTime.ToString("0.0", culture)) : "";

        string trick;
        Brush? brush = TrickBrush;
        if (!_destructionHasData)
        {
            trick = L.Get("ui.destruction.needs_beamng");
            brush = TrickLostBrush;
        }
        else if (DateTime.Now < _trickUntil)
        {
            trick = _trickText;
            brush = _trickBrush;
        }
        else if (s.ComboActive)
        {
            trick = L.Get("ui.stunt.combo_running", s.ComboTricks, (s.ComboTimeLeft * DestructionScorer.ComboGapSeconds).ToString("0.0", culture));
        }
        else
        {
            trick = "";
        }
        TrickText.Text = trick;
        if (brush != null) TrickText.Foreground = brush;

        // Mini-HUD: de tekenfilm (MainWindow.MiniHud.cs); in de lucht ook de luchttijd in de ballon.
        string miniTrick = trick.Length == 0 && s.InAir ? L.Get("ui.stunt.in_air", s.AirTime.ToString("0.0", culture)) : trick;
        ShowMiniDestruction(meter, s.Stats.DestructionPoints, s.Stats.StylePoints, miniTrick, brush, s.InAir);
    }

    // ─── run bewaren ──────────────────────────────────────────────────────

    private void FinishDestructionRun()
    {
        var run = _destructionRun;
        _destructionRun = null;
        if (run == null || _destructionScorer == null) return;

        var stats = _destructionScorer.Finish();
        UpdateDestructionPanel();
        if (stats.TotalPoints < 1f)
        {
            LogAction("DestructionRunDiscarded", $"{stats.Seconds:F0}s");
            return;
        }

        run.DestructionPoints = stats.DestructionPoints;
        run.StylePoints = stats.StylePoints;
        run.BestComboPoints = stats.BestComboPoints;
        run.Tricks = stats.Tricks;
        run.Jumps = stats.Jumps;
        run.Flips = stats.Backflips + stats.Frontflips;
        run.Rolls = stats.BarrelRolls;
        run.PartsLost = stats.PartsLost;
        run.Crushes = stats.Crushes;
        run.DamageDealt = stats.DamageDealt;
        run.CarsWrecked = stats.CarsWrecked;
        run.Rollovers = stats.Rollovers;
        run.LongestAir = stats.LongestAirSeconds;
        run.HighestAir = stats.HighestAirMeters;
        run.MaxDestruction = stats.MaxDestruction;
        run.DurationSeconds = (DateTime.UtcNow - run.StartedAtUtc).TotalSeconds;

        double previousBest = 0;
        try
        {
            previousBest = _localStore.GetBestDestructionTotal(run.TrackName, run.GameName);
            _localStore.SaveDestructionRun(run);
        }
        catch (Exception ex)
        {
            LogAction("DestructionRunSaveError", ex.Message);
            return;
        }

        var culture = CultureInfo.CurrentCulture;
        double total = run.DestructionPoints + run.StylePoints;
        _ = UploadModeRunsAsync();
        LogAction("DestructionRunSaved", $"sloop {run.DestructionPoints:F0} / stijl {run.StylePoints:F0} / beste combo {run.BestComboPoints:F0}"
            + $" / schade bij anderen {run.DamageDealt:F0} ({(_destructionScorer.DamageDealtKnown ? "PCB6" : "oude mod")}), total loss {run.CarsWrecked}");
        ShowChat(L.Get("ui.destruction.run_saved", run.DestructionPoints.ToString("N0", culture),
            run.StylePoints.ToString("N0", culture), run.BestComboPoints.ToString("N0", culture)));
        bool newBest = previousBest > 0 && total > previousBest;
        if (newBest)
            ShowChat(L.Get("ui.destruction.new_best", total.ToString("N0", culture), previousBest.ToString("N0", culture)));
        _coachingEngine.OnDestructionRunFinished(newBest, run.CarsWrecked);
    }
}
