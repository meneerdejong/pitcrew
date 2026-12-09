using System.Text.Json;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// The field while the player drives, from PitCrew's CSP app (PCA1-LF1). Assetto Corsa's shared memory knows the player's car
/// only, so without this the spotter, the glow beside the car, the gaps on the HUD and Fred see nobody else in AC ("Spotter:
/// watching, 0 other cars", the owner's test of 11 November 2026). Car 0 is the player's own car.
/// </summary>
public sealed record AcLiveFieldSnapshot(string Track, string Layout, bool? Started, float? TrackLength,
    IReadOnlyList<AcLiveFieldCar> Cars, bool Named);

/// <summary>Velocity: the car's speed over the ground in the world's axes (m/s), or null when the app did not give it.</summary>
public sealed record AcLiveFieldCar(int Index, string Model, string Name, int Rank, int Laps, float Spline,
    float Speed, float X, float Y, float Z, float[]? Velocity, bool? InPit, float BestLap, float LastLap);

public static class AcLiveFieldMessage
{
    /// <summary>A car is moved along its own velocity for no longer than this: the app sends 15 times a second.</summary>
    public const float MaxAheadSeconds = 0.25f;

    /// <summary>
    /// The player's car in the app's picture and in the game's shared memory are the same car at nearly the same moment.
    /// Further apart than this (a jump to the pits between the two) and the picture is not of this frame.
    /// </summary>
    public const float PlayerApartMetres = 60f;

    /// <summary>
    /// Reads the optional "lf" part. A row that does not read is left out. <see cref="AcLiveFieldSnapshot.Named"/>: every car
    /// has its own name, its place in the race and its place on the lap, so the field can be the game's participants;
    /// without that the cars are known by where they are only.
    /// </summary>
    public static bool TryParse(JsonElement root, out AcLiveFieldSnapshot? snapshot)
    {
        snapshot = null;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("lf", out var lf) || lf.ValueKind != JsonValueKind.Object
            || AcReplayFieldMessage.Integer(lf, "v") != 1 || AcReplayFieldMessage.Boolean(lf, "replay") != false
            || AcReplayFieldMessage.Text(lf, "track", 160) is not { Length: > 0 } track
            || AcReplayFieldMessage.Text(lf, "layout", 160) is not { } layout
            || !lf.TryGetProperty("cars", out var cars) || cars.ValueKind != JsonValueKind.Array
            || cars.GetArrayLength() > AcReplayFieldMessage.MaxCars) return false;
        float? length = AcReplayFieldMessage.Number(lf, "trackLength");
        if (length is not (>= 100 and <= 100000)) length = null;

        var result = new List<AcLiveFieldCar>();
        var indices = new HashSet<int>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        bool named = true;
        foreach (var car in cars.EnumerateArray())
        {
            if (car.ValueKind != JsonValueKind.Object || AcReplayFieldMessage.Boolean(car, "active") != true
                || AcReplayFieldMessage.Boolean(car, "connected") == false) continue;
            if (AcReplayFieldMessage.Integer(car, "i") is not int index || index is < 0 or >= AcReplayFieldMessage.MaxCars
                || !AcReplayFieldMessage.Vector(car, "world", out var world) || !indices.Add(index)) continue;
            string model = AcReplayFieldMessage.Text(car, "id", 160) ?? "", name = AcReplayFieldMessage.Text(car, "name", 160) ?? "";
            int rank = AcReplayFieldMessage.Integer(car, "rank") is int r && r is >= 1 and <= AcReplayFieldMessage.MaxCars ? r : 0;
            int laps = AcReplayFieldMessage.Integer(car, "laps") is int l && l is >= 0 and <= 100000 ? l : 0;
            float spline = AcReplayFieldMessage.Number(car, "spline") is float s && s is >= 0 and <= 1 ? s : -1;
            float[]? velocity = AcReplayFieldMessage.Vector(car, "vel", out var v) && v.All(c => Math.Abs(c) < 200) ? v : null;
            float speed = AcReplayFieldMessage.Number(car, "speedKmh") is float kmh && kmh is >= 0 and <= 1000 ? kmh / 3.6f
                : velocity != null ? MathF.Sqrt(velocity[0] * velocity[0] + velocity[1] * velocity[1] + velocity[2] * velocity[2]) : 0;
            // The participants are told apart by their names: two cars with one name can not be two participants
            if (name.Length == 0 || !names.Add(name) || rank == 0 || spline < 0) named = false;
            result.Add(new(index, model, name, rank, laps, spline, speed, world[0], world[1], world[2], velocity,
                AcReplayFieldMessage.Boolean(car, "pit"), LapSeconds(car, "best"), LapSeconds(car, "last")));
        }
        if (result.Count < 2 || !indices.Contains(0)) return false;   // nobody else, or not the player's own car
        snapshot = new(track, layout, AcReplayFieldMessage.Boolean(lf, "started"), length, result, named);
        return true;
    }

    /// <summary>A lap time in seconds from the app's milliseconds; 0 when there is none (the game gives 0 or a huge number).</summary>
    private static float LapSeconds(JsonElement car, string key) =>
        AcReplayFieldMessage.Number(car, key) is float ms && ms is > 1000 and < 3600000 ? ms / 1000f : 0;

    /// <summary>
    /// Puts the field in a frame of live driving on the same track. The other cars are laid down relative to the player's car
    /// as the app saw both at one moment, and moved along their own velocity for the <paramref name="ageSeconds"/> since: the
    /// frame's own position (the game's shared memory) stays the player's. Nothing of the player's own car, the session or the
    /// race state is changed.
    /// </summary>
    public static bool TryApply(AcLiveFieldSnapshot snapshot, TelemetryData frame, float ageSeconds)
    {
        if (frame.GameState != GameState.IngamePlaying || frame.Replay?.Active == true) return false;
        static bool Same(string left, string right) => string.Equals(AcTrackLimitMessage.NormalizeId(left),
            AcTrackLimitMessage.NormalizeId(right), StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(frame.TrackName) || !Same(frame.TrackName, snapshot.Track)
            || !Same(frame.TrackVariation ?? "", snapshot.Layout)) return false;
        var me = snapshot.Cars.FirstOrDefault(car => car.Index == 0);
        var here = frame.WorldPosition;
        if (me == null || here is not { Length: >= 3 } || !here.All(float.IsFinite)) return false;
        float apartX = me.X - here[0], apartY = me.Y - here[1], apartZ = me.Z - here[2];
        if (apartX * apartX + apartY * apartY + apartZ * apartZ > PlayerApartMetres * PlayerApartMetres) return false;

        float ahead = float.IsFinite(ageSeconds) ? Math.Clamp(ageSeconds, 0f, MaxAheadSeconds) : 0f;
        float length = float.IsFinite(frame.TrackLength) && frame.TrackLength is >= 100 and <= 100000 ? frame.TrackLength
            : snapshot.TrackLength ?? 0;
        float[] Place(AcLiveFieldCar car)
        {
            float x = car.X - me.X, y = car.Y - me.Y, z = car.Z - me.Z;
            if (car.Velocity != null && me.Velocity != null)
            {
                x += (car.Velocity[0] - me.Velocity[0]) * ahead;
                y += (car.Velocity[1] - me.Velocity[1]) * ahead;
                z += (car.Velocity[2] - me.Velocity[2]) * ahead;
            }
            return new[] { here[0] + x, here[1] + y, here[2] + z };
        }

        if (!snapshot.Named)
        {
            // Known by where they are only: the sides and the glow work, the rest needs names
            frame.OtherCars = snapshot.Cars.Where(car => car.Index != 0).Select(car =>
            {
                var at = Place(car);
                return new CarPosition("AC:" + car.Index, at[0], at[1], at[2]);
            }).ToArray();
            return true;
        }
        frame.Participants = snapshot.Cars.Select(car => new ParticipantData
        {
            VehicleId = $"AC:{car.Index}:{car.Model}", Name = car.Name, CarName = car.Model, IsActive = true,
            RacePosition = car.Rank, LapsCompleted = car.Laps, CurrentLap = car.Laps + 1,
            CurrentLapDistance = length > 0 ? (car.Spline + (car.Index == 0 ? 0 : car.Speed * ahead / length)) % 1f * length : -1,
            Speed = car.Speed, WorldPosition = car.Index == 0 ? new[] { here[0], here[1], here[2] } : Place(car),
            PitMode = car.InPit == true ? PitMode.InPit : PitMode.None,
            FastestLapTime = car.BestLap, LastLapTime = car.LastLap,
            RaceState = frame.RaceState,
        }).ToArray();
        frame.NumParticipants = frame.Participants.Length;
        frame.PlayerName = me.Name;
        return true;
    }
}
