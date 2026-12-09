using NAudio.Wave;
#if WINDOWS
using NAudio.CoreAudioApi;
#endif

namespace PitCrewSharp.Services;

/// <summary>
/// The sound card, behind one door: the only place the app opens an output or a microphone or asks which ones there are.
///
/// Windows: WaveOut/WaveIn (WinMM) in shared mode, exactly as before; the defaults here are NAudio's own, so a call that
/// sets nothing gets what <c>new WaveOutEvent()</c> gave. Everything else the app takes from NAudio (formats, buffers,
/// mixers, resamplers, WAV files) is managed code and runs anywhere; only these calls reach Windows.
///
/// Linux uses SDL2's real system devices (PulseAudio/PipeWire/ALSA), with bounded PCM queues and managed MP3 decoding.
/// A missing audio service is reported as an error; audio is never silently consumed by a dummy device.
/// </summary>
public static class AudioDevices
{
    /// <summary>The sound system stopped answering (false) or came back (true). Only Linux detects this; raised off any lock.</summary>
    public static event Action<bool>? SoundAvailabilityChanged;
    internal static void ReportSoundAvailable(bool available) => SoundAvailabilityChanged?.Invoke(available);

#if WINDOWS
    public static bool SoundStalled => false;

    /// <summary>Outputs by WaveOut number (0..count-1); -1 is the Windows default.</summary>
    public static int OutputCount => WaveOut.DeviceCount;

    /// <summary>The WaveOut name of an output, cut at 31 characters by Windows.</summary>
    public static string OutputName(int device) => WaveOut.GetCapabilities(device).ProductName;

    /// <summary>Microphones by WaveIn number (0..count-1).</summary>
    public static int InputCount => WaveInEvent.DeviceCount;

    /// <summary>The WaveIn name of a microphone.</summary>
    public static string InputName(int device) => WaveInEvent.GetCapabilities(device).ProductName;

    /// <summary>The full names of the active outputs (not cut), for matching the WaveOut names.</summary>
    public static List<string> OutputEndpointNames()
    {
        using var en = new MMDeviceEnumerator();
        return en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
            .Select(d => { try { return d.FriendlyName; } catch { return ""; } })
            .Where(n => n.Length > 0).ToList();
    }

    public static IWavePlayer CreateOutput(int device = -1, int desiredLatency = 300, int numberOfBuffers = 2) =>
        new WaveOutEvent { DeviceNumber = device, DesiredLatency = desiredLatency, NumberOfBuffers = numberOfBuffers };

    public static IWaveIn CreateInput(int device, WaveFormat format, int bufferMilliseconds = 100, int numberOfBuffers = 3) =>
        new WaveInEvent { DeviceNumber = device, WaveFormat = format, BufferMilliseconds = bufferMilliseconds, NumberOfBuffers = numberOfBuffers };

    /// <summary>An MP3 file as a stream (Windows' own MP3 codec, through ACM).</summary>
    public static WaveStream OpenMp3(string path) => new Mp3FileReader(path);
#else
    /// <summary>Sound is off because a native call has not come back.</summary>
    public static bool SoundStalled => SdlNative.AudioIsStalled;

    public static int OutputCount => SdlNative.DeviceCount(capture: false);
    public static string OutputName(int device) => SdlNative.DeviceName(device, capture: false);
    public static int InputCount => SdlNative.DeviceCount(capture: true);
    public static string InputName(int device) => SdlNative.DeviceName(device, capture: true);
    public static List<string> OutputEndpointNames() => Enumerable.Range(0, OutputCount).Select(OutputName).ToList();

    public static IWavePlayer CreateOutput(int device = -1, int desiredLatency = 300, int numberOfBuffers = 2) =>
        new LinuxAudioOutput(device, desiredLatency, numberOfBuffers);

    public static IWaveIn CreateInput(int device, WaveFormat format, int bufferMilliseconds = 100, int numberOfBuffers = 3) =>
        new LinuxAudioInput(device, format, bufferMilliseconds, numberOfBuffers);

    /// <summary>A managed MPEG decoder, without Windows ACM or an external ffmpeg process.</summary>
    public static WaveStream OpenMp3(string path) => new NLayer.NAudioSupport.ManagedMpegStream(path);
#endif
}
