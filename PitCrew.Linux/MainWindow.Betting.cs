using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Action? _bettingOpen, _bettingVisibilityChanged;
    private Func<string, Task<JsonElement?>>? _bettingGetFixture;
    private Func<string, object, Task<(bool Ok, JsonElement? Body)>>? _bettingPostFixture;
    private Func<Task<bool>>? _bettingConfirmFixture;
    private const string BetPendingSetting = "ui_betting_pending_review";
    private sealed record LinuxBetTarget(int Id, bool Championship, string Driver, string Name, string Market, decimal Odds);
    private enum LinuxBetResult { NotSent, Confirmed, Unknown }
    private sealed record LinuxBetSubmit(LinuxBetResult Result, string Payout = "");
    // A review is valid only when its list request began after every outstanding POST finished.
    private sealed class BetReviewGate
    {
        private int _outstanding;
        private long _epoch;
        public void Begin() { _outstanding++; _epoch++; }
        public void End() { _outstanding--; _epoch++; }
        public long Snapshot => _epoch;
        public bool CanAcknowledge(long snapshot) => _outstanding == 0 && snapshot == _epoch;
    }
    private static string BetText(JsonElement item, string key, string fallback = "") => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var v)
        ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : v.ValueKind == JsonValueKind.Number ? v.ToString() : fallback : fallback;
    private static int BetInt(JsonElement item, string key) => int.TryParse(BetText(item, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
    private static decimal BetDecimal(JsonElement item, string key) => decimal.TryParse(BetText(item, key), NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : 0;
    private static JsonElement[] BetArray(JsonElement? item, string key) => item is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToArray() : [];
    private static bool BetStake(string? raw, out decimal amount)
    {
        raw = raw?.Trim().Replace(',', '.');
        return decimal.TryParse(raw, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount)
            && amount >= .01m && amount <= 100_000m && decimal.Round(amount, 2) == amount;
    }
    private static bool BetOpenChampionship(JsonElement c, DateTime now)
    {
        var total = BetInt(c, "rounds_total");
        return BetInt(c, "id") > 0 && BetInt(c, "entrants") > 0 && total > 0 && BetInt(c, "rounds_done") < total
            && DateTime.TryParse(BetText(c, "priced_at", BetText(c, "opened_at")), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var priced) && now - priced < TimeSpan.FromDays(14);
    }
    private static string? BetRaceSeason(string reference)
    { var index = reference.LastIndexOf("-r", StringComparison.Ordinal); return index > 0 ? reference[..index] : null; }
    private static object BetPayload(LinuxBetTarget target, decimal amount)
    {
        var stake = amount.ToString("0.00", CultureInfo.InvariantCulture);
        return target.Championship ? new { championship_id = target.Id, driver_ref = target.Driver, market = target.Market, stake }
            : new { race_id = target.Id, driver_ref = target.Driver, market = target.Market, stake };
    }
    private static async Task<LinuxBetSubmit> SendBetOnce(LinuxBetTarget target, decimal amount, Func<bool> current,
        Func<bool> markPending, Func<object, Task<(bool Ok, JsonElement? Body)>> post, Func<bool> clearPending)
    {
        if (!current() || !markPending()) return new(LinuxBetResult.NotSent);
        if (!current()) { clearPending(); return new(LinuxBetResult.NotSent); }
        (bool Ok, JsonElement? Body) result;
        try { result = await post(BetPayload(target, amount)); }
        catch (Exception) { return new(LinuxBetResult.Unknown); }
        if (!current()) return new(LinuxBetResult.Unknown);
        if (!result.Ok || result.Body is not { ValueKind: JsonValueKind.Object } body || BetInt(body, "bet_id") <= 0
            || !body.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True) return new(LinuxBetResult.Unknown);
        return clearPending() ? new(LinuxBetResult.Confirmed, BetText(body, "potential_payout", "—")) : new(LinuxBetResult.Unknown);
    }
    private Control BettingPage()
    {
        var source = new Views.WindowsSourceLayout(action => _translations.Add(action));
        source.Clicks["BettingSubTab_Click"] = () => { };
        var page = source.Build("DashContent7"); page.IsVisible = true;
        var refunds = BettingRefundPanel();
        T Get<T>(string name) where T : Control => (T)source.Named[name];
        var tabs = new[] { "BetSubTabRaces", "BetSubTabMine", "BetSubTabWallet", "BetSubTabRanking" }.Select(Get<Button>).ToArray();
        var contents = new[] { "BetContentRaces", "BetContentMine", "BetContentWallet", "BetContentRanking" }.Select(Get<Control>).ToArray();
        var racesPanel = Get<StackPanel>("BetRacesPanel"); var oddsPanel = Get<StackPanel>("BetOddsPanel");
        var minePanel = Get<StackPanel>("BetMinePanel"); var walletPanel = Get<StackPanel>("BetWalletPanel"); var rankPanel = Get<StackPanel>("BetRankingPanel");
        var oddsTitle = Get<TextBlock>("BetOddsTitle"); var balance = Get<TextBlock>("BetBalanceLabel");
        var allPanels = new[] { racesPanel, minePanel, walletPanel, rankPanel };
        int active = 0; long generation = 0, selectionGeneration = 0, balanceGeneration = 0;
        int selectedId = 0; bool selectedChampionship = false, visible = false, placing = false, pendingReview = false;
        bool reviewed = false; var reviewGate = new BetReviewGate(); Window? confirmWindow = null; TextBox? stakeBox = null;
        bool Valid(CancellationToken token, long request) => Current(token) && token == _profile && visible && request == generation;
        bool Authenticated() => !_host.OfflineMode && _host.Api.IsLoggedIn || _host.OfflineMode && _bettingGetFixture != null;
        bool SavePending(CancellationToken token, bool value) => _host.UseProfile(token, h => h.Store.SaveCoachSetting(BetPendingSetting, value ? "1" : "0"));
        async Task<JsonElement?> Fetch(CancellationToken token, string path)
        {
            if (_host.OfflineMode && _bettingGetFixture != null) return await _bettingGetFixture(path);
            Task<JsonElement?>? pending = null;
            return _host.UseProfile(token, h => pending = h.Api.GetJsonAsync(path)) ? await pending! : null;
        }
        async Task<(bool Ok, JsonElement? Body)> Post(CancellationToken token, object payload)
        {
            if (_host.OfflineMode && _bettingPostFixture != null) return await _bettingPostFixture("/api/betting/bets", payload);
            Task<(bool Ok, JsonElement? Body)>? pending = null;
            return _host.UseProfile(token, h => pending = h.Api.PostJsonAsync("/api/betting/bets", payload)) ? await pending! : (false, null);
        }
        TextBlock Line(string text, string color = "#c0ffffff", double size = 11, bool bold = false) => new()
        { Text = text, Foreground = Brush.Parse(color), FontSize = size, FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2) };
        void Message(StackPanel panel, string text) { panel.Children.Clear(); panel.Children.Add(Line(text, "#80ffffff")); }
        void SetTab(int index)
        {
            active = index;
            for (var i = 0; i < tabs.Length; i++)
            {
                tabs[i].Background = i == index ? Brush.Parse("#30e63946") : Brushes.Transparent;
                tabs[i].Foreground = i == index ? Brushes.White : Brush.Parse("#80ffffff");
                tabs[i].FontWeight = i == index ? FontWeight.SemiBold : FontWeight.Normal; contents[i].IsVisible = i == index;
            }
        }
        async Task Balance(CancellationToken token)
        {
            var serial = ++balanceGeneration;
            if (!Authenticated()) { balance.Text = L.Get("ui.bet.balance_none"); return; }
            var data = await Fetch(token, "/api/betting/wallet");
            if (Current(token) && token == _profile && serial == balanceGeneration)
                balance.Text = data is { ValueKind: JsonValueKind.Object } root ? L.Get("ui.bet.balance", BetDecimal(root, "balance").ToString("N2", L.Culture)) : L.Get("ui.bet.balance_none");
        }
        async Task ShowOdds(CancellationToken token, long request, int id, bool championship)
        {
            var serial = ++selectionGeneration;
            var data = await Fetch(token, "/api/betting/" + (championship ? "championships/" : "races/") + id);
            if (!Valid(token, request) || serial != selectionGeneration || selectedId != id || selectedChampionship != championship) return;
            var rows = BetArray(data, championship ? "standings" : "entrants");
            if (data is not { ValueKind: JsonValueKind.Object } root || rows.Length == 0)
            { Message(oddsPanel, L.Get(championship ? "ui.bet.odds_failed_title" : "ui.bet.odds_failed")); return; }
            var bookKey = championship ? "championship" : "race";
            var book = root.TryGetProperty(bookKey, out var b) && b.ValueKind == JsonValueKind.Object ? b : default;
            oddsTitle.Text = championship ? L.Get("ui.bet.odds_title", BetText(book, "name", L.Get("ui.bet.championship")), BetInt(book, "rounds_done"), BetInt(book, "rounds_total"))
                : L.Get("ui.bet.round_title", BetInt(book, "round_number")) + " — " + BetText(book, "track", BetText(book, "season_name"));
            oddsPanel.Children.Clear();
            var stake = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            stake.Children.Add(Line(L.Get("ui.bet.stake_label"))); stakeBox = new TextBox { Name = "betting_stake", Text = "10", Width = 80, Margin = new Thickness(6, 0) };
            stake.Children.Add(stakeBox); stake.Children.Add(Line(L.Get("ui.bet.stake_hint"), "#80ffffff", 10)); oddsPanel.Children.Add(stake);
            if (pendingReview) oddsPanel.Children.Add(Line(L.Get("ui.bet.result_unknown"), "#ffd166"));
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,70,70,70") };
            var headers = championship ? new[] { L.Get("ui.bet.col_driver"), L.Get("ui.bet.col_title"), "Top-3", "Top-10" }
                : new[] { L.Get("ui.bet.col_driver"), L.Get("ui.bet.col_win"), L.Get("ui.bet.col_podium"), L.Get("ui.bet.col_points") };
            for (var i = 0; i < headers.Length; i++) { var text = Line(headers[i], "#80ffffff", 10, true); Grid.SetColumn(text, i); header.Children.Add(text); }
            oddsPanel.Children.Add(header);
            int rowIndex = 0;
            foreach (var row in rows)
            {
                rowIndex++;
                var driver = BetText(row, "driver_ref"); if (driver.Length == 0) continue;
                var name = BetText(row, "name"); var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,70,70,70") };
                grid.Children.Add(Line(name));
                var markets = new[] { ("win", "win_odds"), ("podium", "podium_odds"), ("points", "points_odds") };
                for (var i = 0; i < markets.Length; i++)
                {
                    var (market, property) = markets[i]; var price = BetDecimal(row, property);
                    var target = new LinuxBetTarget(id, championship, driver, name, market, price);
                    var button = new Button { Name = "bet_odds_" + id + "_" + rowIndex + "_" + market, Content = price > 0 ? price.ToString("0.00", L.Culture) : "—",
                        IsEnabled = price > 0 && !pendingReview && !placing, FontSize = 11, Foreground = Brush.Parse("#4ecdc4"),
                        Background = Brush.Parse("#18ffffff"), BorderThickness = new Thickness(0), Margin = new Thickness(2, 0), Padding = new Thickness(3) };
                    button.Click += (_, _) => _ = Guarded(t => Place(t, request, serial, target)); Grid.SetColumn(button, i + 1); grid.Children.Add(button);
                }
                oddsPanel.Children.Add(grid);
            }
        }
        async Task Races(CancellationToken token, long request)
        {
            var championshipTask = Fetch(token, "/api/betting/championships?status=open");
            var racesTask = Fetch(token, "/api/betting/races?status=open");
            await Task.WhenAll(championshipTask, racesTask);
            if (!Valid(token, request) || active != 0) return;
            var championshipData = await championshipTask; var raceData = await racesTask;
            if (championshipData is not { ValueKind: JsonValueKind.Object } championshipRoot
                || !championshipRoot.TryGetProperty("championships", out var championshipList) || championshipList.ValueKind != JsonValueKind.Array
                || raceData is not { ValueKind: JsonValueKind.Object } raceRoot
                || !raceRoot.TryGetProperty("races", out var raceList) || raceList.ValueKind != JsonValueKind.Array)
            { Message(racesPanel, L.Get("ui.bet.load_failed", L.Get("ui.bet.no_answer"))); return; }
            var championships = BetArray(championshipData, "championships").Where(c => BetOpenChampionship(c, DateTime.UtcNow)).ToArray();
            var rounds = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var c in championships) rounds.TryAdd(BetText(c, "external_ref"), BetInt(c, "rounds_done") + 1);
            var races = BetArray(raceData, "races").Where(r => BetInt(r, "id") > 0 && BetInt(r, "entrants") > 0
                && BetRaceSeason(BetText(r, "external_ref")) is { } season && rounds.TryGetValue(season, out var round) && BetInt(r, "round_number") == round).ToArray();
            racesPanel.Children.Clear();
            void AddSubject(JsonElement item, bool championship)
            {
                var id = BetInt(item, "id"); var label = championship ? BetText(item, "name", L.Get("ui.bet.championship"))
                    : "R" + BetInt(item, "round_number") + " " + BetText(item, "track", BetText(item, "season_name"));
                var details = championship ? L.Get("ui.bet.champ_line", BetText(item, "owner"), L.Get("ui.bet.progress_done_of", BetInt(item, "rounds_done"), BetInt(item, "rounds_total")), BetInt(item, "entrants"), BetInt(item, "bets"))
                    : L.Get("ui.bet.race_line", BetText(item, "owner"), BetInt(item, "entrants"), BetInt(item, "bets"));
                var button = new Button { Name = (championship ? "bet_champ_" : "bet_race_") + id,
                    Content = new TextBlock { Text = label + "\n" + details, TextWrapping = TextWrapping.Wrap }, HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 5), BorderThickness = new Thickness(0),
                    Background = selectedId == id && selectedChampionship == championship ? Brush.Parse("#30e63946") : Brushes.Transparent };
                button.Click += (_, _) =>
                {
                    selectedId = id; selectedChampionship = championship; oddsPanel.Children.Clear();
                    foreach (var subject in racesPanel.Children.OfType<Button>()) subject.Background = ReferenceEquals(subject, button) ? Brush.Parse("#30e63946") : Brushes.Transparent;
                    _ = Guarded(t => ShowOdds(t, generation, id, championship));
                }; racesPanel.Children.Add(button);
            }
            if (championships.Length > 0) { racesPanel.Children.Add(Line(L.Get("ui.bet.championships_header"), "#ffd166", 10, true)); foreach (var item in championships) AddSubject(item, true); }
            if (races.Length > 0) { racesPanel.Children.Add(Line(L.Get("ui.bet.single_races_header"), "#4ecdc4", 10, true)); foreach (var item in races) AddSubject(item, false); }
            if (championships.Length == 0 && races.Length == 0) Message(racesPanel, L.Get("ui.bet.nothing_open"));
        }
        async Task Mine(CancellationToken token, long request)
        {
            var reviewSnapshot = reviewGate.Snapshot;
            var response = await Fetch(token, "/api/betting/bets");
            if (!Valid(token, request) || active != 1) return;
            if (response is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("bets", out var data) || data.ValueKind != JsonValueKind.Array)
            { reviewed = false; Message(minePanel, L.Get("ui.bet.bets_failed")); return; }
            reviewed = true; minePanel.Children.Clear();
            if (pendingReview)
            {
                minePanel.Children.Add(Line(L.Get("ui.bet.result_unknown"), "#ffd166"));
                var acknowledge = new Button { Name = "betting_review_acknowledge", Content = L.Get("ui.linux.continue"), HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = reviewGate.CanAcknowledge(reviewSnapshot) };
                acknowledge.Click += (_, _) =>
                {
                    if (!visible || active != 1 || request != generation || !reviewed || !pendingReview || !Current(_profile) || !reviewGate.CanAcknowledge(reviewSnapshot)) return;
                    if (!SavePending(_profile, false)) return;
                    pendingReview = false; reviewed = false; acknowledge.IsVisible = false;
                };
                minePanel.Children.Add(acknowledge);
            }
            var rows = BetArray(root, "bets");
            if (rows.Length == 0) minePanel.Children.Add(Line(L.Get("ui.bet.no_bets"), "#80ffffff"));
            foreach (var bet in rows)
            {
                var onTitle = BetText(bet, "subject") == "championship"; var target = onTitle ? BetText(bet, "championship_name") : "R" + BetInt(bet, "round_number") + " " + BetText(bet, "track");
                var market = (onTitle, BetText(bet, "market")) switch
                { (true, "win") => "ui.bet.market_title", (true, "podium") => "ui.bet.market_title_top3", (true, "points") => "ui.bet.market_title_top10",
                  (false, "win") => "ui.bet.market_win", (false, "podium") => "ui.bet.market_podium", _ => "ui.bet.market_points" };
                minePanel.Children.Add(Line($"{BetText(bet, "driver")} · {target} · {L.Get(market)} · {BetDecimal(bet, "stake").ToString("N2", L.Culture)} · {BetDecimal(bet, "odds").ToString("N2", L.Culture)} · {BetText(bet, "status")} · {BetDecimal(bet, "payout").ToString("N2", L.Culture)}"));
            }
        }
        async Task Wallet(CancellationToken token, long request)
        {
            var data = await Fetch(token, "/api/betting/wallet");
            if (!Valid(token, request) || active != 2) return;
            if (data is not { ValueKind: JsonValueKind.Object } root) { Message(walletPanel, L.Get("ui.bet.wallet_failed")); return; }
            walletPanel.Children.Clear(); walletPanel.Children.Add(Line(L.Get("ui.bet.balance", BetDecimal(root, "balance").ToString("N2", L.Culture)), "#4ecdc4", 13, true));
            if (root.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Object)
            {
                walletPanel.Children.Add(Line(L.Get("ui.bet.summary_line", BetInt(summary, "bets"), BetInt(summary, "won"), BetInt(summary, "open"))));
                walletPanel.Children.Add(Line(L.Get("ui.bet.money_line", BetDecimal(summary, "staked").ToString("N2", L.Culture), BetDecimal(summary, "returned").ToString("N2", L.Culture), BetDecimal(summary, "net").ToString("N2", L.Culture))));
            }
            walletPanel.Children.Add(Line(L.Get("ui.bet.ledger_header"), "#ffd166", 12, true));
            foreach (var row in BetArray(root, "ledger")) walletPanel.Children.Add(Line($"{BetText(row, "created_at")} · {BetText(row, "kind")} · {BetDecimal(row, "amount").ToString("N2", L.Culture)} · {BetDecimal(row, "balance_after").ToString("N2", L.Culture)}"));
        }
        async Task Ranking(CancellationToken token, long request)
        {
            var data = await Fetch(token, "/api/betting/leaderboard");
            if (!Valid(token, request) || active != 3) return;
            if (data is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("leaderboard", out var rows) || rows.ValueKind != JsonValueKind.Array)
            { Message(rankPanel, L.Get("ui.bet.ranking_failed")); return; }
            rankPanel.Children.Clear(); var rank = 0;
            foreach (var row in BetArray(root, "leaderboard"))
            { rank++; rankPanel.Children.Add(Line($"#{rank} · {BetText(row, "username")} · {BetDecimal(row, "balance").ToString("N2", L.Culture)} · {BetDecimal(row, "net").ToString("N2", L.Culture)} · {BetInt(row, "bets")} · {BetInt(row, "won")}")); }
            if (rank == 0) rankPanel.Children.Add(Line(L.Get("ui.bet.nobody_bet"), "#80ffffff"));
        }
        async Task Load(CancellationToken token)
        {
            var request = ++generation; selectionGeneration++; reviewed = false;
            if (!Authenticated())
            {
                foreach (var panel in allPanels) Message(panel, L.Get("ui.bet.login_needed"));
                balance.Text = L.Get("ui.bet.balance_none"); return;
            }
            _ = Balance(token);
            switch (active) { case 0: await Races(token, request); break; case 1: await Mine(token, request); break; case 2: await Wallet(token, request); break; default: await Ranking(token, request); break; }
        }
        async Task<bool> Confirm(LinuxBetTarget target, decimal amount)
        {
            if (_host.OfflineMode && _bettingConfirmFixture != null) return await _bettingConfirmFixture();
            var dialog = new Window { Title = L.Get("ui.bet.stake_title"), Width = 480, SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Navy };
            confirmWindow = dialog;
            var marketKey = (target.Championship, target.Market) switch
            { (true, "win") => "ui.bet.market_title", (true, "podium") => "ui.bet.market_title_top3", (true, "points") => "ui.bet.market_title_top10",
              (false, "win") => "ui.bet.market_win", (false, "podium") => "ui.bet.market_podium", _ => "ui.bet.market_points" };
            var text = L.Get("ui.bet.stake_label") + " " + amount.ToString("N2", L.Culture) + " · " + target.Name + " · " + L.Get(marketKey) + " · " + target.Odds.ToString("N2", L.Culture)
                + "\n\n" + L.Get("ui.bet.odds_may_change");
            var yes = new Button { Content = L.Get("ui.linux.continue") }; var no = new Button { Content = L.Get("x.cancel") };
            yes.Click += (_, _) => dialog.Close(true); no.Click += (_, _) => dialog.Close(false);
            dialog.Content = new Border { Padding = new Thickness(22), Child = Stack(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, Row(yes, no)) };
            try { return await dialog.ShowDialog<bool>(this); }
            finally { if (ReferenceEquals(confirmWindow, dialog)) confirmWindow = null; }
        }
        async Task Place(CancellationToken token, long request, long selected, LinuxBetTarget target)
        {
            if (placing || pendingReview || !Valid(token, request) || active != 0 || selected != selectionGeneration || target.Id != selectedId || target.Championship != selectedChampionship) return;
            if (!BetStake(stakeBox?.Text, out var amount)) { SetStatus(L.Get("ui.bet.invalid_stake")); return; }
            placing = true;
            try
            {
                if (!await Confirm(target, amount)) return;
                bool CurrentTarget() => Valid(token, request) && active == 0 && selected == selectionGeneration && target.Id == selectedId && target.Championship == selectedChampionship;
                var outcome = await SendBetOnce(target, amount, CurrentTarget,
                    () => { if (!SavePending(token, true)) return false; pendingReview = true; return true; },
                    async payload =>
                    {
                        reviewGate.Begin();
                        try { return await Post(token, payload); }
                        finally
                        {
                            reviewGate.End();
                            // This also covers a profile or tab change while the request was in flight.
                            if (visible && active == 1) _ = Guarded(Load);
                        }
                    }, () => { if (!SavePending(token, false)) return false; pendingReview = false; return true; });
                if (!Current(token) || token != _profile) return;
                if (outcome.Result == LinuxBetResult.Unknown) { pendingReview = true; SetStatus(L.Get("ui.bet.result_unknown")); }
                else if (outcome.Result == LinuxBetResult.Confirmed) SetStatus(L.Get("ui.bet.placed", outcome.Payout));
                placing = false;
                if (visible && active == 0) { await Load(token); if (selectedId > 0) await ShowOdds(token, generation, selectedId, selectedChampionship); }
            }
            finally { if (token == _profile) placing = false; }
        }
        for (var i = 0; i < tabs.Length; i++)
        {
            int tab = i;
            tabs[i].Click += (_, _) => { if (active == tab) return; SetTab(tab); _ = Guarded(Load); };
        }
        _bettingVisibilityChanged = () =>
        {
            var now = _dashboardExpanded && _dashboardRoute == "betting" && !_closing;
            if (visible == now) return;
            visible = now; generation++; selectionGeneration++;
            _refundVisibilityChanged?.Invoke(now);
            if (!now) { confirmWindow?.Close(false); confirmWindow = null; }
            else _ = Guarded(Load);
        };
        _bettingOpen = () => _bettingVisibilityChanged?.Invoke();
        _translations.Add(() => { if (visible) _ = Guarded(Load); });
        _profileRefresh.Add(() =>
        {
            generation++; selectionGeneration++; balanceGeneration++; confirmWindow?.Close(false); confirmWindow = null;
            selectedId = 0; selectedChampionship = placing = reviewed = pendingReview = false;
            _host.UseProfile(_profile, h => pendingReview = h.Store.GetCoachSetting(BetPendingSetting) == "1");
            foreach (var panel in allPanels) panel.Children.Clear(); oddsPanel.Children.Clear(); balance.Text = L.Get("ui.bet.balance_none");
            oddsTitle.Text = L.Get("x.select_a_race_or_championship"); SetTab(0); if (visible) _ = Guarded(Load);
        });
        Closed += (_, _) => { generation++; confirmWindow?.Close(false); confirmWindow = null; };
        return new ScrollViewer { Content = Stack(page, refunds) };
    }
    private async Task SmokeBettingAsync(Action<string, bool> check)
    {
        check("betting_stake_validation", BetStake("0,01", out var cent) && cent == .01m && BetStake("100000", out _)
            && !BetStake("0", out _) && !BetStake("0.001", out _) && !BetStake("100000.01", out _));
        var target = new LinuxBetTarget(7, true, "driver", "Driver", "win", 3m);
        var payload = JsonSerializer.SerializeToElement(BetPayload(target, 2.5m));
        check("betting_payload_names_one_subject", BetInt(payload, "championship_id") == 7 && !payload.TryGetProperty("race_id", out _) && BetText(payload, "stake") == "2.50");
        var live = true; var pending = false; var writes = 0;
        using var accepted = JsonDocument.Parse("{\"success\":true,\"bet_id\":12,\"potential_payout\":\"8.00\"}");
        var success = await SendBetOnce(target, 2.5m, () => live, () => pending = true,
            _ => { writes++; return Task.FromResult<(bool, JsonElement?)>((true, accepted.RootElement)); }, () => { pending = false; return true; });
        check("betting_success_uses_server_payout", success.Result == LinuxBetResult.Confirmed && success.Payout == "8.00" && !pending && writes == 1);
        var unknown = await SendBetOnce(target, 2.5m, () => live, () => pending = true,
            _ => { writes++; return Task.FromResult<(bool, JsonElement?)>((false, null)); }, () => { pending = false; return true; });
        check("betting_unknown_is_not_retried", unknown.Result == LinuxBetResult.Unknown && pending && writes == 2);
        pending = false;
        var stale = await SendBetOnce(target, 2.5m, () => live, () => pending = true,
            _ => { writes++; live = false; return Task.FromResult<(bool, JsonElement?)>((true, accepted.RootElement)); }, () => { pending = false; return true; });
        check("betting_profile_change_keeps_review_marker", stale.Result == LinuxBetResult.Unknown && pending && writes == 3);
        var sent = 0; bool confirm = false, sendUnknown = false;
        JsonElement Json(string text) => JsonSerializer.Deserialize<JsonElement>(text);
        var now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        _bettingGetFixture = path => Task.FromResult<JsonElement?>(path switch
        {
            "/api/betting/wallet" => Json("{\"balance\":\"1000.00\",\"summary\":{},\"ledger\":[]}"),
            "/api/betting/championships?status=open" => Json("{\"championships\":[{\"id\":7,\"name\":\"Fixture\",\"external_ref\":\"season\",\"entrants\":1,\"rounds_total\":5,\"rounds_done\":0,\"priced_at\":\"" + now + "\"}]}"),
            "/api/betting/races?status=open" => Json("{\"races\":[]}"),
            "/api/betting/championships/7" => Json("{\"championship\":{\"name\":\"Fixture\",\"rounds_total\":5,\"rounds_done\":0},\"standings\":[{\"name\":\"Driver\",\"driver_ref\":\"driver\",\"win_odds\":\"3.00\",\"podium_odds\":\"2.00\",\"points_odds\":\"1.20\"}]}"),
            "/api/betting/bets" => Json("{\"bets\":[]}"),
            _ => null,
        });
        _bettingPostFixture = (_, _) => { sent++; return Task.FromResult<(bool, JsonElement?)>(sendUnknown ? (false, null) : (true, accepted.RootElement)); };
        _bettingConfirmFixture = () => Task.FromResult(confirm);
        try
        {
            _host.Store.SaveCoachSetting(BetPendingSetting, "0"); RefreshProfile(); Navigate("betting"); await Task.Delay(100);
            var page = _pages["betting"];
            ((Button)FindNamed(page, "bet_champ_7")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent)); await Task.Delay(100);
            var odds = (Button)FindNamed(page, "bet_odds_7_1_win")!;
            odds.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent)); await Task.Delay(100);
            check("betting_cancel_never_sends", sent == 0 && _host.Store.GetCoachSetting(BetPendingSetting) == "0");
            var delayedConfirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bettingConfirmFixture = () => delayedConfirmation.Task;
            odds.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Navigate("dashboard"); delayedConfirmation.SetResult(true); await Task.Delay(100);
            check("betting_hidden_window_cannot_send", sent == 0 && _host.Store.GetCoachSetting(BetPendingSetting) == "0");
            Navigate("betting"); await Task.Delay(100);
            ((Button)FindNamed(page, "bet_champ_7")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent)); await Task.Delay(100);
            odds = (Button)FindNamed(page, "bet_odds_7_1_win")!;
            _bettingConfirmFixture = () => Task.FromResult(confirm);
            confirm = true; odds.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent)); await Task.Delay(100);
            check("betting_confirm_sends_once", sent == 1 && _host.Store.GetCoachSetting(BetPendingSetting) == "0");
            sendUnknown = true; odds = (Button)FindNamed(page, "bet_odds_7_1_win")!;
            odds.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent)); await Task.Delay(100);
            var locked = (Button)FindNamed(page, "bet_odds_7_1_win")!;
            check("betting_uncertain_blocks_further_bets", sent == 2 && !locked.IsEnabled && _host.Store.GetCoachSetting(BetPendingSetting) == "1");
            ((Button)FindNamed(page, "BetSubTabMine")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent)); await Task.Delay(100);
            var acknowledge = (Button)FindNamed(page, "betting_review_acknowledge")!;
            acknowledge.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            check("betting_review_requires_user_action", _host.Store.GetCoachSetting(BetPendingSetting) == "0");

            ((Button)FindNamed(page, "BetSubTabRaces")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent)); await Task.Delay(100);
            ((Button)FindNamed(page, "bet_champ_7")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent)); await Task.Delay(100);
            var slowPost = new TaskCompletionSource<(bool, JsonElement?)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bettingPostFixture = (_, _) => slowPost.Task;
            ((Button)FindNamed(page, "bet_odds_7_1_win")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent)); await Task.Delay(100);
            ((Button)FindNamed(page, "BetSubTabMine")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent)); await Task.Delay(100);
            acknowledge = (Button)FindNamed(page, "betting_review_acknowledge")!;
            acknowledge.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            check("betting_pending_post_blocks_review_on_tab_switch", !acknowledge.IsEnabled && _host.Store.GetCoachSetting(BetPendingSetting) == "1");

            var oldProfile = _host.ProfileToken;
            await _host.LogoutAsync(); RefreshProfile();
            _host.Store.SaveCoachSetting(BetPendingSetting, "1"); RefreshProfile();
            ((Button)FindNamed(page, "BetSubTabMine")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent)); await Task.Delay(100);
            acknowledge = (Button)FindNamed(page, "betting_review_acknowledge")!;
            acknowledge.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            check("betting_pending_post_blocks_review_after_profile_switch", oldProfile != _host.ProfileToken && !acknowledge.IsEnabled && _host.Store.GetCoachSetting(BetPendingSetting) == "1");
            slowPost.SetResult((false, null)); await Task.Delay(150);
            acknowledge = (Button)FindNamed(page, "betting_review_acknowledge")!;
            check("betting_review_waits_for_post_and_refresh", acknowledge.IsEnabled && _host.Store.GetCoachSetting(BetPendingSetting) == "1");
            acknowledge.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            Navigate("dashboard");
        }
        finally { _bettingGetFixture = null; _bettingPostFixture = null; _bettingConfirmFixture = null; }
        await SmokeRefundAsync(check);
    }

}
