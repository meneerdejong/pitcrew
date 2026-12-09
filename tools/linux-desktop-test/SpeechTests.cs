using System.Collections.Concurrent;
using NAudio.Wave;
using PitCrewSharp.Services;

internal static class SpeechTests
{
    public static async Task Run(string fixture, string evidence, Action<string, bool, string?> check)
    {
        var diagnostics = new ConcurrentQueue<string>();
        try
        {
            using var tts = new TtsService();
            var initialized = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            tts.OnDiagnostic += (_, text) =>
            {
                diagnostics.Enqueue(text);
                Console.WriteLine(text);
                if (text.Contains("SelfTest PASSED")) initialized.TrySetResult(true);
                if (text.Contains("SelfTest FAIL") || text.Contains("SelfTest EXCEPTION")) initialized.TrySetResult(false);
            };
            tts.Initialize("/work/App", Path.Combine(fixture, "user-voices"));
            bool ready = await initialized.Task.WaitAsync(TimeSpan.FromSeconds(120));
            check("Linux Supertonic3 native engine loads real models and passes its audio self-test", ready, string.Join("\n", diagnostics));
            if (!ready) return;
            tts.Language = "nl";
            var bytes = await tts.RenderWavAsync("Goed gereden, je ronde is opgeslagen.", "Jack").WaitAsync(TimeSpan.FromSeconds(90));
            if (bytes == null) { check("Linux coaching renders real Dutch speech PCM", false, string.Join("\n", diagnostics)); return; }
            File.WriteAllBytes(Path.Combine(evidence, "linux-jack-nl.wav"), bytes);
            using var stream = new WaveFileReader(new MemoryStream(bytes));
            var samples = stream.ToSampleProvider();
            var buffer = new float[4096]; double peak = 0; int total = 0, read;
            var recorded = new List<float>();
            while ((read = samples.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                recorded.AddRange(buffer.Take(read));
                for (int i = 0; i < read; i++) peak = Math.Max(peak, Math.Abs(buffer[i]));
            }
            check("Linux coaching renders real Dutch speech PCM", total > stream.WaveFormat.SampleRate / 2 && peak > .01,
                $"samples={total};rate={stream.WaveFormat.SampleRate};peak={peak:F4}");
            string model = "/work/App/Voices/Speech/whisper-base";
            if (Directory.Exists(model))
            {
                using var recognizer = new SpeechRecognizer(model) { ReleaseAfterUse = true, Threads = 2 };
                recognizer.OnDiagnostic += message => diagnostics.Enqueue(message);
                string text = await Task.Run(() => recognizer.Transcribe(recorded.ToArray(), stream.WaveFormat.SampleRate, "nl"))
                    .WaitAsync(TimeSpan.FromSeconds(90));
                await File.WriteAllTextAsync(Path.Combine(evidence, "controlled-whisper-transcript.txt"), text);
                var lower = text.ToLowerInvariant();
                check("Native Whisper transcribes the controlled Dutch TTS fixture", new[] { "goed", "gereden", "opgeslagen" }.Count(lower.Contains) >= 2, text);
                check("Native recognition releases the optional model after use", !recognizer.IsLoaded("nl"), null);
            }
            string wake = "/work/App/Voices/wake-word";
            if (Directory.Exists(wake))
            {
                using var notes = new VoiceNoteService();
                using var listener = new WakeWordService(notes, wake);
                listener.OnDiagnostic += message => diagnostics.Enqueue(message);
                check("Packaged native wake-word assets are complete", WakeWordService.IsInstalled(wake), null);
                listener.Load();
                check("Native wake-word model and VAD load without opening a microphone", !listener.IsListening, null);
            }
        }
        catch (Exception error) { check("Native Linux TTS integration", false, error.ToString()); }
        finally { await File.WriteAllLinesAsync(Path.Combine(evidence, "native-tts.log"), diagnostics); }
    }
}
