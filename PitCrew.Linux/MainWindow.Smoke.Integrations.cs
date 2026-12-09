using System.IO.Compression;
using System.Text;
using PitCrewSharp.Core.Install;
using PitCrewSharp.Services.Integrations.BeamNG;
using PitCrewSharp.Services.Integrations.Rally;
using PitCrewSharp.Services.PaintBooth;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokeIntegrationsAsync(Action<string, bool> check)
    {
        var fixtures = Path.Combine(_host.DataRoot, "integration-fixtures"); Directory.CreateDirectory(fixtures);
        var steam = Path.Combine(fixtures, "steam"); var library = Path.Combine(fixtures, "other-library");
        Directory.CreateDirectory(Path.Combine(steam, "steamapps")); Directory.CreateDirectory(library);
        File.WriteAllText(Path.Combine(steam, "steamapps", "libraryfolders.vdf"), "\"libraryfolders\" { \"1\" { \"path\" \"" + library.Replace("\\", "\\\\") + "\" } }");
        var roots = ProtonPaths.LibraryRoots([steam]);
        check("steam_external_library", roots.Contains(library));
        var prefix = Path.Combine(library, "steamapps", "compatdata", "690790", "pfx");
        var user = Path.Combine(prefix, "drive_c", "users", "steamuser");
        var documents = Path.Combine(user, "Documents"); var appdata = Path.Combine(user, "AppData", "Local");
        Directory.CreateDirectory(documents); Directory.CreateDirectory(appdata);
        check("proton_appid_prefix", ProtonPaths.Prefixes("690790", roots).Contains(prefix));
        check("proton_windows_path", ProtonPaths.Resolve(@"C:\users\steamuser\Documents", prefix) == documents);
        check("proton_windows_path_rejects_escape", ProtonPaths.Resolve(@"C:\..\..\outside", prefix) == null);
        var beforeWine = Environment.GetEnvironmentVariable("WINEPREFIX");
        var beforeBng = Environment.GetEnvironmentVariable("BNG_USER_DIR");
        var beforeRbr = Environment.GetEnvironmentVariable("RBR_DIR");
        var beforeSelectedBng = BeamNGIntegration.SelectedUserFolder;
        try
        {
            Environment.SetEnvironmentVariable("WINEPREFIX", prefix); Environment.SetEnvironmentVariable("BNG_USER_DIR", null);
            var hardware = Path.Combine(documents, "My Games", "DiRT Rally 2.0", "hardwaresettings"); Directory.CreateDirectory(hardware);
            var config = Path.Combine(hardware, "hardware_settings_config.xml");
            const string xml = "<hardware_settings_config><motion_platform><udp enabled=\"false\" extradata=\"0\" ip=\"127.0.0.1\" port=\"20777\" /></motion_platform></hardware_settings_config>";
            File.WriteAllText(config, xml);
            check("dr2_proton_discovery", RallyTelemetrySetup.Dr2ConfigPath == config);
            var dr2 = _integrations.Install("DR2", hardware);
            check("dr2_enable_fake_prefix", dr2.Success && RallyTelemetrySetup.ReadDirtRally2(config).State == RallyTelemetrySetup.State.Ready);
            check("dr2_original_backup", File.ReadAllText(config + ".pitcrew.bak") == xml);
            var bng = Path.Combine(appdata, "BeamNG", "BeamNG.drive", "current"); Directory.CreateDirectory(bng);
            check("beamng_proton_discovery", BeamNGIntegration.FindUserFolders().Contains(bng));
            Environment.SetEnvironmentVariable("BNG_USER_DIR", bng);
            check("paintbooth_beamng_same_userfolder", BngLibrary.UserDir() == bng);
            var install = _integrations.Install("BNG", bng);
            // A BeamNG of another session on this machine makes Install refuse: that is the behaviour, not a failure of the mod.
            if (!install.Success) check("beamng_install_refused_while_the_game_runs", Core.SharedMemory.BeamNGUdpReader.IsGameProcessRunning());
            else
            {
                using (var zip = ZipFile.OpenRead(Path.Combine(bng, "mods", BeamNGIntegration.ModFileName)))
                    check("beamng_real_mod_archive", zip.Entries.Count == 4 && zip.GetEntry("lua/vehicle/protocols/pitcrew.lua") != null);
                var fromMods = _integrations.Install("BNG", Path.Combine(bng, "mods"));
                check("beamng_mods_picker_normalized", fromMods.Success && !Directory.Exists(Path.Combine(bng, "mods", "mods")));
            }
            BeamNGIntegration.SelectedUserFolder = Path.Combine(fixtures, "missing-user-folder");
            check("beamng_stale_choice_falls_back", BeamNGIntegration.FindUserFolders().Contains(bng));
            var rbr = Path.Combine(prefix, "drive_c", "Games", "Richard Burns Rally"); Directory.CreateDirectory(rbr);
            const string ini = "[NGP]\r\nudpTelemetry=0\r\nudpTelemetryEndpoints=127.0.0.1:6776\r\n";
            File.WriteAllBytes(Path.Combine(rbr, "RichardBurnsRally.ini"), Encoding.Latin1.GetBytes(ini));
            Environment.SetEnvironmentVariable("RBR_DIR", rbr);
            var rbrResult = _integrations.Install("RBR", rbr);
            check("rbr_enable_fake_prefix", rbrResult.Success && RallyTelemetrySetup.ReadRbr(rbr).State == RallyTelemetrySetup.State.Ready);
            check("rbr_keeps_other_telemetry", File.ReadAllText(Path.Combine(rbr, "RichardBurnsRally.ini")).Contains("127.0.0.1:6776,127.0.0.1:6777"));
            check("rbr_original_backup", Encoding.Latin1.GetString(File.ReadAllBytes(Path.Combine(rbr, "RichardBurnsRally.ini.pitcrew.bak"))) == ini);
            check("rally_atomic_write_no_temp_files", !Directory.EnumerateFiles(hardware, "*.tmp").Any() && !Directory.EnumerateFiles(rbr, "*.tmp").Any());
            if (OperatingSystem.IsLinux())
            {
                // A shell fixture has a long Wine-like argv[0]; no real game is launched. Some systems
                // implement sleep as a multi-call binary that refuses an unfamiliar executable name.
                var executable = Path.Combine(fixtures, "RichardBurnsRally_SSE.exe"); File.CreateSymbolicLink(executable, "/bin/sh");
                var info = new System.Diagnostics.ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
                info.ArgumentList.Add("-c"); info.ArgumentList.Add("sleep 20; :");
                using var dummy = System.Diagnostics.Process.Start(info)!;
                try
                {
                    await Task.Delay(2200); // Let the shared process-name cache expire.
                    var original = File.ReadAllBytes(Path.Combine(rbr, "RichardBurnsRally.ini"));
                    var deniedInstall = _integrations.Install("RBR", rbr);
                    check("proton_truncated_game_blocks_install", !deniedInstall.Success && File.ReadAllBytes(Path.Combine(rbr, "RichardBurnsRally.ini")).SequenceEqual(original));
                }
                finally { if (!dummy.HasExited) { dummy.Kill(entireProcessTree: true); await dummy.WaitForExitAsync(); } }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("WINEPREFIX", beforeWine); Environment.SetEnvironmentVariable("BNG_USER_DIR", beforeBng);
            Environment.SetEnvironmentVariable("RBR_DIR", beforeRbr);
            BeamNGIntegration.SelectedUserFolder = beforeSelectedBng;
        }
        var url = _integrations.StartPaintBooth(typeof(MainWindow).Assembly); var uri = new Uri(url);
        check("paintbooth_fixed_loopback_no_token", uri.Host == "127.0.0.1" && uri.Port == PaintBoothServer.DefaultPort && uri.Query == "" && uri.Fragment == "");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var bytes = await http.GetByteArrayAsync(uri);
        check("paintbooth_embedded_assets", bytes.SequenceEqual(new EmbeddedSite(typeof(MainWindow).Assembly).Get("index.html")!.Value.Data));
        using var foreign = new HttpRequestMessage(HttpMethod.Get, new Uri(uri, "api/helper")); foreign.Headers.Add("Origin", "https://unrelated.invalid");
        using var denied = await http.SendAsync(foreign);
        check("paintbooth_rejects_foreign_origin", (int)denied.StatusCode == 403);
        _integrations.Dispose();
    }
}
