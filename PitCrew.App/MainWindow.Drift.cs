using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using PitCrewSharp.Core.Drift;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Drift-modus. De DriftScorer (Core) telt de punten; hier zit alles eromheen: wanneer
/// de modus aan staat, het driftpaneel dat in de HUD de plaats van de rondedelta
/// inneemt, Jack laten reageren, en de run bewaren en uploaden.
///
/// Een run loopt gelijk op met een sessie van de app: bij AMS2/LMU/AC de sessie in de
/// game, bij BeamNG een rit. Wisselt de modus of eindigt de sessie, dan wordt de run
/// afgesloten; alleen runs waarin echt gedrift is worden bewaard.
/// </summary>
public partial class MainWindow
{
    private DriftScorer? _driftScorer;
    private DriftRunRecord? _driftRun;
    private DateTime _driftLastTick;
    private DateTime _driftFlashUntil;
    private Brush? _driftFlashBrush;
    // Bumper eraf of crash: even in beeld (volle en mini-HUD).
    private string _driftStatus = "";
    private DateTime _driftStatusUntil;
    private Brush? _driftStatusBrush;
    private bool _driftUploadRunning;
    private float _lastDriftCollision;
    private float _lastDriftSpeedKmh;
    private DriftProximity _driftProximity = DriftProximity.None;
    // Assetto Corsa kan zelf niets over de omgeving vertellen; de CSP-app stuurt het
    // hierheen. De poort gaat alleen open als AC ook echt de actieve game is.
    private readonly AcProximityServer _acProximity = new();

    private static readonly Brush DriftChainBrush = new SolidColorBrush(Color.FromRgb(0x4E, 0xCD, 0xC4));
    private static readonly Brush DriftLinkingBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xD9, 0x3D));
    private static readonly Brush DriftLostBrush = new SolidColorBrush(Color.FromRgb(0xE6, 0x39, 0x46));
    private static readonly Brush DriftWallBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0x8C, 0x42));
    private static readonly Brush DriftIdleBrush = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));
    private static readonly Brush DriftPartBrush = new SolidColorBrush(Color.FromRgb(0xFF, 0xD9, 0x3D));

    /// <summary>
    /// Zet de poort voor Assetto Corsa open zodra AC de actieve game is, en weer dicht
    /// als je een andere game start.
    ///
    /// Bewust niet pas in drift-modus: de app in AC laat zien of de verbinding staat, en
    /// dat moet kloppen ook als je nog in de pits staat of gewoon aan het racen bent.
    /// Anders lijkt de koppeling stuk terwijl er alleen nog niets te meten valt.
    /// </summary>
    private void UpdateProximitySource()
    {
        if (_currentGameType == "AC")
            _acProximity.Start();
        else if (_acProximity.IsListening)
            _acProximity.Stop();
    }

    /// <summary>
    /// Waar de ruimte om de auto heen vandaan komt. BeamNG meet het in de koppeling zelf
    /// en levert het mee met de telemetrie; Assetto Corsa stuurt het los over een
    /// WebSocket. AMS2 en LMU meten niets, dan blijft de bonus vanzelf nul.
    /// </summary>
    private DriftProximity ReadProximity() =>
        _currentGameType == "AC"
            ? _acProximity.Proximity
            : (_memoryReader as IProximitySource)?.Proximity ?? DriftProximity.None;

    // ─── per frame ────────────────────────────────────────────────────────

    /// <summary>Na HandleSession aanroepen (via UpdateModes), zodat _currentSessionId klopt voor dit frame.</summary>
    private void UpdateDrift(TelemetryData t, bool active)
    {
        // Run afsluiten: modus uit, of de sessie waar hij bij hoorde is voorbij.
        if (_driftRun != null && (!active || _currentSessionId != _driftRun.SessionId))
            FinishDriftRun();

        if (!active || _currentSessionId <= 0 || t.GameState != GameState.IngamePlaying
            || t.ViewingOtherCar || !_liveFilter.Live || _liveFilter.Teleport)
        {
            _driftLastTick = default;
            return;
        }
        // A single repeated UDP/shared-memory sample is not a pause: the next fresh timestamp spans it.
        if (!_liveFilter.Fresh) return;

        if (_driftRun == null) StartDriftRun(t);

        _lastDriftCollision = t.LastCollisionMagnitude;
        _lastDriftSpeedKmh = t.SpeedKph;
        _driftProximity = ReadProximity();
        _driftFrames++;
        if (_driftProximity.HasWall) _driftWallFrames++;
        if (_driftProximity.HasOther) _driftOtherFrames++;
        // Schade per onderdeel (BeamNG): een verloren bumper scoort, een wiel uit het lood is een crash.
        var damage = (_memoryReader as IVehicleStateSource)?.Damage;
        _lastDriftDamage = damage;
        var now = t.Timestamp;
        if (_driftLastTick != default)
            _driftScorer!.Update(t, (float)(now - _driftLastTick).TotalSeconds, _driftProximity, damage);
        _driftLastTick = now;

        UpdateDriftPanel();
    }

    // Frames in this run, and how many carried wall / other-car distances: the log line of a saved run says whether the
    // proximity bonus could score at all (an AC run on 2 October had 668 s of drift and no distances; nothing told why).
    private long _driftFrames, _driftWallFrames, _driftOtherFrames;

    private string ProximityReport()
    {
        string source = _currentGameType == "AC"
            ? $"AC-app {(_acProximity.IsListening ? "luistert" : "luistert niet")}, {_acProximity.MessagesReceived} berichten"
              + (_acProximity.LastError != null ? $", {_acProximity.LastError}" : "")
            : _memoryReader is BeamNGUdpReader bng ? $"BeamNG PCB{bng.ProtocolVersion}" : "geen bron";
        return $"nabijheid: muur {_driftWallFrames}/{_driftFrames}, auto {_driftOtherFrames}/{_driftFrames} frames ({source})";
    }

    private void StartDriftRun(TelemetryData t)
    {
        _driftFrames = _driftWallFrames = _driftOtherFrames = 0;
        if (_driftScorer == null)
        {
            _driftScorer = new DriftScorer();
            _driftScorer.Event += OnDriftScorerEvent;
        }
        _driftScorer.Reset();
        // BeamNG meldt schade als opgenomen energie (joules) sinds het laden van de auto;
        // een tik tegen een vangrail is daarin klein. 1500 bleek veel te hoog: een hele
        // driftsessie leverde 2 klappen tegen 11 spins. De klap wordt nu vooral aan de
        // vertraging herkend (ImpactDeceleration), dit is nog de tweede ingang.
        _driftScorer.CollisionThreshold = _currentGameType == "BNG" ? 300f : 500f;
        _driftRun = new DriftRunRecord
        {
            SessionId = _currentSessionId,
            GameName = _memoryReader.GameName,
            TrackName = string.IsNullOrEmpty(t.TrackVariation) ? t.TrackName : $"{t.TrackName} {t.TrackVariation}",
            CarName = t.CarName,
            StartedAtUtc = DateTime.UtcNow,
        };
        _driftLastTick = default;
        LogAction("DriftRunStart", $"{_driftRun.GameName} / {_driftRun.TrackName}");
    }

    private VehicleDamage? _lastDriftDamage;

    private void OnDriftScorerEvent(object? sender, DriftEvent e)
    {
        if (_driftScorer == null) return;
        var culture = CultureInfo.CurrentCulture;
        if (e.Kind == DriftEventKind.PartLost)
        {
            float points = DriftScorer.PartLostPoints * e.Multiplier * e.Value;
            LogAction("DriftPartLost", $"deel={e.Text} aantal={e.Value:F0} punten={points:F0}");
            ShowDriftStatus(L.Get("ui.drift.part_lost", string.IsNullOrEmpty(e.Text) ? L.Get("ui.drift.part") : e.Text,
                points.ToString("N0", culture)), DriftPartBrush);
            Flash(DriftPartBrush);
        }
        if (e.Kind == DriftEventKind.Contact && e.Value > 0)
        {
            LogAction("DriftCleanTouch", $"punten={e.Value:F0} x{e.Multiplier:F1} snelheid={_lastDriftSpeedKmh:F0}");
            ShowDriftStatus(L.Get("ui.drift.clean_touch", e.Value.ToString("N0", culture)), DriftChainBrush);
            Flash(DriftChainBrush);
        }
        if (e.Kind == DriftEventKind.ChainLostCrash)
        {
            var d = _lastDriftDamage;
            LogAction("DriftCrash", $"punten={e.Points:F0} ophanging={d?.AlignmentDamage:F2} as={d?.AlignmentAxle} " +
                                    $"wielen={d?.WheelsBroken} lek={d?.TyresDeflated}");
            ShowDriftStatus(L.Get("ui.drift.crash"), DriftLostBrush);
        }
        // Meeschrijven waaraan een ketting sneuvelde, zodat de drempels met echte
        // ritten bij te stellen zijn in plaats van op gevoel.
        if (e.Kind is DriftEventKind.ChainLostHit or DriftEventKind.ChainLostSpin)
            LogAction("Drift" + e.Kind, $"punten={e.Points:F0} hoek={_driftScorer.SlipAngleDeg:F0} " +
                                        $"botsing={_lastDriftCollision:F0} snelheid={_lastDriftSpeedKmh:F0}");
        if (e.Kind == DriftEventKind.Full360)
            LogAction("DriftFull360", $"nummer={e.Value:F0} punten={e.Points:F0} " +
                                      $"snelheid={_lastDriftSpeedKmh:F0}");
        if (e.Kind is DriftEventKind.NearMiss or DriftEventKind.Tandem)
            LogAction("Drift" + e.Kind, $"ruimte={e.Value:F2}m punten={e.Points:F0} " +
                                        $"snelheid={_lastDriftSpeedKmh:F0}");
        switch (e.Kind)
        {
            case DriftEventKind.ChainBanked:
            case DriftEventKind.NewBestChain:
                Flash(DriftChainBrush);
                break;
            case DriftEventKind.ChainLostSpin:
            case DriftEventKind.ChainLostHit:
            case DriftEventKind.ChainLostCrash:
                Flash(DriftLostBrush);
                break;
            case DriftEventKind.NearMiss:
                Flash(DriftWallBrush);
                break;
            case DriftEventKind.Tandem:
                Flash(DriftChainBrush);
                break;
            case DriftEventKind.Full360:
                Flash(DriftChainBrush);
                break;
        }
        MiniDriftFx(e.Kind);
        try
        {
            _coachingEngine.OnDriftEvent(e, _driftScorer.Stats.ChainsBanked);
        }
        catch (Exception ex)
        {
            LogAction("DriftCoachError", ex.Message);
        }
    }

    private void Flash(Brush brush)
    {
        _driftFlashBrush = brush;
        _driftFlashUntil = DateTime.Now.AddSeconds(1.2);
    }

    private void ShowDriftStatus(string text, Brush brush)
    {
        _driftStatus = text;
        _driftStatusBrush = brush;
        _driftStatusUntil = DateTime.Now.AddSeconds(3);
    }

    // ─── HUD ──────────────────────────────────────────────────────────────

    private void ResetDriftPanel()
    {
        DriftChainText.Text = "0";
        DriftChainText.Foreground = DriftIdleBrush;
        DriftMultiplierText.Text = "";
        DriftTotalText.Text = "0";
        DriftBestText.Text = "0";
        DriftAngleText.Text = "";
        DriftWallText.Text = "";
        DriftTandemText.Text = "";
        DriftStatusText.Text = "";
        MiniDriftChainText.Text = "0";
        MiniDriftChainText.Foreground = DriftIdleBrush;
        MiniDriftMultiplierText.Text = "";
        MiniDriftTotalText.Text = "0";
        MiniDriftBestText.Text = "0";
        MiniDriftAngleText.Text = "";
        MiniDriftStatusText.Text = "";
        ResetMiniDrift();
        _driftStatus = "";
    }

    private void UpdateDriftPanel()
    {
        var s = _driftScorer!;
        var culture = CultureInfo.CurrentCulture;
        bool flashing = DateTime.Now < _driftFlashUntil;

        // Tijdens een ketting de lopende punten; daarna even de uitkomst laten staan.
        if (s.Phase != DriftScorer.State.Idle)
        {
            DriftChainText.Text = s.ChainPoints.ToString("N0", culture);
            DriftChainText.Foreground = s.Phase == DriftScorer.State.Drifting ? DriftChainBrush : DriftLinkingBrush;
            DriftMultiplierText.Text = s.Multiplier > 1f ? $"×{s.Multiplier.ToString("0.##", culture)}" : "";
        }
        else if (flashing && _driftFlashBrush != null)
        {
            DriftChainText.Foreground = _driftFlashBrush;
            DriftMultiplierText.Text = "";
        }
        else
        {
            DriftChainText.Text = "0";
            DriftChainText.Foreground = DriftIdleBrush;
            DriftMultiplierText.Text = "";
        }

        DriftTotalText.Text = s.Stats.TotalPoints.ToString("N0", culture);
        DriftBestText.Text = s.Stats.BestChainPoints.ToString("N0", culture);
        float angle = MathF.Abs(s.SlipAngleDeg);
        DriftAngleText.Text = angle >= DriftScorer.EndAngleDeg ? $"{angle:0}°" : "";

        // Alleen tonen wat meetelt: een muur op vijf meter is geen informatie.
        var prox = _driftProximity;
        DriftWallText.Text = prox.HasWall && prox.WallNearest < DriftScorer.WallBonusDistance
            ? $"\u2590{prox.WallNearest.ToString("0.0", culture)}"
            : "";
        DriftTandemText.Text = prox.HasOther && prox.OtherGap <= DriftScorer.TandemMaxGap
            ? $"\u00BB{prox.OtherGap.ToString("0.0", culture)}"
            : "";

        bool status = DateTime.Now < _driftStatusUntil;
        DriftStatusText.Text = status ? _driftStatus : "";
        if (status && _driftStatusBrush != null) DriftStatusText.Foreground = _driftStatusBrush;

        // Mini-HUD: hetzelfde, als tekenfilm (MainWindow.MiniHud.cs). Het autootje kleurt mee met de ketting.
        Brush carBrush = s.Phase switch
        {
            DriftScorer.State.Drifting => DriftChainBrush,
            DriftScorer.State.Linking => DriftLinkingBrush,
            _ => flashing && _driftFlashBrush != null ? _driftFlashBrush : MiniCarIdleBrush,
        };
        ShowMiniDrift(DriftChainText.Text, DriftChainText.Foreground, carBrush,
            s.Phase != DriftScorer.State.Idle ? s.Multiplier : 1f, s.Phase == DriftScorer.State.Drifting, s.SlipAngleDeg,
            DriftTotalText.Text, DriftBestText.Text, DriftAngleText.Text,
            status ? _driftStatus : "", _driftStatusBrush ?? DriftPartBrush);
    }

    // ─── run bewaren en uploaden ──────────────────────────────────────────

    private void FinishDriftRun()
    {
        var run = _driftRun;
        _driftRun = null;
        if (run == null || _driftScorer == null) return;

        var stats = _driftScorer.Finish();
        UpdateDriftPanel();
        // Een sessie zonder echte drift is geen run: niets bewaren.
        if (stats.DriftSeconds < 1f || stats.TotalPoints < 1f)
        {
            LogAction("DriftRunDiscarded", $"drift={stats.DriftSeconds:F1}s");
            return;
        }

        run.TotalPoints = stats.TotalPoints;
        run.BestChainPoints = stats.BestChainPoints;
        run.ChainsBanked = stats.ChainsBanked;
        run.ChainsLost = stats.ChainsLost;
        run.Transitions = stats.Transitions;
        run.Spins = stats.Spins;
        run.Hits = stats.Hits;
        run.DriftSeconds = stats.DriftSeconds;
        run.DurationSeconds = (DateTime.UtcNow - run.StartedAtUtc).TotalSeconds;
        run.AverageAngle = stats.AverageAngleDeg;
        run.MaxAngle = stats.MaxAngleDeg;
        run.MaxSpeedKmh = stats.MaxSpeedKmh;
        run.BonusPoints = stats.BonusPoints;
        run.NearMisses = stats.NearMisses;
        run.Full360s = stats.Full360s;
        run.TandemSeconds = stats.TandemSeconds;
        run.ClosestWall = stats.ClosestWall;
        run.PartsLost = stats.PartsLost;
        run.Crashes = stats.Crashes;
        run.DamagePoints = stats.DamagePoints;

        try
        {
            _localStore.SaveDriftRun(run);
        }
        catch (Exception ex)
        {
            LogAction("DriftRunSaveError", ex.Message);
            return;
        }

        var culture = CultureInfo.CurrentCulture;
        LogAction("DriftRunSaved", $"{run.TotalPoints:F0} / best {run.BestChainPoints:F0} / bonus {run.BonusPoints:F0} / {ProximityReport()}");
        ShowChat(L.Get("ui.drift.run_saved", run.TotalPoints.ToString("N0", culture),
            run.BestChainPoints.ToString("N0", culture)));
        _ = UploadDriftRunsAsync();
    }

    /// <summary>Stuurt nog niet gesynchroniseerde runs naar de server. Faalt stil: de
    /// volgende sync of run probeert het opnieuw.</summary>
    private async Task UploadDriftRunsAsync()
    {
        if (_profileSwitching || _driftUploadRunning || !_apiClient.IsLoggedIn) return;
        _driftUploadRunning = true;
        var profileToken = _profileSync.ProfileToken;
        try
        {
            foreach (var run in _localStore.GetUnsyncedDriftRuns())
            {
                var (ok, _) = await _apiClient.PostJsonAsync("/api/drift/runs", run.ToUploadPayload());
                profileToken.ThrowIfCancellationRequested();
                if (!ok)
                {
                    // Niet als verstuurd markeren: bij een verlopen token of geen netwerk
                    // moet de volgende sync het gewoon opnieuw proberen.
                    SyncLog($"DRIFT RUN UPLOAD FAILED: {run.ExternalRef}");
                    continue;
                }
                _localStore.MarkDriftRunSynced(run.ExternalRef);
                SyncLog($"DRIFT RUN UPLOADED: {run.ExternalRef} ({run.TotalPoints:F0})");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SyncLog($"DRIFT RUN UPLOAD ERROR: {ex.Message}");
        }
        finally
        {
            _driftUploadRunning = false;
        }
    }
}
