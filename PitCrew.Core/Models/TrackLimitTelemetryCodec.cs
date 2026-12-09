using System.Text.Json;
using System.Text.Json.Serialization;

namespace PitCrewSharp.Core.Models;

/// <summary>Optional observations must never prevent a drive being recorded.</summary>
public static class TrackLimitTelemetryCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 16
    };

    public static string? Serialize(TrackLimitTelemetry? data)
    {
        if (data == null || !ValidCollections(data)) return null;
        try
        {
            var json = JsonSerializer.Serialize(data, Options);
            return json.Length <= 131072 ? json : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
        {
            // A non-finite or otherwise invalid optional source is unknown in this frame.
            return null;
        }
    }

    public static TrackLimitTelemetry? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 131072) return null;
        try
        {
            var data = JsonSerializer.Deserialize<TrackLimitTelemetry>(json, Options);
            // JSON numeric overflow (for example 1e999) can deserialize to Infinity.
            // The strict writer validates every numeric property, vector and named channel.
            return data != null && ValidCollections(data) && Serialize(data) != null ? data : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException) { return null; }
    }

    private static bool ValidCollections(TrackLimitTelemetry data) =>
        data.Wheels is { Length: <= 4 } && data.Channels is { Count: <= 128 } &&
        data.Wheels.All(w => w != null && w.Channels is { Count: <= 128 });
}
