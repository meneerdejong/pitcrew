using System.Globalization;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Services.Replay;

/// <summary>
/// Replays without a named timing field still have a car or a circuit. Fred describes only available measurements and
/// supplied track background; a racing order, an overtake, a driver intention or a stage record cannot be reconstructed.
/// </summary>
public sealed class ReplaySoloCommentary(ResponseManager lines, RaceCommentary.IAir air)
{
    public bool CircuitHistoryAvailable { get; set; } = true;
    private string _focus = "", _track = "";
    private double _lastSpoken = double.NegativeInfinity, _brakingSince = -1;
    private float _beforeBrake, _lastSpeed, _spokenSpeed;
    private bool _braking, _inputsKnown;
    private IReadOnlyList<string> _history = Array.Empty<string>();
    private readonly HashSet<int> _usedHistory = new();

    public void Reset()
    {
        _focus = ""; _track = ""; _lastSpoken = double.NegativeInfinity;
        _brakingSince = -1; _braking = _inputsKnown = false; _lastSpeed = _spokenSpeed = 0;
        _history = Array.Empty<string>(); _usedHistory.Clear();
    }

    /// <summary>Discard time-sensitive car observations, preserving already told circuit history across pause/seek.</summary>
    public void Suspend(double now)
    {
        _focus = ""; _lastSpoken = now; _brakingSince = -1; _braking = _inputsKnown = false;
        _lastSpeed = _spokenSpeed = 0;
    }

    public void Observe(TelemetryData t, double now)
    {
        string track = $"{t.TrackName}|{t.TrackVariation}|{lines.CurrentLanguage}";
        if (track != _track)
        {
            _track = track;
            _history = CircuitHistoryAvailable ? TrackHistory.Facts(t.TrackName, t.TrackVariation, lines.CurrentLanguage) : Array.Empty<string>();
            _usedHistory.Clear();
            _lastSpoken = now; // establish the picture before starting a story
        }
        string focus = t.Replay?.FocusId ?? "";
        if (focus != _focus) { _focus = focus; _braking = _inputsKnown = false; _brakingSince = -1; _lastSpeed = 0; }
        bool physics = t.Replay?.VehicleTelemetryAvailable == true && float.IsFinite(t.SpeedKph) && t.Speed >= 0;
        if (!physics) { _lastSpeed = 0; _braking = false; _brakingSince = -1; }
        bool inputs = physics && t.Replay?.InputsAvailable == true && float.IsFinite(t.Brake);
        bool braking = inputs && t.Brake >= 0.4f;
        if (braking && !_braking && _inputsKnown) { _brakingSince = now; _beforeBrake = _lastSpeed; }
        _braking = braking;
        _inputsKnown = inputs;
        if (!braking) _brakingSince = -1;
        if (physics) _lastSpeed = t.SpeedKph;
        if (!air.IsClear() || now - _lastSpoken < 30) return;
        if (braking && _brakingSince >= 0 && now - _brakingSince is >= 0.2 and <= 2 && _beforeBrake >= 80)
        {
            if (Say("replay_braking", MathF.Round(_beforeBrake).ToString("0", CultureInfo.InvariantCulture))) _brakingSince = -1;
            return;
        }
        if (physics && now - _lastSpoken >= 90 && t.SpeedKph >= 80 && Math.Abs(t.SpeedKph - _spokenSpeed) >= 20)
        {
            if (Say("replay_speed", MathF.Round(t.SpeedKph).ToString("0", CultureInfo.InvariantCulture))) _spokenSpeed = t.SpeedKph;
            return;
        }
        if (now - _lastSpoken < 100) return;
        for (int i = 0; i < _history.Count; i++)
        {
            if (_usedHistory.Contains(i)) continue;
            if (Say("history_fact", _history[i])) _usedHistory.Add(i);
            return;
        }

        bool Say(string trigger, params object[] args)
        {
            string template = lines.GetRandomResponse("Fred", trigger);
            if (template.Length == 0) return false;
            string text;
            try { text = string.Format(CultureInfo.InvariantCulture, template, args); }
            catch (FormatException) { return false; }
            if (!air.Say(text, "Fred", trigger)) return false;
            _lastSpoken = now;
            return true;
        }
    }
}
