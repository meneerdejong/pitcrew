using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PitCrewSharp.Services;

internal static class InstalledUserProbe
{
    public static async Task<int> Run(string archive, string destination, bool upgrade = false, bool requireVrAssets = true, bool writePreferenceFixture = true, bool enforceWindowBounds = true)
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("PITCREW_INSTALL_TEST") != "1")
            throw new InvalidOperationException("The installation probe requires its isolated fresh user.");
        string home = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (home is not ("/home/pitcrew-install/default" or "/home/pitcrew-install/explicit")) throw new InvalidOperationException("Refusing to touch an existing home.");
        string uid = (await Command("id", "-u")).Output.Trim();
        if (uid is "0" or "10001") throw new InvalidOperationException("The runtime installer must use a different unprivileged uid from the builder.");
        var checks = new Dictionary<string, bool>(); var details = new List<string>();
        void Check(string name, bool okay, string? detail = null) { checks[name] = okay; if (detail != null) details.Add(detail); Console.WriteLine($"{(okay ? "PASS" : "FAIL")} {name}"); }
        string data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") ?? Path.Combine(home, ".local", "share");
        if (!Path.GetFullPath(data).StartsWith(home + "/", StringComparison.Ordinal)) throw new InvalidOperationException("XDG data must remain inside this fresh test home.");
        // SpecialFolderOption.None may return empty before this genuinely fresh directory exists.
        // Derive the expected XDG contract independently, then compare the product-created path after startup.
        string appData = Path.Combine(data, "PitCrew");
        string install = Path.Combine(home, "apps", "PitCrew $ literal % path");
        string appFolder = Path.Combine(install, "PitCrew"), executable = Path.Combine(appFolder, "PitCrew.Linux");
        Process? app = null;
        try
        {
            string desktop = Path.Combine(data, "applications", "pitcrew.desktop");
            if (!upgrade && (Directory.Exists(appData) || Directory.Exists(install) || File.Exists(desktop))) throw new IOException("A genuinely clean install/home is required.");
            if (upgrade && (!Directory.Exists(appData) || !Directory.Exists(appFolder) || !File.Exists(desktop))) throw new IOException("A genuine previous installation and profile are required.");
            // Ordinary Linux child adoption lets the probe observe the real GIO grandchild's wait status.
            // No privilege, tracing, host setting or production process is involved.
            if (prctl(36, 1, 0, 0, 0) != 0) throw new IOException("Cannot adopt this probe's launcher descendants.");
            string extraction = upgrade ? Path.Combine(home, "owned-upgrade-stage") : install;
            Directory.CreateDirectory(extraction);
            using (var file = File.OpenRead(archive)) using (var gzip = new GZipStream(file, CompressionMode.Decompress)) TarFile.ExtractToDirectory(gzip, extraction, overwriteFiles: false);
            if (upgrade)
            {
                // All paths are fixed descendants of the already validated disposable HOME; no profile is moved.
                Directory.Move(appFolder, Path.Combine(home, "owned-previous-app"));
                Directory.Move(Path.Combine(extraction, "PitCrew"), appFolder);
            }
            var launchers = new List<string> { executable, Path.Combine(appFolder, "pitcrew"), Path.Combine(appFolder, "install-user.sh"), Path.Combine(appFolder, "bridge/pitcrew-proton-bridge") };
            if (requireVrAssets) launchers.Add(Path.Combine(appFolder, "vr/pitcrew-vr-host"));
            Check("Archive extraction on native Linux retains executable modes", launchers.All(path => (File.GetUnixFileMode(path) & UnixFileMode.UserExecute) != 0));
            Check("Extracted app belongs to the fresh runtime user rather than the builder", (await Command("stat", "-c", "%u", executable)).Output.Trim() == uid);
            var installed = await Command(Path.Combine(appFolder, "install-user.sh"));
            Check("Actual executable per-user installer creates its own desktop entry", installed.ExitCode == 0 && File.Exists(desktop), installed.Output);
            var validation = await Command("desktop-file-validate", desktop);
            Check("Installed desktop entry passes the real freedesktop validator", validation.ExitCode == 0, validation.Output);
            Check("The desktop entry launches directly rather than hiding app ownership behind DBus activation", !File.ReadAllText(desktop).Contains("DBusActivatable=true", StringComparison.OrdinalIgnoreCase));
            string applicationLog = Path.ChangeExtension(destination, ".application.log");
            var launched = await Command("/bin/sh", "-c", "exec gio launch \"$1\" > \"$2\" 2>&1", "pitcrew-gio-probe", desktop, applicationLog);
            Check("GIO launches the actual installed desktop entry without an SDK path", launched.ExitCode == 0, launched.Output);
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromSeconds(20) && app == null)
            {
                foreach (var candidate in Process.GetProcessesByName("PitCrew.Linux"))
                {
                    string? actual = new FileInfo("/proc/" + candidate.Id + "/exe").ResolveLinkTarget(true)?.FullName;
                    if (actual == executable) { app = candidate; break; }
                    candidate.Dispose();
                }
                if (app == null) await Task.Delay(50);
            }
            Check("Normal startup runs the unpacked ELF in this fresh user's installation", app != null, executable);
            if (app == null) throw new IOException("The installed app did not remain running.");
            string? window = null;
            clock.Restart();
            while (clock.Elapsed < TimeSpan.FromSeconds(20) && window == null && !app.HasExited)
            {
                var mapped = await Command("xdotool", "search", "--onlyvisible", "--pid", app.Id.ToString());
                window = mapped.ExitCode == 0 ? mapped.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() : null;
                if (window == null) await Task.Delay(70);
            }
            Check("The actual GIO-launched window maps through the private XWayland server", window != null, window);
            clock.Restart();
            string[] databases = [];
            while (clock.Elapsed < TimeSpan.FromSeconds(15) && databases.Length == 0 && !app.HasExited)
            { if (Directory.Exists(appData)) databases = Directory.GetFiles(appData, "telemetry.db", SearchOption.AllDirectories); if (databases.Length == 0) await Task.Delay(50); }
            Check(upgrade ? "Upgrade startup retains the existing XDG telemetry store" : "Normal startup creates the real XDG telemetry store", databases.Length == 1
                && Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) == data, appData);
            if (databases.Length == 1)
            {
                await using var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databases[0], Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString);
                await database.OpenAsync(); await using var query = database.CreateCommand();
                query.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('sessions','telemetry','coach_settings')";
                Check(upgrade ? "The existing application database schema remains usable" : "The first-run default database is a usable real application schema", Convert.ToInt32(await query.ExecuteScalarAsync()) == 3);
                bool productOpenedDatabase = false;
                foreach (string fd in Directory.EnumerateFiles("/proc/" + app.Id + "/fd"))
                {
                    try { if (new FileInfo(fd).ResolveLinkTarget(false)?.FullName == databases[0]) productOpenedDatabase = true; }
                    catch (IOException) { }
                }
                Check("The actual running product owns an open descriptor to this exact telemetry database", productOpenedDatabase);
            }
            string outer = Environment.GetEnvironmentVariable("PITCREW_COMPOSITOR_DISPLAY") ?? throw new IOException("Independent compositor display is required.");
            bool painted = await WaitForClientPaint(outer);
            Check("Real compositor pixels show the mapped dark application client before the screenshot", painted);
            if (window != null)
            {
                var geometry = await Command("xdotool", "getwindowgeometry", "--shell", window);
                var values = geometry.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(line => line.Contains('='))
                    .Select(line => line.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1].Trim());
                bool fits = geometry.ExitCode == 0 && values.TryGetValue("X", out var rawX) && int.TryParse(rawX, out int x)
                    && values.TryGetValue("Y", out var rawY) && int.TryParse(rawY, out int y)
                    && values.TryGetValue("WIDTH", out var rawWidth) && int.TryParse(rawWidth, out int width)
                    && values.TryGetValue("HEIGHT", out var rawHeight) && int.TryParse(rawHeight, out int height)
                    && x >= 0 && y >= 0 && width > 0 && height > 0 && (long)x + width <= 1280 && (long)y + height <= 850;
                if (enforceWindowBounds) Check("The real candidate client window fits entirely within the private desktop", fits, geometry.Output);
                else details.Add("Legacy baseline geometry (candidate bounds gate intentionally applies only after replacement): " + geometry.Output);
            }
            Check("Independent compositor screenshot is captured while the installed app is mapped", !app.HasExited && window != null && (await Command("ffmpeg", "-hide_banner", "-loglevel", "error", "-f", "x11grab", "-video_size", "1280x850", "-i", outer, "-frames:v", "1", Path.ChangeExtension(destination, ".png"))).ExitCode == 0 && new FileInfo(Path.ChangeExtension(destination, ".png")).Length > 1000);
            int beforeCloseStatus = -1;
            bool aliveAtClose = waitpid(app.Id, ref beforeCloseStatus, 1) == 0 && window != null;
            Check("The installed app is still alive immediately before the actual close request", aliveAtClose);
            if (!aliveAtClose) throw new IOException("The app exited before its close request.");
            SendDeleteWindow(ulong.Parse(window!));
            int status = -1, waited = 0;
            clock.Restart();
            while (clock.Elapsed < TimeSpan.FromSeconds(15) && waited == 0) { waited = waitpid(app.Id, ref status, 1); if (waited == 0) await Task.Delay(50); }
            Check("A real WM_DELETE request closes the normal app with an observed zero wait status", waited == app.Id && status == 0,
                $"waitpid={waited}, status={status}, errno={Marshal.GetLastPInvokeError()}");
            var defaults = new VrSettings { WorldLocked = false, OverlayAlpha = .63f, OverlayWidthMeters = 1.37f };
            bool saved = !writePreferenceFixture || defaults.TrySave(null, out _); var restored = VrSettings.Load(null);
            Check(upgrade ? "Existing nondefault machine preference file values survive the new app startup" : "The product preference API roundtrips nondefault values in this same clean XDG home", saved && !restored.WorldLocked && restored.OverlayAlpha == .63f && restored.OverlayWidthMeters == 1.37f && File.Exists(Path.Combine(appData, "vr_settings.json")));
            Check("No installer or startup wrote a launcher into the system application directory", !File.Exists("/usr/share/applications/pitcrew.desktop"));
        }
        catch (Exception error) { Check("Fresh installed startup exception", false, error.ToString()); }
        finally
        {
            if (app != null)
            {
                try
                {
                    int status = 0;
                    if (waitpid(app.Id, ref status, 1) == 0)
                    {
                        app.Kill(); var cleanupClock = Stopwatch.StartNew();
                        while (waitpid(app.Id, ref status, 1) == 0 && cleanupClock.Elapsed < TimeSpan.FromSeconds(2)) await Task.Delay(20);
                    }
                }
                catch { /* The outer runner always removes this exact owned container, including timeout paths. */ }
                app.Dispose();
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        bool success = checks.Values.All(value => value);
        File.WriteAllText(destination, JsonSerializer.Serialize(new { success, scope = "Normal per-user archive/GIO startup on an actual private XWayland desktop, native Linux filesystem and fresh uid; no game/VR hardware claim", uid, home, xdg_data_home_set = Environment.GetEnvironmentVariable("XDG_DATA_HOME") != null, data, appData, checks, details }, new JsonSerializerOptions { WriteIndented = true }));
        return success ? 0 : 1;
    }

    private static async Task<(int ExitCode, string Output)> Command(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Cannot start the isolated probe command.");
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await output + await error);
    }

    private static async Task<bool> WaitForClientPaint(string outer)
    {
        // The fixed private 1280x850 desktop has a blank dark panel here in both owned packages.
        // A mapped but unpainted window shows Weston's light wallpaper instead. This is a compositor
        // readback, not a RenderTargetBitmap or a product-side readiness flag.
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            var start = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-f", "x11grab", "-video_size", "16x16", "-i", outer + "+900,200", "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1" }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new IOException("Cannot inspect the private compositor frame.");
            var errors = process.StandardError.ReadToEndAsync(); using var pixels = new MemoryStream();
            await process.StandardOutput.BaseStream.CopyToAsync(pixels); await process.WaitForExitAsync(); await errors;
            byte[] rgb = pixels.ToArray(); int dark = 0;
            for (int offset = 0; offset + 2 < rgb.Length; offset += 3) if (rgb[offset] < 80 && rgb[offset + 1] < 80 && rgb[offset + 2] < 100) dark++;
            if (process.ExitCode == 0 && rgb.Length == 16 * 16 * 3 && dark >= 240) return true;
            await Task.Delay(100);
        }
        return false;
    }

    private static void SendDeleteWindow(ulong window)
    {
        nint display = XOpenDisplay(0);
        if (display == 0) throw new IOException("The private XWayland display is unavailable.");
        try
        {
            var message = new ClientMessage { Type = 33, Display = display, Window = window,
                MessageType = XInternAtom(display, "WM_PROTOCOLS", 0), Format = 32,
                Protocol = (long)XInternAtom(display, "WM_DELETE_WINDOW", 0) };
            if (XSendEvent(display, window, 0, 0, ref message) == 0) throw new IOException("The WM_DELETE_WINDOW event could not be sent.");
            XFlush(display);
        }
        finally { XCloseDisplay(display); }
    }
    [StructLayout(LayoutKind.Explicit, Size = 192)]
    private struct ClientMessage
    {
        [FieldOffset(0)] public int Type;
        [FieldOffset(24)] public nint Display;
        [FieldOffset(32)] public ulong Window;
        [FieldOffset(40)] public ulong MessageType;
        [FieldOffset(48)] public int Format;
        [FieldOffset(56)] public long Protocol;
    }
    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint name);
    [DllImport("libX11.so.6")] private static extern ulong XInternAtom(nint display, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int onlyIfExists);
    [DllImport("libX11.so.6")] private static extern int XSendEvent(nint display, ulong window, int propagate, long eventMask, ref ClientMessage message);
    [DllImport("libX11.so.6")] private static extern int XFlush(nint display);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(nint display);
    [DllImport("libc", SetLastError = true)] private static extern int prctl(int option, ulong arg2, ulong arg3, ulong arg4, ulong arg5);
    [DllImport("libc", SetLastError = true)] private static extern int waitpid(int pid, ref int status, int options);
}
