// Real Linux integration checks: PulseAudio monitor/remap-source, SDL2 native virtual wheel, and an Xvfb keyboard.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.Wave;
using PitCrewSharp.Services;

if (!OperatingSystem.IsLinux()) { Console.Error.WriteLine("This test requires Linux, real PulseAudio and SDL2. It does not substitute silent audio."); return 2; }
if (args.Contains("--no-audio"))
{
    bool refused = false;
    int outputCount = AudioDevices.OutputCount, inputCount = AudioDevices.InputCount;
    using var output = AudioDevices.CreateOutput();
    try { output.Init(new Tone(.1)); output.Play(); } catch (InvalidOperationException) { refused = true; }
    Console.WriteLine($"Unavailable backend: outputs {outputCount}, inputs {inputCount}, open refused {refused}");
    return outputCount == 0 && inputCount == 0 && refused ? 0 : 1;
}
string? Argument(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
string evidence = Argument("--evidence") ?? Path.Combine(Environment.CurrentDirectory, ".review-evidence", "linux-audio");
Directory.CreateDirectory(evidence);
Environment.SetEnvironmentVariable(AppLog.FolderVariable, Path.Combine(evidence, "logs"));
if (args.Contains("--default-mic-child")) return await DefaultMicrophoneTests.RunChild(evidence);
int passed = 0, failed = 0;
void Check(string name, bool value) { Console.WriteLine($"{(value ? "PASS" : "FAIL")} {name}"); if (value) passed++; else failed++; }
async Task<bool> Until(Func<bool> condition, int milliseconds = 2000)
{
    var clock = Stopwatch.StartNew();
    while (!condition() && clock.ElapsedMilliseconds < milliseconds) await Task.Delay(10);
    return condition();
}
TaskCompletionSource<StoppedEventArgs> Stopped() => new(TaskCreationOptions.RunContinuationsAsynchronously);
try
{
    foreach (string backend in new[] { "pitcrew_missing_backend", "dummy" })
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(Tone).Assembly.Location);
        start.ArgumentList.Add("--no-audio"); start.Environment["SDL_AUDIODRIVER"] = backend;
        using var child = Process.Start(start) ?? throw new IOException("Cannot start unavailable-device regression");
        await child.WaitForExitAsync();
        Check($"{backend}: device lists stay safe and opening audio reports the backend error", child.ExitCode == 0);
    }
    var bytesMethod = typeof(AudioDevices).Assembly.GetType("PitCrewSharp.Services.LinuxAudio")!.GetMethod("Bytes", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
    Check("96kHz eight-channel float buffers do not overflow at one second", (int)bytesMethod.Invoke(null, new object[] { WaveFormat.CreateIeeeFloatWaveFormat(96000, 8), 1000 })! == 3072000);
    int outputs = AudioDevices.OutputCount, inputs = AudioDevices.InputCount;
    Native.SDL_GetVersion(out var sdlVersion);
    string sdlVersionText = $"{sdlVersion.Major}.{sdlVersion.Minor}.{sdlVersion.Patch}";
    string loadedSdl = string.Join(Environment.NewLine, File.ReadLines("/proc/self/maps").Where(line => line.Contains("libSDL2-2.0.so.0")));
    File.WriteAllText(Path.Combine(evidence, "loaded-sdl-runtime.txt"), $"SDL2 {sdlVersionText}{Environment.NewLine}{loadedSdl}{Environment.NewLine}");
    Console.WriteLine($"Loaded SDL2 {sdlVersionText}: {loadedSdl.Split('\n').FirstOrDefault()}");
    Check("the private fixed SDL2 2.32.10 runtime is actually loaded beside the test", sdlVersionText == "2.32.10" && loadedSdl.Contains(Path.Combine(AppContext.BaseDirectory, "libSDL2-2.0.so.0")));
    Console.WriteLine("Outputs: " + string.Join(" | ", Enumerable.Range(0, outputs).Select(AudioDevices.OutputName)));
    Console.WriteLine("Inputs: " + string.Join(" | ", Enumerable.Range(0, inputs).Select(AudioDevices.InputName)));
    Check("real SDL outputs and microphones are enumerated", outputs > 0 && inputs > 0);
    Check("PulseAudio is the native backend", Marshal.PtrToStringUTF8(Native.SDL_GetCurrentAudioDriver()) == "pulseaudio");
    bool invalidDevice = false;
    using (var invalid = AudioDevices.CreateInput(int.MaxValue, new WaveFormat(48000, 16, 1)))
        try { invalid.StartRecording(); } catch (ArgumentOutOfRangeException) { invalidDevice = true; }
    Check("an unavailable microphone reports an error instead of silent capture", invalidDevice);

    using (var capture = AudioDevices.CreateInput(-1, new WaveFormat(48000, 16, 1), 20))
    using (var output = AudioDevices.CreateOutput(-1, 80, 3))
    using (var pcm = new MemoryStream())
    {
        var completed = Stopped();
        int captureEvents = 0;
        capture.RecordingStopped += (_, e) => Console.WriteLine("Capture stopped: " + (e.Exception?.ToString() ?? "clean"));
        capture.DataAvailable += (_, e) => { lock (pcm) pcm.Write(e.Buffer, 0, e.BytesRecorded); Interlocked.Increment(ref captureEvents); };
        output.PlaybackStopped += (_, e) => completed.TrySetResult(e);
        capture.StartRecording();
        await Task.Delay(150);
        output.Init(new Tone(1.0)); output.Play();
        var stopped = await completed.Task.WaitAsync(TimeSpan.FromSeconds(6));
        await Task.Delay(500); capture.StopRecording();
        byte[] bytes; lock (pcm) bytes = pcm.ToArray();
        var samples = new double[bytes.Length / 2];
        for (int i = 0; i < samples.Length; i++) samples[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i * 2)) / 32768.0;
        double peak = samples.Select(Math.Abs).DefaultIfEmpty().Max();
        double bestCoherence = 0;
        const int window = 9600;
        for (int start = 0; start + window <= samples.Length; start += 2400)
        {
            double sine = 0, cosine = 0, power = 0;
            for (int n = 0; n < window; n++)
            {
                double value = samples[start + n], phase = 2 * Math.PI * 440 * n / 48000;
                sine += value * Math.Sin(phase); cosine += value * Math.Cos(phase); power += value * value;
            }
            if (power > 1) bestCoherence = Math.Max(bestCoherence, (sine * sine + cosine * cosine) / window / power);
        }
        using (var wav = new WaveFileWriter(Path.Combine(evidence, "pulse-loopback-440hz.wav"), capture.WaveFormat)) wav.Write(bytes, 0, bytes.Length);
        Check("capture receives real PCM buffers", captureEvents > 5 && bytes.Length > 48000);
        Check($"speaker-to-monitor PCM preserves the 440 Hz tone (peak {peak:F3}, coherence {bestCoherence:F3})", peak > .15 && bestCoherence > .35);
        Check("natural playback ends without an exception", stopped.Exception == null && output.PlaybackState == PlaybackState.Stopped);
        int afterStop = captureEvents; await Task.Delay(120);
        Check("microphone stops producing buffers before StopRecording returns", captureEvents == afterStop);
        capture.StartRecording(); await Until(() => captureEvents > afterStop); capture.StopRecording();
        Console.WriteLine($"Capture reopen: events before {afterStop}, after {captureEvents}");
        Check("the microphone can be reopened after a stop", captureEvents > afterStop);
        capture.StartRecording(); await Task.Delay(80); capture.Dispose();
        int afterDispose = captureEvents; await Task.Delay(100);
        Check("disposing an active microphone closes capture", captureEvents == afterDispose);
    }

    using (var output = AudioDevices.CreateOutput(-1, 60, 2))
    {
        using var monitor = AudioDevices.CreateInput(-1, new WaveFormat(48000, 16, 1), 20);
        using var observed = new MemoryStream();
        monitor.DataAvailable += (_, e) => { lock (observed) observed.Write(e.Buffer, 0, e.BytesRecorded); };
        monitor.StartRecording();
        int stops = 0;
        var completed = Stopped();
        output.PlaybackStopped += (_, e) => { Interlocked.Increment(ref stops); completed.TrySetResult(e); };
        output.Init(new Tone(30)); output.Play();
        await Until(() => { lock (observed) return observed.Length > 48000; });
        output.Pause(); Check("native output pauses", output.PlaybackState == PlaybackState.Paused);
        await Task.Delay(60); output.Play(); Check("native output resumes", output.PlaybackState == PlaybackState.Playing);
        var clock = Stopwatch.StartNew(); output.Stop();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Console.WriteLine($"Long-stream stop: {clock.Elapsed.TotalMilliseconds:F0}ms, state {output.PlaybackState}, stopped events {stops}");
        Check("stopping a long PCM stream is bounded", clock.Elapsed < TimeSpan.FromSeconds(1.2) && output.PlaybackState == PlaybackState.Stopped && stops == 1);
        byte[] before; lock (observed) before = observed.ToArray();
        await Task.Delay(750); monitor.StopRecording();
        byte[] after; lock (observed) after = observed.ToArray();
        double livePeak = 0, tailPower = 0;
        for (int i = 0; i + 1 < before.Length; i += 2) livePeak = Math.Max(livePeak, Math.Abs(BinaryPrimitives.ReadInt16LittleEndian(before.AsSpan(i)) / 32768.0));
        int tailStart = Math.Max(0, after.Length - 19200), tailSamples = (after.Length - tailStart) / 2;
        for (int i = tailStart; i + 1 < after.Length; i += 2) tailPower += Math.Pow(BinaryPrimitives.ReadInt16LittleEndian(after.AsSpan(i)) / 32768.0, 2);
        double tailRms = Math.Sqrt(tailPower / Math.Max(1, tailSamples));
        Check($"cancelling real playback cuts the measured loopback to silence (tail RMS {tailRms:F4})",
            livePeak > .15 && after.Length - before.Length >= 24000 && tailRms < .01);
        output.Dispose(); output.Dispose(); Check("audio disposal is repeatable", output.PlaybackState == PlaybackState.Stopped);
    }

    using (var output = AudioDevices.CreateOutput(-1, 60, 2))
    {
        int stops = 0;
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = Stopped();
        output.PlaybackStopped += (_, e) =>
        {
            if (Interlocked.Increment(ref stops) == 1)
            {
                output.Init(new Tone(.4)); output.Play(); restarted.TrySetResult();
            }
            else completed.TrySetResult(e);
        };
        output.Init(new Tone(30)); output.Play(); await Task.Delay(80); output.Stop();
        await restarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var stopped = await completed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Check("a stopped handler can restart output without the old Stop closing its device", stops == 2 && stopped.Exception == null);
    }

    using (var input = AudioDevices.CreateInput(-1, new WaveFormat(48000, 16, 1), 20))
    {
        int stops = 0, events = 0;
        input.DataAvailable += (_, _) => Interlocked.Increment(ref events);
        input.RecordingStopped += (_, e) =>
        {
            Console.WriteLine("Restart capture stopped: " + (e.Exception?.ToString() ?? "clean"));
            if (Interlocked.Increment(ref stops) == 1) input.StartRecording();
        };
        input.StartRecording(); await Task.Delay(100); input.StopRecording();
        int atRestart = events;
        Check("a stopped handler can reopen capture without the old stop closing it", await Until(() => events > atRestart));
        input.StopRecording();
    }

    foreach (int bits in new[] { 16, 32 })
    {
        var format = new WaveFormatExtensible(48000, bits, 1);
        var pcm = new byte[4800 * bits / 8];
        for (int i = 0; i < 4800; i++)
        {
            double value = Math.Sin(2 * Math.PI * 440 * i / 48000) * .3;
            if (bits == 16) BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)(value * 32767));
            else BinaryPrimitives.WriteSingleLittleEndian(pcm.AsSpan(i * 4), (float)value);
        }
        using var memory = new MemoryStream();
        using (var writer = new WaveFileWriter(memory, format)) writer.Write(pcm, 0, pcm.Length);
        using var reader = new WaveFileReader(new MemoryStream(memory.ToArray()));
        using var output = AudioDevices.CreateOutput(-1, 80, 3);
        var completed = Stopped(); output.PlaybackStopped += (_, e) => completed.TrySetResult(e);
        output.Init(reader); output.Play();
        Check($"a real extensible {bits}-bit WAV plays through native SDL", reader.WaveFormat.Encoding == WaveFormatEncoding.Extensible
            && (await completed.Task.WaitAsync(TimeSpan.FromSeconds(6))).Exception == null);
    }

    string? mp3 = Argument("--mp3") ?? Environment.GetEnvironmentVariable("PITCREW_TEST_MP3");
    if (mp3 == null || !File.Exists(mp3)) throw new InvalidOperationException("Pass --mp3 with a real encoded sine fixture; MP3 coverage may not be silently skipped.");
    using (var decoder = AudioDevices.OpenMp3(mp3))
    {
        var data = new byte[16384]; int read = decoder.Read(data, 0, data.Length);
        Check("managed MP3 decoder produces float PCM on Linux", read > 0 && decoder.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat && decoder.Length > 0);
        decoder.Position = 0;
        using var output = AudioDevices.CreateOutput(-1, 80, 3);
        var completed = Stopped(); output.PlaybackStopped += (_, e) => completed.TrySetResult(e);
        output.Init(decoder); output.Play();
        Check("decoded MP3 plays through the real native backend", (await completed.Task.WaitAsync(TimeSpan.FromSeconds(6))).Exception == null);
    }

    string? originalSession = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
    string? originalWayland = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
    try
    {
        Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", "wayland");
        LinuxKeyboardInput.ReleaseAll();
        using var ptt = new PushToTalkService(); ptt.StartListening();
        Check("Wayland does not claim global keyboard access", !LinuxKeyboardInput.HasGlobalKeyboard);
        LinuxKeyboardInput.ReportKey("V", true);
        Check("focused frontend key presses reach PTT", await Until(() => ptt.IsPressed));
        LinuxKeyboardInput.ReleaseAll();
        Check("focus loss releases PTT", await Until(() => !ptt.IsPressed));
        var key = new TaskCompletionSource<(string, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
        ptt.StartKeyCapture((name, code) => key.TrySetResult((name, code)));
        LinuxKeyboardInput.ReportKey("F8", true);
        Check("focused keyboard binding captures the actual key", await key.Task.WaitAsync(TimeSpan.FromSeconds(2)) == ("F8", 119));
        LinuxKeyboardInput.ReleaseAll(); ptt.SetKeyboardKeyByName("Ctrl");
        bool cancelledBinding = false;
        ptt.StartKeyCapture((_, _) => cancelledBinding = true); ptt.StopCapture();
        LinuxKeyboardInput.ReportKey("F4", true); await Task.Delay(100); LinuxKeyboardInput.ReleaseAll();
        Check("cancelled key binding cannot run after a later key", !cancelledBinding);
        LinuxKeyboardInput.ReportKey("LeftCtrl", true);
        Check("Avalonia modifier names map to saved PTT bindings", await Until(() => ptt.IsPressed));
        LinuxKeyboardInput.ReportKey("RightCtrl", true); LinuxKeyboardInput.ReportKey("LeftCtrl", false); await Task.Delay(60);
        Check("releasing one modifier keeps PTT down while its opposite side is held", ptt.IsPressed);
        ptt.StopListening(); Check("StopListening clears the pressed state", !ptt.IsPressed);
        LinuxKeyboardInput.ReleaseAll();
        foreach (var alias in new[] { ("Capital", 20), ("Prior", 33), ("Next", 34), ("Oem1", 186), ("Oem2", 191), ("Oem3", 192),
            ("Oem4", 219), ("Oem5", 220), ("Oem6", 221), ("Oem7", 222), ("Oem102", 226), ("OemBackslash", 226) })
        {
            ptt.SetKeyboardKey("", alias.Item2); ptt.StartListening(); LinuxKeyboardInput.ReportKey(alias.Item1, true);
            bool pressed = await Until(() => ptt.IsPressed);
            LinuxKeyboardInput.ReportKey(alias.Item1, false);
            Check($"Avalonia duplicate enum name {alias.Item1} preserves key press/release", pressed && await Until(() => !ptt.IsPressed));
        }
        Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", null);
        Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", "pitcrew-test-wayland");
        Check("WAYLAND_DISPLAY alone prevents a false global Xwayland keyboard claim", !LinuxKeyboardInput.HasGlobalKeyboard);
        Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", "wayland");
        Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", originalWayland);
        var timeout = new TaskCompletionSource<(string, int)>(TaskCreationOptions.RunContinuationsAsynchronously);
        ptt.StartKeyCapture((name, code) => timeout.TrySetResult((name, code)));
        Check("a binding without input expires within the advertised bounded interval",
            await timeout.Task.WaitAsync(PushToTalkService.CaptureTimeout + TimeSpan.FromSeconds(2)) == ("", 0));
    }
    finally { Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", originalSession); Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", originalWayland); LinuxKeyboardInput.ReleaseAll(); }

    Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", "x11");
    try
    {
        Check("the Xvfb display provides a real global keymap", LinuxKeyboardInput.HasGlobalKeyboard);
        using var ptt = new PushToTalkService(); ptt.StartListening();
        await Xdotool("keydown", "v"); Check("X11 key state reaches PTT outside the app window", await Until(() => ptt.IsPressed));
        await Xdotool("keyup", "v"); Check("X11 release reaches PTT", await Until(() => !ptt.IsPressed));
    }
    finally { Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", originalSession); }

    Native.SDL_InitSubSystem(0x200 | 0x4000);
    int virtualIndex = Native.SDL_JoystickAttachVirtual(2, 2, 8, 0);
    if (virtualIndex < 0) throw new InvalidOperationException("SDL could not create its native virtual wheel.");
    IntPtr wheel = Native.SDL_JoystickOpen(virtualIndex);
    try
    {
        using var ptt = new PushToTalkService(); ptt.SetKeyboardKey("", 0);
        var devices = ptt.GetJoystickDevices();
        var device = devices.FirstOrDefault(d => d.Name.Contains("Virtual", StringComparison.OrdinalIgnoreCase));
        Check("SDL enumerates the native virtual wheel and its real button count", device != null && device.ButtonCount == 8 && device.DeviceGuid != Guid.Empty);
        if (device == null) throw new InvalidOperationException("Virtual wheel was not enumerated.");
        ptt.SetJoystickButton(3, device.DeviceGuid, device.Name); ptt.StartListening(); await Task.Delay(100);
        Native.SDL_JoystickSetVirtualButton(wheel, 3, 1); Native.SDL_JoystickUpdate();
        Check("native wheel button presses reach PTT", await Until(() => ptt.IsPressed));
        Native.SDL_JoystickSetVirtualButton(wheel, 3, 0); Native.SDL_JoystickUpdate();
        Check("native wheel releases reach PTT", await Until(() => !ptt.IsPressed));
        using var binding = new PushToTalkService();
        Native.SDL_JoystickSetVirtualButton(wheel, 2, 1); Native.SDL_JoystickUpdate();
        var captured = new TaskCompletionSource<(int, Guid, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        binding.StartJoystickCapture((button, id, name) => captured.TrySetResult((button, id, name)));
        await Task.Delay(1200); Check("wheel binding ignores a button held before capture and across hotplug discovery", !captured.Task.IsCompleted);
        Native.SDL_JoystickSetVirtualButton(wheel, 2, 0); Native.SDL_JoystickUpdate(); await Task.Delay(60);
        Native.SDL_JoystickSetVirtualButton(wheel, 2, 1); Native.SDL_JoystickUpdate();
        var found = await captured.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check("wheel binding reports the fresh native button and device", found.Item1 == 2 && found.Item2 == device.DeviceGuid);
        Native.SDL_JoystickSetVirtualButton(wheel, 3, 1); Native.SDL_JoystickUpdate(); await Until(() => ptt.IsPressed);
        Native.SDL_JoystickDetachVirtual(virtualIndex); virtualIndex = -1;
        Check("unplugging a wheel releases PTT", await Until(() => !ptt.IsPressed));
        binding.StopCapture();
    }
    finally { Native.SDL_JoystickClose(wheel); if (virtualIndex >= 0) Native.SDL_JoystickDetachVirtual(virtualIndex); }
    await DefaultMicrophoneTests.Run(evidence, Check);
}
catch (Exception ex) { failed++; Console.WriteLine("FAIL integration exception: " + ex); }
Console.WriteLine($"{passed} passed, {failed} failed; evidence {evidence}");
return failed == 0 ? 0 : 1;

static async Task Xdotool(string command, string key)
{
    var start = new ProcessStartInfo("xdotool") { UseShellExecute = false };
    start.ArgumentList.Add(command); start.ArgumentList.Add(key);
    using var process = Process.Start(start) ?? throw new IOException("Cannot run xdotool");
    await process.WaitForExitAsync();
    if (process.ExitCode != 0) throw new IOException("xdotool failed");
}

sealed class Tone(double seconds) : IWaveProvider
{
    public WaveFormat WaveFormat { get; } = new(48000, 16, 1);
    private int _sample;
    public int Read(byte[] buffer, int offset, int count)
    {
        int frames = Math.Min(count / 2, Math.Max(0, (int)(seconds * 48000) - _sample));
        for (int i = 0; i < frames; i++)
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(offset + i * 2), (short)(Math.Sin(2 * Math.PI * 440 * _sample++ / 48000) * 10000));
        return frames * 2;
    }
}

static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct SdlVersion { public byte Major, Minor, Patch; }
    private const string Sdl = "libSDL2-2.0.so.0";
    [DllImport(Sdl, CallingConvention = CallingConvention.Cdecl)] public static extern void SDL_GetVersion(out SdlVersion version);
    [DllImport(Sdl, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr SDL_GetCurrentAudioDriver();
    [DllImport(Sdl, CallingConvention = CallingConvention.Cdecl)] public static extern int SDL_InitSubSystem(uint flags);
    [DllImport(Sdl, CallingConvention = CallingConvention.Cdecl)] public static extern int SDL_JoystickAttachVirtual(int type, int axes, int buttons, int hats);
    [DllImport(Sdl, CallingConvention = CallingConvention.Cdecl)] public static extern int SDL_JoystickDetachVirtual(int index);
    [DllImport(Sdl, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr SDL_JoystickOpen(int index);
    [DllImport(Sdl, CallingConvention = CallingConvention.Cdecl)] public static extern void SDL_JoystickClose(IntPtr joystick);
    [DllImport(Sdl, CallingConvention = CallingConvention.Cdecl)] public static extern int SDL_JoystickSetVirtualButton(IntPtr joystick, int button, byte value);
    [DllImport(Sdl, CallingConvention = CallingConvention.Cdecl)] public static extern void SDL_JoystickUpdate();
}
