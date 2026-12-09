using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Strategy;

namespace PitCrewSharp.Services;

/// <summary>
/// Wat Carlo uit eerdere sessies weet: verbruik per ronde, rondetijd en
/// bandenslijtage op deze baan met deze auto. Daarmee heeft hij voor de start
/// van een race al een plan, ook zonder training vooraf.
///
/// Per ronde: brandstof aan het begin van de ronde min die aan het begin van
/// de volgende. Ronden waarin de auto in de pits was tellen niet (dan is er
/// getankt, of verbruikt hij bijna niets). De mediaan, zodat een ronde achter
/// de safety car of een spin het getal niet verschuift.
/// </summary>
public partial class LocalTelemetryStore
{
    public EngineerHistory? LoadCarloHistory(string game, string track, string car, int excludeSessionId)
    {
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();

            var ids = new List<(int Id, float Capacity)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    SELECT id, IFNULL(setup_fuel_capacity, 0) FROM sessions
                    WHERE IFNULL(game_name, '') = $g AND track = $t AND car = $c AND id != $x
                      AND IFNULL(setup_fuel_capacity, 0) > 0
                    ORDER BY id DESC LIMIT 6";
                cmd.Parameters.AddWithValue("$g", game ?? "");
                cmd.Parameters.AddWithValue("$t", track ?? "");
                cmd.Parameters.AddWithValue("$c", car ?? "");
                cmd.Parameters.AddWithValue("$x", excludeSessionId);
                using var r = cmd.ExecuteReader();
                while (r.Read()) ids.Add((r.GetInt32(0), (float)r.GetDouble(1)));
            }
            if (ids.Count == 0) return null;

            var fuelPerLap = new List<float>();
            var wearPerLap = new List<float>();
            var lapTimes = new List<float>();
            foreach (var (id, capacity) in ids)
            {
                // Per ronde: het eerste meetmoment, en of de auto die ronde in de pits was.
                var laps = new List<(int Lap, float Fuel, float Wear, bool Pit)>();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"
                        SELECT t.lap, t.fuel_level, f.pit,
                               IFNULL(t.tyre_wear_fl, 0), IFNULL(t.tyre_wear_fr, 0), IFNULL(t.tyre_wear_rl, 0), IFNULL(t.tyre_wear_rr, 0)
                        FROM telemetry t
                        JOIN (SELECT lap, MIN(id) AS first_id, MAX(IFNULL(pit_mode, 0)) AS pit
                              FROM telemetry WHERE session_id = $s GROUP BY lap) f ON f.first_id = t.id
                        ORDER BY t.lap";
                    cmd.Parameters.AddWithValue("$s", id);
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        // The most worn tyre. Older AC recordings hold the grip left (100 = new): MAX of those raw values
                        // picked the least worn one (TyreWearScale).
                        float worst = 0f;
                        for (int c = 3; c <= 6; c++)
                            worst = Math.Max(worst, TyreWearScale.ToWornFraction((float)r.GetDouble(c)));
                        laps.Add((r.GetInt32(0), r.IsDBNull(1) ? 0f : (float)r.GetDouble(1), worst, !r.IsDBNull(2) && r.GetInt64(2) != 0));
                    }
                }

                for (int i = 0; i + 1 < laps.Count; i++)
                {
                    var (lap, fuel, wear, pit) = laps[i];
                    var next = laps[i + 1];
                    // De eerste ronde (uit de box of de start) telt niet, net als in de app.
                    if (lap < 1 || pit || next.Lap != lap + 1) continue;
                    float used = (fuel - next.Fuel) * capacity;
                    if (used is > 0.05f and < 20f) fuelPerLap.Add(used);
                    float worn = next.Wear - wear;
                    if (worn is > 0.00005f and < 0.2f) wearPerLap.Add(worn);
                }

                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT lap_time FROM lap_times WHERE session_id = $s AND valid = 1 AND lap_time > 20";
                    cmd.Parameters.AddWithValue("$s", id);
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) lapTimes.Add((float)r.GetDouble(0));
                }
            }

            if (fuelPerLap.Count < 3) return null;
            return new EngineerHistory
            {
                LitresPerLap = Median(fuelPerLap),
                AvgLapTime = lapTimes.Count > 0 ? Median(lapTimes) : 0f,
                BestLapTime = lapTimes.Count > 0 ? lapTimes.Min() : 0f,
                TyreWearPerLap = wearPerLap.Count >= 3 ? Median(wearPerLap) : 0f,
                Source = Localization.L.Get("ui.carlo.src.history_laps", fuelPerLap.Count),
            };
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] LoadCarloHistory: {ex.Message}");
            return null;
        }
    }

    private static float Median(List<float> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        return sorted[sorted.Count / 2];
    }
}
