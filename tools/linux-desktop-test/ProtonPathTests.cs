using System;
using System.IO;
using PitCrewSharp.Core.Install;

internal static class ProtonPathTests
{
    // Pure path resolution: no Wine process, Steam discovery, game or hardware is needed.
    public static void Run(string fixture, Action<string, bool, string?> check)
    {
        var prefix = Path.Combine(fixture, "path-validation-prefix");
        var drive = Path.GetFullPath(Path.Combine(prefix, "drive_c"));
        Directory.CreateDirectory(drive);

        void Resolve(string name, string path, string? expected)
        {
            try
            {
                var actual = ProtonPaths.Resolve(path, prefix);
                check(name, actual == expected, actual == expected ? null : "Unexpected resolved path.");
            }
            catch (Exception error) { check(name, false, error.GetType().Name); }
        }

        Resolve("A native rooted path containing NUL is rejected without throwing", Path.DirectorySeparatorChar + "bad\0folder", null);
        Resolve("A Windows drive path containing NUL is rejected without throwing", "C:\\bad\0folder", null);
        Resolve("A quoted Windows path containing NUL is rejected without throwing", "\"C:\\bad\0folder\"", null);
        Resolve("A relative path containing NUL remains rejected", "bad\0folder", null);
        var native = Path.DirectorySeparatorChar + "pitcrew native path";
        Resolve("A valid native rooted path is normalized", native, Path.GetFullPath(native));
        Resolve("A valid quoted Windows path resolves inside its prefix", "\"C:\\folder with spaces\"", Path.Combine(drive, "folder with spaces"));
        Resolve("Windows path traversal outside the prefix remains rejected", "C:\\..\\outside", null);
    }
}
