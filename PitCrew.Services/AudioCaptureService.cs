using System;
using System.Collections.Generic;
using NAudio.Wave;

namespace PitCrewSharp.Services
{
    public class AudioDeviceInfo
    {
        public int DeviceIndex { get; set; }
        public string Name { get; set; } = "";
        public string Id { get; set; } = "";
    }

    /// <summary>
    /// Captures audio from microphone using NAudio WaveInEvent.
    /// Provides VU meter level and raw PCM data for WebRTC.
    /// Format: 48kHz, 16-bit, mono (WebRTC standard).
    /// </summary>
    public class AudioCaptureService : IDisposable
    {
        private IWaveIn? _waveIn;
        private readonly object _captureGate = new();
        private bool _disposed;
        private int _deviceIndex = -1;
        private float _volume = 1.0f;
        private bool _isCapturing;
        private bool _isTesting;
        private float _currentLevel;

        // 48kHz 16-bit mono — WebRTC/Opus standard
        public static readonly WaveFormat CaptureFormat = new WaveFormat(48000, 16, 1);

        public bool IsCapturing { get { lock (_captureGate) return _isCapturing; } }

        /// <summary>Fired when audio data is captured (raw PCM bytes)</summary>
        public event EventHandler<byte[]>? OnAudioCaptured;

        /// <summary>Fired when audio level changes (for VU meter, 0.0-1.0)</summary>
        public event EventHandler<float>? OnLevelChanged;

        public List<AudioDeviceInfo> GetInputDevices()
        {
            var devices = new List<AudioDeviceInfo>();
            for (int i = 0; i < AudioDevices.InputCount; i++)
            {
                devices.Add(new AudioDeviceInfo
                {
                    DeviceIndex = i,
                    Name = AudioDevices.InputName(i),
                    Id = i.ToString()
                });
            }
            return devices;
        }

        /// <summary>
        /// The WaveIn number of the microphone with this name now, else <paramref name="fallback"/> (if it exists), else -1.
        /// Windows numbers the microphones in the order they are there: a VR headset or SteamVR adding its own (Virtual
        /// Desktop Audio, Steam Streaming Microphone) shifts them, and a saved number then opens another microphone. On
        /// 9 Oct 2026 that was SteamVR's, muted in Windows: twelve voice notes of pure silence.
        /// </summary>
        public static int FindInputDevice(string? name, int fallback = -1)
        {
            int count = AudioDevices.InputCount;
            if (!string.IsNullOrEmpty(name))
                for (int i = 0; i < count; i++)
                    if (AudioDevices.InputName(i) == name) return i;
            return fallback >= 0 && fallback < count ? fallback : -1;
        }

        private string? _deviceName;

        public void SetInputDevice(int deviceIndex)
        {
            _deviceIndex = deviceIndex;
            try { _deviceName = deviceIndex >= 0 && deviceIndex < AudioDevices.InputCount ? AudioDevices.InputName(deviceIndex) : null; }
            catch { _deviceName = null; }
            if (_isCapturing)
            {
                StopCapture();
                StartCapture();
            }
        }

        public void SetVolume(float volume)
        {
            _volume = Math.Clamp(volume, 0f, 2f);
        }

        public void StartCapture()
        {
            IWaveIn? input = null;
            try
            {
                lock (_captureGate)
                {
                    if (_disposed || _isCapturing) return;
                    int device = FindInputDevice(_deviceName, _deviceIndex);
                    if (device < 0 && OperatingSystem.IsWindows()) device = 0;
                    input = AudioDevices.CreateInput(device, CaptureFormat,
                        bufferMilliseconds: 20);  // 20ms buffers for low latency
                    input.DataAvailable += OnDataAvailable;
                    input.RecordingStopped += OnRecordingStopped;
                    _waveIn = input;
                    _isCapturing = true;
                }
                input.StartRecording();
                if (!IsCurrent(input)) CloseInput(input);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AudioCapture: Failed to start: {ex.Message}");
                lock (_captureGate) if (ReferenceEquals(_waveIn, input)) { _waveIn = null; _isCapturing = false; }
                CloseInput(input);
            }
        }

        public void StopCapture()
        {
            IWaveIn? input;
            lock (_captureGate)
            {
                input = _waveIn; _waveIn = null; _isCapturing = false;
            }
            CloseInput(input);
        }

        /// <summary>Start capture just for level metering (test mode)</summary>
        public void StartTest()
        {
            _isTesting = true;
            StartCapture();
        }

        public void StopTest()
        {
            _isTesting = false;
            StopCapture();
            _currentLevel = 0;
            OnLevelChanged?.Invoke(this, 0);
        }

        private void OnDataAvailable(object? sender, WaveInEventArgs e)
        {
            if (e.BytesRecorded == 0 || !IsCurrent(sender)) return;

            // Calculate RMS level for VU meter
            float maxSample = 0;
            for (int i = 0; i < e.BytesRecorded; i += 2)
            {
                if (i + 1 < e.BytesRecorded)
                {
                    short sample = (short)(e.Buffer[i] | (e.Buffer[i + 1] << 8));
                    float abs = Math.Abs(sample / 32768f);
                    if (abs > maxSample) maxSample = abs;
                }
            }

            if (!IsCurrent(sender)) return;
            _currentLevel = maxSample * _volume;
            _currentLevel = Math.Min(_currentLevel, 1.0f);
            OnLevelChanged?.Invoke(this, _currentLevel);

            // Apply volume and send PCM data (skip if just testing)
            if (!_isTesting)
            {
                byte[] buffer;
                if (Math.Abs(_volume - 1.0f) > 0.01f)
                {
                    // Apply volume scaling
                    buffer = new byte[e.BytesRecorded];
                    for (int i = 0; i < e.BytesRecorded; i += 2)
                    {
                        if (i + 1 < e.BytesRecorded)
                        {
                            short sample = (short)(e.Buffer[i] | (e.Buffer[i + 1] << 8));
                            sample = (short)Math.Clamp(sample * _volume, short.MinValue, short.MaxValue);
                            buffer[i] = (byte)(sample & 0xFF);
                            buffer[i + 1] = (byte)((sample >> 8) & 0xFF);
                        }
                    }
                }
                else
                {
                    buffer = new byte[e.BytesRecorded];
                    Array.Copy(e.Buffer, buffer, e.BytesRecorded);
                }

                if (IsCurrent(sender)) OnAudioCaptured?.Invoke(this, buffer);
            }
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs e)
        {
            IWaveIn? input;
            lock (_captureGate)
            {
                if (!ReferenceEquals(sender, _waveIn)) return;
                input = _waveIn; _waveIn = null; _isCapturing = false;
            }
            try { input?.Dispose(); } catch { }
        }

        public void Dispose()
        {
            lock (_captureGate) { if (_disposed) return; _disposed = true; }
            StopCapture();
        }

        private bool IsCurrent(object? input) { lock (_captureGate) return !_disposed && _isCapturing && ReferenceEquals(input, _waveIn); }

        private static void CloseInput(IWaveIn? input)
        {
            if (input == null) return;
            try { input.StopRecording(); } catch { }
            try { input.Dispose(); } catch { }
        }
    }
}
