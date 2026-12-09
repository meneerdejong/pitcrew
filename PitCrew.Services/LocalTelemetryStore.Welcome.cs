using System.Data.Common;
using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.Services;

/// <summary>
/// What Jack's welcome at start-up looks back on (WelcomeBack): the last session with a timed lap, the earlier sessions on that
/// track (SessionMemory, as the coaches remember them on track), and the corner Jack worked on there with that car.
/// </summary>
public partial class LocalTelemetryStore
{
    /// <summary>The game's driver name of the last session, kept for the welcome of a player without an account (local only).</summary>
    public const string GameDriverNameSetting = "ui_game_driver_name";

    /// <summary>Background thread. Null when nothing was driven yet (or the database cannot be read).</summary>
    public WelcomeFacts? ReadWelcomeFacts(string name)
    {
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            return ReadWelcomeFacts(conn, name);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] ReadWelcomeFacts: {ex.Message}");
            return null;
        }
    }

    /// <summary>Also for the test tools, on their own read-only connection.</summary>
    public static WelcomeFacts? ReadWelcomeFacts(DbConnection conn, string name)
    {
        string game, track, variation, car;
        int sessions;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT IFNULL(s.game_name, ''), IFNULL(s.track, ''), IFNULL(s.track_variation, ''), IFNULL(s.car, ''),
                       (SELECT COUNT(*) FROM sessions c WHERE EXISTS (SELECT 1 FROM lap_times l WHERE l.session_id = c.id AND l.lap_time > 0))
                FROM sessions s
                WHERE EXISTS (SELECT 1 FROM lap_times l WHERE l.session_id = s.id AND l.lap_time > 0)
                ORDER BY s.id DESC LIMIT 1";
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            (game, track, variation, car, sessions) = (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4));
        }

        var memories = ReadSessionMemories(conn, game, track, variation, 0);
        if (memories.Count == 0) return null;
        var recall = new SessionRecall(memories, car, memories[0].Wet);

        TrackTurn? focus = null;
        if (TableExists(conn, "coach_focus"))
        {
            int? turn;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT turn_number FROM coach_focus WHERE game = $g AND track = $t AND variation = $v AND car = $c";
                cmd.Parameters.AddWithValue("$g", game);
                cmd.Parameters.AddWithValue("$t", track);
                cmd.Parameters.AddWithValue("$v", variation);
                cmd.Parameters.AddWithValue("$c", car);
                turn = cmd.ExecuteScalar() is long n ? (int)n : null;
            }
            if (turn is int number) focus = NamedTurn(conn, game, track, variation, number);
        }

        return new WelcomeFacts
        {
            Name = WelcomeBack.SpokenName(name),
            Sessions = sessions,
            Track = WelcomeBack.SpokenTrack(track),
            Recall = recall,
            FocusTurn = focus,
        };
    }

    /// <summary>
    /// The corner on the saved map with the names and the circuit's numbers Jack uses on track; a bare corner with only its
    /// number when there is no map.
    /// </summary>
    private static TrackTurn NamedTurn(DbConnection conn, string game, string track, string variation, int number)
    {
        TrackCornerMap? map = null;
        if (TableExists(conn, "coach_track_maps"))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT map_json FROM coach_track_maps WHERE game = $g AND track = $t AND variation = $v";
            cmd.Parameters.AddWithValue("$g", game);
            cmd.Parameters.AddWithValue("$t", track);
            cmd.Parameters.AddWithValue("$v", variation);
            if (cmd.ExecuteScalar() is string json) map = TrackCornerMap.FromJson(json);
        }
        if (map?.TurnByNumber(number) is not { } turn) return new TrackTurn { Number = number };
        map.ApplyOfficialNumbers(track, variation);
        map.ClearNames();
        var (names, exact) = CornerNameCatalog.For(game, track, variation);
        map.ApplyNames(names, exact);
        return turn;
    }
}
