using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.Services;

/// <summary>Protect a spotter clip from less urgent calls. Safety updates must never wait for audio.</summary>
public sealed class SpotterAudioGate
{
    private double _playingUntil;

    public bool ShouldSpeak(RaceSpotter.Call call, double now) =>
        now >= _playingUntil || (call.Trigger != "spot_still_there" && call.Trigger != "spot_pit_in");

    public void Started(double now, double duration) => _playingUntil = now + Math.Max(0, duration);
    public void Reset() => _playingUntil = 0;
}
