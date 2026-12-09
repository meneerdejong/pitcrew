using System;
using System.Globalization;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Drift, destruction and rally leaderboards in the app (0.8.4; the website had drift, and since 8 October all three):
/// a level or stage filter from the server, the best run per driver. Destruction and drift can show all levels; rally is
/// always one stage (times of different stages are no comparison), the one with the most drivers first.
///
/// "server": the PitCrew AMS2 dedicated server (18 October 2026, the website had it, the app not): the best lap per driver per
/// circuit from the server's own results (also drivers without PitCrew, by their name in the game), and the latest races.
/// </summary>
public partial class MainWindow
{
    private string _lbMode = "";
    private bool _lbModesFilling;

    private async Task LoadModeLeaderboardAsync(string mode)
    {
        if (_lbMode != mode)
        {
            _lbMode = mode;
            LbModesTitle.Text = L.Get(mode switch
            {
                "drift" => "x.lb_drift",
                "destruction" => "x.lb_destruction",
                "server" => "x.lb_server",
                _ => "x.lb_rally",
            });
            await FillModeFilterAsync(mode);
        }
        await ShowModeLeaderboardAsync();
    }

    private async Task FillModeFilterAsync(string mode)
    {
        _lbModesFilling = true;
        try
        {
            LbModesCombo.Items.Clear();
            if (mode == "server")
            {
                var server = await _apiClient.GetJsonAsync("/api/ams2/leaderboard");
                if (server is { } sv && sv.TryGetProperty("tracks", out var tracks))
                    foreach (var row in tracks.EnumerateArray())
                    {
                        string id = row.TryGetProperty("track_id", out var t) ? t.ToString() : "";
                        int sessions = row.TryGetProperty("sessions", out var n) && n.TryGetInt32(out var c) ? c : 0;
                        LbModesCombo.Items.Add(new ComboBoxItem
                        {
                            Content = $"{LeaderboardText(row, "track_name").Replace('_', ' ')} ({L.Get("ui.leaderboard.sessions_count", sessions)})",
                            Tag = id,
                        });
                    }
                if (LbModesCombo.Items.Count > 0) LbModesCombo.SelectedIndex = 0;
                return;
            }
            if (mode != "rally")
                LbModesCombo.Items.Add(new ComboBoxItem { Content = L.Get("ui.ai.all_tracks"), Tag = "" });
            string path = mode switch
            {
                "drift" => "/api/leaderboard/drift/tracks",
                "destruction" => "/api/leaderboard/destruction/tracks",
                _ => "/api/leaderboard/rally/stages",
            };
            var data = await _apiClient.GetJsonAsync(path);
            if (data is { } d && (d.TryGetProperty("tracks", out var list) || d.TryGetProperty("stages", out list)))
            {
                foreach (var row in list.EnumerateArray())
                {
                    string track = LeaderboardText(row, "track_name"), game = LeaderboardText(row, "game_name");
                    int drivers = row.TryGetProperty("drivers", out var n) && n.TryGetInt32(out var count) ? count : 0;
                    LbModesCombo.Items.Add(new ComboBoxItem
                    {
                        Content = $"{TrackLabel(track, game)} · {game} ({drivers})",
                        Tag = track + "|" + game,
                    });
                }
            }
            if (LbModesCombo.Items.Count > 0) LbModesCombo.SelectedIndex = 0;
        }
        finally
        {
            _lbModesFilling = false;
        }
    }

    private void LbModesCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_lbModesFilling || _lbMode.Length == 0) return;
        _ = ShowModeLeaderboardAsync();
    }

    private async Task ShowModeLeaderboardAsync()
    {
        LeaderboardModesPanel.Children.Clear();
        if (_lbMode == "server")
        {
            await ShowServerLeaderboardAsync();
            return;
        }
        string filter = (LbModesCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var parts = filter.Split('|');
        string query = filter.Length == 0 ? "" :
            $"?track={Uri.EscapeDataString(parts[0])}&game={Uri.EscapeDataString(parts.Length > 1 ? parts[1] : "")}";
        if (_lbMode == "rally" && filter.Length == 0)
        {
            AddLeaderboardLine(LeaderboardModesPanel, L.Get("ui.leaderboard.no_data"), 0);
            return;
        }
        var data = await _apiClient.GetJsonAsync($"/api/leaderboard/{_lbMode}{query}");
        if (data is not { } d || !d.TryGetProperty("leaderboard", out var board) || board.GetArrayLength() == 0)
        {
            AddLeaderboardLine(LeaderboardModesPanel, L.Get("ui.leaderboard.no_data"), 0);
            return;
        }

        var culture = CultureInfo.CurrentCulture;
        double best = 0;
        int rank = 1;
        foreach (var r in board.EnumerateArray())
        {
            string name = LeaderboardText(r, "username"), car = LeaderboardText(r, "car_name");
            string where = filter.Length == 0 ? " · " + TrackLabel(LeaderboardText(r, "track_name"), LeaderboardText(r, "game_name")) : "";
            string value = _lbMode switch
            {
                "rally" => StageTime(Num(r, "stage_time"), rank == 1 ? 0 : Num(r, "stage_time") - best),
                _ => Num(r, "total_points").ToString("N0", culture),
            };
            if (rank == 1) best = Num(r, "stage_time");
            var medal = rank <= 3 ? new[] { "🥇", "🥈", "🥉" }[rank - 1] : $"#{rank}";
            AddLeaderboardLine(LeaderboardModesPanel, $"{medal} {name} — {value}  ({car}{where})", rank);
            rank++;
        }
    }

    /// <summary>The PitCrew server: the best lap per driver on the chosen circuit, then the latest races.</summary>
    private async Task ShowServerLeaderboardAsync()
    {
        var hint = new TextBlock
        {
            Text = L.Get("ui.leaderboard.server_intro"),
            Foreground = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)),
            FontSize = 10, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8),
        };
        LeaderboardModesPanel.Children.Add(hint);
        string trackId = (LbModesCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        if (LbModesCombo.Items.Count == 0)
        {
            AddLeaderboardLine(LeaderboardModesPanel, L.Get("ui.leaderboard.server_no_data"), 0);
            return;
        }
        var data = await _apiClient.GetJsonAsync("/api/ams2/leaderboard" + (trackId.Length > 0 ? "?track_id=" + Uri.EscapeDataString(trackId) : ""));
        if (data is { } d && d.TryGetProperty("leaderboard", out var board) && board.GetArrayLength() > 0)
        {
            int rank = 1;
            double best = 0;
            foreach (var r in board.EnumerateArray())
            {
                string name = LeaderboardText(r, "name"), pitcrew = LeaderboardText(r, "pitcrew_name"), car = LeaderboardText(r, "vehicle_name");
                double ms = Num(r, "best_ms");
                if (rank == 1) best = ms;
                // A driver who connected Steam to PitCrew also shows their PitCrew name
                string who = pitcrew.Length > 0 && pitcrew != name ? $"{name} · {pitcrew}" : name;
                string gap = rank == 1 || best <= 0 ? "" : $" (+{(ms - best) / 1000:0.000})";
                var medal = rank <= 3 ? new[] { "🥇", "🥈", "🥉" }[rank - 1] : $"#{rank}";
                AddLeaderboardLine(LeaderboardModesPanel,
                    $"{medal} {who} — {LapTimeMs(ms)}{gap}  · {L.Get("ui.leaderboard.name_laps", car, (int)Num(r, "laps"))}", rank);
                rank++;
            }
        }
        else AddLeaderboardLine(LeaderboardModesPanel, L.Get("ui.leaderboard.no_lap_times"), 0);

        var races = await _apiClient.GetJsonAsync("/api/ams2/races");
        if (races is { } rs && rs.TryGetProperty("races", out var list) && list.GetArrayLength() > 0)
        {
            LeaderboardModesPanel.Children.Add(new TextBlock
            {
                Text = L.Get("ui.leaderboard.server_recent"),
                Foreground = new SolidColorBrush(Color.FromRgb(0x4E, 0xCD, 0xC4)),
                FontSize = 12, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 12, 0, 4),
            });
            int shown = 0;
            foreach (var race in list.EnumerateArray())
            {
                if (shown++ >= 10) break;
                string when = DateTime.TryParse(LeaderboardText(race, "started_at"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var at)
                    ? at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "";
                string winner = PitCrewSharp.Core.Coaching.DriverNames.Clean(LeaderboardText(race, "winner"));
                AddLeaderboardLine(LeaderboardModesPanel, L.Get("ui.leaderboard.server_race",
                    when, LeaderboardText(race, "track_name").Replace('_', ' '), winner.Length > 0 ? winner : "-", (int)Num(race, "cars")), 0);
            }
        }
    }

    /// <summary>93412 ms -> "1:33.412". Milliseconds; Betting.cs has LapTime(decimal seconds).</summary>
    private static string LapTimeMs(double ms)
    {
        if (ms <= 0) return "-";
        int m = (int)(ms / 60000);
        return $"{m}:{(ms - m * 60000) / 1000:00.000}";
    }

    private static void AddLeaderboardLine(Panel panel, string text, int rank)
    {
        panel.Children.Add(new TextBlock
        {
            Text = text,
            Foreground = new SolidColorBrush(rank is >= 1 and <= 3 ? Colors.White : Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF)),
            FontSize = rank is >= 1 and <= 3 ? 13 : 11,
            FontWeight = rank is >= 1 and <= 3 ? FontWeights.Bold : FontWeights.Normal,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 2),
        });
    }

    // Not "Str": MainWindow.Betting.cs has Str(e, prop, fallback = "") in the same partial class, and C# picks the overload
    // without the optional parameter, so a second Str(e, name) took over every two-argument Str call in Betting,
    // Championship and Paddock and read numbers as "" - ids, rounds and drivers all 0 (8-24 October 2026).
    private static string LeaderboardText(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static double Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    /// <summary>BeamNG levels are called "west_coast_usa": readable for the list.</summary>
    private static string TrackLabel(string track, string game)
    {
        if (game.StartsWith("BeamNG", StringComparison.Ordinal) && !track.Contains(' '))
            return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(track.Replace('_', ' '));
        return track;
    }

    /// <summary>412.6 -> "6:52.6", with "+6.6" behind the leader.</summary>
    private static string StageTime(double seconds, double gap)
    {
        int m = (int)(seconds / 60);
        string time = $"{m}:{seconds - m * 60:00.0}";
        return gap > 0 ? $"{time} (+{gap:0.0})" : time;
    }
}
