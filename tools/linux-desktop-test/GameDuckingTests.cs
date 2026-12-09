using System.Diagnostics;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

/// <summary>The game's real stream on a real sound server: a private PipeWire with pipewire-pulse, started by run-ducking.sh, never the desktop's.</summary>
internal static class GameDuckingTests
{
    private const string Game = "pw-play", Other = "pw-cat";

    [System.Runtime.InteropServices.DllImport("libc")] private static extern int setenv(string name, string value, int overwrite);
    [System.Runtime.InteropServices.DllImport("libc")] private static extern int unsetenv(string name);

    private static void Wave(string path)
    {
        const int rate = 48000, seconds = 120;
        using var file = new BinaryWriter(File.Create(path));
        void Text(string text) => file.Write(System.Text.Encoding.ASCII.GetBytes(text));
        Text("RIFF"); file.Write(36 + rate * seconds * 2); Text("WAVEfmt "); file.Write(16); file.Write((short)1); file.Write((short)1);
        file.Write(rate); file.Write(rate * 2); file.Write((short)2); file.Write((short)16); Text("data"); file.Write(rate * seconds * 2);
        file.Write(new byte[rate * seconds * 2]);
    }

    private static Process Play(string tool, string wave)
    {
        var start = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        if (tool == Other) start.ArgumentList.Add("--playback");
        start.ArgumentList.Add(wave);
        return Process.Start(start)!;
    }

    private static PulseMixer.Stream? Find(PulseMixer mixer, string name) => mixer.Streams()?.FirstOrDefault(s => s.Names.Contains(name, StringComparer.OrdinalIgnoreCase));
    private static float Level(PulseMixer mixer, string name) => Find(mixer, name) is { } stream ? PulseMixer.ToLinear(stream.Volume[0]) : -1;
    private static async Task<bool> Until(Func<bool> condition, int milliseconds = 8000)
    {
        for (int i = 0; i < milliseconds / 20 && !condition(); i++) await Task.Delay(20);
        return condition();
    }
    private static bool Near(float value, float expected, float margin = .015f) => Math.Abs(value - expected) <= margin;
    private static void End(Process process) { try { process.Kill(); process.WaitForExit(2000); } catch (InvalidOperationException) { } process.Dispose(); }

    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        var names = PulseMixer.Names(0, @"C:\Games\AMS2AVX.exe", null);
        check("A Proton game is found under its Windows file name", names.Contains("AMS2AVX", StringComparer.OrdinalIgnoreCase) && LinuxDesktopHost.GameProcessesFor("AMS2").Any(n => names.Contains(n, StringComparer.OrdinalIgnoreCase)), string.Join(",", names));
        check("A path and an application name count too", PulseMixer.Names(0, "/opt/game/BeamNG.drive.x64", "Other").Contains("BeamNG.drive.x64") && PulseMixer.Names(0, null, "acs.exe").Contains("acs"), null);
        check("Every game has its process names; no game none", new[] { "AMS2", "AC", "ACC", "RR", "LMU", "BNG", "DR2", "RBR", "ACR", "ACE" }.All(g => LinuxDesktopHost.GameProcessesFor(g).Count > 0) && LinuxDesktopHost.GameProcessesFor("").Count == 0, null);

        var wave = Path.Combine(fixture, "silence.wav");
        Wave(wave);
        var state = Path.Combine(fixture, "game_volume.json");
        using var mixer = new PulseMixer(_ => { });
        var game = Play(Game, wave); var other = Play(Other, wave);
        check("Both streams play on the private server", await Until(() => Find(mixer, Game) != null && Find(mixer, Other) != null), string.Join(" | ", mixer.Streams()?.Select(s => string.Join("/", s.Names)) ?? ["no server"]));
        var own = Find(mixer, Game)!;
        mixer.SetVolume(own.Index, own.Volume.Select(_ => PulseMixer.FromLinear(.8)).ToArray());
        mixer.Finish();
        check("The test can set a level and read it back", await Until(() => Near(Level(mixer, Game), .8f)), Level(mixer, Game).ToString());

        var audible = false; var diagnostics = new List<string>();
        var ducker = new GameAudioDucker(state) { CoachAudible = () => audible, GameProcesses = () => [Game], Depth = .5f };
        ducker.OnDiagnostic += message => { lock (diagnostics) diagnostics.Add(message); };
        await Task.Delay(1500);
        check("Switched off it does not touch the sound server", diagnostics.Count == 0, string.Join("|", diagnostics));
        ducker.Enabled = true;
        check("It finds the game by its process", await Until(() => { lock (diagnostics) return diagnostics.Any(d => d.Contains("found", StringComparison.Ordinal)); }), string.Join("|", diagnostics));
        check("While nobody speaks the game stays at its level", Near(Level(mixer, Game), .8f), Level(mixer, Game).ToString());

        var otherBefore = Level(mixer, Other);
        var samples = new List<float>();
        audible = true;
        var clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 600) { samples.Add(Level(mixer, Game)); await Task.Delay(10); }
        var distinct = samples.Distinct().Count();
        check("Down takes under half a second to half the level", Near(samples[^1], .4f, .02f), string.Join(" ", samples.Take(12).Select(s => s.ToString("0.00"))));
        check("In steps, never up on the way down", distinct >= 5 && samples.Zip(samples.Skip(1)).All(pair => pair.Second <= pair.First + .005f), $"{distinct} levels");
        check("The depth is written to file before the first step, so a crash can put it back", File.Exists(state) && File.ReadAllText(state).Contains(Game, StringComparison.Ordinal), null);
        check("Another program stays as it was", Near(Level(mixer, Other), otherBefore, .001f), Level(mixer, Other).ToString());

        audible = false;
        await Task.Delay(300);
        check("It holds through the gap between two lines", Near(Level(mixer, Game), .4f, .03f), Level(mixer, Game).ToString());
        check("Then comes back to the game's own level", await Until(() => Near(Level(mixer, Game), .8f), 3000), Level(mixer, Game).ToString());
        check("Nothing left to put back then", await Until(() => !File.Exists(state), 1000), null);

        var moved = Find(mixer, Game)!;
        mixer.SetVolume(moved.Index, moved.Volume.Select(_ => PulseMixer.FromLinear(.6)).ToArray());
        mixer.Finish();
        await Task.Delay(2400);
        audible = true;
        check("A level the driver set between lines is the new level", await Until(() => Near(Level(mixer, Game), .3f, .02f), 2000), Level(mixer, Game).ToString());
        audible = false;
        check("And it comes back to that one", await Until(() => Near(Level(mixer, Game), .6f), 3500), Level(mixer, Game).ToString());

        audible = true;
        await Until(() => Near(Level(mixer, Game), .3f, .02f), 2000);
        audible = false;
        ducker.Dispose();
        check("Closing PitCrew during a line puts the level back at once", await Until(() => Near(Level(mixer, Game), .6f), 800), Level(mixer, Game).ToString());
        check("And leaves nothing behind", !File.Exists(state), null);

        // A crash while the game was down: the stream is low, and only the file knows its level
        var low = Find(mixer, Game)!;
        mixer.SetVolume(low.Index, low.Volume.Select(_ => PulseMixer.FromLinear(.2)).ToArray());
        mixer.Finish();
        File.WriteAllText(state, $"{{\"{Game}\":0.7}}");
        using (var after = new GameAudioDucker(state) { GameProcesses = () => [Game], Depth = .5f })
        {
            check("The next start puts a game left low back, even with ducking off", await Until(() => Near(Level(mixer, Game), .7f), 4000), Level(mixer, Game).ToString());
            check("And clears the note", await Until(() => !File.Exists(state), 1000), null);
        }

        var gone = new GameAudioDucker(state) { CoachAudible = () => true, GameProcesses = () => [Game], Depth = .5f, Enabled = true };
        await Until(() => Near(Level(mixer, Game), .35f, .02f), 4000);
        End(game);
        await Task.Delay(1400);
        var replacement = Play(Game, wave);
        check("A game that leaves and comes back during a line is found again and goes down", await Until(() => Level(mixer, Game) is > 0 and < .9f, 5000), Level(mixer, Game).ToString());
        gone.Dispose();
        End(replacement); End(other);

        setenv("PULSE_SERVER", "unix:/nonexistent/pitcrew", 1); // the client library reads the native environment, which .NET's call does not change
        var quiet = new List<string>();
        var none = new GameAudioDucker(Path.Combine(fixture, "none.json")) { CoachAudible = () => true, GameProcesses = () => [Game], Enabled = true };
        none.OnDiagnostic += message => { lock (quiet) quiet.Add(message); };
        check("Without a sound server it says so once and goes on", await Until(() => { lock (quiet) return quiet.Any(q => q.Contains("no sound server", StringComparison.Ordinal)); }, 4000), string.Join("|", quiet));
        await Task.Delay(1500);
        lock (quiet) check("Once", quiet.Count == 1, string.Join("|", quiet));
        var closing = Stopwatch.StartNew();
        none.Dispose();
        check("And closes without waiting for it", closing.ElapsedMilliseconds < 1600, closing.ElapsedMilliseconds.ToString());
        unsetenv("PULSE_SERVER");
    }
}
