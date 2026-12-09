using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Integrations.BeamNG;
using PitCrewSharp.Services.Integrations.Rally;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

/// <summary>
/// A game that runs but sends nothing: say once why the HUD stays empty and what to do, instead of silently showing nothing,
/// as Windows' CheckGameWaiting. LMU after 20 seconds, BeamNG and the rally games after 30.
/// </summary>
public sealed class GameWaitHints
{
    private readonly Func<DateTime> _now;
    private readonly Action<string> _log;
    private string? _waitingGame;
    private DateTime _waitingSince;
    private bool _lmu, _beamNG, _rally;

    public GameWaitHints(Action<string> log, Func<DateTime>? now = null) { _log = log; _now = now ?? (() => DateTime.UtcNow); }

    /// <summary>What to tell the driver now, if anything.</summary>
    public string? Check(string game, ITelemetryReader? reader, bool replayViewing)
    {
        // NGP's exporter has no replay stream, and the replay-viewing explanation already says another source is needed.
        if (game == "RBR" && replayViewing && (reader as RbrUdpReader)?.LastConnectError == null) { _waitingGame = null; return null; }
        if (game is not ("LMU" or "BNG" or "DR2" or "RBR") || reader == null || reader.IsConnected) { _waitingGame = null; return null; }
        if (_waitingGame != game) { _waitingGame = game; _waitingSince = _now(); return null; }
        var waited = (_now() - _waitingSince).TotalSeconds;
        if (game == "LMU" && !_lmu && waited >= 20)
        {
            _lmu = true;
            _log("LmuNoTelemetry: " + (reader as LMUSharedMemoryReader)?.LastConnectError);
            return L.Get("ui.game.lmu_no_telemetry");
        }
        if (game == "BNG" && !_beamNG && waited >= 30)
        {
            _beamNG = true;
            var portError = (reader as BeamNGUdpReader)?.LastConnectError;
            var state = BeamNGIntegration.GetState();
            _log($"BeamNGNoTelemetry: state={state} port={portError}");
            return portError != null ? L.Get("ui.beamng.hint_port", BeamNGUdpReader.Port)
                : state is BeamNGIntegration.InstallState.NotInstalled or BeamNGIntegration.InstallState.Outdated ? L.Get("ui.beamng.hint_install")
                : L.Get("ui.beamng.hint_protocols");
        }
        if (game is "DR2" or "RBR" && !_rally && waited >= 30)
        {
            // The rally games send telemetry only when their own settings say so.
            _rally = true;
            var portError = (reader as DirtRally2UdpReader)?.LastConnectError ?? (reader as RbrUdpReader)?.LastConnectError;
            var status = game == "DR2" ? RallyTelemetrySetup.ReadDirtRally2() : RallyTelemetrySetup.ReadRbr();
            _log($"RallyNoTelemetry: {game} state={status.State} port={status.Port} error={portError}");
            return portError != null && portError.Contains("extradata", StringComparison.Ordinal) ? L.Get("ui.rally.hint_extradata")
                : portError != null ? L.Get("ui.rally.hint_port", status.Port)
                : status.State != RallyTelemetrySetup.State.Ready ? L.Get(game == "DR2" ? "ui.rally.hint_dr2_off" : "ui.rally.hint_rbr_off")
                : L.Get("ui.rally.hint_restart");
        }
        return null;
    }
}
