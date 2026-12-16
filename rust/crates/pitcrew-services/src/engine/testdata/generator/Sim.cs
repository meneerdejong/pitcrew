// A made-up circuit and cars that drive it, for the engine generator. Nothing here has to match anything on the Rust
// side: the frames it makes are written out and read back (Codec), and the Rust test reads the same text.
//
// The circuit ("Parity Ring", 2.36 km, clockwise): the start-finish straight, a slow right (T1), a straight, a fast right
// (T2), the back straight with a left-right-left chicane, a slow right (T3), a straight and a fast right (T4). Opposite
// corners have the same radius, so it closes by construction.
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

sealed class Track
{
    public readonly string Name;
    public readonly float Length;
    /// <summary>Per metre: x, z, heading (radians, 0 = +x, turning right is negative), curvature (1/m, right negative).</summary>
    public readonly float[] X, Z, Heading, Curv;

    private Track(string name, List<(double Len, double Curv)> pieces)
    {
        Name = name;
        double total = pieces.Sum(p => p.Len);
        int n = (int)Math.Round(total);
        Length = n;
        X = new float[n + 1]; Z = new float[n + 1]; Heading = new float[n + 1]; Curv = new float[n + 1];
        double x = 0, z = 0, h = 0, s = 0;
        int piece = 0;
        double pieceEnd = pieces[0].Len;
        const int sub = 20;
        for (int i = 0; i <= n; i++)
        {
            X[i] = (float)x; Z[i] = (float)z; Heading[i] = (float)h;
            while (piece < pieces.Count - 1 && s >= pieceEnd - 1e-9) { piece++; pieceEnd += pieces[piece].Len; }
            Curv[i] = (float)pieces[piece].Curv;
            double step = total / n / sub;
            for (int k = 0; k < sub; k++)
            {
                double at = s + step * (k + 0.5);
                int p = 0; double end = pieces[0].Len;
                while (p < pieces.Count - 1 && at >= end) { p++; end += pieces[p].Len; }
                double c = pieces[p].Curv;
                x += Math.Cos(h + c * step / 2) * step;
                z += Math.Sin(h + c * step / 2) * step;
                h += c * step;
            }
            s += total / n;
        }
    }

    public static Track ParityRing()
    {
        const double r1 = 35, r2 = 110, rc = 40, a = 35 * Math.PI / 180;
        double chicaneForward = 4 * rc * Math.Sin(a);
        var p = new List<(double, double)>
        {
            (600, 0),
            (r1 * Math.PI / 2, -1 / r1),
            (350, 0),
            (r2 * Math.PI / 2, -1 / r2),
            (250, 0),
            (rc * a, 1 / rc), (rc * 2 * a, -1 / rc), (rc * a, 1 / rc),
            (600 - 250 - chicaneForward, 0),
            (r1 * Math.PI / 2, -1 / r1),
            (350, 0),
            (r2 * Math.PI / 2, -1 / r2),
        };
        return new Track("Parity Ring", p);
    }

    public int Index(double s)
    {
        double m = s % Length;
        if (m < 0) m += Length;
        return Math.Min((int)m, (int)Length - 1);
    }

    public float OnLap(double s)
    {
        double m = s % Length;
        if (m < 0) m += Length;
        return (float)m;
    }

    public (float X, float Z, float Heading, float Curv) At(double s)
    {
        double m = s % Length;
        if (m < 0) m += Length;
        int i = (int)m;
        float f = (float)(m - i);
        int j = i + 1;
        return (X[i] + (X[j] - X[i]) * f, Z[i] + (Z[j] - Z[i]) * f, Heading[i] + (Heading[j] - Heading[i]) * f, Curv[i]);
    }

    /// <summary>The corners: where the curvature is not zero, as (start, end) metres, in order.</summary>
    public List<(int Start, int End)> Corners()
    {
        var list = new List<(int, int)>();
        int n = (int)Length;
        int i = 0;
        while (i < n)
        {
            if (Curv[i] == 0) { i++; continue; }
            int start = i;
            while (i < n && Curv[i] != 0) i++;
            list.Add((start, i));
        }
        return list;
    }
}

/// <summary>How one lap is driven: per corner how much grip is used and how hard the braking is, and the mistakes.</summary>
sealed class LapPlan
{
    public float[] Grip = Array.Empty<float>();
    public float[] BrakeDecel = Array.Empty<float>();
    public int LockupCorner = -1;
    public int CoastCorner = -1;
    public int OffCorner = -1;
    public int SpinCorner = -1;
    public float Pace = 1f;
}

/// <summary>A car on the circuit: where it is and how fast, following the speed a lap plan allows.</summary>
sealed class Car
{
    public readonly Track Track;
    public double S;
    public float V;
    public float A;
    public LapPlan Plan = new();
    public float[] Profile = Array.Empty<float>();
    private readonly List<(int Start, int End)> _corners;
    public float TopSpeed = 70f;
    public float LatGrip = 15f;

    public Car(Track track, double s)
    {
        Track = track;
        S = s;
        _corners = track.Corners();
        UsePlan(new LapPlan());
    }

    public int Corners => _corners.Count;

    /// <summary>The corner a lap distance belongs to (from its braking zone to its end), or -1.</summary>
    public int CornerAt(float lapDistance, float before = 140)
    {
        for (int c = 0; c < _corners.Count; c++)
            if (lapDistance >= _corners[c].Start - before && lapDistance < _corners[c].End) return c;
        return -1;
    }

    public (int Start, int End) Corner(int c) => _corners[c];

    public void UsePlan(LapPlan plan)
    {
        Plan = plan;
        int n = (int)Track.Length;
        var vmax = new float[n];
        for (int i = 0; i < n; i++)
        {
            float k = MathF.Abs(Track.Curv[i]);
            float grip = LatGrip;
            int c = CornerOf(i);
            if (c >= 0 && plan.Grip.Length > c) grip *= plan.Grip[c];
            vmax[i] = k > 0 ? MathF.Min(TopSpeed, MathF.Sqrt(grip / k)) : TopSpeed;
            vmax[i] *= plan.Pace;
        }
        var v = new float[n];
        Array.Copy(vmax, v, n);
        // forward (acceleration) twice round, then backward (braking) twice round
        for (int pass = 0; pass < 2; pass++)
            for (int i = 0; i < n; i++)
            {
                int prev = (i + n - 1) % n;
                float acc = 9f * (1f - v[prev] / (TopSpeed * 1.05f)) + 0.5f;
                v[i] = MathF.Min(vmax[i], MathF.Sqrt(v[prev] * v[prev] + 2f * acc));
            }
        for (int pass = 0; pass < 2; pass++)
            for (int i = n - 1; i >= 0; i--)
            {
                int next = (i + 1) % n;
                int c = CornerOf(next, 200);
                float decel = c >= 0 && plan.BrakeDecel.Length > c ? plan.BrakeDecel[c] : 14f;
                v[i] = MathF.Min(v[i], MathF.Sqrt(v[next] * v[next] + 2f * decel));
            }
        Profile = v;
    }

    private int CornerOf(int i, int before = 0)
    {
        for (int c = 0; c < _corners.Count; c++)
            if (i >= _corners[c].Start - before && i < _corners[c].End) return c;
        return -1;
    }

    public float ProfileAt(double s)
    {
        int n = (int)Track.Length;
        double m = s % n;
        if (m < 0) m += n;
        int i = (int)m;
        float f = (float)(m - i);
        return Profile[i] + (Profile[(i + 1) % n] - Profile[i]) * f;
    }

    /// <summary>One step of dt seconds along the profile; returns the acceleration.</summary>
    public float Step(double dt, float speedScale = 1f)
    {
        float target = ProfileAt(S) * speedScale;
        float a = (target - V) / (float)dt;
        a = Math.Clamp(a, -16f, 10f);
        V = MathF.Max(0f, V + a * (float)dt);
        S += V * dt;
        A = a;
        return a;
    }
}

/// <summary>Fills in a frame of the player's car from where it is and what it does.</summary>
static class Frames
{
    public static void Car(TelemetryData t, Car car, float lapTimeNow, bool coasting, bool lockup, bool off, bool spin, float wear, float fuel)
    {
        var track = car.Track;
        var (x, z, h, k) = track.At(car.S);
        float v = car.V, a = car.A;
        t.TrackLength = track.Length;
        t.LapDistance = track.OnLap(car.S);
        t.Speed = Q(v, 64);
        bool braking = a < -2f && !coasting;
        float brake = braking ? Math.Clamp(-a / 15f, 0.2f, 1f) : 0f;
        float throttle = coasting || braking ? 0f : a > 1f ? 1f : Math.Clamp(0.35f + a * 0.2f, 0.25f, 1f);
        if (spin) { throttle = 0f; brake = 0.4f; }
        t.Throttle = Q(throttle, 256);
        t.Brake = Q(brake, 256);
        t.ABSActive = lockup;
        t.Steering = Q(Math.Clamp(-k * 25f, -1f, 1f), 64);
        int gear = v < 18 ? 2 : v < 28 ? 3 : v < 38 ? 4 : v < 50 ? 5 : 6;
        if (v < 6) gear = 1;
        float[] ratios = { 0, 0.9f, 0.65f, 0.5f, 0.4f, 0.33f, 0.28f };
        t.Gear = gear;
        t.NumGears = 6;
        t.MaxRPM = 8000;
        t.RPM = Q(Math.Clamp(v / ratios[gear] * 30f + 2500f, 2500f, 7900f), 0.05f);
        t.CurrentLapTime = lapTimeNow;
        float yaw = v * k;
        float lat = v * v * k;
        t.LocalVelocity = new[] { spin ? Q(v * 0.7f, 16) : Q(-yaw * 0.05f, 64), 0f, Q(v, 64) };
        t.AngularVelocity = new[] { 0f, spin ? 2.5f : Q(yaw, 256), 0f };
        t.LocalAcceleration = new[] { Q(lat, 8), 0f, Q(-a, 8) };
        t.WorldPosition = new[] { Q(x, 16), 0f, Q(z, 16) };
        t.WorldVelocity = new[] { Q(MathF.Cos(h) * v, 16), 0f, Q(MathF.Sin(h) * v, 16) };
        t.Orientation = new[] { 0f, Q(-h, 256), 0f };
        float rps = Q(v / 0.33f, 16);
        t.TyreRPS = new[] { lockup ? Q(rps * 0.1f, 16) : rps, rps, rps, rps };
        t.Terrain = off ? new uint[] { 7, 7, 7, 7 } : new uint[] { 0, 0, 0, 0 };
        t.TyresOut = off ? 4 : 0;
        t.CrashState = spin ? (uint)CrashDamageState.Spinning : (uint)CrashDamageState.None;
        float heat = Q(Math.Clamp(80f + v * 0.25f + (braking ? 6f : 0f), 60f, 110f), 1);
        t.TyreTemp = new[] { Q(heat + 2, 4), Q(heat, 4), Q(heat - 3, 4), Q(heat - 4, 4) };
        t.TyreTempLeft = new[] { Q(heat + 3, 4), Q(heat + 1, 4), Q(heat - 2, 4), Q(heat - 3, 4) };
        t.TyreTempCenter = (float[])t.TyreTemp.Clone();
        t.TyreTempRight = new[] { Q(heat + 1, 4), Q(heat - 1, 4), Q(heat - 4, 4), Q(heat - 5, 4) };
        t.TyreWear = new[] { Q(wear, 1024), Q(wear * 0.95f, 1024), Q(wear * 0.8f, 1024), Q(wear * 0.8f, 1024) };
        t.TyrePressure = new[] { 180f, 180f, 176f, 176f };
        float brakeT = Q(Math.Clamp(350f + (braking ? 300f * brake : 0f) + v * 2f, 300f, 800f), 0.1f);
        t.BrakeTemp = new[] { Q(brakeT, 1), Q(brakeT, 1), Q(brakeT * 0.8f, 1), Q(brakeT * 0.8f, 1) };
        t.RideHeight = new[] { 5.5f, 5.5f, 6.5f, 6.5f };
        t.FuelLevel = Q(fuel, 4096);
        t.FuelCapacity = 100f;
        t.WaterTemp = 88f;
        t.OilTemp = 95f;
        t.TrackTemp = 30f;
        t.AmbientTemp = 22f;
        t.BrakeBias = 0.56f;
        t.Wings = new[] { 4f, 7f };
        t.TyreCompound = new[] { "Slick Medium", "Slick Medium", "Slick Medium", "Slick Medium" };
    }

    /// <summary>A value on a grid of 1/<paramref name="steps"/>: the frames change less often and pack smaller.</summary>
    public static float Q(float value, float steps) => MathF.Round(value * steps) / steps;
}
