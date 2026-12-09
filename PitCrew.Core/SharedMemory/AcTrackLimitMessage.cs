using System.Text.Json;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>Optional PCA1 extension. It describes observations, never a legal-track polygon.</summary>
internal static class AcTrackLimitMessage
{
    public static bool TryParse(JsonElement root, out TrackLimitTelemetry? data)
    {
        data = null;
        if (!root.TryGetProperty("tl", out var tl) || tl.ValueKind != JsonValueKind.Object
            || Integer(tl, "v") != 1 || Boolean(tl, "physics") != true
            || Boolean(tl, "active") != true || Boolean(tl, "paused") != false
            || Boolean(tl, "replay") != false)
            return false;
        var track = Id(tl, "track");
        var layout = Id(tl, "layout");
        var car = Id(tl, "car");
        var time = Number(tl, "time");
        var sequence = Long(root, "s");
        if (string.IsNullOrEmpty(track) || layout == null || string.IsNullOrEmpty(car)
            || time is null or < 0 || sequence is null or < 0)
            return false;

        data = new TrackLimitTelemetry
        {
            Source = "AC.CSP", SourceVersion = "PCA1-TL1",
            ObservedAtUtc = DateTime.UtcNow, SourceTimeSeconds = time,
            SourceSequence = sequence, TrackId = track, LayoutId = layout, CarId = car,
            WheelsOutside = Integer(tl, "wheelsOutside", 0, 4),
            AllowedTyresOut = Integer(tl, "allowedTyresOut", -1, 4),
            PenaltiesEnabled = Boolean(tl, "penaltiesEnabled"),
            LapValid = Boolean(tl, "lapValid"),
            LapCuts = Integer(tl, "lapCuts", 0), LastLapCuts = Integer(tl, "lastLapCuts", 0),
            PenaltyType = Integer(tl, "penaltyType", 0),
            PenaltyParameter = Number(tl, "penaltyParameter"),
            AiLeftM = Nonnegative(tl, "aiLeft"), AiRightM = Nonnegative(tl, "aiRight"),
            BodySizeM = Vector(tl, "bodySize", positive: true)
        };
        Channel(tl, data.Channels, "simTimeMs", "ac.csp.sim_time_ms");
        Channel(tl, data.Channels, "simFrame", "ac.csp.sim_frame");
        Channel(tl, data.Channels, "lapCount", "ac.csp.lap_count");
        Channel(tl, data.Channels, "lapTimeMs", "ac.csp.lap_time_ms");
        Channel(tl, data.Channels, "splinePosition", "ac.csp.spline_position");
        if (Boolean(tl, "lastLapValid") is bool lastValid)
            data.Channels["ac.csp.last_lap_valid"] = lastValid ? 1 : 0;
        if (tl.TryGetProperty("wheels", out var wheels) && wheels.ValueKind == JsonValueKind.Array
            && wheels.GetArrayLength() == 4)
        {
            data.Wheels = wheels.EnumerateArray().Select(Wheel).ToArray();
        }
        return true;
    }

    private static WheelTrackTelemetry Wheel(JsonElement wheel)
    {
        if (wheel.ValueKind != JsonValueKind.Object) return new();
        var result = new WheelTrackTelemetry
        {
            ContactPoint = Vector(wheel, "contact"), Position = Vector(wheel, "position"),
            ContactNormal = Vector(wheel, "normal"), OutsideDirection = Vector(wheel, "outside"),
            WidthM = Positive(wheel, "width"), RadiusM = Positive(wheel, "radius"),
            SurfaceValid = Boolean(wheel, "valid"),
            SurfaceSection = Integer(wheel, "section", -1),
            SurfaceOrigin = Integer(wheel, "origin", -1),
            SurfaceType = Integer(wheel, "type", -1),
            SurfacePitlane = Boolean(wheel, "pitlane"),
            SurfaceGrip = Nonnegative(wheel, "grip")
        };
        Channel(wheel, result.Channels, "extendedType", "ac.csp.surface_extended_type");
        return result;
    }

    public static string NormalizeId(string id) => id.Trim(' ', '\t', '\r', '\n', '\0');

    private static string? Id(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var text = value.GetString();
        return text is { Length: <= 256 } && !text.Any(char.IsControl) ? NormalizeId(text) : null;
    }

    private static bool? Boolean(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : null;

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out double number) && double.IsFinite(number) ? number : null;

    private static double? Nonnegative(JsonElement element, string name) =>
        Number(element, name) is double number && number >= 0 ? number : null;

    private static double? Positive(JsonElement element, string name) =>
        Number(element, name) is double number && number > 0 ? number : null;

    private static int? Integer(JsonElement element, string name, int min = int.MinValue, int max = int.MaxValue) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out int number) && number >= min && number <= max ? number : null;

    private static long? Long(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out long number) ? number : null;

    private static float[]? Vector(JsonElement element, string name, bool positive = false)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Array
            || value.GetArrayLength() != 3) return null;
        var result = new float[3];
        int i = 0;
        foreach (var component in value.EnumerateArray())
        {
            if (component.ValueKind != JsonValueKind.Number || !component.TryGetSingle(out float number)
                || !float.IsFinite(number) || positive && number <= 0) return null;
            result[i++] = number;
        }
        return result;
    }

    private static void Channel(JsonElement element, Dictionary<string, double> target, string field, string name)
    {
        if (Number(element, field) is double value) target[name] = value;
    }

    public static TrackLimitTelemetry Copy(TrackLimitTelemetry data) => new()
    {
        Source = data.Source, SourceVersion = data.SourceVersion, ObservedAtUtc = data.ObservedAtUtc,
        SourceTimeSeconds = data.SourceTimeSeconds, SourceSequence = data.SourceSequence,
        TrackId = data.TrackId, LayoutId = data.LayoutId, CarId = data.CarId,
        WheelsOutside = data.WheelsOutside, AllowedTyresOut = data.AllowedTyresOut,
        PenaltiesEnabled = data.PenaltiesEnabled, LapValid = data.LapValid, LapCuts = data.LapCuts,
        LastLapCuts = data.LastLapCuts, PenaltyType = data.PenaltyType, PenaltyParameter = data.PenaltyParameter,
        AiLeftM = data.AiLeftM, AiRightM = data.AiRightM, BodySizeM = data.BodySizeM?.ToArray(),
        Channels = new(data.Channels),
        Wheels = data.Wheels.Select(wheel => new WheelTrackTelemetry
        {
            ContactPoint = wheel.ContactPoint?.ToArray(), Position = wheel.Position?.ToArray(),
            ContactNormal = wheel.ContactNormal?.ToArray(), OutsideDirection = wheel.OutsideDirection?.ToArray(),
            WidthM = wheel.WidthM, RadiusM = wheel.RadiusM, SurfaceValid = wheel.SurfaceValid,
            SurfaceSection = wheel.SurfaceSection, SurfaceOrigin = wheel.SurfaceOrigin,
            SurfaceType = wheel.SurfaceType, SurfacePitlane = wheel.SurfacePitlane, SurfaceGrip = wheel.SurfaceGrip,
            Channels = new(wheel.Channels)
        }).ToArray()
    };
}
