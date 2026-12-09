using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Valve.VR;

namespace PitCrewSharp.Services
{
    /// <summary>
    /// Lightweight VR headset detection service.
    /// Polls for SteamVR process every 5 seconds, confirms HMD via OpenVR.
    /// Zero overhead when VR is not running.
    /// </summary>
    public class VrDetectionService : IDisposable
    {
        private Timer? _pollTimer;
        private bool _isVrActive;
        private bool _isMonitoring;
        private bool _disposed;
        private string? _hmdName;
        private string? _headsetPlaybackDevice;
        private string? _headsetRecordDevice;

        private const int PollIntervalMs = 5000; // 5 seconds
        private static void VrLog(string msg)
        {
            var line = $"[{DateTime.Now:HH:mm:ss.fff}] VrDetection: {msg}";
            System.Diagnostics.Debug.WriteLine(line);
            AppLog.Vr.Append(line + "\n");
        }

        public bool IsVrActive => _isVrActive;
        public string? HmdName => _hmdName;

        /// <summary>Fired when VR state changes (true = VR detected, false = VR lost)</summary>
        public event EventHandler<bool>? VrStateChanged;

        /// <summary>Fired when VR audio devices are detected</summary>
        public event EventHandler<VrAudioDevices>? VrAudioDevicesDetected;

        /// <summary>Start polling for VR headset</summary>
        public void StartMonitoring()
        {
            if (_isMonitoring) return;
            _isMonitoring = true;

            VrLog("Starting VR monitoring (5s interval)");
            _pollTimer = new Timer(PollVrStatus, null, 0, PollIntervalMs);
        }

        /// <summary>Stop polling</summary>
        public void StopMonitoring()
        {
            _isMonitoring = false;
            _pollTimer?.Dispose();
            _pollTimer = null;

            if (_isVrActive)
            {
                _isVrActive = false;
                _hmdName = null;
                _headsetPlaybackDevice = null;
                _headsetRecordDevice = null;
                VrStateChanged?.Invoke(this, false);
            }

            System.Diagnostics.Debug.WriteLine("VrDetection: Monitoring stopped");
        }

        private void PollVrStatus(object? state)
        {
            if (!_isMonitoring) return;

            try
            {
                bool steamVrRunning = IsSteamVrRunning();

                if (steamVrRunning && !_isVrActive)
                {
                    VrLog("SteamVR detected! Confirming HMD...");
                    if (TryConfirmHmd())
                    {
                        _isVrActive = true;
                        VrLog($"VR ACTIVE — HMD: {_hmdName}");
                        FetchAudioDevices();
                        VrLog("Firing VrStateChanged(true)...");
                        VrStateChanged?.Invoke(this, true);
                        VrLog("VrStateChanged(true) returned");
                    }
                    else
                    {
                        VrLog("TryConfirmHmd FAILED — SteamVR running but no HMD confirmed");
                    }
                }
                else if (!steamVrRunning && _isVrActive)
                {
                    _isVrActive = false;
                    _hmdName = null;
                    _headsetPlaybackDevice = null;
                    _headsetRecordDevice = null;
                    VrLog("VR INACTIVE — SteamVR stopped");
                    VrStateChanged?.Invoke(this, false);
                }
            }
            catch (Exception ex)
            {
                VrLog($"Poll EXCEPTION: {ex.Message}\n{ex.StackTrace}");
            }
        }

        /// <summary>Check if vrserver.exe (SteamVR) is running</summary>
        private bool IsSteamVrRunning()
        {
            try
            {
                var processes = Process.GetProcessesByName("vrserver");
                bool running = processes.Length > 0;
                foreach (var p in processes) p.Dispose();
                return running;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Confirm HMD is connected via OpenVR Background init</summary>
        private bool TryConfirmHmd()
        {
            try
            {
                var error = EVRInitError.None;
                OpenVR.Init(ref error, EVRApplicationType.VRApplication_Background);

                if (error == EVRInitError.None)
                {
                    _hmdName = GetTrackedDeviceString(0, ETrackedDeviceProperty.Prop_TrackingSystemName_String);
                    var modelName = GetTrackedDeviceString(0, ETrackedDeviceProperty.Prop_ModelNumber_String);
                    if (!string.IsNullOrEmpty(modelName))
                        _hmdName = modelName;

                    OpenVR.Shutdown();
                    VrLog($"TryConfirmHmd OK: {_hmdName}");
                    return true;
                }
                else
                {
                    VrLog($"OpenVR Background init failed: {error}");
                    return false;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"VrDetection: TryConfirmHmd error: {ex.Message}");
                return false;
            }
        }

        /// <summary>Fetch headset audio device names from SteamVR settings</summary>
        private void FetchAudioDevices()
        {
            try
            {
                var error = EVRInitError.None;
                OpenVR.Init(ref error, EVRApplicationType.VRApplication_Utility);

                if (error != EVRInitError.None)
                {
                    System.Diagnostics.Debug.WriteLine($"VrDetection: Utility init failed: {error}");
                    return;
                }

                var settingsError = EVRSettingsError.None;
                var sb = new StringBuilder(256);

                // Get headset playback device (speakers)
                OpenVR.Settings.GetString("audio", "onPlaybackDevice", sb, 256, ref settingsError);
                if (settingsError == EVRSettingsError.None && sb.Length > 0)
                {
                    _headsetPlaybackDevice = sb.ToString();
                    System.Diagnostics.Debug.WriteLine($"VrDetection: Headset playback: {_headsetPlaybackDevice}");
                }

                // Get headset recording device (mic)
                sb.Clear();
                settingsError = EVRSettingsError.None;
                OpenVR.Settings.GetString("audio", "onRecordDevice", sb, 256, ref settingsError);
                if (settingsError == EVRSettingsError.None && sb.Length > 0)
                {
                    _headsetRecordDevice = sb.ToString();
                    System.Diagnostics.Debug.WriteLine($"VrDetection: Headset mic: {_headsetRecordDevice}");
                }

                OpenVR.Shutdown();

                // Fire event with audio device info
                if (_headsetPlaybackDevice != null || _headsetRecordDevice != null)
                {
                    VrAudioDevicesDetected?.Invoke(this, new VrAudioDevices
                    {
                        PlaybackDevice = _headsetPlaybackDevice,
                        RecordDevice = _headsetRecordDevice
                    });
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"VrDetection: FetchAudioDevices error: {ex.Message}");
            }
        }

        /// <summary>Get a string property from a tracked device</summary>
        private string? GetTrackedDeviceString(uint deviceIndex, ETrackedDeviceProperty prop)
        {
            try
            {
                var error = ETrackedPropertyError.TrackedProp_Success;
                uint bufferSize = OpenVR.System.GetStringTrackedDeviceProperty(deviceIndex, prop, null, 0, ref error);
                if (bufferSize <= 1) return null;

                var sb = new StringBuilder((int)bufferSize);
                OpenVR.System.GetStringTrackedDeviceProperty(deviceIndex, prop, sb, bufferSize, ref error);
                return error == ETrackedPropertyError.TrackedProp_Success ? sb.ToString() : null;
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            StopMonitoring();
        }
    }

    /// <summary>VR audio device information</summary>
    public class VrAudioDevices
    {
        public string? PlaybackDevice { get; set; }
        public string? RecordDevice { get; set; }
    }
}
