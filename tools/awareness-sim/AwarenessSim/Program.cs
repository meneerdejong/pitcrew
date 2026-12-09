// Plays recorded sessions from the local database through RaceAwareness, frame by frame as the app gets them, and prints
// every call: when (game clock), where, who, the trigger and why, and the line in a language.
//
//   AwarenessSim <session-id> [...] [--db path] [--lang nl]
//
// The recording has no corner map: a corner is named by its distance, rounded to 200 m ("@1000 m"). AC's tyres-out count is not recorded,
// so AC sessions only show flags.
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;

Console.OutputEncoding = Encoding.UTF8;
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
var ids = args.Where(a => int.TryParse(a, out _)).Select(int.Parse).ToList();
string Arg(string name, string fallback) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback; }
string db = Arg("--db", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "PitCrew", "Users", "André de Jong", "Data", "telemetry.db"));
string lang = Arg("--lang", "nl");
if (ids.Count == 0) { Console.WriteLine("AwarenessSim <session-id> [...] [--db path] [--lang nl]"); return; }

var responses = new ResponseManager();
responses.SetLanguage(lang);

using var conn = new SqliteConnection($"Data Source={db};Mode=ReadOnly");
conn.Open();
foreach (int id in ids)
{
    string type = "", game = "";
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "select session_type, coalesce(game_name, '') from sessions where id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) { Console.WriteLine($"session {id}: not found"); continue; }
        type = r.GetString(0); game = r.GetString(1);
    }
    bool race = type == "Race";
    var sessionState = Enum.TryParse<SessionState>(type, out var st) ? st : SessionState.Practice;
    Console.WriteLine($"== session {id}: {game}, {type}");

    var awareness = new RaceAwareness();
    int calls = 0;
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = @"select timestamp, lap, lap_distance, speed, flag_colour, flag_reason, yellow_flag_state,
            terrain_fl, terrain_fr, terrain_rl, terrain_rr, crash_state, pit_mode, pit_schedule,
            local_vel_x, local_vel_y, local_vel_z, gear
            from telemetry where session_id = $id order by timestamp, id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        DateTime? first = null;
        var lastFlag = FlagColour.None;
        while (r.Read())
        {
            var at = DateTime.Parse(r.GetString(0), null, DateTimeStyles.RoundtripKind);
            first ??= at;
            int I(int i) => r.IsDBNull(i) ? 0 : r.GetInt32(i);
            var t = new TelemetryData
            {
                LapsCompleted = I(1),
                LapDistance = r.IsDBNull(2) ? 0 : r.GetFloat(2),
                Speed = r.IsDBNull(3) ? 0 : r.GetFloat(3),
                HighestFlag = (FlagColour)I(4),
                FlagReason = (FlagReason)I(5),
                YellowFlagState = (YellowFlagState)I(6),
                Terrain = new[] { (uint)I(7), (uint)I(8), (uint)I(9), (uint)I(10) },
                CrashState = (uint)I(11),
                PitMode = (PitMode)I(12),
                PitSchedule = (PitSchedule)I(13),
                // The spin check needs the slip angle (AMS2 also says "spinning" for a kart in a hairpin).
                LocalVelocity = r.IsDBNull(14) ? null : new[] { r.GetFloat(14), r.GetFloat(15), r.GetFloat(16) },
                Gear = I(17),
                // Not recorded: a live session that is running (the stopped-on-track check needs it)
                GameState = GameState.IngamePlaying,
                SessionState = sessionState,
                RaceState = RaceState.Racing,
            };
            double now = (at - first.Value).TotalSeconds;
            if (args.Contains("--trace-flags") && t.HighestFlag != lastFlag)
                Console.WriteLine($"    flag {lastFlag} -> {t.HighestFlag} at {at.ToLocalTime():HH:mm:ss.f} ({now:F1} s)");
            lastFlag = t.HighestFlag;
            var got = awareness.Update(t, now, d => $"@{Math.Round(d / 200) * 200:F0} m", race);
            foreach (var call in got)
            {
                calls++;
                string trigger = call.Corner != null && responses.GetRandomResponse(call.Coach, call.Trigger + "_at") is { Length: > 0 }
                    ? call.Trigger + "_at" : call.Trigger;
                string text = responses.GetRandomResponse(call.Coach, trigger);
                if (call.Corner != null && text.Contains("{0}")) text = text.Replace("{0}", call.Corner);
                var local = at.ToLocalTime();
                Console.WriteLine($"  {local:HH:mm:ss} lap {t.LapsCompleted + 1,2} {t.LapDistance,6:F0} m  {call.Coach,-5}{(call.Urgent ? " !" : "  ")} {trigger,-26} ({call.Why})");
                if (call.Coach == "Fred") text = "";   // the commentary names the player itself (RaceCommentary.PlayerIncident)
                if (text.Length > 0) Console.WriteLine($"           \"{text}\"");
            }
        }
    }
    Console.WriteLine($"   {calls} calls");
}
