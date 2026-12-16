// Put into the copy of PitCrew.Services by rewrite_clock.py (see VirtualClock.cs): AudioDevices.CreateOutput and
// CreateInput become these, which throw as when there is no sound device. The cue player catches it and is not ready;
// no sound device is ever opened by the engine replay.
public static class VirtualAudio
{
    public static NAudio.Wave.IWavePlayer NoAudioOutput(int device = -1, int desiredLatency = 300, int numberOfBuffers = 2) =>
        throw new InvalidOperationException("no sound device in the engine replay");

    public static NAudio.Wave.IWaveIn NoAudioInput(int device, NAudio.Wave.WaveFormat format, int bufferMilliseconds = 100, int numberOfBuffers = 3) =>
        throw new InvalidOperationException("no sound device in the engine replay");
}
