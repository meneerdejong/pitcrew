using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using NAudio.Wave;
using PitCrewSharp.Services;

internal static class DefaultMicrophoneTests
{
    public static async Task Run(string evidence, Action<string, bool> check)
    {
        var modules = new List<string>();
        string childEvidence = Path.Combine(evidence, "default-mic-child");
        Directory.CreateDirectory(childEvidence);
        try
        {
            modules.Add(await Pactl("load-module", "module-null-sink", "sink_name=pitcrew_default_decoy", "rate=48000", "channels=1", "sink_properties=device.description=PitCrew_Decoy_Output"));
            modules.Add(await Pactl("load-module", "module-remap-source", "master=pitcrew_default_decoy.monitor", "source_name=pitcrew_default_decoy_mic", "source_properties=device.description=PitCrew_Decoy_Microphone"));
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(Tone).Assembly.Location);
            start.ArgumentList.Add("--default-mic-child"); start.ArgumentList.Add("--evidence"); start.ArgumentList.Add(childEvidence);
            // libpulse caches this override when its context is created. This child must start
            // without it, then follow a real daemon default change after enumerating devices.
            start.Environment.Remove("PULSE_SOURCE");
            using var child = Process.Start(start) ?? throw new IOException("Cannot start the fresh Pulse default-device regression");
            var stdout = child.StandardOutput.ReadToEndAsync(); var stderr = child.StandardError.ReadToEndAsync();
            try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25)); }
            catch (TimeoutException) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); throw; }
            File.WriteAllText(Path.Combine(childEvidence, "runtime.log"), await stdout + await stderr);
            using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(childEvidence, "result.json")));
            foreach (var item in report.RootElement.GetProperty("checks").EnumerateArray())
                check(item.GetProperty("name").GetString()!, item.GetProperty("passed").GetBoolean());
            if (child.ExitCode != 0) throw new IOException("Default-microphone child failed; see its runtime.log.");
        }
        finally
        {
            await Pactl("set-default-source", "pitcrew_mic");
            foreach (string module in modules.AsEnumerable().Reverse()) await Pactl("unload-module", module);
        }
    }

    public static async Task<int> RunChild(string evidence)
    {
        var checks = new List<object>(); int failed = 0;
        void Check(string name, bool passed) { Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {name}"); checks.Add(new { name, passed }); if (!passed) failed++; }
        try { await RunCases(evidence, Check); }
        catch (Exception error) { Check("default-microphone integration exception: " + error, false); }
        File.WriteAllText(Path.Combine(evidence, "result.json"), JsonSerializer.Serialize(new { checks }));
        return failed == 0 ? 0 : 1;
    }

    private static async Task RunCases(string evidence, Action<string, bool> check)
    {
        var inputs = Enumerable.Range(0, AudioDevices.InputCount).Select(i => (Index: i, Name: AudioDevices.InputName(i))).ToList();
        Console.WriteLine("Fresh-context inputs: " + string.Join(" | ", inputs));
        var target = inputs.FirstOrDefault(i => i.Index > 0 && (i.Name == "PitCrew_Decoy_Microphone" || i.Name == "PitCrew_Test_Microphone"));
        if (target.Index <= 0) throw new IOException("The fixture needs two enumerable real Pulse sources.");
        bool decoy = target.Name == "PitCrew_Decoy_Microphone";
        string source = decoy ? "pitcrew_default_decoy_mic" : "pitcrew_mic";
        int outputDevice = Enumerable.Range(0, AudioDevices.OutputCount).First(i => (AudioDevices.OutputName(i) == "PitCrew_Decoy_Output") == decoy);
        await Pactl("set-default-source", source);
        check("the daemon default changes to a real microphone whose SDL index is not zero", target.Index > 0 && await Pactl("get-default-source") == source);
            using (var service = new AudioCaptureService())
            using (var output = AudioDevices.CreateOutput(outputDevice, 80, 3))
            {
                double peak = 0; int buffers = 0;
                service.OnAudioCaptured += (_, bytes) => { peak = Math.Max(peak, Peak(bytes)); Interlocked.Increment(ref buffers); };
                service.SetInputDevice(-1); service.StartCapture();
                output.Init(new Tone(60)); output.Play(); // Keep the virtual microphone clock live until Dispose, throughout reopening.
                check("voice-chat system-default capture follows Pulse default rather than SDL index0", await Until(() => peak > .15));
                var inputField = typeof(AudioCaptureService).GetField("_waveIn", BindingFlags.NonPublic | BindingFlags.Instance)!;
                object oldInput = inputField.GetValue(service)!;
                var reopenClock = Stopwatch.StartNew();
                service.SetInputDevice(-1);
                var replacementInput = (IWaveIn)inputField.GetValue(service)!;
                replacementInput.RecordingStopped += (_, error) => Console.WriteLine("Replacement stopped: " + (error.Exception?.ToString() ?? "clean"));
                typeof(AudioCaptureService).GetMethod("OnRecordingStopped", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(service, new[] { oldInput, new StoppedEventArgs() });
                int before = buffers;
                bool running = service.IsCapturing, replacement = !ReferenceEquals(oldInput, inputField.GetValue(service));
                bool receives = await Until(() => buffers > before);
                Console.WriteLine($"Capture switch: running={running}/{service.IsCapturing}, replacement={replacement}, buffers={before}->{buffers}, output={output.PlaybackState}, latency={reopenClock.ElapsedMilliseconds}ms");
                if (!receives)
                {
                    uint nativeDevice = (uint)replacementInput.GetType().GetField("_device", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(replacementInput)!;
                    var native = typeof(AudioDevices).Assembly.GetType("PitCrewSharp.Services.SdlNative")!;
                    Console.WriteLine("Replacement native device/status/queued: " + nativeDevice + "/" + native.GetMethod("SDL_GetAudioDeviceStatus", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, new object[] { nativeDevice }) + "/" + native.GetMethod("SDL_GetQueuedAudioSize", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, new object[] { nativeDevice }));
                    Console.WriteLine("Replacement worker: " + ((Thread?)replacementInput.GetType().GetField("_thread", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(replacementInput))?.ThreadState);
                    Console.WriteLine("Pulse source outputs: " + await Pactl("list", "source-outputs"));
                    Console.WriteLine("Pulse sink inputs: " + await Pactl("list", "sink-inputs"));
                    Console.WriteLine("Pulse sources: " + await Pactl("list", "sources", "short"));
                    Console.WriteLine("Later replacement buffers: " + await Until(() => buffers > before) + " / " + buffers);
                }
                check("a late stopped event from the old device cannot dispose its replacement", running && replacement && receives);
                service.Dispose(); before = buffers; await Task.Delay(100);
                service.StartCapture(); await Task.Delay(100);
                check("disposed capture cannot reopen or emit later PCM", !service.IsCapturing && buffers == before);
            }

            using (var notes = new VoiceNoteService { InputDevice = -1, OutputFolder = Path.Combine(evidence, "default-mic-notes") })
            using (var output = AudioDevices.CreateOutput(outputDevice, 80, 3))
            {
                var saved = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                notes.OnSaved += (_, note) => saved.TrySetResult(note.Path);
                notes.OnSilent += (_, device) => saved.TrySetException(new IOException("Default note microphone was silent: " + device));
                notes.Button.SetKeyboardKeyByName("F9"); notes.Start();
                LinuxKeyboardInput.ReleaseAll(); LinuxKeyboardInput.ReportKey("F9", true);
                if (!await Until(() => notes.IsRecording)) throw new IOException("The real note button did not start capture.");
                var noteInput = (IWaveIn)typeof(VoiceNoteService).GetField("_waveIn", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(notes)!;
                WaveInEventArgs? oldCallbackData = null;
                noteInput.DataAvailable += (_, data) => oldCallbackData = new WaveInEventArgs(data.Buffer.AsSpan(0, data.BytesRecorded).ToArray(), data.BytesRecorded);
                noteInput.RecordingStopped += (_, error) => Console.WriteLine("Note capture stopped: " + (error.Exception?.ToString() ?? "clean"));
                output.Init(new Tone(6)); output.Play();
                var wait = Stopwatch.StartNew();
                while (wait.Elapsed < TimeSpan.FromSeconds(6) && !Directory.EnumerateFiles(notes.OutputFolder, "*.tmp").Any(path => new FileInfo(path).Length > 24000)) await Task.Delay(20);
                Console.WriteLine("Note temporary PCM: " + string.Join(" | ", Directory.EnumerateFiles(notes.OutputFolder, "*.tmp").Select(path => new FileInfo(path).Length)));
                LinuxKeyboardInput.ReportKey("F9", false); notes.Finish();
                string path = await saved.Task.WaitAsync(TimeSpan.FromSeconds(6));
                using var wav = new WaveFileReader(path);
                var pcm = new byte[(int)wav.Length]; wav.ReadExactly(pcm);
                check("voice notes record real16kHz PCM through the non-index0 system-default microphone", wav.WaveFormat.SampleRate == 16000 && Peak(pcm) > .15);
                await Task.Delay(40); // Let the real binding observe the previous release before the next note.
                LinuxKeyboardInput.ReportKey("F9", true);
                if (!await Until(() => notes.IsRecording)) throw new IOException("The second real voice-note capture did not start.");
                var currentInput = (IWaveIn)typeof(VoiceNoteService).GetField("_waveIn", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(notes)!;
                currentInput.StopRecording(); // Quiesce native delivery so writer-length assertions are exact.
                var writer = (WaveFileWriter)typeof(VoiceNoteService).GetField("_writer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(notes)!;
                var callback = (EventHandler<WaveInEventArgs>)typeof(VoiceNoteService).GetMethod("OnData", BindingFlags.NonPublic | BindingFlags.Instance)!.CreateDelegate(typeof(EventHandler<WaveInEventArgs>), notes);
                var captured = oldCallbackData ?? throw new IOException("The first note delivered no real DataAvailable payload to replay.");
                long before = writer.Length;
                callback(noteInput, captured);
                check("a delayed old-note DataAvailable callback cannot write into the next note", writer.Length == before);
                callback(currentInput, captured);
                check("the current note input can still deliver its final captured PCM buffer", writer.Length == before + captured.BytesRecorded);
                LinuxKeyboardInput.ReportKey("F9", false); notes.Finish();
            }
    }

    private static double Peak(byte[] bytes)
    {
        double peak = 0;
        for (int i = 0; i + 1 < bytes.Length; i += 2) peak = Math.Max(peak, Math.Abs(BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i)) / 32768.0));
        return peak;
    }
    private static async Task<bool> Until(Func<bool> condition)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(3)) { if (condition()) return true; await Task.Delay(15); }
        return condition();
    }
    private static async Task<string> Pactl(params string[] arguments)
    {
        var start = new ProcessStartInfo("pactl") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Cannot start the private PulseAudio fixture command");
        string output = await process.StandardOutput.ReadToEndAsync(), error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException("Pulse fixture failed: " + error);
        return output.Trim();
    }
}
