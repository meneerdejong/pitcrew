#if !WINDOWS
using System.Buffers.Binary;
using NAudio.Wave;

namespace PitCrewSharp.Services;

internal static class LinuxAudio
{
    internal static uint Open(int index, bool capture, WaveFormat format, int milliseconds)
    {
        format = StandardFormat(format);
        ushort encoding = format.Encoding switch
        {
            WaveFormatEncoding.IeeeFloat when format.BitsPerSample == 32 => SdlNative.F32,
            WaveFormatEncoding.Pcm when format.BitsPerSample == 8 => SdlNative.U8,
            WaveFormatEncoding.Pcm when format.BitsPerSample == 16 => SdlNative.S16,
            WaveFormatEncoding.Pcm when format.BitsPerSample == 32 => SdlNative.S32,
            _ => throw new NotSupportedException($"Linux audio cannot open {format}; supply PCM or float32 audio.")
        };
        if (format.Channels is < 1 or > 8 || format.SampleRate is < 8000 or > 192000)
            throw new NotSupportedException($"Unsupported Linux audio format: {format}");
        int requestedSamples = (int)Math.Clamp((long)format.SampleRate * milliseconds / 1000, 128, 4096);
        ushort samples = 128;
        while (samples < requestedSamples) samples *= 2;
        var wanted = new SdlNative.AudioSpec { Frequency = format.SampleRate, Channels = (byte)format.Channels, Format = encoding, Samples = samples };
        // SDL2 allocates its device IDs and format-conversion scratch state globally, so opens stay serialized;
        // closing a retired device must not hold up an unrelated active device.
        return SdlNative.RunAudio(() =>
        {
            SdlNative.EnsureAudio();
            string? name = index < 0 ? null : SdlNative.ReadDeviceName(index, capture);
            uint device = SdlNative.SDL_OpenAudioDevice(name, capture ? 1 : 0, ref wanted, out var obtained, 0);
            if (device == 0) throw SdlNative.Error(capture ? "Cannot open microphone" : "Cannot open sound output");
            if (obtained.Frequency != wanted.Frequency || obtained.Format != wanted.Format || obtained.Channels != wanted.Channels)
            {
                SdlNative.SDL_CloseAudioDevice(device);
                throw new InvalidOperationException("The audio backend did not provide the requested PCM format.");
            }
            return device;
        }, SdlNative.SDL_CloseAudioDevice);
    }

    internal static int Bytes(WaveFormat format, int milliseconds) => (int)Math.Max(format.BlockAlign,
        (long)format.AverageBytesPerSecond * Math.Clamp(milliseconds, 5, 1000) / 1000 / format.BlockAlign * format.BlockAlign);

    internal sealed class StandardFormatProvider(IWaveProvider source) : IWaveProvider
    {
        public WaveFormat WaveFormat { get; } = StandardFormat(source.WaveFormat);
        public int Read(byte[] buffer, int offset, int count) => source.Read(buffer, offset, count);
    }

    private static WaveFormat StandardFormat(WaveFormat format)
    {
        if (format.Encoding != WaveFormatEncoding.Extensible) return format;
        if (format is WaveFormatExtensible extensible) return extensible.ToStandardWaveFormat();
        // NAudio 2.x WaveFileReader represents a fmt chunk as WaveFormatExtraData, not
        // WaveFormatExtensible. Read its actual subtype rather than guessing from bit depth.
        if (format is not WaveFormatExtraData extra || extra.ExtraSize < 22)
            throw new InvalidDataException("The extensible WAV format is incomplete.");
        Guid subtype = new(extra.ExtraData.AsSpan(6, 16));
        WaveFormatEncoding encoding = subtype == new Guid("00000001-0000-0010-8000-00aa00389b71") ? WaveFormatEncoding.Pcm
            : subtype == new Guid("00000003-0000-0010-8000-00aa00389b71") ? WaveFormatEncoding.IeeeFloat
            : throw new NotSupportedException($"Unsupported extensible WAV subtype {subtype}.");
        return WaveFormat.CreateCustomFormat(encoding, format.SampleRate, format.Channels, format.AverageBytesPerSecond, format.BlockAlign, format.BitsPerSample);
    }

    internal static void Volume(byte[] data, int length, WaveFormat format, float volume)
    {
        if (volume == 1f) return;
        for (int i = 0; i < length; i += format.BitsPerSample / 8)
        {
            var sample = data.AsSpan(i);
            if (format.Encoding == WaveFormatEncoding.IeeeFloat)
                BinaryPrimitives.WriteSingleLittleEndian(sample, Math.Clamp(BinaryPrimitives.ReadSingleLittleEndian(sample) * volume, -1f, 1f));
            else if (format.BitsPerSample == 8)
                data[i] = (byte)Math.Clamp((data[i] - 128) * volume + 128, 0, 255);
            else if (format.BitsPerSample == 16)
                BinaryPrimitives.WriteInt16LittleEndian(sample, (short)Math.Clamp(BinaryPrimitives.ReadInt16LittleEndian(sample) * volume, short.MinValue, short.MaxValue));
            else
                BinaryPrimitives.WriteInt32LittleEndian(sample, (int)Math.Clamp(BinaryPrimitives.ReadInt32LittleEndian(sample) * (double)volume, int.MinValue, int.MaxValue));
        }
    }
}

/// <summary>Bounded PCM queue to a real SDL sound device. Stop interrupts the queue instead of waiting for its duration.</summary>
internal sealed class LinuxAudioOutput(int index, int latency, int buffers) : IWavePlayer
{
    private readonly object _gate = new();
    private IWaveProvider? _source;
    private Thread? _thread;
    private CancellationTokenSource? _stop;
    private TaskCompletionSource? _finished;
    private uint _device;
    private long _generation;
    private bool _disposed;
    private volatile PlaybackState _state = PlaybackState.Stopped;
    private float _volume = 1f;
    public float Volume { get => _volume; set => _volume = Math.Clamp(value, 0f, 1f); }
    public PlaybackState PlaybackState => _state;
    public WaveFormat OutputWaveFormat => _source?.WaveFormat ?? new WaveFormat();
    public event EventHandler<StoppedEventArgs>? PlaybackStopped;

    public void Init(IWaveProvider waveProvider)
    {
        ArgumentNullException.ThrowIfNull(waveProvider);
        Stop();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _source = waveProvider.WaveFormat.Encoding == WaveFormatEncoding.Extensible
                ? new LinuxAudio.StandardFormatProvider(waveProvider) : waveProvider;
            if (_source.WaveFormat.BitsPerSample == 24 || (_source.WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat && _source.WaveFormat.BitsPerSample == 64))
                _source = _source.ToSampleProvider().ToWaveProvider();
        }
    }

    public void Play()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_source == null) throw new InvalidOperationException("Init must be called before Play.");
            if (_state == PlaybackState.Playing) return;
            if (_state == PlaybackState.Paused)
            {
                _state = PlaybackState.Playing;
                SdlNative.SDL_PauseAudioDevice(_device, 0);
                return;
            }
            if (_thread?.IsAlive == true) throw new InvalidOperationException("The previous PCM source is still stopping.");
            _stop?.Dispose();
            _stop = new CancellationTokenSource();
            _finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            long generation = ++_generation;
            _device = LinuxAudio.Open(index, false, _source.WaveFormat, Math.Clamp(latency / Math.Max(1, buffers), 5, 100));
            _state = PlaybackState.Playing;
            var source = _source;
            var stopSource = _stop;
            uint device = _device;
            var finished = _finished;
            _thread = new Thread(() => Run(source, device, generation, stopSource, finished)) { IsBackground = true, Name = "PitCrew Linux audio output" };
            SdlNative.SDL_PauseAudioDevice(device, 0);
            _thread.Start();
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_state != PlaybackState.Playing) return;
            _state = PlaybackState.Paused;
            SdlNative.SDL_PauseAudioDevice(_device, 1);
        }
    }

    public void Stop()
    {
        Thread? thread;
        Task? finished;
        lock (_gate)
        {
            _state = PlaybackState.Stopped;
            _stop?.Cancel();
            if (_device != 0)
            {
                SdlNative.SDL_PauseAudioDevice(_device, 1);
                SdlNative.SDL_ClearQueuedAudio(_device);
            }
            thread = _thread;
            finished = _finished?.Task;
        }
        if (thread != null && thread != Thread.CurrentThread) finished?.Wait(1000);
    }

    private void Run(IWaveProvider source, uint device, long generation, CancellationTokenSource stopSource, TaskCompletionSource finished)
    {
        var token = stopSource.Token;
        Exception? error = null;
        try
        {
            int maximum = LinuxAudio.Bytes(source.WaveFormat, Math.Clamp(latency, 20, 1000));
            var buffer = new byte[LinuxAudio.Bytes(source.WaveFormat, Math.Clamp(latency / Math.Max(1, buffers), 5, 50))];
            bool ended = false;
            while (!token.IsCancellationRequested)
            {
                if (_state == PlaybackState.Paused) { token.WaitHandle.WaitOne(5); continue; }
                if (SdlNative.SDL_GetAudioDeviceStatus(device) == 0) throw new IOException("The Linux sound output disconnected.");
                uint queued = SdlNative.SDL_GetQueuedAudioSize(device);
                if (ended) { if (queued == 0) break; token.WaitHandle.WaitOne(5); continue; }
                if (queued >= maximum) { token.WaitHandle.WaitOne(5); continue; }
                int read = source.Read(buffer, 0, buffer.Length);
                if (token.IsCancellationRequested) break;
                if (read <= 0) { ended = true; continue; }
                if (read % source.WaveFormat.BlockAlign != 0) throw new InvalidDataException("The PCM source returned an incomplete sample frame.");
                LinuxAudio.Volume(buffer, read, source.WaveFormat, _volume);
                if (SdlNative.SDL_QueueAudio(device, buffer, (uint)read) != 0) throw SdlNative.Error("Cannot queue sound");
            }
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) error = ex; }
        finally
        {
            bool interrupted = token.IsCancellationRequested || error != null;
            bool close;
            lock (_gate)
            {
                close = generation == _generation && _device == device;
                if (close) _device = 0;
            }
            // A cancelled queue is already silent. PulseAudio may take seconds to retire its
            // native thread; let that cleanup continue on this worker after the managed stream
            // has stopped. EOF still drains/closes before reporting completion.
            if (close && interrupted) { SdlNative.SDL_PauseAudioDevice(device, 1); SdlNative.SDL_ClearQueuedAudio(device); }
            if (close && !interrupted) SdlNative.SDL_CloseAudioDevice(device);
            lock (_gate)
            {
                if (generation == _generation) { _state = PlaybackState.Stopped; _thread = null; }
                if (ReferenceEquals(_stop, stopSource)) _stop = null;
                stopSource.Dispose();
            }
            finished.TrySetResult();
            try { PlaybackStopped?.Invoke(this, new StoppedEventArgs(error)); }
            catch (Exception ex) { AppLog.Sync.Append($"Audio stopped handler: {ex.Message}{Environment.NewLine}"); }
            finally { if (close && interrupted) SdlNative.SDL_CloseAudioDevice(device); }
        }
    }

    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; }
        Stop();
        lock (_gate) if (_thread == null) { _stop?.Dispose(); _stop = null; }
    }
}

/// <summary>A real capture device with bounded buffers. Native delivery stops before its worker retires the device.</summary>
internal sealed class LinuxAudioInput(int index, WaveFormat format, int milliseconds, int buffers) : IWaveIn
{
    private readonly object _gate = new();
    private CancellationTokenSource? _stop;
    private TaskCompletionSource? _finished;
    private Thread? _thread;
    private uint _device;
    private bool _disposed;
    private long _generation;
    private WaveFormat _format = format;
    public WaveFormat WaveFormat
    {
        get => _format;
        set { lock (_gate) { if (_device != 0) throw new InvalidOperationException("Stop capture before changing its format."); _format = value; } }
    }
    public event EventHandler<WaveInEventArgs>? DataAvailable;
    public event EventHandler<StoppedEventArgs>? RecordingStopped;

    public void StartRecording()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_device != 0) return;
            if (_thread?.IsAlive == true) throw new InvalidOperationException("The previous capture handler is still stopping.");
            _stop?.Dispose(); _stop = new CancellationTokenSource();
            _finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            uint device = _device = LinuxAudio.Open(index, true, WaveFormat, milliseconds);
            long generation = ++_generation;
            var stopSource = _stop;
            var waveFormat = WaveFormat;
            var finished = _finished;
            _thread = new Thread(() => Run(device, waveFormat, generation, stopSource, finished)) { IsBackground = true, Name = "PitCrew Linux microphone" };
            SdlNative.SDL_ClearQueuedAudio(device);
            SdlNative.SDL_PauseAudioDevice(device, 0);
            _thread.Start();
        }
    }

    public void StopRecording()
    {
        Thread? thread;
        Task? finished;
        lock (_gate)
        {
            _stop?.Cancel();
            if (_device != 0) SdlNative.SDL_PauseAudioDevice(_device, 1);
            thread = _thread;
            finished = _finished?.Task;
        }
        if (thread != null && thread != Thread.CurrentThread) finished?.Wait(1000);
    }

    private void Run(uint device, WaveFormat format, long generation, CancellationTokenSource stopSource, TaskCompletionSource finished)
    {
        var token = stopSource.Token;
        Exception? error = null;
        try
        {
            var buffer = new byte[LinuxAudio.Bytes(format, milliseconds)];
            var discard = new byte[buffer.Length];
            int maxQueue = Math.Max(format.AverageBytesPerSecond, buffer.Length * Math.Max(2, buffers));
            while (!token.IsCancellationRequested)
            {
                if (SdlNative.SDL_GetAudioDeviceStatus(device) == 0) throw new IOException("The Linux microphone disconnected.");
                uint queued = SdlNative.SDL_GetQueuedAudioSize(device);
                while (queued > maxQueue && !token.IsCancellationRequested)
                {
                    SdlNative.SDL_DequeueAudio(device, discard, (uint)discard.Length);
                    queued = SdlNative.SDL_GetQueuedAudioSize(device);
                }
                int read = (int)SdlNative.SDL_DequeueAudio(device, buffer, (uint)buffer.Length);
                if (token.IsCancellationRequested) break;
                if (read == 0) { token.WaitHandle.WaitOne(5); continue; }
                if (read % format.BlockAlign != 0) throw new InvalidDataException("The microphone returned an incomplete PCM frame.");
                DataAvailable?.Invoke(this, new WaveInEventArgs(buffer, read));
            }
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) error = ex; }
        finally
        {
            bool close;
            lock (_gate)
            {
                close = generation == _generation && _device == device;
                if (generation == _generation) { _device = 0; _thread = null; }
                if (ReferenceEquals(_stop, stopSource)) _stop = null;
                stopSource.Dispose();
            }
            if (close) { SdlNative.SDL_PauseAudioDevice(device, 1); SdlNative.SDL_ClearQueuedAudio(device); }
            finished.TrySetResult();
            try
            {
                if (!_disposed) RecordingStopped?.Invoke(this, new StoppedEventArgs(error));
            }
            catch (Exception ex) { AppLog.Sync.Append($"Capture stopped handler: {ex.Message}{Environment.NewLine}"); }
            finally { if (close) SdlNative.SDL_CloseAudioDevice(device); }
        }
    }

    public void Dispose()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; }
        StopRecording();
        lock (_gate) if (_thread == null) { _stop?.Dispose(); _stop = null; }
    }
}
#endif
