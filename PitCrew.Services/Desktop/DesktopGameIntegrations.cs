using System.Reflection;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Integrations.AssettoCorsa;
using PitCrewSharp.Services.Integrations.BeamNG;
using PitCrewSharp.Services.Integrations.Rally;
using PitCrewSharp.Services.Localization;
using PitCrewSharp.Services.PaintBooth;

namespace PitCrewSharp.Services.Desktop;

public sealed record DesktopIntegrationState(string Code, string Message, string? Path, bool CanInstall);
public sealed record DesktopIntegrationResult(bool Success, string Message, IReadOnlyList<string> Paths);

/// <summary>Native integration commands; only an explicit user action writes game configuration (a link already installed updates itself, see <see cref="GameLinkAutoUpdate"/>).</summary>
public sealed class DesktopGameIntegrations : IDisposable
{
    private PaintBoothServer? _paint;
    public IReadOnlyList<DesktopIntegrationState> GetStates()
    {
        var bng = BeamNGIntegration.GetState(); var ac = AssettoCorsaIntegration.GetState();
        var dr2 = RallyTelemetrySetup.ReadDirtRally2(); var rbr = RallyTelemetrySetup.ReadRbr();
        return [
            new("BNG", L.Get(bng switch { BeamNGIntegration.InstallState.GameNotFound => "ui.beamng.status_not_found", BeamNGIntegration.InstallState.Installed => "ui.beamng.status_installed", BeamNGIntegration.InstallState.Outdated => "ui.beamng.status_outdated", _ => "ui.beamng.status_not_installed" }), BeamNGIntegration.FindUserFolders().FirstOrDefault(), bng != BeamNGIntegration.InstallState.GameNotFound),
            new("AC", L.Get(ac switch { AssettoCorsaIntegration.InstallState.GameNotFound => "ui.ac.status_not_found", AssettoCorsaIntegration.InstallState.CspMissing => "ui.ac.status_no_csp", AssettoCorsaIntegration.InstallState.Installed => "ui.ac.status_installed", AssettoCorsaIntegration.InstallState.Outdated => "ui.ac.status_outdated", _ => "ui.ac.status_not_installed" }), AssettoCorsaIntegration.FindGameFolder(), ac is not (AssettoCorsaIntegration.InstallState.GameNotFound or AssettoCorsaIntegration.InstallState.CspMissing)),
            new("DR2", L.Get(dr2.State switch { RallyTelemetrySetup.State.Ready => "ui.rally.dr2_ready", RallyTelemetrySetup.State.NotFound => "ui.rally.dr2_not_found", RallyTelemetrySetup.State.WrongFormat => "ui.rally.dr2_wrong_format", _ => "ui.rally.dr2_off" }, dr2.Port), dr2.Path, dr2.State != RallyTelemetrySetup.State.NotFound),
            new("RBR", L.Get(rbr.State switch { RallyTelemetrySetup.State.Ready => "ui.rally.rbr_ready", RallyTelemetrySetup.State.NotFound => "ui.rally.rbr_not_found", _ => "ui.rally.rbr_off" }, rbr.Port), rbr.Path, rbr.State != RallyTelemetrySetup.State.NotFound)
        ];
    }
    public DesktopIntegrationResult Install(string code, string? optionalChosenFolder = null)
    {
        var running = code switch { "BNG" => BeamNGUdpReader.IsGameProcessRunning(), "AC" => ProcessCheck.AnyRunning(["acs", "acs_x86"]), "DR2" => DirtRally2UdpReader.IsGameProcessRunning(), "RBR" => RbrUdpReader.IsGameProcessRunning(), _ => false };
        if (running) return new(false, L.Get("ui.rally.close_game_first", code), []);
        try
        {
            if (code == "BNG")
            {
                var result = BeamNGIntegration.Install(optionalChosenFolder);
                return new(result.Success, L.Get(result.Success ? "ui.beamng.installed" : "ui.beamng.install_failed", result.Success ? string.Join(", ", result.Paths) : result.Error), result.Paths);
            }
            if (code == "AC")
            {
                var result = AssettoCorsaIntegration.Install();
                return new(result.Success, L.Get(result.Success ? "ui.ac.installed" : "ui.ac.install_failed", result.Success ? string.Join(", ", result.Paths) : result.Error), result.Paths);
            }
            string? error;
            string path;
            if (code == "DR2")
            {
                path = optionalChosenFolder == null ? RallyTelemetrySetup.Dr2ConfigPath : Path.Combine(optionalChosenFolder, "hardware_settings_config.xml");
                error = RallyTelemetrySetup.EnableDirtRally2At(path);
            }
            else if (code == "RBR")
            {
                var folder = optionalChosenFolder ?? RallyTelemetrySetup.FindRbrInstall();
                if (folder == null) return new(false, L.Get("ui.rally.rbr_not_found"), []);
                path = Path.Combine(folder, "RichardBurnsRally.ini"); error = RallyTelemetrySetup.EnableRbrAt(path);
            }
            else return new(false, L.Get("ui.rally.enable_failed", code), []);
            return new(error == null, error == null ? L.Get(code == "DR2" ? "ui.rally.dr2_enabled" : "ui.rally.rbr_enabled")
                : L.Get("ui.rally.enable_failed", error), error == null ? [path] : []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { return new(false, L.Get("ui.rally.enable_failed", ex.Message), []); }
    }
    public string StartPaintBooth(Assembly assembly)
    {
        if (_paint?.IsListening == true) return "http://127.0.0.1:" + _paint.Port + "/";
        var site = new EmbeddedSite(assembly);
        if (!site.Available) throw new InvalidOperationException(L.Get("ui.linux.helper_failed", "index.html"));
        var helper = new PaintBoothServer { Site = site.Get };
        if (!helper.Start()) { var error = helper.LastError; helper.Dispose(); throw new IOException(L.Get("ui.linux.helper_failed", error)); }
        _paint = helper;
        return "http://127.0.0.1:" + helper.Port + "/";
    }
    public void Dispose() { _paint?.Dispose(); _paint = null; }
}
