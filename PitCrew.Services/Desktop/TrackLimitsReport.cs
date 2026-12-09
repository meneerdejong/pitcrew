using System.Globalization;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

public sealed record TrackLimitsRow(string Name, string Value);
public sealed record TrackLimitsWheelRow(string Wheel, string Valid, string Surface, string Contact, string Position, string Size);

/// <summary>What the measurements window shows: Windows' TrackLimitsWindow.Refresh, line by line, without the window.</summary>
public sealed record TrackLimitsReport(string State, string Context, string Knowledge, IReadOnlyList<TrackLimitsRow> Values, IReadOnlyList<TrackLimitsWheelRow> Wheels, IReadOnlyList<TrackLimitsRow> Channels)
{
    private static string Value(object? value) => value switch
    {
        null => L.Get("track.measure.unknown"),
        string s when string.IsNullOrWhiteSpace(s) => L.Get("track.measure.unknown"),
        bool b => L.Get(b ? "track.measure.yes" : "track.measure.no"),
        double d when double.IsFinite(d) => d.ToString("0.###", L.Culture),
        float f when float.IsFinite(f) => f.ToString("0.###", L.Culture),
        double or float => L.Get("track.measure.unknown"),
        _ => Convert.ToString(value, L.Culture) ?? L.Get("track.measure.unknown")
    };

    private static string Vector(float[]? value) => value?.Length >= 3 && value.Take(3).All(float.IsFinite)
        ? string.Join(" / ", value.Take(3).Select(part => Value(part))) : Value(null);

    public static TrackLimitsReport Build(string game, TelemetryData? t, string geometry)
    {
        var data = t?.TrackLimits;
        var rows = new List<TrackLimitsRow>();
        void Add(string key, object? value) => rows.Add(new(L.Get("track.measure." + key), Value(value)));
        Add("source", data?.Source); Add("sourceVersion", data?.SourceVersion);
        Add("outside", data?.WheelsOutside);
        Add("outsideNative", t?.TyresOut is >= 0 and <= 4 ? t.TyresOut : null);
        Add("allowed", data?.AllowedTyresOut); Add("penalties", data?.PenaltiesEnabled);
        Add("lapValid", data?.LapValid); Add("cuts", data?.LapCuts); Add("lastCuts", data?.LastLapCuts);
        Add("recordKnown", t?.LapValidityKnown);
        Add("recordValid", t?.LapValidityKnown == true ? !t.LapInvalidated : null);
        Add("penaltyType", data?.PenaltyType); Add("penaltyParameter", data?.PenaltyParameter);
        Add("steps", data?.LimitSteps); Add("stepsPenalty", data?.StepsPerPenalty); Add("stepsPoint", data?.StepsPerPoint);
        Add("numPenalties", data?.NumPenalties); Add("pathLateral", data?.PathLateralM); Add("edge", data?.TrackEdgeM);
        Add("aiLeft", data?.AiLeftM); Add("aiRight", data?.AiRightM);
        Add("geometryKind", data?.GeometryKind); Add("geometrySource", data?.GeometrySource);
        Add("geometryLeft", data?.GeometryLeftM); Add("geometryRight", data?.GeometryRightM);
        Add("geometryLateral", data?.GeometryLateralM); Add("geometryFlag", data?.GeometryFlag);
        Add("geometryState", geometry); Add("body", Vector(data?.BodySizeM));
        Add("sourceClock", data?.SourceTimeSeconds); Add("sequence", data?.SourceSequence);
        var wheels = data?.Wheels?.Take(4).Where(w => w != null).Select((w, i) => new TrackLimitsWheelRow(
            i.ToString(CultureInfo.InvariantCulture), Value(w.SurfaceValid),
            $"{Value(w.SurfaceOrigin)}/{Value(w.SurfaceSection)} · {w.SurfaceName} · {Value(w.SurfaceType)}",
            Vector(w.ContactPoint), Vector(w.Position), $"{Value(w.WidthM)} / {Value(w.RadiusM)}")).ToArray() ?? [];
        var channels = new List<TrackLimitsRow>();
        foreach (var pair in data?.Channels?.OrderBy(p => p.Key) ?? Enumerable.Empty<KeyValuePair<string, double>>())
            channels.Add(new(pair.Key, Value(pair.Value)));
        for (int i = 0; i < (data?.Wheels?.Length ?? 0) && i < 4; i++)
        {
            var w = data!.Wheels[i];
            if (w == null) continue;
            void WheelValue(string key, object? value) => channels.Add(new($"{L.Get("track.measure.wheel")} {i} · {L.Get("track.measure." + key)}", Value(value)));
            WheelValue("material1", w.ContactMaterialId1); WheelValue("material2", w.ContactMaterialId2);
            WheelValue("contactState", w.InContact); WheelValue("pitlane", w.SurfacePitlane); WheelValue("grip", w.SurfaceGrip);
            foreach (var pair in w.Channels?.OrderBy(p => p.Key) ?? Enumerable.Empty<KeyValuePair<string, double>>()) channels.Add(new($"{i} · {pair.Key}", Value(pair.Value)));
        }
        return new(L.Get(t == null ? "track.measure.waiting" : "track.measure.receiving"),
            t == null ? game : $"{game} · {t.TrackName} · {t.TrackVariation} · {t.CarName}",
            L.Get("track.measure.knowledge." + (game.Length == 0 ? "unknown" : game.ToLowerInvariant())), rows, wheels, channels);
    }
}
