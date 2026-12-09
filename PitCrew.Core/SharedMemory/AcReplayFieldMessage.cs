using System.Text.Json;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>A bounded, named CSP scoring snapshot. It never carries player physics, driver intent or inferred results.</summary>
public sealed record AcReplayFieldSnapshot(string Track, string Layout, int SessionIndex, SessionState Session,
    bool Paused, bool? Started, float? TrackLength, int FocusIndex, IReadOnlyList<AcReplayFieldCar> Cars);

public sealed record AcReplayFieldCar(int Index, string Model, string Name, int Rank, int Laps, float Spline,
    float SpeedKmh, float X, float Y, float Z, bool? InPit);

public static class AcReplayFieldMessage
{
    public const int MaxCars = 128;

    /// <summary>The optional PCA1-RF1 extension. Explicit native replay status and canonical track/layout IDs are required.</summary>
    public static bool TryParse(JsonElement root, out AcReplayFieldSnapshot? snapshot)
    {
        snapshot = null;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("rf", out var rf) || rf.ValueKind != JsonValueKind.Object
            || Integer(rf, "v") != 1 || Boolean(rf, "replay") != true || Boolean(rf, "paused") is not bool paused
            || Text(rf, "track", 160) is not { Length: > 0 } track || Text(rf, "layout", 160) is not { } layout
            || Integer(rf, "sessionIndex") is not int sessionIndex || sessionIndex is < 0 or > 1000
            || !rf.TryGetProperty("cars", out var cars) || cars.ValueKind != JsonValueKind.Array
            || cars.GetArrayLength() > MaxCars) return false;
        float? length = Number(rf, "trackLength");
        if (length is not (>= 100 and <= 100000)) length = null;
        int focus = Integer(rf, "focus") is int f && f is >= 0 and < MaxCars ? f : -1;
        var session = Text(rf, "session", 16) switch
        {
            "race" => SessionState.Race, "qualify" => SessionState.Qualify, "practice" => SessionState.Practice,
            "timeattack" => SessionState.TimeAttack, _ => SessionState.Invalid,
        };
        var result = new List<AcReplayFieldCar>();
        var indices = new HashSet<int>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var car in cars.EnumerateArray())
        {
            if (car.ValueKind != JsonValueKind.Object || Boolean(car, "active") != true || Boolean(car, "connected") == false)
                continue;
            if (Integer(car, "i") is not int index || index is < 0 or >= MaxCars
                || Text(car, "id", 160) is not { Length: > 0 } model || Text(car, "name", 160) is not { Length: > 0 } name
                || Integer(car, "rank") is not int rank || rank is < 1 or > MaxCars
                || Integer(car, "laps") is not int laps || laps is < 0 or > 100000
                || Number(car, "spline") is not float spline || spline is < 0 or > 1
                || Number(car, "speedKmh") is not float speed || speed is < 0 or > 1000
                || !Vector(car, "world", out var world)) continue;
            // ParticipantTracker is keyed by names. Ambiguous names must not silently combine separate physical cars.
            if (!indices.Add(index) || !names.Add(name)) return false;
            result.Add(new(index, model, name, rank, laps, spline, speed, world[0], world[1], world[2], Boolean(car, "pit")));
        }
        snapshot = new(track, layout, sessionIndex, session, paused, Boolean(rf, "started"), length, focus, result);
        return true;
    }

    /// <summary>Joins the replay field to the same native track/layout. Original player physics is preserved and unqualified.</summary>
    public static bool TryApply(AcReplayFieldSnapshot snapshot, TelemetryData frame)
    {
        if (frame.GameState is not (GameState.IngameReplay or GameState.FrontEndReplay or GameState.IngamePaused)
            && frame.Replay?.Active != true) return false;
        static bool Same(string left, string right) => string.Equals(AcTrackLimitMessage.NormalizeId(left),
            AcTrackLimitMessage.NormalizeId(right), StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(frame.TrackName) || !Same(frame.TrackName, snapshot.Track) || !Same(frame.TrackVariation ?? "", snapshot.Layout)) return false;
        float length = float.IsFinite(frame.TrackLength) && frame.TrackLength is >= 100 and <= 100000 ? frame.TrackLength
            : snapshot.TrackLength ?? 0;
        if (snapshot.TrackLength is float sourceLength && length > 0 && Math.Abs(sourceLength - length) > 10) return false;
        frame.TrackLength = length;
        if (snapshot.Session != SessionState.Invalid) frame.SessionState = snapshot.Session;
        if (frame.SessionState == SessionState.Race) frame.RaceState = snapshot.Started == true ? RaceState.Racing : RaceState.NotStarted;
        frame.GameState = snapshot.Paused ? GameState.IngamePaused : GameState.IngameReplay;
        frame.Participants = snapshot.Cars.Select(car => new ParticipantData
        {
            VehicleId = $"AC:{car.Index}:{car.Model}", Name = car.Name, CarName = car.Model, IsActive = true,
            RacePosition = car.Rank, LapsCompleted = car.Laps, CurrentLap = car.Laps + 1,
            CurrentLapDistance = length > 0 ? car.Spline * length : -1,
            Speed = car.SpeedKmh / 3.6f, WorldPosition = new[] { car.X, car.Y, car.Z },
            PitMode = car.InPit == true ? PitMode.InPit : PitMode.None,
            // Presence and rank do not establish whether an individual car has finished or retired.
            RaceState = frame.SessionState == SessionState.Race && snapshot.Started == true ? RaceState.Racing : RaceState.NotStarted,
        }).ToArray();
        frame.NumParticipants = frame.Participants.Length;
        var focused = snapshot.Cars.FirstOrDefault(car => car.Index == snapshot.FocusIndex);
        frame.Replay = (frame.Replay ?? new ReplayTelemetry()) with
        {
            Active = true, TimelineId = $"AC.CSP:{snapshot.Track}|{snapshot.Layout}|{snapshot.SessionIndex}",
            FocusId = focused != null ? $"AC:{focused.Index}:{focused.Model}" : "",
            FocusWorldPosition = focused != null ? new[] { focused.X, focused.Y, focused.Z } : null,
            FocusDistanceMeters = focused != null && length > 0 ? focused.Laps * (double)length + focused.Spline * length : null,
            FieldAvailable = frame.Participants.Length >= 2 && length > 0,
            VehicleTelemetryAvailable = false, InputsAvailable = false, WheelTelemetryAvailable = false,
            RaceClockAvailable = false,
        };
        return true;
    }

    internal static int? Integer(JsonElement value, string key) => value.TryGetProperty(key, out var item)
        && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int number) ? number : null;
    internal static float? Number(JsonElement value, string key) => value.TryGetProperty(key, out var item)
        && item.ValueKind == JsonValueKind.Number && item.TryGetSingle(out float number) && float.IsFinite(number) ? number : null;
    internal static bool? Boolean(JsonElement value, string key) => value.TryGetProperty(key, out var item)
        && item.ValueKind is JsonValueKind.True or JsonValueKind.False ? item.GetBoolean() : null;
    internal static string? Text(JsonElement value, string key, int max)
    {
        if (!value.TryGetProperty(key, out var item) || item.ValueKind != JsonValueKind.String) return null;
        string text = item.GetString()?.Trim() ?? "";
        return text.Length <= max && !text.Any(char.IsControl) ? text : null;
    }
    internal static bool Vector(JsonElement value, string key, out float[] result)
    {
        result = Array.Empty<float>();
        if (!value.TryGetProperty(key, out var vector) || vector.ValueKind != JsonValueKind.Array || vector.GetArrayLength() != 3) return false;
        var elements = vector.EnumerateArray().ToArray(); var numbers = new float[3];
        for (int i = 0; i < 3; i++)
            if (elements[i].ValueKind != JsonValueKind.Number || !elements[i].TryGetSingle(out numbers[i])
                || !float.IsFinite(numbers[i]) || Math.Abs(numbers[i]) > 10000000) return false;
        result = numbers; return true;
    }
}
