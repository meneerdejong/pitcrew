using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace PitCrewSharp.Services
{
    /// <summary>What was going on when a voice note was made, saved next to it.</summary>
    public sealed class VoiceNoteContext
    {
        public string Game { get; set; } = "";
        public string Track { get; set; } = "";
        public string Car { get; set; } = "";
        public string Session { get; set; } = "";
        public int Lap { get; set; }
        public float LapDistance { get; set; }
        public int Position { get; set; }
        public string Language { get; set; } = "";
        /// <summary>The coach whose wake word started the note ("Carlo" for "hey Carlo", WakeWordService); null: the button.</summary>
        public string? WokenBy { get; set; }
        /// <summary>The coach lines heard just before the note, oldest first.</summary>
        public List<VoiceNoteLine> RecentLines { get; set; } = new();
    }

    public sealed class VoiceNoteLine
    {
        public DateTime At { get; set; }
        public string Coach { get; set; } = "";
        public string Text { get; set; } = "";
        /// <summary>Seconds before the note started.</summary>
        public double SecondsBefore { get; set; }
    }

    /// <summary>What a short note was heard as (<see cref="VoiceNoteService.Listener"/>), and what a coach answered, if anything.</summary>
    public sealed record VoiceNoteHeard(string Heard, string? Answered);

    /// <summary>The chosen destination and optional context update for one note-button transition.</summary>
    public readonly record struct VoiceNoteButtonDecision(bool Diverted, Action<VoiceNoteContext>? PrepareContext = null);

    /// <summary>
    /// Voice notes while driving: hold a button, say what you think of a coach line ("Jack said off track at Turn 8, I was
    /// not"), let go. A driver forgets these by the end of the race (9 Oct 2026). Each note is a WAV in
    /// %LOCALAPPDATA%\PitCrew\VoiceNotes with a JSON next to it: game, track, lap and the coach lines heard just before.
    ///
    /// The button is its own binding (a second <see cref="PushToTalkService"/>): a key or a wheel button, wherever the game
    /// has focus. A short high beep says recording, a low double beep says saved; a press shorter than 0.6 s is taken for a
    /// slip and not kept. A note stops by itself after two minutes.
    ///
    /// The same button talks back to the coaches (22 Oct 2026): a short note goes to <see cref="Listener"/> first, and when a
    /// coach answers it ("how much fuel?") the answer is the confirmation instead of the beeps. It is kept as a note all the
    /// same, with what was heard: a note about a coach line that was taken for a question is not lost.
    /// </summary>
    public sealed class VoiceNoteService : IDisposable
    {
        public static readonly string Folder = Path.Combine(AppLog.Folder, "VoiceNotes");
        /// <summary>One profile's notes; Windows keeps its existing default folder.</summary>
        public string OutputFolder { get; set; } = Folder;
        private static readonly WaveFormat Format = new(16000, 16, 1);   // speech, small, what speech recognisers take
        private static readonly TimeSpan MinLength = TimeSpan.FromSeconds(0.6);
        private static readonly TimeSpan MaxLength = TimeSpan.FromMinutes(2);

        /// <summary>A question or a command is short; a longer note is not listened to (no recognition, no CPU).</summary>
        public static readonly TimeSpan AskMaxLength = TimeSpan.FromSeconds(8);

        private readonly object _lock = new();
        private IWaveIn? _waveIn;
        private WaveFileWriter? _writer;
        private string? _tempPath;
        private DateTime _startedAt;
        private VoiceNoteContext? _context;
        private bool _pressed, _disposed;
        /// <summary>The recording is fed by the wake word listener (its own microphone stream), not a WaveIn of its own.</summary>
        private bool _fed;

        /// <summary>The note button: its own key and wheel button.</summary>
        public PushToTalkService Button { get; } = new();

        public VoiceNoteService()
        {
            // PushToTalkService starts on the V key; a note button has no key until one is bound (typing a V recorded a note).
            Button.SetKeyboardKey("", 0);
        }

        /// <summary>The microphone by name (found again when Windows renumbers them), and its number when it was chosen.</summary>
        public string? InputDeviceName { get; set; }
        public int InputDevice { get; set; } = -1;

        /// <summary>Where the beeps go (WaveOut device number, -1 = Windows default).</summary>
        public int BeepDevice { get; set; } = -1;

        /// <summary>Asked when a note starts: what is going on.</summary>
        public Func<VoiceNoteContext>? ContextProvider { get; set; }

        /// <summary>
        /// Asked for a short note (<see cref="AskMaxLength"/> at most) before it is saved, on a worker thread, with its sound
        /// (mono, -1..1, the rate) and the context: what was heard and whether a coach answered. Null: notes only.
        /// </summary>
        public Func<float[], int, VoiceNoteContext?, VoiceNoteHeard?>? Listener { get; set; }

        public bool IsRecording { get { lock (_lock) return _writer != null; } }

        /// <summary>A note was saved: the WAV path, its length, and what a coach answered it with (null: nothing, a plain note).</summary>
        public event EventHandler<(string Path, TimeSpan Length, string? Answered)>? OnSaved;

        /// <summary>A note came out silent (the microphone gave nothing): the name of the microphone used. Not kept.</summary>
        public event EventHandler<string>? OnSilent;

        private int _peak;
        private string _deviceUsed = "";

        /// <summary>Recording started (true) or stopped (false).</summary>
        public event EventHandler<bool>? OnRecordingChanged;

        private static void Log(string text) =>
            AppLog.Sync.Append($"[{DateTime.Now:HH:mm:ss.fff}] VoiceNote: {text}{Environment.NewLine}");

        /// <summary>Starts listening to the note button.</summary>
        public void Start()
        {
            lock (_lock) if (_disposed) return;
            Button.Initialize();
            Button.OnPttStateChanged -= ButtonChanged;
            Button.OnPttStateChanged += ButtonChanged;
            Button.StartListening();

            // A recording the app did not finish (it closed or crashed while the button was down).
            try
            {
                foreach (var f in new DirectoryInfo(OutputFolder).GetFiles("recording-*.tmp"))
                    if (DateTime.Now - f.LastWriteTime > TimeSpan.FromMinutes(10)) DeleteQuietly(f.FullName);
            }
            catch { }
        }

        private void ButtonChanged(object? sender, bool pressed)
        {
            if (RouteButton is { } routeButton)
            {
                var decision = routeButton(pressed);
                if (!decision.Diverted) SetPressed(pressed, decision.PrepareContext);
                return;
            }
            if (Divert?.Invoke(pressed) == true) return;
            SetPressed(pressed);
        }

        /// <summary>Optional button routing; a local recording receives the decision's context before it starts.</summary>
        public Func<bool, VoiceNoteButtonDecision>? RouteButton { get; set; }

        /// <summary>The note button pressed (true) or let go: true when it went elsewhere (talking in the voice chat, the
        /// "Chat" choice of where the button talks to) and is no note. On the button's own thread.</summary>
        public Func<bool, bool>? Divert { get; set; }

        /// <summary>The note button (or push-to-talk outside a voice channel) went down or up.</summary>
        public void SetPressed(bool pressed) => SetPressed(pressed, null);

        private void SetPressed(bool pressed, Action<VoiceNoteContext>? prepareContext)
        {
            if (pressed == _pressed) return;
            _pressed = pressed;
            if (pressed) Begin(prepareContext: prepareContext);
            else End();
        }

        /// <summary>
        /// A note starts. <paramref name="wokenBy"/>: started by a wake word (WakeWordService), which then feeds the sound itself
        /// (<see cref="Feed"/>, 16 kHz mono 16-bit), beginning with <paramref name="preRoll"/>: the second before the wake word
        /// was heard, so "hey Carlo, how much fuel" said in one breath keeps its first words. False when a note was running.
        /// </summary>
        private bool Begin(string? wokenBy = null, byte[]? preRoll = null, Action<VoiceNoteContext>? prepareContext = null)
        {
            VoiceNoteContext? context = null;
            try { context = ContextProvider?.Invoke(); }
            catch (Exception ex) { Log($"context: {ex.Message}"); }
            if (prepareContext != null) prepareContext(context ??= new VoiceNoteContext());
            if (wokenBy != null) (context ??= new VoiceNoteContext()).WokenBy = wokenBy;

            lock (_lock)
            {
                if (_disposed || _writer != null) return false;
                try
                {
                    Directory.CreateDirectory(OutputFolder);
                    _startedAt = DateTime.Now;
                    _context = context;
                    _tempPath = Path.Combine(OutputFolder, $"recording-{Guid.NewGuid():N}.tmp");
                    _writer = new WaveFileWriter(_tempPath, Format);
                    _peak = 0;
                    _fed = wokenBy != null;
                    if (_fed)
                    {
                        _deviceUsed = "the wake word listener";
                        if (preRoll is { Length: > 0 }) Write(preRoll, preRoll.Length);
                    }
                    else
                    {
                        int device = AudioCaptureService.FindInputDevice(InputDeviceName, InputDevice);
                        if (device < 0 && OperatingSystem.IsWindows()) device = 0;
                        _deviceUsed = device < 0 ? Localization.L.Get("ui.linux.default_device") : AudioDevices.InputName(device);
                        _waveIn = AudioDevices.CreateInput(device, Format, bufferMilliseconds: 50);
                        _waveIn.DataAvailable += OnData;
                        _waveIn.StartRecording();
                    }
                }
                catch (Exception ex)
                {
                    Log($"cannot record: {ex.Message}");
                    CloseRecording(out _);
                    DeleteQuietly(_tempPath);
                    return false;
                }
            }
            Beep(start: true);
            Log(wokenBy != null ? $"recording (hey {wokenBy})" : "recording");
            OnRecordingChanged?.Invoke(this, true);
            return true;
        }

        /// <summary>A wake word was heard: a note for that coach, fed by the listener. False when a note was already running.</summary>
        public bool BeginFromWakeWord(string coach, byte[] preRoll) => Begin(coach, preRoll);

        /// <summary>The wake word listener's sound for the note it started (16 kHz mono 16-bit).</summary>
        public void Feed(byte[] buffer, int count)
        {
            bool tooLong;
            lock (_lock)
            {
                if (_disposed || _writer == null || !_fed) return;
                tooLong = Write(buffer, count);
            }
            if (tooLong) System.Threading.Tasks.Task.Run(End);
        }

        /// <summary>The driver stopped talking after the wake word: the note ends as when the button is let go.</summary>
        public void Finish() => End();

        private void OnData(object? sender, WaveInEventArgs e)
        {
            bool tooLong;
            lock (_lock)
            {
                if (_disposed || _writer == null || !ReferenceEquals(sender, _waveIn)) return;
                tooLong = Write(e.Buffer, e.BytesRecorded);
            }
            if (tooLong) System.Threading.Tasks.Task.Run(End);
        }

        /// <summary>Into the file, with the peak kept. Call inside the lock. True when the note has reached its longest.</summary>
        private bool Write(byte[] buffer, int count)
        {
            _writer!.Write(buffer, 0, count);
            for (int i = 0; i + 1 < count; i += 2)
            {
                int v = Math.Abs((int)BitConverter.ToInt16(buffer, i));
                if (v > _peak) _peak = v;
            }
            return DateTime.Now - _startedAt > MaxLength;
        }

        private void End()
        {
            string? temp;
            TimeSpan length;
            VoiceNoteContext? context;
            DateTime started;
            int peak;
            string device;
            lock (_lock)
            {
                if (_disposed || _writer == null) return;
                temp = _tempPath;
                _tempPath = null;
                context = _context;
                started = _startedAt;
                peak = _peak;
                device = _deviceUsed;
                CloseRecording(out length);
            }
            OnRecordingChanged?.Invoke(this, false);

            if (temp == null) return;
            if (length < MinLength)
            {
                DeleteQuietly(temp);
                Log($"too short ({length.TotalSeconds:0.0} s), not kept");
                return;
            }
            // Speech peaks in the thousands; a muted or wrong microphone gives zeros. Say so at once, not after the race.
            if (peak < 50)
            {
                DeleteQuietly(temp);
                Log($"silent: {device} gave no sound (peak {peak}), not kept");
                OnSilent?.Invoke(this, device);
                return;
            }

            // Listening takes up to a second: not on the button's thread (the keyboard hook, the wheel's polling).
            System.Threading.Tasks.Task.Run(() => Save(temp, length, context, started));
        }

        private void Save(string temp, TimeSpan length, VoiceNoteContext? context, DateTime started)
        {
            VoiceNoteHeard? heard = null;
            var listener = Listener;
            // A note a wake word started carries the two seconds before it on top (WakeWordService): three of the owner's first
            // ones came out 8.5-10 s and nobody heard them (24 October 2026)
            var longest = context?.WokenBy != null ? AskMaxLength + TimeSpan.FromSeconds(3) : AskMaxLength;
            if (listener != null && length <= longest)
            {
                try
                {
                    var (rate, samples) = ReadSamples(temp);
                    heard = listener(samples, rate, context);
                }
                catch (Exception ex)
                {
                    Log($"listening failed: {ex.Message}");
                }
            }

            try
            {
                string name = started.ToString("yyyy-MM-dd_HH-mm-ss");
                string wav = Path.Combine(OutputFolder, name + ".wav");
                for (int i = 2; File.Exists(wav); i++) wav = Path.Combine(OutputFolder, $"{name}_{i}.wav");
                File.Move(temp, wav);
                File.WriteAllText(Path.ChangeExtension(wav, ".json"), JsonSerializer.Serialize(new
                {
                    started = started.ToString("yyyy-MM-ddTHH:mm:ss.fffK"),
                    seconds = Math.Round(length.TotalSeconds, 1),
                    heard = heard?.Heard,
                    answered = heard?.Answered,
                    context
                }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                // A coach answering is the confirmation; the beeps would talk over him.
                if (heard?.Answered == null) Beep(start: false);
                Log($"saved {Path.GetFileName(wav)} ({length.TotalSeconds:0.0} s)"
                    + (context == null ? "" : $", {context.Track} lap {context.Lap}")
                    + (heard == null ? "" : $", heard \"{heard.Heard}\"" + (heard.Answered == null ? "" : $", answered: {heard.Answered}")));
                OnSaved?.Invoke(this, (wav, length, heard?.Answered));
            }
            catch (Exception ex)
            {
                Log($"cannot save: {ex.Message}");
                DeleteQuietly(temp);
            }
        }

        /// <summary>The recording as samples (-1..1) and its rate.</summary>
        private static (int Rate, float[] Samples) ReadSamples(string path)
        {
            using var reader = new WaveFileReader(path);
            var provider = reader.ToSampleProvider();
            var samples = new float[reader.SampleCount];
            int read = 0, n;
            while (read < samples.Length && (n = provider.Read(samples, read, samples.Length - read)) > 0) read += n;
            return (reader.WaveFormat.SampleRate, read == samples.Length ? samples : samples[..read]);
        }

        /// <summary>Stops the microphone and closes the file. Call inside the lock.</summary>
        private void CloseRecording(out TimeSpan length)
        {
            length = TimeSpan.Zero;
            var waveIn = _waveIn;
            _waveIn = null;
            if (waveIn != null)
            {
                waveIn.DataAvailable -= OnData;
                try { waveIn.StopRecording(); } catch { }
                try { waveIn.Dispose(); } catch { }
            }
            _fed = false;
            var writer = _writer;
            _writer = null;
            if (writer != null)
            {
                try { length = writer.TotalTime; } catch { }
                try { writer.Dispose(); } catch { }
            }
        }

        /// <summary>The beeps on (off for tools/talkback-sim, which plays hundreds of notes).</summary>
        public bool Beeps { get; set; } = true;

        /// <summary>One high beep for "recording", two low ones for "saved": heard without looking away from the track.</summary>
        private void Beep(bool start)
        {
            if (!Beeps) return;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var tones = start
                        ? new[] { (Hz: 1046.0, Ms: 90) }
                        : new[] { (Hz: 659.0, Ms: 70), (Hz: 0.0, Ms: 50), (Hz: 659.0, Ms: 70) };
                    var parts = tones.Select(t => (ISampleProvider)new SignalGenerator(44100, 1)
                    {
                        Type = SignalGeneratorType.Sin,
                        Frequency = t.Hz,
                        Gain = t.Hz > 0 ? 0.25 : 0.0
                    }.Take(TimeSpan.FromMilliseconds(t.Ms)));
                    using var output = AudioDevices.CreateOutput(BeepDevice);
                    output.Init(new ConcatenatingSampleProvider(parts));
                    output.Play();
                    while (output.PlaybackState == PlaybackState.Playing) System.Threading.Thread.Sleep(20);
                }
                catch (Exception ex)
                {
                    Log($"beep: {ex.Message}");
                }
            });
        }

        /// <summary>The notes on disk, newest first.</summary>
        public static List<FileInfo> List()
        {
            try
            {
                var dir = new DirectoryInfo(Folder);
                return dir.Exists ? dir.GetFiles("*.wav").OrderByDescending(f => f.Name).ToList() : new List<FileInfo>();
            }
            catch
            {
                return new List<FileInfo>();
            }
        }

        private static void DeleteQuietly(string? path)
        {
            if (path == null) return;
            try { File.Delete(path); } catch { }
        }

        public void Dispose()
        {
            string? temporary;
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                temporary = _tempPath; _tempPath = null; _context = null; _pressed = false;
                CloseRecording(out _);
            }
            Button.OnPttStateChanged -= ButtonChanged;
            Button.Dispose();
            DeleteQuietly(temporary);
        }
    }
}
