namespace PitCrewSharp.Core.Setup;

/// <summary>
/// The tyres per wheel over a stint, from the grip channels a game gives (slip angle, load, camber; see GripChannels), as the
/// ground for Carlo's camber and balance advice once drives show what the numbers do (26 October 2026). Not spoken yet, only
/// in Carlo's stint log line:
///  - camber on the straight and in the middle of a corner on the loaded wheel of each axle (the one with the most load: the
///    outside wheel, whatever side the game calls left), time-weighted;
///  - the size of the slip angle per axle in the middle of a corner (neither braking nor full throttle): a front axle that
///    slips more than the rear at the limit is understeer, a rear that slips more oversteer.
/// </summary>
public sealed class TyreGripStats
{
    private const float CornerAccel = 8f, StraightAccel = 1f;

    private readonly double[] _straightCamber = new double[4], _straightWeight = new double[4];
    private readonly double[] _loadedCamber = new double[2], _loadedWeight = new double[2];
    private readonly double[] _slip = new double[2];
    private double _slipWeight;
    private bool _anyLoad, _anyCamber, _anySlip;

    /// <param name="lateral">m/s² across the car.</param>
    public void Add(float[]? slip, float[]? load, float[]? camber, float lateral, float steering, float throttle, float brake, float dt)
    {
        if (dt <= 0f) return;
        float lat = MathF.Abs(lateral);
        bool corner = lat >= CornerAccel, straight = lat < StraightAccel && MathF.Abs(steering) < 0.03f && brake < 0.05f;
        bool loadGiven = load is { Length: 4 } && load.Any(l => l > 0f && float.IsFinite(l));
        bool camberGiven = camber is { Length: 4 } && camber.Any(c => c != 0f && float.IsFinite(c));
        bool slipGiven = slip is { Length: 4 } && slip.Any(s => s != 0f && float.IsFinite(s));
        _anyLoad |= loadGiven; _anyCamber |= camberGiven; _anySlip |= slipGiven;

        if (camberGiven && straight)
            for (int w = 0; w < 4; w++)
            {
                _straightCamber[w] += camber![w] * dt;
                _straightWeight[w] += dt;
            }
        if (camberGiven && loadGiven && corner)
            for (int axle = 0; axle < 2; axle++)
            {
                int a = axle * 2, b = a + 1;
                int loaded = load![a] >= load[b] ? a : b;
                _loadedCamber[axle] += camber![loaded] * dt;
                _loadedWeight[axle] += dt;
            }
        if (slipGiven && corner && brake < 0.05f && throttle < 0.9f)
        {
            _slip[0] += (MathF.Abs(slip![0]) + MathF.Abs(slip[1])) / 2f * dt;
            _slip[1] += (MathF.Abs(slip[2]) + MathF.Abs(slip[3])) / 2f * dt;
            _slipWeight += dt;
        }
    }

    public bool HasAny => _anyLoad || _anyCamber || _anySlip;

    /// <summary>Camber of a wheel on the straight (degrees), NaN without data.</summary>
    public float StraightCamber(int wheel) => _straightWeight[wheel] > 1 ? (float)(_straightCamber[wheel] / _straightWeight[wheel]) : float.NaN;

    /// <summary>Camber of the loaded wheel of an axle (0 front, 1 rear) in the corners (degrees), NaN without data.</summary>
    public float LoadedCamber(int axle) => _loadedWeight[axle] > 1 ? (float)(_loadedCamber[axle] / _loadedWeight[axle]) : float.NaN;

    /// <summary>The size of the slip angle of an axle (0 front, 1 rear) in mid-corner, as the game gives it; NaN without data.</summary>
    public float MidCornerSlip(int axle) => _slipWeight > 1 ? (float)(_slip[axle] / _slipWeight) : float.NaN;

    /// <summary>For Carlo's stint log line; empty when the game gives none of it.</summary>
    public string Describe()
    {
        if (!HasAny) return "";
        static string N(float v) => float.IsNaN(v) ? "-" : v.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        return $"camber recht {N(StraightCamber(0))}/{N(StraightCamber(1))}/{N(StraightCamber(2))}/{N(StraightCamber(3))}, "
             + $"belaste wiel in de bocht voor {N(LoadedCamber(0))} achter {N(LoadedCamber(1))}; "
             + $"slip midden bocht voor {N(MidCornerSlip(0))} achter {N(MidCornerSlip(1))}"
             + (_anyLoad ? "" : " (geen belasting)") + (_anyCamber ? "" : " (geen camber)") + (_anySlip ? "" : " (geen sliphoek)");
    }
}
