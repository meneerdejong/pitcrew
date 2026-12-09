using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using PitCrewSharp.Core.Championship;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Championship (dash tab 6) and Betting (dash tab 7).
///
/// Championship leest de championship-module: seizoenen, stand, uitslag per
/// ronde en het verhaal eromheen. Betting leest de betting-module, waar zowel
/// losse races als hele seizoenen een boek kunnen hebben.
///
/// Beide worden gevuld vanuit het Championship-tabblad in de instellingen, dat
/// het veld wegschrijft naar custom_ai_drivers.xml en daarna naar de server
/// duwt - wat hier staat is dus het veld dat de AI ook echt heeft gekregen.
///
/// Kept in its own partial so MainWindow.xaml.cs does not grow further.
/// </summary>
public partial class MainWindow
{
    private int _bettingActiveSubTab;
    private int? _betSelectedRaceId;
    private int? _betSelectedChampionshipId;

    /// <summary>
    /// Waar een quoteringsknop op inzet. De server neemt race_id of
    /// championship_id aan, nooit allebei, dus die keuze reist mee met de knop
    /// in plaats van uit losse velden te worden afgeleid.
    /// </summary>
    private readonly record struct BetTarget(
        int Id, bool IsChampionship, string DriverRef, string Market);

    // ─── small helpers ────────────────────────────────────────────────────

    private static readonly Brush Teal = new SolidColorBrush(Color.FromRgb(0x4E, 0xCD, 0xC4));
    private static readonly Brush Yellow = new SolidColorBrush(Color.FromRgb(0xFF, 0xD1, 0x66));
    private static readonly Brush Red = new SolidColorBrush(Color.FromRgb(0xE6, 0x39, 0x46));
    private static readonly Brush Purple = new SolidColorBrush(Color.FromRgb(0xA7, 0x8B, 0xFA));
    private static readonly Brush Muted = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF));
    private static readonly Brush Normal = new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF));

    /// <summary>A race's name in the lists: its track, or, for a race opened without a calendar (no track), the championship
    /// it belongs to. It said "R1 unknown" for all of those.</summary>
    private static string RaceTrackName(JsonElement race)
    {
        foreach (var field in new[] { "track", "season_name", "car_class" })
            if (Str(race, field) is { Length: > 0 } name && name != "unknown") return name;
        return L.Get("ui.bet.unknown");
    }

    /// <summary>Reads a property as text. The API returns DECIMAL columns as JSON
    /// strings, so both shapes have to be handled.</summary>
    private static string Str(JsonElement e, string prop, string fallback = "")
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(prop, out var v)) return fallback;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? fallback,
            JsonValueKind.Number => v.ToString(),
            JsonValueKind.True => "ja",
            JsonValueKind.False => "nee",
            JsonValueKind.Null => fallback,
            _ => fallback,
        };
    }

    private static int Int(JsonElement e, string prop, int fallback = 0)
        => int.TryParse(Str(e, prop), NumberStyles.Any, CultureInfo.InvariantCulture, out var n) ? n : fallback;

    private static decimal Dec(JsonElement e, string prop, decimal fallback = 0m)
        => decimal.TryParse(Str(e, prop), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : fallback;

    /// <summary>Kort af op kolombreedte; de lijst is uitgelijnd met spaties.</summary>
    private static string Trim(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)] + "…";

    /// <summary>
    /// Een regel in een uitgelijnde lijst. Consolas, want elke aanroeper zet zijn
    /// kolommen met spaties recht en dat werkt alleen in een vaste breedte - net
    /// als bij de telemetrie-uitlezing elders in het venster.
    /// </summary>
    private static TextBlock Line(string text, Brush? brush = null, double size = 11, bool bold = false)
        => new()
        {
            Text = text,
            Foreground = brush ?? Normal,
            FontFamily = Mono,
            FontSize = size,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            Margin = new Thickness(0, 2, 0, 2),
            TextWrapping = TextWrapping.NoWrap,
        };

    private static readonly FontFamily Mono = new("Consolas");

    private static void Fill(Panel panel, IEnumerable<UIElement> items)
    {
        panel.Children.Clear();
        foreach (var i in items) panel.Children.Add(i);
    }

    private static void Message(Panel panel, string text)
        => Fill(panel, new[] { Line(text, Muted) });

    private bool RequireLogin(params Panel[] panels)
    {
        if (_apiClient.IsLoggedIn) return true;
        foreach (var p in panels) Message(p, L.Get("ui.bet.login_needed"));
        return false;
    }

    // ─── Championship (tab 6) ─────────────────────────────────────────────

    /// <summary>
    /// Wat er in de boom links geselecteerd staat.
    ///
    /// De boom draagt zijn betekenis in Tag, niet in de tekst van de kop: een
    /// kop is voor de lezer en mag veranderen, een Tag is waar de rechterkant
    /// op beslist. Aparte typen in plaats van één knoop met lege velden, zodat
    /// de switch hieronder niet hoeft te raden waar hij naar kijkt.
    /// </summary>
    private sealed record ChampSeasonNode(int SeasonId);

    /// <summary>The season's story: what the AI drivers and the player said after each race (championship_feed).</summary>
    private sealed record ChampFeedNode(int SeasonId);

    private sealed record ChampRoundNode(int SeasonId, int Round, bool Raced, string Track);

    private sealed record ChampLapNode(int SeasonId, int Round, int LapNumber);

    /// <summary>Takken die hun inhoud pas ophalen als ze opengeklapt worden.</summary>
    private readonly HashSet<object> _champExpanded = new();

    private async void ChampRefresh_Click(object sender, RoutedEventArgs e)
    {
        // async void: alles opvangen, anders valt het hele proces om.
        try { await LoadChampionshipTabAsync(); }
        catch (Exception ex) { LogAction("ChampRefreshError", ex.Message); }
    }

    /// <summary>
    /// De kampioenschappen als boom: seizoen, daaronder de rondes, daaronder de
    /// rondetijden.
    ///
    /// Alleen het eerste niveau wordt hier gevuld. Een seizoen heeft tien rondes
    /// en elke ronde een stuk of tien ronden tijden; dat allemaal vooraf ophalen
    /// zijn tientallen aanvragen voor iets wat meestal dichtgeklapt blijft. De
    /// rest komt bij het openklappen.
    /// </summary>
    private async Task LoadChampionshipTabAsync()
    {
        ChampTree.Items.Clear();
        _champExpanded.Clear();

        if (!RequireLogin(ChampRoundsPanel, ChampFieldPanel)) return;

        var body = await _apiClient.GetJsonAsync("/api/championship/seasons");
        if (body is not { } root || !root.TryGetProperty("seasons", out var seasons)
            || seasons.ValueKind != JsonValueKind.Array)
        {
            Message(ChampRoundsPanel, L.Get("ui.bet.champs_failed"));
            return;
        }

        var any = false;
        foreach (var season in seasons.EnumerateArray())
        {
            var id = Int(season, "id");
            if (id <= 0) continue;
            any = true;

            var total = Int(season, "total_rounds");
            var current = Int(season, "current_round");
            var progress = total > 0 ? L.Get("ui.bet.round_of", current, total) : L.Get("ui.bet.round_n", current);

            var item = Node(
                $"\U0001F3C6  {Str(season, "name", L.Get("ui.bet.championship"))}   ({progress})",
                new ChampSeasonNode(id), Yellow, bold: true);

            // Een plaatshouder, anders tekent WPF geen uitklappijl en is er niets
            // om op te klikken.
            item.Items.Add(Node("laden...", null, Muted));
            item.Expanded += ChampSeason_Expanded;
            ChampTree.Items.Add(item);
        }

        if (!any)
        {
            Message(ChampRoundsPanel,
                    L.Get("ui.bet.none_yet"));
            return;
        }

        ChampRoundsPanel.Children.Clear();
    }

    /// <summary>Eén tak, met zijn betekenis in Tag.</summary>
    private static TreeViewItem Node(string header, object? tag,
                                     Brush? brush = null, bool bold = false)
        => new()
        {
            Header = header,
            Tag = tag,
            Foreground = brush ?? Normal,
            FontFamily = Mono,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        };

    // ─── openklappen ──────────────────────────────────────────────────────

    private async void ChampSeason_Expanded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not TreeViewItem { Tag: ChampSeasonNode node } item) return;
            if (!_champExpanded.Add(node)) return;        // al een keer gevuld

            await FillSeasonAsync(item, node);
        }
        catch (Exception ex)
        {
            LogAction("ChampTreeError", ex.Message);
        }
    }

    /// <summary>
    /// De rondes onder een seizoen: wat gereden is met de winnaar erbij, en wat
    /// er nog moet komen.
    ///
    /// De uitslagen komen van de server. De circuits van de rondes die nog
    /// moeten komen staan daar niet - een seizoen heeft daar wel een aantal
    /// rondes maar geen programma - dus die komen uit de kalender op deze pc, en
    /// alleen als dit ook het kampioenschap van deze pc is. Van iemand anders
    /// zijn seizoen is enkel te tonen wat er al gereden is.
    /// </summary>
    private async Task FillSeasonAsync(TreeViewItem item, ChampSeasonNode node)
    {
        item.Items.Clear();
        item.Items.Add(Node("laden...", null, Muted));

        var detail = await _apiClient.GetJsonAsync(
            $"/api/championship/seasons/{node.SeasonId}");
        var season = detail is { } d && d.TryGetProperty("season", out var se) ? se : default;

        var body = await _apiClient.GetJsonAsync(
            $"/api/championship/seasons/{node.SeasonId}/rounds");
        var results = body is { } r && r.TryGetProperty("results", out var rr)
                      && rr.ValueKind == JsonValueKind.Array
            ? rr.EnumerateArray().ToList()
            : new List<JsonElement>();

        var byRound = results.GroupBy(x => Int(x, "round_number"))
                             .ToDictionary(g => g.Key, g => g.ToList());

        var isOurs = Str(season, "external_ref") == _champSeasonId && _champCalendar.Count > 0;
        var planned = isOurs
            ? _champCalendar.ToDictionary(x => x.RoundNumber, x => x)
            : new Dictionary<int, SeasonRound>();

        var total = Int(season, "total_rounds");
        if (total <= 0) total = Math.Max(planned.Count, byRound.Keys.DefaultIfEmpty(0).Max());

        item.Items.Clear();
        item.Items.Add(Node("\U0001F4F0  " + L.Get("ui.bet.season_story"), new ChampFeedNode(node.SeasonId), Teal));

        for (var round = 1; round <= total; round++)
        {
            byRound.TryGetValue(round, out var finished);
            planned.TryGetValue(round, out var plan);

            var circuit = finished?.Select(x => Str(x, "track")).FirstOrDefault(x => x.Length > 0)
                          ?? (plan != null && !string.IsNullOrWhiteSpace(plan.TrackKey)
                              ? plan.TrackDisplay
                              : "");

            if (finished is { Count: > 0 })
            {
                var winner = finished.OrderBy(x => Int(x, "finish_position", int.MaxValue))
                                     .FirstOrDefault();
                var name = Str(winner, "name");
                var head = $"R{round}  {Trim(circuit.Length > 0 ? circuit : "onbekend circuit", 22)}"
                           + (name.Length > 0 ? $"  ✓ {Trim(name, 18)}" : "  ✓");

                var branch = Node(head, new ChampRoundNode(node.SeasonId, round, true, circuit));
                branch.Items.Add(Node("laden...", null, Muted));
                branch.Expanded += ChampRound_Expanded;
                item.Items.Add(branch);
            }
            else
            {
                // Nog te rijden. Dat hoort hier te staan en niet pas rechts, want
                // dit is waar je langs scrolt om te zien wat er nog komt.
                var head = $"R{round}  {Trim(circuit.Length > 0 ? circuit : L.Get("ui.bet.not_planned"), 22)}"
                           + L.Get("ui.bet.still_to_drive");
                item.Items.Add(Node(head, new ChampRoundNode(node.SeasonId, round, false, circuit),
                                    Muted));
            }
        }

    }

    private async void ChampRound_Expanded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not TreeViewItem { Tag: ChampRoundNode node } item) return;
            if (!node.Raced) return;
            if (!_champExpanded.Add(node)) return;

            await FillRoundLapsAsync(item, node);
        }
        catch (Exception ex)
        {
            LogAction("ChampTreeError", ex.Message);
        }
    }

    /// <summary>De rondetijden die in deze race gereden zijn.</summary>
    private async Task FillRoundLapsAsync(TreeViewItem item, ChampRoundNode node)
    {
        var body = await _apiClient.GetJsonAsync(
            $"/api/championship/seasons/{node.SeasonId}/rounds/{node.Round}/laps");

        item.Items.Clear();

        var laps = body is { } b && b.TryGetProperty("laps", out var l)
                   && l.ValueKind == JsonValueKind.Array
            ? l.EnumerateArray().ToList()
            : new List<JsonElement>();

        if (laps.Count == 0)
        {
            var reason = body is { } r ? Str(r, "reason", L.Get("ui.bet.no_laps_stored")) : L.Get("ui.bet.no_answer");
            item.Items.Add(Node(reason, null, Muted));
            return;
        }

        var best = laps.Where(x => Dec(x, "lap_time") > 0).Select(x => Dec(x, "lap_time"))
                       .DefaultIfEmpty(0m).Min();

        foreach (var lap in laps)
        {
            var number = Int(lap, "lap_number");
            var time = Dec(lap, "lap_time");
            var valid = Str(lap, "valid") is not ("nee" or "0");
            var isBest = time > 0 && time == best;

            var head = $"ronde {number,-3} {LapTime(time),10}"
                       + (isBest ? "  ★" : valid ? "" : "  ongeldig");

            item.Items.Add(Node(head, new ChampLapNode(node.SeasonId, node.Round, number),
                                isBest ? Purple : valid ? Normal : Muted));
        }
    }

    /// <summary>Seconden als 1:36.960; zo staat het ook in de rest van het venster.</summary>
    private static string LapTime(decimal seconds) => PitCrewSharp.Core.Timing.LapTimeText.Format(seconds);

    // ─── de rechterkant volgt de selectie ─────────────────────────────────

    private async void ChampTree_SelectionChanged(
        object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        try
        {
            if (e.NewValue is not TreeViewItem { Tag: { } tag }) return;

            switch (tag)
            {
                case ChampSeasonNode n:
                    await ShowStandingsAsync(n.SeasonId);
                    break;
                case ChampFeedNode n:
                    await ShowSeasonFeedAsync(n.SeasonId, null);
                    break;
                case ChampRoundNode n:
                    await ShowRoundAsync(n);
                    break;
                case ChampLapNode n:
                    // Een rondetijd staat in de boom; rechts hoort de uitslag
                    // van de race waar hij bij hoort.
                    await ShowRoundAsync(
                        new ChampRoundNode(n.SeasonId, n.Round, true, string.Empty));
                    break;
            }
        }
        catch (Exception ex)
        {
            LogAction("ChampTreeError", ex.Message);
            Message(ChampFieldPanel, L.Get("ui.bet.load_failed", ex.Message));
        }
    }

    /// <summary>Haalt seizoen plus stand op; beide schermen hieronder gebruiken ze.</summary>
    private async Task<(JsonElement Season, List<JsonElement> Standings)?> SeasonAsync(int seasonId)
    {
        var body = await _apiClient.GetJsonAsync($"/api/championship/seasons/{seasonId}");
        if (body is not { } root || !root.TryGetProperty("standings", out var standings)
            || standings.ValueKind != JsonValueKind.Array)
            return null;

        var season = root.TryGetProperty("season", out var s) ? s : default;
        return (season, standings.EnumerateArray().ToList());
    }

    private void ChampTitle(JsonElement season, string suffix = "")
    {
        var total = Int(season, "total_rounds");
        ChampDetailTitle.Text = Str(season, "name", L.Get("ui.bet.championship"))
                                + $"  —  {Str(season, "vehicle_class", L.Get("ui.bet.unknown_class"))}"
                                + (total > 0 ? $"  ({L.Get("ui.bet.round_of", Int(season, "current_round"), total)})"
                                             : string.Empty)
                                + suffix;
    }

    /// <summary>
    /// Alleen de stand. Uitslagen per race, het veld en de paddock hebben hun
    /// eigen tak in de boom - hier staat wat iemand komt halen als hij het
    /// kampioenschap zelf aanklikt.
    /// </summary>
    private async Task ShowStandingsAsync(int seasonId)
    {
        if (await SeasonAsync(seasonId) is not { } data)
        {
            Message(ChampFieldPanel, L.Get("ui.bet.standings_failed"));
            return;
        }

        ChampTitle(data.Season);

        var rows = new List<UIElement>
        {
            Line(L.Get("ui.bet.standings_header"), Yellow, 10, bold: true),
            Line($"{L.Get("ui.bet.col_pos"),-4}{L.Get("ui.bet.col_driver"),-22}{L.Get("ui.bet.col_races"),6}{L.Get("ui.bet.col_wins"),6}{L.Get("ui.bet.col_podiums"),6}{L.Get("ui.bet.col_dnf"),5}{L.Get("ui.bet.col_points"),8}",
                 Muted, 10, bold: true),
        };

        foreach (var d in data.Standings)
        {
            var isPlayer = Str(d, "is_player") is "ja" or "1";
            rows.Add(Line(
                $"{Int(d, "position"),-4}{Trim(Str(d, "name"), 21),-22}"
                + $"{Int(d, "races"),6}{Int(d, "wins"),6}{Int(d, "podiums"),6}"
                + $"{Int(d, "dnfs"),5}{Int(d, "points"),8}",
                isPlayer ? Yellow : Normal, 11, isPlayer));
        }

        Fill(ChampFieldPanel, rows);
    }

    /// <summary>
    /// The season's story (GET /api/championship/seasons/{id}/feed), newest first: per race what every AI driver and the
    /// player said about it. With a driver picked, only his story: following one driver through the season. The same
    /// posts go to the Paddock under the drivers' own accounts; here they stay together with the season.
    /// </summary>
    private async Task ShowSeasonFeedAsync(int seasonId, string? driverRef)
    {
        var data = await SeasonAsync(seasonId);
        if (data is { } d) ChampTitle(d.Season, "  —  " + L.Get("ui.bet.season_story"));

        var path = $"/api/championship/seasons/{seasonId}/feed"
                   + (string.IsNullOrEmpty(driverRef) ? "" : "?driver_ref=" + Uri.EscapeDataString(driverRef));
        var body = await _apiClient.GetJsonAsync(path);
        if (body is not { } root || !root.TryGetProperty("feed", out var feed) || feed.ValueKind != JsonValueKind.Array)
        {
            Message(ChampFieldPanel, L.Get("ui.bet.story_failed"));
            return;
        }

        // Whose story: everyone, or one driver of the standings
        var picker = new ComboBox { Margin = new Thickness(0, 0, 0, 10), FontSize = 11, MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Left };
        picker.Items.Add(new ComboBoxItem { Content = L.Get("ui.bet.story_all_drivers"), Tag = "" });
        foreach (var driver in data?.Standings ?? new List<JsonElement>())
        {
            var reference = Str(driver, "driver_ref");
            if (reference.Length == 0) continue;
            var choice = new ComboBoxItem { Content = Str(driver, "name", reference), Tag = reference };
            picker.Items.Add(choice);
            if (reference == driverRef) picker.SelectedItem = choice;
        }
        if (picker.SelectedItem == null) picker.SelectedIndex = 0;
        picker.SelectionChanged += async (_, _) =>
        {
            try
            {
                var chosen = (picker.SelectedItem as ComboBoxItem)?.Tag as string;
                await ShowSeasonFeedAsync(seasonId, string.IsNullOrEmpty(chosen) ? null : chosen);
            }
            catch (Exception ex) { LogAction("ChampFeedError", ex.Message); }
        };

        var rows = new List<UIElement> { picker };
        int lastRound = int.MinValue;
        foreach (var item in feed.EnumerateArray())
        {
            int round = Int(item, "round_number");
            if (round != lastRound)
            {
                rows.Add(Line(L.Get("ui.bet.round_n", round), Yellow, 10, bold: true));
                lastRound = round;
            }
            var post = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 8), FontSize = 12 };
            post.Inlines.Add(new System.Windows.Documents.Run(Str(item, "driver_name", "?")) { FontWeight = FontWeights.SemiBold, Foreground = Teal });
            post.Inlines.Add(new System.Windows.Documents.LineBreak());
            post.Inlines.Add(new System.Windows.Documents.Run(Str(item, "body")) { Foreground = Normal });
            rows.Add(post);
        }
        if (lastRound == int.MinValue) rows.Add(Line(L.Get("ui.bet.story_empty"), Muted));
        Fill(ChampFieldPanel, rows);
    }

    /// <summary>
    /// De uitslag van één race. Alleen dat: wie waar eindigde en wat het
    /// opleverde. De rondetijden staan links in de boom.
    /// </summary>
    private async Task ShowRoundAsync(ChampRoundNode node)
    {
        var data = await SeasonAsync(node.SeasonId);
        if (data is { } d) ChampTitle(d.Season, "  —  " + L.Get("ui.bet.round_n", node.Round));
        else ChampDetailTitle.Text = L.Get("ui.bet.round_title", node.Round);

        if (!node.Raced)
        {
            var waar = node.Track.Length > 0 ? node.Track : L.Get("ui.bet.unplanned_circuit");
            Fill(ChampFieldPanel, new UIElement[]
            {
                Line(L.Get("ui.bet.round_todo", node.Round), Teal, 12, bold: true),
                Line(L.Get("ui.bet.on_programme", waar), Muted),
                Line(L.Get("ui.bet.drive_it"), Muted),
            });
            return;
        }

        var body = await _apiClient.GetJsonAsync(
            $"/api/championship/seasons/{node.SeasonId}/rounds?round={node.Round}");
        var results = body is { } b && b.TryGetProperty("results", out var rr)
                      && rr.ValueKind == JsonValueKind.Array
            ? rr.EnumerateArray().ToList()
            : new List<JsonElement>();

        if (results.Count == 0)
        {
            Message(ChampFieldPanel, L.Get("ui.bet.no_result"));
            return;
        }

        var circuit = results.Select(x => Str(x, "track")).FirstOrDefault(x => x.Length > 0)
                      ?? node.Track;

        var rows = new List<UIElement>
        {
            Line(L.Get("ui.bet.result_header", node.Round)
                 + (circuit.Length > 0 ? $" — {circuit.ToUpperInvariant()}" : string.Empty),
                 Yellow, 10, bold: true),
            Line($"{L.Get("ui.bet.col_pos"),-5}{L.Get("ui.bet.col_driver"),-24}{L.Get("ui.bet.col_points"),8}", Muted, 10, bold: true),
        };

        foreach (var entry in results.OrderBy(x => Str(x, "dnf") is "ja" or "1" ? 1 : 0)
                                     .ThenBy(x => Int(x, "finish_position", int.MaxValue)))
        {
            var dnf = Str(entry, "dnf") is "ja" or "1";
            var pos = Int(entry, "finish_position", 0);
            var prefix = dnf ? "DNF  " : pos > 0 ? $"{pos,-5}" : "—    ";
            rows.Add(Line(
                $"{prefix}{Trim(Str(entry, "name"), 23),-24}{Int(entry, "points_awarded"),8}",
                dnf ? Muted : Normal));
        }

        Fill(ChampFieldPanel, rows);
    }

    // ─── Betting (tab 7) ──────────────────────────────────────────────────

    private async void BettingSubTab_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out var index)) return;
            _bettingActiveSubTab = index;

            var tabs = new[] { BetSubTabRaces, BetSubTabMine, BetSubTabWallet, BetSubTabRanking };
            var contents = new FrameworkElement[]
                { BetContentRaces, BetContentMine, BetContentWallet, BetContentRanking };
            var activeBg = new SolidColorBrush(Color.FromArgb(0x30, 0xE6, 0x39, 0x46));
            var inactiveFg = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));

            for (int i = 0; i < tabs.Length; i++)
            {
                tabs[i].Background = i == index ? activeBg : Brushes.Transparent;
                tabs[i].Foreground = i == index ? Brushes.White : inactiveFg;
                tabs[i].FontWeight = i == index ? FontWeights.SemiBold : FontWeights.Normal;
                contents[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
            }

            await LoadBettingSubTabAsync(index);
        }
        catch (Exception ex) { LogAction("BettingSubTabError", ex.Message); }
    }

    private async Task LoadBettingTabAsync()
    {
        await RefreshBalanceAsync();
        await LoadBettingSubTabAsync(_bettingActiveSubTab);
    }

    private async Task LoadBettingSubTabAsync(int index)
    {
        if (!RequireLogin(BetRacesPanel, BetMinePanel, BetWalletPanel, BetRankingPanel)) return;
        try
        {
            switch (index)
            {
                case 0: await LoadBettingRacesAsync(); break;
                case 1: await LoadBettingMineAsync(); break;
                case 2: await LoadBettingWalletAsync(); break;
                case 3: await LoadBettingRankingAsync(); break;
            }
        }
        catch (Exception ex)
        {
            LogAction("BettingLoadError", ex.Message);
        }
    }

    private async Task RefreshBalanceAsync()
    {
        if (!_apiClient.IsLoggedIn) { BetBalanceLabel.Text = L.Get("ui.bet.balance_none"); return; }
        var body = await _apiClient.GetJsonAsync("/api/betting/wallet");
        BetBalanceLabel.Text = body is { } root
            ? L.Get("ui.bet.balance", Dec(root, "balance").ToString("N2"))
            : L.Get("ui.bet.balance_none");
    }

    /// <summary>
    /// How long a season book stays listed without its owner's app pricing it again. The app prices it at every start and
    /// after every round, so a book that has not moved for two weeks belongs to a season nobody drives any more; a bet on
    /// it would stay open for good. It comes back as soon as the owner's app prices it again.
    /// </summary>
    private static readonly TimeSpan BetBookStale = TimeSpan.FromDays(14);

    /// <summary>A season book worth a bet: a field, rounds still to drive, and an owner whose app still prices it.</summary>
    private static bool BettableChampionship(JsonElement c, DateTime nowUtc)
    {
        var total = Int(c, "rounds_total");
        if (Int(c, "id") <= 0 || Int(c, "entrants") <= 0 || total <= 0 || Int(c, "rounds_done") >= total) return false;
        return DateTime.TryParse(Str(c, "priced_at", Str(c, "opened_at")), CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var priced)
               && nowUtc - priced < BetBookStale;
    }

    /// <summary>
    /// Alles waar op ingezet kan worden, in twee groepen: eerst de
    /// kampioenschappen, dan de losse races. Ze delen een lijst en een
    /// quoteringspaneel, want voor wie inzet is het dezelfde handeling - alleen
    /// de vraag verschilt: wie wint de titel, of wie wint vanmiddag.
    ///
    /// The server lists every open book of every player. Only the ones worth a bet are shown: a season that is over, one
    /// nobody drives any more, or a race of a round that is already driven is left out (24 October 2026: the list was
    /// full of those, and showed 0 rounds and 0 drivers for all of them, see LeaderboardText in MainWindow.LeaderboardModes.cs).
    /// </summary>
    private async Task LoadBettingRacesAsync()
    {
        var rows = new List<UIElement>();
        var now = DateTime.UtcNow;

        var champBody = await _apiClient.GetJsonAsync("/api/betting/championships?status=open");
        var champs = champBody is { } cb && cb.TryGetProperty("championships", out var cs)
                     && cs.ValueKind == JsonValueKind.Array
            ? cs.EnumerateArray().Where(c => BettableChampionship(c, now)).ToList()
            : new List<JsonElement>();

        // A race book goes with its season (external_ref "<season>-r<round>"): the app opens one for the round that is
        // next, so that is the one round of a listed season still to bet on.
        var nextRound = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in champs) nextRound.TryAdd(Str(c, "external_ref"), Int(c, "rounds_done") + 1);

        if (champs.Count > 0)
        {
            rows.Add(Line(L.Get("ui.bet.championships_header"), Yellow, 10, bold: true));
            foreach (var c in champs)
            {
                var id = Int(c, "id");
                var total = Int(c, "rounds_total");
                var done = Int(c, "rounds_done");
                var progress = total > 0 ? L.Get("ui.bet.progress_done_of", done, total) : L.Get("ui.bet.rounds_driven", done);
                rows.Add(SubjectButton(
                    $"\U0001F3C6  {Str(c, "name", L.Get("ui.bet.championship"))}\n"
                    + L.Get("ui.bet.champ_line", Str(c, "owner"), progress, Int(c, "entrants"), Int(c, "bets")),
                    id, selected: id == _betSelectedChampionshipId, BetChampionship_Click));
            }
        }

        var body = await _apiClient.GetJsonAsync("/api/betting/races?status=open");
        var races = body is { } root && root.TryGetProperty("races", out var rs)
                    && rs.ValueKind == JsonValueKind.Array
            ? rs.EnumerateArray().Where(r => Int(r, "id") > 0 && Int(r, "entrants") > 0
                                             && SeasonOfRace(Str(r, "external_ref")) is { } season
                                             && nextRound.TryGetValue(season, out var next)
                                             && Int(r, "round_number") == next).ToList()
            : new List<JsonElement>();

        if (races.Count > 0)
        {
            if (rows.Count > 0) rows.Add(new TextBlock { Height = 8 });
            rows.Add(Line(L.Get("ui.bet.single_races_header"), Teal, 10, bold: true));
            foreach (var r in races)
            {
                var id = Int(r, "id");
                rows.Add(SubjectButton(
                    $"R{Int(r, "round_number")}  {RaceTrackName(r)}\n"
                    + L.Get("ui.bet.race_line", Str(r, "owner"), Int(r, "entrants"), Int(r, "bets")),
                    id, selected: id == _betSelectedRaceId, BetRace_Click));
            }
        }

        if (rows.Count == 0)
            Message(BetRacesPanel,
                L.Get("ui.bet.nothing_open"));
        else
            Fill(BetRacesPanel, rows);
    }

    /// <summary>The season of a race book's external_ref ("&lt;season&gt;-r&lt;round&gt;", see RaceRef); null for another shape.</summary>
    private static string? SeasonOfRace(string reference)
    {
        var at = reference.LastIndexOf("-r", StringComparison.Ordinal);
        return at > 0 ? reference[..at] : null;
    }

    private Button SubjectButton(string content, int id, bool selected, RoutedEventHandler onClick)
    {
        var button = new Button
        {
            Content = content,
            Tag = id,
            Background = selected
                ? new SolidColorBrush(Color.FromArgb(0x30, 0xE6, 0x39, 0x46))
                : Brushes.Transparent,
            Foreground = Normal,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 11,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        button.Click += onClick;
        return button;
    }

    private async void BetRace_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not Button { Tag: int raceId }) return;
            _betSelectedRaceId = raceId;
            _betSelectedChampionshipId = null;
            await LoadBettingRacesAsync();
            await LoadBettingOddsAsync(raceId);
        }
        catch (Exception ex) { LogAction("BetRaceError", ex.Message); }
    }

    private async void BetChampionship_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not Button { Tag: int championshipId }) return;
            _betSelectedChampionshipId = championshipId;
            _betSelectedRaceId = null;
            await LoadBettingRacesAsync();
            await LoadChampionshipOddsAsync(championshipId);
        }
        catch (Exception ex) { LogAction("BetChampionshipError", ex.Message); }
    }

    private TextBox? _stakeBox;

    /// <summary>Inzetvak; hoort bij het paneel, niet bij een race of titel.</summary>
    private StackPanel StakeRow()
    {
        var stakeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8),
        };
        stakeRow.Children.Add(new TextBlock
        {
            Text = L.Get("ui.bet.stake_label"), Foreground = Muted, FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0),
        });
        _stakeBox = new TextBox
        {
            Text = "10", Width = 70, FontSize = 11, Padding = new Thickness(4, 2, 4, 2),
        };
        stakeRow.Children.Add(_stakeBox);
        stakeRow.Children.Add(new TextBlock
        {
            Text = L.Get("ui.bet.stake_hint"), Foreground = Muted,
            FontSize = 10, VerticalAlignment = VerticalAlignment.Center,
        });
        return stakeRow;
    }

    private Button OddsButton(BetTarget target, decimal odds)
    {
        var b = new Button
        {
            Content = odds > 0 ? odds.ToString("0.00", CultureInfo.InvariantCulture) : "—",
            Tag = target,
            Width = 62,
            Margin = new Thickness(2, 0, 2, 0),
            Background = new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)),
            Foreground = Teal,
            BorderThickness = new Thickness(0),
            FontSize = 11,
            Padding = new Thickness(2),
            Cursor = System.Windows.Input.Cursors.Hand,
            IsEnabled = odds > 0,
        };
        b.Click += PlaceBet_Click;
        return b;
    }

    /// <summary>
    /// De titelmarkt. Dezelfde drie markten als een race, maar over een heel
    /// seizoen: de titel, een plek bij de eerste drie en bij de eerste tien in
    /// de eindstand. De koers verschuift na elke ronde; wat al ingezet is
    /// blijft staan op de koers van toen.
    /// </summary>
    private async Task LoadChampionshipOddsAsync(int championshipId)
    {
        var body = await _apiClient.GetJsonAsync($"/api/betting/championships/{championshipId}");
        if (body is not { } root || !root.TryGetProperty("standings", out var standings)
            || standings.ValueKind != JsonValueKind.Array)
        {
            Message(BetOddsPanel, L.Get("ui.bet.odds_failed_title"));
            return;
        }

        var book = root.TryGetProperty("championship", out var bk) ? bk : default;
        var total = Int(book, "rounds_total");
        var done = Int(book, "rounds_done");
        BetOddsTitle.Text = total > 0
            ? L.Get("ui.bet.odds_title", Str(book, "name", L.Get("ui.bet.championship")), done, total)
            : Str(book, "name", L.Get("ui.bet.championship"));

        var rows = new List<UIElement> { StakeRow() };
        // In the app's language (they were Dutch for everyone)
        rows.Add(Line($"{L.Get("ui.bet.col_driver"),-22}{L.Get("ui.bet.col_pts"),6}{L.Get("ui.bet.col_title"),8}{"Top-3",9}{"Top-10",9}",
                      Muted, 10, bold: true));

        foreach (var d in standings.EnumerateArray())
        {
            var driverRef = Str(d, "driver_ref");
            var isPlayer = Str(d, "is_player") is "ja" or "1";

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1),
            };
            row.Children.Add(new TextBlock
            {
                Text = Str(d, "name"), Width = 140, FontSize = 11,
                Foreground = isPlayer ? Yellow : Normal,
                FontWeight = isPlayer ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
            });
            row.Children.Add(new TextBlock
            {
                Text = Int(d, "points_scored").ToString(CultureInfo.InvariantCulture),
                Width = 34, FontSize = 11, Foreground = Muted,
                TextAlignment = TextAlignment.Right, Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });

            foreach (var (market, prop) in new[]
                     { ("win", "win_odds"), ("podium", "podium_odds"), ("points", "points_odds") })
            {
                row.Children.Add(OddsButton(
                    new BetTarget(championshipId, true, driverRef, market), Dec(d, prop)));
            }
            rows.Add(row);
        }

        Fill(BetOddsPanel, rows);
    }

    private async Task LoadBettingOddsAsync(int raceId)
    {
        var body = await _apiClient.GetJsonAsync($"/api/betting/races/{raceId}");
        if (body is not { } root || !root.TryGetProperty("entrants", out var entrants)
            || entrants.ValueKind != JsonValueKind.Array)
        {
            Message(BetOddsPanel, L.Get("ui.bet.odds_failed"));
            return;
        }

        var race = root.TryGetProperty("race", out var rc) ? rc : default;
        BetOddsTitle.Text = $"{L.Get("ui.bet.round_title", Int(race, "round_number"))} — {RaceTrackName(race)}";

        var rows = new List<UIElement> { StakeRow() };
        rows.Add(Line($"{L.Get("ui.bet.col_driver"),-24}{L.Get("ui.bet.col_win"),8}{L.Get("ui.bet.col_podium"),9}{L.Get("ui.bet.col_points"),9}", Muted, 10, bold: true));

        foreach (var d in entrants.EnumerateArray())
        {
            var name = Str(d, "name");
            var driverRef = Str(d, "driver_ref");
            var isPlayer = Str(d, "is_player") is "ja" or "1";

            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 1, 0, 1) };
            row.Children.Add(new TextBlock
            {
                Text = name, Width = 170, FontSize = 11,
                Foreground = isPlayer ? Yellow : Normal,
                FontWeight = isPlayer ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
            });

            foreach (var (market, prop) in new[] { ("win", "win_odds"), ("podium", "podium_odds"), ("points", "points_odds") })
            {
                row.Children.Add(OddsButton(
                    new BetTarget(raceId, false, driverRef, market), Dec(d, prop)));
            }
            rows.Add(row);
        }

        Fill(BetOddsPanel, rows);
    }

    private async void PlaceBet_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not Button { Tag: BetTarget target }) return;

            var raw = _stakeBox?.Text?.Replace(',', '.') ?? "";
            if (!decimal.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture, out var stake) || stake <= 0)
            {
                MessageBox.Show(L.Get("ui.bet.invalid_stake"), L.Get("ui.bet.stake_title"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var amount = stake.ToString("0.00", CultureInfo.InvariantCulture);
            // Precies een van de twee, anders weigert de server het.
            object payload = target.IsChampionship
                ? new { championship_id = target.Id, driver_ref = target.DriverRef, market = target.Market, stake = amount }
                : new { race_id = target.Id, driver_ref = target.DriverRef, market = target.Market, stake = amount };

            var (ok, body) = await _apiClient.PostJsonAsync("/api/betting/bets", payload);

            if (!ok)
            {
                var msg = body is { } b ? Str(b, "error", L.Get("ui.bet.not_placed")) : L.Get("ui.bet.not_placed");
                MessageBox.Show(msg, L.Get("ui.bet.stake_title"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var payout = body is { } ok2 ? Str(ok2, "potential_payout") : "";
            LogAction("BetPlaced",
                $"{(target.IsChampionship ? "titel" : "race")} {target.Id} {target.Market} {target.DriverRef} {stake}");
            await RefreshBalanceAsync();
            await LoadBettingRacesAsync();
            MessageBox.Show(L.Get("ui.bet.placed", payout),
                L.Get("ui.bet.stake_title"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            LogAction("PlaceBetError", ex.Message);
        }
    }

    private async Task LoadBettingMineAsync()
    {
        var body = await _apiClient.GetJsonAsync("/api/betting/bets");
        if (body is not { } root || !root.TryGetProperty("bets", out var bets)
            || bets.ValueKind != JsonValueKind.Array)
        {
            Message(BetMinePanel, L.Get("ui.bet.bets_failed"));
            return;
        }

        var rows = new List<UIElement>
        {
            Line($"{L.Get("ui.bet.col_driver"),-18}{L.Get("ui.bet.col_on"),-20}{L.Get("ui.bet.col_market"),-11}{L.Get("ui.bet.col_stake"),8}{L.Get("ui.bet.col_odds"),8}{L.Get("ui.bet.col_status"),8}{L.Get("ui.bet.col_payout"),9}",
                 Muted, 10, bold: true),
        };

        foreach (var b in bets.EnumerateArray())
        {
            var status = Str(b, "status");
            var brush = status switch
            {
                "won" => Teal,
                "lost" => Muted,
                "void" => Yellow,
                _ => Normal,
            };

            var onTitle = Str(b, "subject") == "championship";
            var what = onTitle
                ? Str(b, "championship_name", L.Get("ui.bet.championship"))
                : $"R{Int(b, "round_number")} {Str(b, "track", "race")}";
            // Dezelfde drie markten betekenen iets anders over een seizoen.
            var market = (onTitle, Str(b, "market")) switch
            {
                (true, "win") => L.Get("ui.bet.market_title"),
                (true, "podium") => L.Get("ui.bet.market_title_top3"),
                (true, "points") => L.Get("ui.bet.market_title_top10"),
                (false, "win") => L.Get("ui.bet.market_win"),
                (false, "podium") => L.Get("ui.bet.market_podium"),
                (false, "points") => L.Get("ui.bet.market_points"),
                var (_, m) => m,
            };

            rows.Add(Line(
                $"{Trim(Str(b, "driver"), 17),-18}{Trim(what, 19),-20}{market,-11}"
                + $"{Dec(b, "stake"),8:N2}{Dec(b, "odds"),8:N2}{status,8}{Dec(b, "payout"),9:N2}",
                brush));
        }

        if (rows.Count == 1) Message(BetMinePanel, L.Get("ui.bet.no_bets"));
        else Fill(BetMinePanel, rows);
    }

    private async Task LoadBettingWalletAsync()
    {
        var body = await _apiClient.GetJsonAsync("/api/betting/wallet");
        if (body is not { } root)
        {
            Message(BetWalletPanel, L.Get("ui.bet.wallet_failed"));
            return;
        }

        var rows = new List<UIElement>
        {
            Line(L.Get("ui.bet.balance", Dec(root, "balance").ToString("N2")), Teal, 13, bold: true),
        };

        if (root.TryGetProperty("summary", out var s))
        {
            rows.Add(Line(L.Get("ui.bet.summary_line", Int(s, "bets"), Int(s, "won"), Int(s, "open")), Muted));
            var net = Dec(s, "net");
            rows.Add(Line(L.Get("ui.bet.money_line", Dec(s, "staked").ToString("N2"), Dec(s, "returned").ToString("N2"), net.ToString("N2")),
                          net >= 0 ? Teal : Red));
        }

        rows.Add(Line(" ", Muted));
        rows.Add(Line(L.Get("ui.bet.ledger_header"), Yellow, 12, bold: true));

        if (root.TryGetProperty("ledger", out var ledger) && ledger.ValueKind == JsonValueKind.Array)
        {
            foreach (var l in ledger.EnumerateArray())
            {
                var amount = Dec(l, "amount");
                rows.Add(Line(
                    $"{Str(l, "created_at").Replace('T', ' '),-20}{Str(l, "kind"),-10}{amount,10:N2}{Dec(l, "balance_after"),12:N2}",
                    amount >= 0 ? Teal : Muted, 10));
            }
        }

        Fill(BetWalletPanel, rows);
    }

    private async Task LoadBettingRankingAsync()
    {
        var body = await _apiClient.GetJsonAsync("/api/betting/leaderboard");
        if (body is not { } root || !root.TryGetProperty("leaderboard", out var lb)
            || lb.ValueKind != JsonValueKind.Array)
        {
            Message(BetRankingPanel, L.Get("ui.bet.ranking_failed"));
            return;
        }

        var rows = new List<UIElement>
        {
            Line($"{"#",-4}{L.Get("ui.bet.col_player"),-20}{L.Get("ui.bet.col_balance"),10}{L.Get("ui.bet.col_net"),10}{L.Get("ui.bet.col_bets"),10}{L.Get("ui.bet.col_won"),10}", Muted, 10, bold: true),
        };

        var rank = 1;
        foreach (var r in lb.EnumerateArray())
        {
            var net = Dec(r, "net");
            rows.Add(Line(
                $"{rank,-4}{Str(r, "username"),-20}{Dec(r, "balance"),10:N2}{net,10:N2}{Int(r, "bets"),10}{Int(r, "won"),10}",
                net > 0 ? Teal : net < 0 ? Muted : Normal));
            rank++;
        }

        if (rows.Count == 1) Message(BetRankingPanel, L.Get("ui.bet.nobody_bet"));
        else Fill(BetRankingPanel, rows);
    }
}
