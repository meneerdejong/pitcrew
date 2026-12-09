namespace PitCrewSharp.LinuxApp;

/// <summary>Reserve a private data and home environment before any smoke host or app data is opened.</summary>
internal static class SmokeIsolation
{
    internal static async Task WriteNewTextAsync(string path, string text)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
        await using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false));
        await writer.WriteAsync(text);
    }

    internal static bool Prepare(string[] arguments, out string? root, out string? error)
    {
        root = null;
        error = null;
        var smokeIndex = Array.IndexOf(arguments, "--smoke-test");
        if (smokeIndex < 0) return true;
        // Refuse before changing the environment or touching any app-data path, regardless of option order.
        if (Array.IndexOf(arguments, "--data-root") >= 0)
        { error = "--smoke-test cannot be combined with --data-root."; return false; }
        if (arguments.Count(arg => arg == "--smoke-test") != 1 || smokeIndex + 1 >= arguments.Length ||
            string.IsNullOrWhiteSpace(arguments[smokeIndex + 1]) || arguments[smokeIndex + 1].StartsWith("--", StringComparison.Ordinal))
        { error = "--smoke-test requires one report path."; return false; }
        try
        {
            var directory = Directory.CreateTempSubdirectory("pitcrew-smoke-");
            root = directory.FullName;
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string home = Path.Combine(root, "home"), data = Path.Combine(root, "xdg-data"),
                config = Path.Combine(root, "xdg-config"), cache = Path.Combine(root, "xdg-cache"),
                state = Path.Combine(root, "xdg-state"), logs = Path.Combine(root, "logs");
            foreach (var path in new[] { home, data, config, cache, state, logs })
            {
                Directory.CreateDirectory(path);
                if (OperatingSystem.IsLinux())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", data);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", config);
            Environment.SetEnvironmentVariable("XDG_CACHE_HOME", cache);
            Environment.SetEnvironmentVariable("XDG_STATE_HOME", state);
            Environment.SetEnvironmentVariable("PITCREW_LOG_DIR", logs);
            // XDG_RUNTIME_DIR is intentionally preserved: the active Wayland/Pulse sockets live there.
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = "Could not prepare a private smoke environment.";
            return false;
        }
    }
}
