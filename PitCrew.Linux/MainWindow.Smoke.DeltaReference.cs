using System.Data.SQLite;
using System.Reflection;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Core.Timing;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokeDeltaReferenceAsync(Action<string, bool> check)
    {
        // The read loop ends a session whose game is not the selected one, so frames fed as AMS2 need AMS2 selected.
        var selectedGame = _host.Settings.Game;
        _host.UpdateSettings(s => s.Game = "AMS2");
        var path = _host.Store.GetDatabasePath();
        using (var conn = new SQLiteConnection("Data Source=" + path))
        {
            conn.Open(); using var tx = conn.BeginTransaction();
            void Sql(string sql) { using var c = conn.CreateCommand(); c.Transaction = tx; c.CommandText = sql; c.ExecuteNonQuery(); }
            void Fixture(string track, string variant, float seconds, float length = 1000, string game = "AMS2")
            {
                Sql($"INSERT INTO sessions(track,track_variation,car,session_type,track_length,started_at,game_name) VALUES ('{track}','{variant}','FixtureCar','Practice',{length},'2026-01-01','{game}')");
                var id = conn.LastInsertRowId;
                Sql($"INSERT INTO lap_times(session_id,lap_number,lap_time,valid,timestamp) VALUES({id},2,{seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)},1,'2026-01-01')");
                for (int i = 0; i < 100; i++)
                {
                    var time = (seconds * i / 100).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    Sql($"INSERT INTO telemetry(session_id,timestamp,lap,lap_distance,lap_time) VALUES({id},'2026-01-01',1,{i * 10},{time})");
                }
            }
            Fixture("FixtureVariant", "Wrong", 18); Fixture("FixtureVariant", "", 17); Fixture("FixtureVariant", "Right", 20);
            Fixture("FixtureA", "A", 18); Fixture("FixtureB", "B", 20);
            Fixture("FixtureSingle", "", 22, game: "BNG"); Fixture("FixtureSingle", "gp", 19, game: "BNG");
            for (int n = 0; n < 8; n++) Fixture("FixtureCrowded", "Long", 10 + n, 1500);
            Fixture("FixtureCrowded", "Short", 30, 1000);
            for (int n = 0; n < 33; n++)
            {
                Sql("INSERT INTO sessions(track,track_variation,car,session_type,track_length,started_at,game_name) VALUES ('FixturePartial','Full','FixtureCar','Practice',1000,'2026-01-01','AMS2')");
                var id = conn.LastInsertRowId;
                Sql($"INSERT INTO lap_times(session_id,lap_number,lap_time,valid,timestamp) VALUES({id},2,{10 + n},1,'2026-01-01')");
            }
            Fixture("FixturePartial", "Full", 60);
            Sql("INSERT INTO sessions(track,track_variation,car,session_type,track_length,started_at,game_name) VALUES ('FixtureCancel','Full','FixtureCar','Practice',1000,'2026-01-01','AMS2')");
            var cancelId = conn.LastInsertRowId;
            Sql($"INSERT INTO lap_times(session_id,lap_number,lap_time,valid,timestamp) VALUES({cancelId},2,20,1,'2026-01-01')");
            Sql($"WITH RECURSIVE seq(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM seq WHERE i < 49999) INSERT INTO telemetry(session_id,timestamp,lap,lap_distance,lap_time) SELECT {cancelId},'2026-01-01',1,i/50.0,i/2500.0 FROM seq");
            tx.Commit();
        }
        var variant = _host.Store.GetPersonalBestTrace("AMS2", "FixtureVariant", "Right", "FixtureCar", 1000);
        check("delta_reference_uses_matching_variant", variant?.LapTime == 20);
        check("delta_reference_does_not_assume_unknown_variant", _host.Store.GetPersonalBestTrace("AMS2", "FixtureVariant", "", "FixtureCar", 1000) == null
            && _host.Store.GetPersonalBestTrace("AMS2", "FixtureVariant", "Unknown", "FixtureCar", 1000) == null);
        check("delta_reference_blank_layout_loads_where_the_game_has_none", _host.Store.GetPersonalBestTrace("BNG", "FixtureSingle", "", "FixtureCar", 1000)?.LapTime == 22);
        check("delta_reference_blank_layout_stays_apart_from_named", _host.Store.GetPersonalBestTrace("BNG", "FixtureSingle", "gp", "FixtureCar", 1000)?.LapTime == 19);
        var crowded = _host.Store.GetPersonalBestTrace("AMS2", "FixtureCrowded", "Short", "FixtureCar", 1000);
        check("delta_reference_filters_before_limit", crowded?.LapTime == 30);
        check("delta_reference_pages_past_unusable_laps", _host.Store.GetPersonalBestTrace("AMS2", "FixturePartial", "Full", "FixtureCar", 1000)?.LapTime == 60);
        check("delta_reference_requires_known_length_and_game", _host.Store.GetPersonalBestTrace("AMS2", "FixtureVariant", "Right", "FixtureCar", 0) == null
            && _host.Store.GetPersonalBestTrace("", "FixtureVariant", "Right", "FixtureCar", 1000) == null);
        using (var cancel = new CancellationTokenSource())
        {
            var running = Task.Run(() => _host.Store.GetPersonalBestTrace("AMS2", "FixtureCancel", "Full", "FixtureCar", 1000, cancel.Token));
            await Task.Delay(10); cancel.Cancel(); bool stopped = false;
            try { await running; } catch (OperationCanceledException) { stopped = true; }
            check("delta_reference_long_read_can_be_cancelled", stopped);
        }
        var state = typeof(PitCrewSharp.Services.Desktop.LinuxDesktopHost).GetField("_state", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_host)!;
        var timer = (DeltaTimer)typeof(PitCrewSharp.Services.Desktop.LinuxDesktopHost).GetField("_delta", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_host)!;
        TelemetryData Frame(string track) => new() { GameState = GameState.IngamePlaying, SessionState = SessionState.Practice,
            TrackName = track, TrackVariation = track == "FixtureA" ? "A" : "B", CarName = "FixtureCar", TrackLength = 1000, Timestamp = DateTime.UtcNow };
        // A game keeps sending frames; without them the host rightly stops showing the last one as live after two seconds.
        async Task LiveUntilReferenceAsync(string track)
        {
            for (int i = 0; i < 250 && timer.PersonalBest == null; i++) { _host.ProcessFrame(Frame(track), "AMS2"); await Task.Delay(30); }
            _host.ProcessFrame(Frame(track), "AMS2");
        }
        void CheckCurrentReference(string name, float lapTime, string track)
        {
            var pass = timer.PersonalBest?.LapTime == lapTime && _host.Frame?.TrackName == track;
            if (!pass) Console.WriteLine($"DETAIL {name}: reference={timer.PersonalBest?.LapTime} frame={_host.Frame?.TrackName} session={_host.CurrentSessionId} game={_host.Settings.Game}");
            check(name, pass);
        }
        lock (state)
        {
            _host.ProcessFrame(Frame("FixtureA"), "AMS2");
            _host.ProcessFrame(new TelemetryData { GameState = GameState.Exited }, "AMS2");
            _host.ProcessFrame(Frame("FixtureB"), "AMS2");
        }
        await LiveUntilReferenceAsync("FixtureB");
        CheckCurrentReference("delta_reference_old_session_cannot_replace_new", 20, "FixtureB");
        _host.ProcessFrame(new TelemetryData { GameState = GameState.Exited }, "AMS2");
        lock (state)
        {
            _host.ProcessFrame(Frame("FixtureA"), "AMS2");
            _host.ProcessFrame(new TelemetryData { GameState = GameState.Exited }, "AMS2");
        }
        var oldProfile = _host.ProfileToken;
        await _host.LogoutAsync();
        check("delta_reference_logout_clears_old_reference", oldProfile.IsCancellationRequested && timer.PersonalBest == null);
        // A sound server that stalls at session start holds the host this long; the live frame runs out meanwhile.
        lock (state) { _host.ProcessFrame(Frame("FixtureB"), "AMS2"); Thread.Sleep(2300); }
        await LiveUntilReferenceAsync("FixtureB");
        CheckCurrentReference("delta_reference_old_profile_cannot_replace_new", 20, "FixtureB");
        _host.ProcessFrame(new TelemetryData { GameState = GameState.Exited }, "AMS2");
        var late = Frame("FixtureA"); late.TrackLength = 0;
        _host.ProcessFrame(late, "AMS2");
        await Task.Delay(200);
        check("delta_reference_waits_for_track_length", timer.PersonalBest == null);
        late.TrackLength = 1000; late.TrackName = ""; _host.ProcessFrame(late, "AMS2");
        late.TrackName = "FixtureA"; late.CarName = ""; _host.ProcessFrame(late, "AMS2");
        await Task.Delay(150);
        check("delta_reference_waits_for_track_and_car", timer.PersonalBest == null);
        late.CarName = "FixtureCar"; _host.ProcessFrame(late, "AMS2");
        for (int i = 0; i < 250 && timer.PersonalBest == null; i++) await Task.Delay(30);
        check("delta_reference_loads_when_length_arrives", timer.PersonalBest?.LapTime == 18);
        _host.ProcessFrame(new TelemetryData { GameState = GameState.Exited }, "AMS2");
        var unknown = Frame("FixtureA"); unknown.TrackVariation = ""; unknown.TrackLength = 0;
        _host.ProcessFrame(unknown, "AMS2"); timer.PersonalBest = variant;
        _host.ProcessFrame(new TelemetryData { GameState = GameState.Exited }, "AMS2");
        _host.ProcessFrame(unknown, "AMS2");
        check("delta_reference_unknown_combination_does_not_carry_over", timer.PersonalBest == null);
        _host.ProcessFrame(new TelemetryData { GameState = GameState.Exited }, "AMS2");
        _host.UpdateSettings(s => s.Game = selectedGame);
    }
}
