using System.Diagnostics;
using System.Reflection;
using PitCrewSharp.Services;

internal static class NativePipeTests
{
    public static async Task Run(Action<string, bool, string?> check)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        string fixture = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "vr-pipe-fixtures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixture);
        string Helper(string mode)
        {
            string directory = Path.Combine(fixture, mode); Directory.CreateDirectory(directory);
            static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'") + "'";
            File.WriteAllText(Path.Combine(directory, "pitcrew-vr-host"), "#!/bin/sh\nexec dotnet " + Quote(Assembly.GetExecutingAssembly().Location) + " --fake-native-host " + Quote(mode) + " \"$@\"\n");
            File.SetUnixFileMode(Path.Combine(directory, "pitcrew-vr-host"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.WriteAllText(Path.Combine(directory, "libopenvr_api.so"), "explicit fake client placeholder; never loaded");
            return directory;
        }
        static bool Alive(int? pid) => pid is { } value && Directory.Exists("/proc/" + value);
        static int RecordedPid(string directory) => int.Parse(File.ReadAllText(Path.Combine(directory, "owned-child.pid")));
        foreach (string mode in new[] { "bad-magic", "wrong-sequence", "oversized-reply" })
        {
            string directory = Helper(mode);
            await using var backend = new LinuxVrProcessBackend(directory, TimeSpan.FromMilliseconds(350));
            bool rejected = false;
            try { await backend.StartAsync(new(), 4, CancellationToken.None); } catch (InvalidDataException) { rejected = true; }
            check("Real child/mock protocol: " + mode + " fails before unbounded allocation and retires only its child",
                rejected && backend.ProcessId == null && !Alive(RecordedPid(directory)), null);
        }
        string healthy = Helper("stderr-flood");
        await using (var backend = new LinuxVrProcessBackend(healthy, TimeSpan.FromSeconds(1)))
        {
            await backend.StartAsync(new(), 7, CancellationToken.None);
            int pid = backend.ProcessId!.Value;
            var events = await backend.PollAsync(CancellationToken.None);
            await backend.SubmitFrameAsync(false, [1, 2, 3, 4], 1, 1, 7, CancellationToken.None);
            byte[] oversizedPoolBuffer = new byte[64]; Array.Fill(oversizedPoolBuffer, (byte)0xcd);
            new byte[] { 5, 6, 7, 8 }.CopyTo(oversizedPoolBuffer, 0);
            await backend.SubmitFrameAsync(false, oversizedPoolBuffer, 1, 1, 7, CancellationToken.None);
            byte[] framePayload = File.ReadAllBytes(Path.Combine(healthy, "last-frame-payload.bin"));
            check("Real child/mock protocol: only logical frame bytes cross the pipe, excluding pooled slack canaries",
                framePayload.Length == 20 && framePayload.AsSpan(16).SequenceEqual(new byte[] { 5, 6, 7, 8 }), null);
            await backend.CancelKeyboardAsync(7, 12345, CancellationToken.None);
            byte[] canceledKeyboard = File.ReadAllBytes(Path.Combine(healthy, "last-keyboard-cancel.bin"));
            check("Real child/mock protocol: owned keyboard cancellation carries exact generation and request identity",
                canceledKeyboard.Length == 16 && BitConverter.ToInt64(canceledKeyboard) == 7 && BitConverter.ToInt64(canceledKeyboard, 8) == 12345, null);
            await backend.ClearContentAsync(8, CancellationToken.None);
            check("Real child/mock protocol: framed request/response works while native stderr exceeds a pipe buffer", events.HudActive && events.DashboardActive && Alive(pid), null);
            await backend.StopAsync(CancellationToken.None);
            check("Real child/mock protocol: a normal stop acknowledges then reaps the exact helper PID", backend.ProcessId == null && !Alive(pid), null);
        }
        string oldAck = Helper("old-clear-ack");
        await using (var backend = new LinuxVrProcessBackend(oldAck, TimeSpan.FromSeconds(1)))
        {
            await backend.StartAsync(new(), 3, CancellationToken.None);
            bool rejected = false;
            try { await backend.ClearContentAsync(4, CancellationToken.None); } catch (InvalidDataException) { rejected = true; }
            check("Real child/mock protocol: stale native clear acknowledgement cannot satisfy the privacy barrier", rejected && backend.ProcessId == null && !Alive(RecordedPid(oldAck)), null);
        }
        string keyboardEvent = Helper("keyboard-event");
        await using (var backend = new LinuxVrProcessBackend(keyboardEvent, TimeSpan.FromSeconds(1)))
        {
            await backend.StartAsync(new(), 9, CancellationToken.None);
            var events = await backend.PollAsync(CancellationToken.None);
            check("Real child/mock protocol: keyboard reply preserves both profile generation and request identity",
                events.Keyboard.Count == 1 && events.Keyboard[0] is { Generation: 9, RequestId: 777, Text: "fixture keyboard" }, null);
        }
        string leaveEvent = Helper("leave-event");
        await using (var backend = new LinuxVrProcessBackend(leaveEvent, TimeSpan.FromSeconds(1)))
        {
            await backend.StartAsync(new(), 9, CancellationToken.None);
            var events = await backend.PollAsync(CancellationToken.None);
            check("Real child/mock protocol: a compositor leave message remains a typed input event",
                events.Input.Count == 1 && events.Input[0] is { Kind: LinuxVrDashboardInputKind.Leave, Generation: 9 }, null);
        }
        foreach (string hangingMode in new[] { "hang-poll", "half-header" })
        {
        string hanging = Helper(hangingMode);
        using var unrelated = Process.Start(new ProcessStartInfo("/bin/sleep") { UseShellExecute = false, ArgumentList = { "20" } })!;
        try
        {
            await using var backend = new LinuxVrProcessBackend(hanging, TimeSpan.FromMilliseconds(220));
            await backend.StartAsync(new(), 1, CancellationToken.None);
            int pid = backend.ProcessId!.Value; var clock = Stopwatch.StartNew();
            bool timedOut = false;
            try { await backend.PollAsync(CancellationToken.None); } catch (OperationCanceledException) { timedOut = true; }
            check("Real child/mock protocol: " + hangingMode + " has a bounded timeout and owned-process kill", timedOut && clock.Elapsed < TimeSpan.FromSeconds(2) && !Alive(pid) && backend.ProcessId == null, null);
            check("Real child/mock protocol: retiring " + hangingMode + " leaves an independent local process untouched", !unrelated.HasExited, null);
        }
        finally { if (!unrelated.HasExited) unrelated.Kill(); await unrelated.WaitForExitAsync(); }
        }
        foreach (string mode in new[] { "trailing-poll", "oversized-event-count" })
        {
            string directory = Helper(mode);
            var backend = new LinuxVrProcessBackend(directory, TimeSpan.FromSeconds(1));
            await using var service = new LinuxVrOverlayService(backend);
            await service.StartAsync();
            var elapsed = Stopwatch.StartNew();
            while ((service.IsSessionActive || backend.ProcessId != null) && elapsed.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(10);
            check("Real child/mock protocol: " + mode + " stops service polling and cannot leave a live helper",
                !service.IsSessionActive && backend.ProcessId == null && !Alive(RecordedPid(directory)) && service.Status.Kind == LinuxVrStatusKind.Error, null);
        }
        string invalidText = Helper("malformed-utf8");
        await using (var backend = new LinuxVrProcessBackend(invalidText, TimeSpan.FromSeconds(1)))
        {
            await backend.StartAsync(new(), 9, CancellationToken.None);
            string? message = null;
            try { await backend.PollAsync(CancellationToken.None); } catch (InvalidDataException error) { message = error.Message; }
            check("Real child/mock protocol: malformed keyboard UTF8 retires its child without exposing input bytes",
                message == "Invalid VR keyboard text encoding." && backend.ProcessId == null && !Alive(RecordedPid(invalidText)), null);
        }
        string unavailable = Helper("native-error");
        await using (var backend = new LinuxVrProcessBackend(unavailable, TimeSpan.FromSeconds(1)))
        {
            bool explicitError = false;
            try { await backend.StartAsync(new(), 1, CancellationToken.None); }
            catch (LinuxVrException error) { explicitError = error.Kind == LinuxVrStatusKind.HeadsetUnavailable && error.NativeError == 108; }
            check("Real child/mock protocol: the simulated native error preserves its typed status and numeric cause", explicitError && backend.ProcessId == null && !Alive(RecordedPid(unavailable)), null);
        }
    }
}
