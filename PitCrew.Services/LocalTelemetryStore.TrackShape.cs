using System.Data.Common;

namespace PitCrewSharp.Services;

/// <summary>A driver's own recorded line, not the track centre or a legal track boundary.</summary>
public sealed record DrivenTrackShape(double TrackLength, IReadOnlyList<LocalLapPositionPoint> Points);

public partial class LocalTelemetryStore
{
    /// <summary>Find a complete recorded lap for this exact game and layout. No cross-game or same-length fallback.</summary>
    public DrivenTrackShape? LoadDrivenTrackShape(string game, string track, string variation)
    {
        if (string.IsNullOrWhiteSpace(game) || string.IsNullOrWhiteSpace(track)) return null;
        var candidates = new List<(int Session, int Lap, double Time, double Length)>();
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT l.session_id, l.lap_number, l.lap_time, s.track_length
                FROM lap_times l JOIN sessions s ON s.id = l.session_id
                WHERE s.game_name = @game AND s.track = @track AND COALESCE(s.track_variation, '') = @variation
                    AND l.valid = 1 AND l.lap_time > 0 AND s.track_length >= 500
                ORDER BY l.lap_time ASC LIMIT 12";
            cmd.Parameters.AddWithValue("@game", game);
            cmd.Parameters.AddWithValue("@track", track);
            cmd.Parameters.AddWithValue("@variation", variation ?? "");
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) candidates.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetDouble(2), reader.GetDouble(3)));
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] LoadDrivenTrackShape: {ex.Message}");
            return null;
        }
        foreach (var c in candidates)
        {
            var points = GetLapPositionsLocal(c.Session, c.Lap, c.Time);
            if (IsCompleteDrivenTrackShape(points, c.Length)) return new(c.Length, points);
        }
        return null;
    }

    /// <summary>Reject incomplete, discontinuous or invalid position samples; this does not establish track edges.</summary>
    public static bool IsCompleteDrivenTrackShape(IReadOnlyList<LocalLapPositionPoint> points, double length)
    {
        if (!double.IsFinite(length) || length < 500 || points.Count < 30 || points.Count > 100_000) return false;
        if (points[0].Dist > length * .05 || points[^1].Dist < length * .95 || points[^1].Dist > length * 1.05) return false;
        static double Distance(LocalLapPositionPoint a, LocalLapPositionPoint b) =>
            Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z));
        double maxGap = Math.Max(40, Math.Min(150, length * .03));
        double travelled = 0;
        for (int i = 0; i < points.Count; i++)
        {
            var p = points[i];
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Z) || !double.IsFinite(p.Dist) || p.Dist < 0) return false;
            if (i == 0) continue;
            var prev = points[i - 1];
            double step = Distance(p, prev);
            if (p.Dist <= prev.Dist || p.Dist - prev.Dist > maxGap || step > maxGap) return false;
            travelled += step;
        }
        return travelled >= length * .5 && travelled <= length * 2 && Distance(points[0], points[^1]) <= maxGap;
    }
}
