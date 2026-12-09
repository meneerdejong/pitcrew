using System;
using System.Collections.Generic;
using System.IO;
using Concentus.Structs;
using Concentus.Enums;
using NAudio.Wave;

namespace PitCrewSharp.Services
{
    /// <summary>
    /// Handles voice chat audio playback (separate from TTS).
    /// Decodes Opus audio from WebRTC peers and plays back via NAudio.
    /// Uses NAudio WaveOutEvent in shared mode.
    /// </summary>
    public class AudioPlaybackService : IDisposable
    {
        // Opus/WebRTC standard: 48kHz, 16-bit, mono
        private static readonly WaveFormat PlaybackFormat = new WaveFormat(48000, 16, 1);
        private const int SampleRate = 48000;
        private const int Channels = 1;
        private const int FrameSizeMs = 20;
        private const int FrameSizeSamples = SampleRate * FrameSizeMs / 1000; // 960 samples per 20ms
        private const int MaxFrameSize = 5760; // Max Opus frame size (120ms at 48kHz)

        private int _deviceIndex = -1;
        private float _volume = 1.0f;
        private IWavePlayer? _testPlayer;

        // Playback pipeline
        private IWavePlayer? _player;
        private BufferedWaveProvider? _buffer;
        private OpusDecoder? _decoder;
        private readonly object _playbackLock = new();
        private bool _isPlaying;

        public float Volume => _volume;

        public List<AudioDeviceInfo> GetOutputDevices()
        {
            var devices = new List<AudioDeviceInfo>();
            for (int i = -1; i < AudioDevices.OutputCount; i++)
            {
                string name;
                if (i == -1)
                {
                    name = "Default";
                }
                else
                {
                    name = AudioDevices.OutputName(i);
                }
                devices.Add(new AudioDeviceInfo
                {
                    DeviceIndex = i,
                    Name = name,
                    Id = i.ToString()
                });
            }
            return devices;
        }

        public void SetOutputDevice(int deviceIndex)
        {
            _deviceIndex = deviceIndex;
            // If playback is active, restart with new device
            if (_isPlaying)
            {
                StopPlayback();
                StartPlayback();
            }
        }

        public void SetVolume(float volume)
        {
            _volume = Math.Clamp(volume, 0f, 2f);
        }

        /// <summary>
        /// Start the audio playback pipeline.
        /// Call this when joining a voice channel.
        /// </summary>
        public void StartPlayback()
        {
            lock (_playbackLock)
            {
                if (_isPlaying) return;

                try
                {
                    // Create Opus decoder (48kHz, mono) — Concentus 2.x obsolete but functional
#pragma warning disable CS0618
                    _decoder = new OpusDecoder(SampleRate, Channels);
#pragma warning restore CS0618

                    // Create buffered wave provider for queuing decoded PCM
                    _buffer = new BufferedWaveProvider(PlaybackFormat)
                    {
                        BufferLength = SampleRate * 2 * 2,  // 2 seconds buffer (48000 * 2 bytes * 2 sec)
                        DiscardOnBufferOverflow = true       // Drop old audio if buffer fills up
                    };

                    // Create and start WaveOut player
                    _player = AudioDevices.CreateOutput(_deviceIndex,
                        desiredLatency: 100,     // Low latency for voice
                        numberOfBuffers: 3);
                    _player.Init(_buffer);
                    _player.Play();
                    _isPlaying = true;

                    System.Diagnostics.Debug.WriteLine("AudioPlayback: Playback pipeline started");
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"AudioPlayback: StartPlayback failed: {ex.Message}");
                    StopPlayback();
                }
            }
        }

        /// <summary>
        /// Stop the audio playback pipeline.
        /// Call this when leaving a voice channel.
        /// </summary>
        public void StopPlayback()
        {
            lock (_playbackLock)
            {
                _isPlaying = false;

                try
                {
                    _player?.Stop();
                    _player?.Dispose();
                    _player = null;
                }
                catch { }

                _buffer = null;
                _decoder = null;

                System.Diagnostics.Debug.WriteLine("AudioPlayback: Playback pipeline stopped");
            }
        }

        /// <summary>
        /// Decode and queue Opus audio data for playback.
        /// Called from WebRTC OnAudioReceived callback (background thread).
        /// Thread-safe via BufferedWaveProvider.
        /// </summary>
        /// <param name="opusData">Raw Opus-encoded bytes from RTP payload</param>
        public void PlayOpusAudio(byte[] opusData)
        {
            if (!_isPlaying || _decoder == null || _buffer == null || opusData == null || opusData.Length == 0)
                return;

            try
            {
                // Decode Opus to PCM (short[] samples) — Concentus 2.x obsolete but functional
                short[] pcmSamples = new short[MaxFrameSize];
#pragma warning disable CS0618
                int samplesDecoded = _decoder.Decode(opusData, 0, opusData.Length, pcmSamples, 0, MaxFrameSize, false);
#pragma warning restore CS0618

                if (samplesDecoded > 0)
                {
                    // Convert short[] to byte[] (16-bit little-endian)
                    int byteCount = samplesDecoded * 2;
                    byte[] pcmBytes = new byte[byteCount];

                    for (int i = 0; i < samplesDecoded; i++)
                    {
                        // Apply volume
                        float scaledSample = pcmSamples[i] * _volume;
                        short clampedSample = (short)Math.Clamp(scaledSample, short.MinValue, short.MaxValue);
                        pcmBytes[i * 2] = (byte)(clampedSample & 0xFF);
                        pcmBytes[i * 2 + 1] = (byte)((clampedSample >> 8) & 0xFF);
                    }

                    // Queue PCM bytes for playback (thread-safe)
                    _buffer.AddSamples(pcmBytes, 0, byteCount);
                }
            }
            catch (Exception ex)
            {
                // Don't spam debug output — Opus decode errors can happen with packet loss
                System.Diagnostics.Debug.WriteLine($"AudioPlayback: Opus decode error: {ex.Message}");
            }
        }

        /// <summary>Play a test tone (440Hz sine wave, 1 second)</summary>
        public void TestOutput()
        {
            StopTest();

            try
            {
                var sineProvider = new SineWaveProvider(440, 0.3f * _volume);
                _testPlayer = AudioDevices.CreateOutput(_deviceIndex, desiredLatency: 200, numberOfBuffers: 3);
                _testPlayer.Init(sineProvider);
                _testPlayer.Play();

                // Auto-stop after 1 second
                System.Threading.Tasks.Task.Delay(1000).ContinueWith(_ => StopTest());
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"AudioPlayback: Test failed: {ex.Message}");
            }
        }

        public void StopTest()
        {
            try
            {
                _testPlayer?.Stop();
                _testPlayer?.Dispose();
                _testPlayer = null;
            }
            catch { }
        }

        public void Dispose()
        {
            StopPlayback();
            StopTest();
        }
    }

    /// <summary>Simple sine wave generator for audio test</summary>
    internal class SineWaveProvider : IWaveProvider
    {
        private readonly float _frequency;
        private readonly float _amplitude;
        private int _sampleIndex;

        public WaveFormat WaveFormat { get; } = new WaveFormat(48000, 16, 1);

        public SineWaveProvider(float frequency, float amplitude)
        {
            _frequency = frequency;
            _amplitude = Math.Clamp(amplitude, 0f, 1f);
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            int samplesNeeded = count / 2;
            for (int i = 0; i < samplesNeeded; i++)
            {
                double sampleValue = _amplitude * Math.Sin(2 * Math.PI * _frequency * _sampleIndex / WaveFormat.SampleRate);
                short sample = (short)(sampleValue * short.MaxValue);
                buffer[offset + i * 2] = (byte)(sample & 0xFF);
                buffer[offset + i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
                _sampleIndex++;
            }
            return count;
        }
    }
}
