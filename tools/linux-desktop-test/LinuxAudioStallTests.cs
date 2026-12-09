using System.Diagnostics;
using System.Reflection;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

/// <summary>A sound server that never answers must cost a bounded wait, never the caller's thread: the host locks its state around these calls.</summary>
internal static class LinuxAudioStallTests
{
    private static readonly Type Native = typeof(AudioDevices).Assembly.GetType("PitCrewSharp.Services.SdlNative")!;

    private static T Call<T>(Func<T> call, Action<T>? abandon, TimeSpan limit)
    {
        var method = Native.GetMethod("RunAudio", BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(typeof(T));
        try { return (T)method.Invoke(null, [call, abandon, limit])!; }
        catch (TargetInvocationException ex) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException!).Throw(); throw; }
    }

    private static (bool Refused, long Milliseconds) Attempt(Action action)
    {
        var clock = Stopwatch.StartNew();
        try { action(); return (false, clock.ElapsedMilliseconds); }
        catch (InvalidOperationException) { return (true, clock.ElapsedMilliseconds); }
    }

    public static async Task Notice(string fixture, Action<string, bool, string?> check)
    {
        foreach (var language in new[] { "en", "nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt" })
        {
            LocalizationService.Instance.SetLanguage(language);
            var stalled = L.Get("ui.sound.stalled"); var back = L.Get("ui.sound.back");
            check($"The sound notice exists in {language}", stalled != "ui.sound.stalled" && back != "ui.sound.back" && (language == "en" || (stalled != English[0] && back != English[1])), stalled);
            if (language == "en") { English[0] = stalled; English[1] = back; }
        }
        LocalizationService.Instance.SetLanguage("en");
        await using var host = new LinuxDesktopHost(Path.Combine(fixture, "sound-notice"), offline: true);
        var lines = new List<string>();
        host.CoachMessage += line => { lock (lines) lines.Add(line.Text); };
        using var release = new ManualResetEventSlim();
        Attempt(() => Call(() => { release.Wait(); return 1; }, null, TimeSpan.FromMilliseconds(100)));
        bool Saw(string key) { lock (lines) return lines.Count(l => l == L.Get(key)) == 1; }
        for (var i = 0; i < 200 && !Saw("ui.sound.stalled"); i++) await Task.Delay(10);
        check("A sound stall shows one notice", Saw("ui.sound.stalled"), string.Join(" | ", lines));
        check("The app knows sound is off", AudioDevices.SoundStalled, null);
        release.Set();
        for (var i = 0; i < 200 && !Saw("ui.sound.back"); i++) await Task.Delay(10);
        check("Sound coming back shows one notice", Saw("ui.sound.back") && !AudioDevices.SoundStalled, string.Join(" | ", lines));
    }

    private static readonly string[] English = ["", ""];

    public static void Run(Action<string, bool, string?> check)
    {
        check("Audio call returns its result", Call(() => 7, null, TimeSpan.FromSeconds(5)) == 7, null);
        var typed = Attempt(() => Call<int>(() => throw new InvalidOperationException("no device"), null, TimeSpan.FromSeconds(5)));
        check("Audio call failure keeps its own error", typed.Refused, null);

        using var release = new ManualResetEventSlim();
        var abandoned = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = Attempt(() => Call(() => { release.Wait(); return 42; }, abandoned.SetResult, TimeSpan.FromMilliseconds(200)));
        check("A stalled audio call gives its caller back within the limit", stalled.Refused && stalled.Milliseconds < 2000, $"{stalled}");

        var ran = false;
        var refused = Attempt(() => Call(() => { ran = true; return 1; }, null, TimeSpan.FromSeconds(5)));
        check("Sound is refused at once while a call is stalled", refused.Refused && refused.Milliseconds < 100 && !ran, $"{refused} ran={ran}");
        var listing = Stopwatch.StartNew();
        check("The device list stays empty and instant while a call is stalled", AudioDevices.OutputCount == 0 && AudioDevices.InputCount == 0 && listing.ElapsedMilliseconds < 100, $"{listing.ElapsedMilliseconds} ms");

        release.Set();
        check("A device that opens late is handed back to be closed", abandoned.Task.Wait(5000) && abandoned.Task.Result == 42, null);
        var recovered = 0;
        for (var i = 0; i < 100 && recovered == 0; i++)
        {
            try { recovered = Call(() => 3, null, TimeSpan.FromSeconds(5)); }
            catch (InvalidOperationException) { Thread.Sleep(10); }
        }
        check("Sound works again once the stalled call returns", recovered == 3, null);
    }
}
