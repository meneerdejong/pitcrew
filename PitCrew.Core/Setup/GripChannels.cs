using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Core.Setup;

/// <summary>
/// What a game gives per wheel for grip (slip angle, load, camber) and for the force feedback (aligning torque per wheel, the
/// torque on the steering shaft), written down once per car and track for sync.log
/// (26 October 2026: the owner wants Carlo to give camber advice where the tyre temperatures cannot, as in ACC with one
/// temperature per tyre). The documents of the games do not settle it: ACC's calls load and camber unused, and nobody says
/// in what unit AC and ACC give their slip angle. So after enough hard cornering the note says per channel whether the game
/// fills it, and its typical size: on the straight (static camber, the car's weight per wheel) and in the corners.
/// </summary>
public sealed class GripChannels
{
    /// <summary>Frames hard in a corner (over 0.8 g) before the note is written: a few laps of a track.</summary>
    public const int CorneringFrames = 600;
    private const float CornerAccel = 8f, StraightAccel = 1f;
    private const int MaxValues = 3000;

    private string _key = "";
    private int _cornering;
    private static readonly string[] Wheels = { "FL", "FR", "RL", "RR" };
    private readonly Channel _slip = new(Wheels), _load = new(Wheels), _camber = new(Wheels), _aligning = new(Wheels),
        _shaft = new(new[] { "" }), _slipSpeed = new(Wheels), _grip = new(Wheels), _stiffness = new(Wheels);

    /// <summary>The note, once there is one for this car and track; null before that.</summary>
    public string? Note { get; private set; }

    public void Add(string game, TelemetryData t)
    {
        string key = $"{game}|{t.CarName}|{t.TrackName}";
        if (key != _key)
        {
            _key = key;
            _cornering = 0;
            Note = null;
            foreach (var c in Channels()) c.Channel.Clear();
        }
        if (Note != null || t.GameState != GameState.IngamePlaying || t.ViewingOtherCar || t.Speed < 15f
            || t.PitMode != PitMode.None || t.LocalAcceleration is not { Length: >= 3 } accel) return;

        float lat = MathF.Abs(accel[0]);
        bool corner = lat >= CornerAccel;
        bool straight = lat < StraightAccel && MathF.Abs(t.Steering) < 0.03f && t.Brake < 0.05f;
        _slip.Add(t.TyreSlipAngle, corner, straight);
        _load.Add(t.TyreLoad, corner, straight);
        _camber.Add(t.TyreCamber, corner, straight);
        _aligning.Add(t.TyreAligningTorque, corner, straight);
        _shaft.Add(float.IsFinite(t.SteeringShaftTorque) ? new[] { t.SteeringShaftTorque } : null, corner, straight);
        _slipSpeed.Add(t.TyreSlipSpeed, corner, straight);
        _grip.Add(t.TyreGrip, corner, straight);
        _stiffness.Add(t.TyreLateralStiffness, corner, straight);
        if (corner && ++_cornering >= CorneringFrames)
        {
            // What the game gives first; what this reader does not read for it at the end, in one go
            var read = Channels().Where(c => c.Channel.Read).Select(c => $"{c.Name} {c.Channel.Describe(c.Unit, c.Absolute, c.Decimals)}");
            var notRead = Channels().Where(c => !c.Channel.Read).Select(c => c.Name).ToList();
            Note = $"{game} / {t.CarName}: " + string.Join("; ", read) + (notRead.Count > 0 ? $"; not read: {string.Join(", ", notRead)}" : "");
        }
    }

    private IEnumerable<(string Name, Channel Channel, string Unit, bool Absolute, int Decimals)> Channels()
    {
        yield return ("slip angle", _slip, "", true, 1);
        yield return ("load", _load, " N", false, 0);
        yield return ("camber", _camber, " deg", false, 1);
        yield return ("aligning torque", _aligning, " Nm", true, 1);
        yield return ("steering torque", _shaft, " Nm", true, 1);
        // AMS2's three fields its header calls obsolete: does it still fill them?
        yield return ("slip speed", _slipSpeed, " m/s", true, 2);
        yield return ("grip", _grip, "", false, 2);
        yield return ("lateral stiffness", _stiffness, "", false, 0);
    }

    private sealed class Channel
    {
        private bool _read, _filled;
        public bool Read => _read;
        private readonly string[] _names;
        private readonly List<float>[] _corner, _straight;

        public Channel(string[] names)
        {
            _names = names;
            _corner = names.Select(_ => new List<float>()).ToArray();
            _straight = names.Select(_ => new List<float>()).ToArray();
        }

        public void Clear()
        {
            _read = _filled = false;
            foreach (var l in _corner.Concat(_straight)) l.Clear();
        }

        public void Add(float[]? values, bool corner, bool straight)
        {
            if (values == null || values.Length != _names.Length) return;
            _read = true;
            for (int w = 0; w < values.Length; w++)
            {
                float v = values[w];
                if (!float.IsFinite(v)) continue;
                if (v != 0f) _filled = true;
                if (corner && _corner[w].Count < MaxValues) _corner[w].Add(v);
                else if (straight && _straight[w].Count < MaxValues) _straight[w].Add(v);
            }
        }

        /// <summary>
        /// "not read", "all zeros", or the medians per wheel on the straight and in the corners the 5-95% range (or, for a
        /// size whose sign is the corner's direction, the median and 95% of the size).
        /// </summary>
        public string Describe(string unit, bool absolute, int decimals = 1)
        {
            if (!_read) return "not read for this game";
            if (!_filled) return "all zeros (not filled by the game)";
            string N(float v) => v.ToString("F" + decimals, System.Globalization.CultureInfo.InvariantCulture);
            string L(string name, string value) => name.Length == 0 ? value : name + " " + value;
            string straight = string.Join(" ", _names.Select((n, w) =>
                L(n, _straight[w].Count > 0 ? N(Quantile(_straight[w], 0.5f, false)) : "-")));
            string corner = string.Join(" ", _names.Select((n, w) => L(n, _corner[w].Count == 0 ? "-"
                : absolute
                    ? $"{N(Quantile(_corner[w], 0.5f, true))}/{N(Quantile(_corner[w], 0.95f, true))}"
                    : $"{N(Quantile(_corner[w], 0.05f, false))}..{N(Quantile(_corner[w], 0.95f, false))}")));
            return $"straight {straight}{unit}, corners {corner}{unit}" + (absolute ? " (size median/95%)" : " (5-95%)");
        }

        private static float Quantile(List<float> values, float q, bool absolute)
        {
            var v = values.Select(x => absolute ? MathF.Abs(x) : x).OrderBy(x => x).ToList();
            return v[Math.Clamp((int)(q * v.Count), 0, v.Count - 1)];
        }
    }
}
