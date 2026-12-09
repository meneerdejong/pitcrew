using PitCrewSharp.Core.Timing;

namespace PitCrewSharp.Services;

public partial class LocalTelemetryStore
{
    /// <summary>
    /// Whether a live frame identifies its circuit well enough to compare laps. AMS2 and RaceRoom name every layout, so a
    /// blank one there means the name has not arrived yet. BeamNG, the rally games, LMU, ACC and AC's single-layout circuits
    /// never send one, so blank is simply their layout.
    /// </summary>
    public static bool KnownDeltaCircuit(string? game, string? track, string? variation, string? car, float trackLength) =>
        !string.IsNullOrWhiteSpace(game) && !string.IsNullOrWhiteSpace(track) && !string.IsNullOrWhiteSpace(car)
        && float.IsFinite(trackLength) && trackLength > 0
        && (!string.IsNullOrWhiteSpace(variation) || game is not ("Automobilista 2" or "AMS2" or "RaceRoom Racing Experience" or "RR"));

    /// <summary>
    /// A saved lap is a personal reference only when game, circuit, layout, car and length all match.
    /// An absent game, car or length, or a layout that has not arrived, is unknown rather than evidence of the same circuit.
    /// </summary>
    public LapTrace? GetPersonalBestTrace(string game, string track, string? variation, string car, float trackLength, CancellationToken cancellationToken = default)
    {
        if (!KnownDeltaCircuit(game, track, variation, car, trackLength)) return null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var connection = CreateReadConnection(); connection.Open();
            const int batchSize = 32;
            for (var offset = 0; ; offset += batchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidates = new List<(long Session, int Lap, double Time)>();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = @"SELECT lt.session_id, lt.lap_number, lt.lap_time
                        FROM lap_times lt JOIN sessions s ON s.id = lt.session_id
                        WHERE s.game_name = @game AND s.track = @track AND COALESCE(s.track_variation, '') = @variation AND s.car = @car
                          AND s.track_length > 0 AND ABS(s.track_length - @length) <= @length * 0.02
                          AND lt.valid = 1 AND lt.lap_time > 0
                        ORDER BY lt.lap_time, lt.id LIMIT @limit OFFSET @offset";
                    command.Parameters.AddWithValue("@game", game); command.Parameters.AddWithValue("@track", track);
                    command.Parameters.AddWithValue("@variation", variation ?? ""); command.Parameters.AddWithValue("@car", car);
                    command.Parameters.AddWithValue("@length", trackLength); command.Parameters.AddWithValue("@limit", batchSize);
                    command.Parameters.AddWithValue("@offset", offset);
                    using var reader = command.ExecuteReader();
                    while (reader.Read()) { cancellationToken.ThrowIfCancellationRequested(); candidates.Add((reader.GetInt64(0), reader.GetInt32(1), reader.GetDouble(2))); }
                }
                foreach (var (session, lap, time) in candidates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var telemetryLap = ResolveTelemetryLap(connection, session, lap, time);
                    var frames = new List<(float, float)>();
                    using (var command = connection.CreateCommand())
                    {
                        command.CommandText = @"SELECT lap_distance, lap_time FROM telemetry
                            WHERE session_id = @sid AND lap = @lap AND lap_distance IS NOT NULL AND lap_time IS NOT NULL
                            ORDER BY timestamp, id";
                        command.Parameters.AddWithValue("@sid", session); command.Parameters.AddWithValue("@lap", telemetryLap);
                        using var reader = command.ExecuteReader();
                        while (reader.Read()) { cancellationToken.ThrowIfCancellationRequested(); frames.Add((reader.GetFloat(0), reader.GetFloat(1))); }
                    }
                    if (trackLength > 100 && frames.Count > 0 && frames.Max(f => f.Item1) <= 1.01f)
                        frames = frames.Select(f => (f.Item1 * trackLength, f.Item2)).ToList();
                    var trace = LapTrace.FromFrames(frames, trackLength, (float)time);
                    if (trace is { Irregular: false, FlyingStart: true } && trace.EndDistance - trace.StartDistance >= trackLength * 0.9f)
                        return trace;
                }
                if (candidates.Count < batchSize) return null;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[LocalStore] GetPersonalBestTrace: {ex.Message}"); return null; }
    }
}
