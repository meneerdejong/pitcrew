using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Services.TrackLimits;

/// <summary>A bounded, local-only research stream. Each row is an observation, not a legal-boundary verdict.</summary>
public sealed class TrackResearchRecorder : IDisposable
{
    private const int MaxRows = 432_000; // at 20 Hz, at most six hours of observations
    private readonly Channel<string> _rows = Channel.CreateBounded<string>(new BoundedChannelOptions(1024)
    { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Task _worker;
    private long _dropped;
    private int _attempted;
    private bool _stopped;
    public string Path { get; }
    public event Action<string>? Failed;

    public TrackResearchRecorder(string directory)
    {
        Directory.CreateDirectory(directory);
        Path = System.IO.Path.Combine(directory, $"track-research-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.jsonl");
        var stream = new FileStream(Path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536, useAsync: true);
        _worker = WriteAsync(stream);
        Enqueue(JsonSerializer.Serialize(new { kind = "header", schema = 1, utc = DateTime.UtcNow,
            target_hz = 20, max_rows = MaxRows, local_only = true,
            note = "Measurements and game verdicts are separate; missing fields are unknown." }));
    }

    private void Enqueue(string row)
    {
        if (!_rows.Writer.TryWrite(row)) Interlocked.Increment(ref _dropped);
    }

    public void Record(string game, TelemetryData? t, string? geometryStatus, bool replay)
    {
        if (_stopped) return;
        if (++_attempted > MaxRows) { Stop(); Failed?.Invoke("Track research recording reached its six-hour sample limit."); return; }
        try
        {
            var json = TrackLimitTelemetryCodec.Serialize(t?.TrackLimits);
            JsonElement? limits = json == null ? null : JsonSerializer.Deserialize<JsonElement>(json);
            static float? Finite(float x) => float.IsFinite(x) ? x : null;
            static float?[]? Vector(float[]? a) => a?.Take(3).Select(Finite).ToArray();
            var row = new
            {
                kind = "frame", utc = DateTime.UtcNow, elapsed_seconds = _clock.Elapsed.TotalSeconds,
                game, connected = t != null, replay, geometry_status = geometryStatus,
                source_time = t?.Timestamp, sequence = t?.SequenceNumber, version = t?.Version,
                state = t?.GameState.ToString(), session = t?.SessionState.ToString(),
                viewing_other_car = t?.ViewingOtherCar, track = t?.TrackName, layout = t?.TrackVariation, car = t?.CarName,
                lap = t?.CurrentLap, laps_completed = t?.LapsCompleted,
                lap_distance_m = t == null ? null : Finite(t.LapDistance),
                track_length_m = t == null ? null : Finite(t.TrackLength),
                lap_time_s = t == null ? null : Finite(t.CurrentLapTime),
                speed_m_s = t == null ? null : Finite(t.Speed),
                world_position = Vector(t?.WorldPosition), orientation = Vector(t?.Orientation),
                tyres_out = t is { TyresOut: >= 0 and <= 4 } ? t.TyresOut : (int?)null,
                lap_validity_known = t?.LapValidityKnown,
                lap_invalidated = t is { LapValidityKnown: true } ? t.LapInvalidated : (bool?)null,
                previous_lap_valid = t?.PreviousLapValid,
                track_limit_warnings = t is { TrackLimitWarnings: >= 0 } ? t.TrackLimitWarnings : (int?)null,
                penalty = t?.OpenPenalty.ToString(), penalty_reason = t is { PenaltyReason: >= 0 } ? t.PenaltyReason : (int?)null,
                track_limits = limits
            };
            Enqueue(JsonSerializer.Serialize(row));
        }
        catch (Exception e) when (e is JsonException or ArgumentException or NotSupportedException)
        { Interlocked.Increment(ref _dropped); }
    }

    private async Task WriteAsync(FileStream stream)
    {
        try
        {
            await using var writer = new StreamWriter(stream);
            var lastFlush = Stopwatch.StartNew();
            await foreach (var row in _rows.Reader.ReadAllAsync())
            {
                await writer.WriteLineAsync(row);
                if (lastFlush.Elapsed >= TimeSpan.FromSeconds(1)) { await writer.FlushAsync(); lastFlush.Restart(); }
            }
            await writer.WriteLineAsync(JsonSerializer.Serialize(new { kind = "footer", attempted = _attempted,
                dropped = Interlocked.Read(ref _dropped), elapsed_seconds = _clock.Elapsed.TotalSeconds }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
        { _rows.Writer.TryComplete(e); Failed?.Invoke(e.Message); }
    }

    public void Stop()
    {
        if (_stopped) return;
        _stopped = true;
        _rows.Writer.TryComplete();
    }
    public void Dispose()
    {
        Stop();
        try { if (!_worker.Wait(TimeSpan.FromSeconds(5))) Failed?.Invoke("Track research recording is still being written."); }
        catch (AggregateException) { }
    }
}
