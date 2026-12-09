using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Carlo on the car's health (PitCrew.Core/Coaching/CarHealth): a puncture or a lost wheel and heavy damage at once, the rest
/// in its turn. In AMS2, LMU and RaceRoom (since 28 October 2026), the games whose damage is known; elsewhere the general
/// damage line stays.
/// </summary>
public partial class CoachingEngine
{
    private readonly CarHealth _carHealth = new();
    private bool _carHealthOn;

    private void ResetCarHealth(string? gameName)
    {
        _carHealth.Reset();
        _carHealthOn = gameName is "Automobilista 2" or "Le Mans Ultimate" or "RaceRoom Racing Experience";
        // LMU only gives dents as aero damage; per-part damage (0..1) is AMS2's and RaceRoom's.
        _carHealth.DamagePerPart = gameName is "Automobilista 2" or "RaceRoom Racing Experience";
    }

    private void UpdateCarHealth(TelemetryData t)
    {
        if (!_carHealthOn || RallyMode || DriftMode) return;
        double now = CornerClock?.Invoke() ?? _cornerClock.Elapsed.TotalSeconds;
        foreach (var call in _carHealth.Update(t, now, t.SessionState == SessionState.Race))
        {
            var args = call.Args.Select(a => a is CarHealth.WheelRef w ? (object)L.Get(w.Key) : a).ToArray();
            string? text = _responseManager.GetRandomResponse("Carlo", call.Trigger) is { Length: > 0 } line
                ? (args.Length > 0 ? SafeFormat(line, args) : line)
                : null;
            if (string.IsNullOrEmpty(text) || text.Contains('{'))
            {
                OnAwareness?.Invoke($"Carlo {call.Trigger}: no line ({call.Why})");
                continue;
            }
            bool spoken = SpeakAwareness(text, "Carlo", call.Trigger, call.Urgent);
            OnAwareness?.Invoke($"Carlo {call.Trigger}{(call.Urgent ? " (urgent)" : "")}{(spoken ? "" : " not spoken")}: {call.Why}");
        }
    }
}
