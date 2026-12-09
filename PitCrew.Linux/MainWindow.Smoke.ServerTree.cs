using System.Text.Json;
using Avalonia.Controls;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokeAcAiPanelAsync(Action<string, bool> check)
    {
        var page = _pages["championship"];
        var cars = (ComboBox)FindNamed(page, "ac_ai_car")!;
        var export = (Button)FindNamed(page, "ac_ai_export")!;
        var hint = (TextBlock)FindNamed(page, "ac_ai_hint")!;
        check("ac_ai_ui_no_game_no_export", !export.IsEnabled && hint.Text == L.Get("ui.ac_ai.no_cars"));
        var game = Path.Combine(_host.DataRoot, "ac-fixture");
        foreach (var car in new[] { "bbb_car", "aaa_car" }) Directory.CreateDirectory(Path.Combine(game, "content", "cars", car, "skins", "red"));
        var saved = Path.Combine(_host.DataRoot, "ac-export.cmpreset");
        _acAiGameFixture = game; _acAiSaveFixture = _ => saved;
        try
        {
            _acAiRefresh?.Invoke();
            check("ac_ai_ui_lists_cars", cars.ItemCount == 2 && export.IsEnabled && hint.Text == L.Get("ui.ac_ai.hint"));
            cars.SelectedIndex = 1;
            var chosen = ((AssettoCorsaGridCar)cars.SelectedItem!).Id;
            cars.SelectedIndex = 0; cars.SelectedIndex = 1;
            _acAiRefresh?.Invoke();
            check("ac_ai_ui_remembers_the_car", ((AssettoCorsaGridCar)cars.SelectedItem!).Id == chosen);
            export.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            for (var i = 0; i < 200 && !File.Exists(saved); i++) await Task.Delay(20);
            check("ac_ai_ui_exports_the_grid", File.Exists(saved) && File.ReadAllText(saved).Contains(chosen));
            check("ac_ai_ui_says_where", hint.Text?.Contains(saved) == true);
            Directory.Delete(Path.Combine(game, "content", "cars", chosen), true);
            File.Delete(saved);
            export.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            await Task.Delay(100);
            check("ac_ai_ui_removed_car_exports_nothing", !File.Exists(saved) && cars.ItemCount == 1);
        }
        finally { _acAiGameFixture = null; _acAiSaveFixture = null; _acAiRefresh?.Invoke(); }
    }

    private async Task SmokeDedicatedServerPanelAsync(Action<string, bool> check)
    {
        var page = _pages["championship"];
        var status = (TextBlock)FindNamed(page, "champ_server_status")!;
        var host = (TextBox)FindNamed(page, "champ_server_host")!;
        check("dedicated_ui_defaults", host.Text == "127.0.0.1:9000" && status.Text == L.Get("x.not_connected_yet"));
        check("dedicated_ui_password_is_masked", ((TextBox)FindNamed(page, "champ_server_password")!).PasswordChar != default);
        host.Text = "127.0.0.1:9";
        ((Button)FindNamed(page, "champ_server_connect")!).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        var expected = L.Get("ui.ded.not_running", "127.0.0.1", 9);
        for (var i = 0; i < 200 && status.Text != expected; i++) await Task.Delay(20);
        check("dedicated_ui_says_no_server", status.Text == expected);
        host.Text = "127.0.0.1:9000";
    }

    private async Task SmokeServerChampionshipTreeAsync(Action<string, bool> check)
    {
        var asked = new List<string>();
        Task<JsonElement?> Answer(string path)
        {
            asked.Add(path);
            var json = path switch
            {
                "/api/championship/seasons" => """{"seasons":[{"id":7,"name":"Fixture Cup","total_rounds":2,"current_round":2}]}""",
                "/api/championship/seasons/7" => """{"season":{"name":"Fixture Cup","vehicle_class":"GT3","total_rounds":2,"current_round":2},"standings":[{"position":1,"name":"Ann","driver_ref":"ann","points":25}]}""",
                "/api/championship/seasons/7/rounds" => """{"results":[{"round_number":1,"track":"Spa","name":"Ann","finish_position":1}]}""",
                "/api/championship/seasons/7/rounds/1/laps" => """{"laps":[{"lap_number":1,"lap_time":96.96,"valid":true}]}""",
                "/api/championship/seasons/7/feed" => """{"feed":[{"round_number":1,"driver_name":"Ann","body":"Won it."}]}""",
                "/api/championship/seasons/7/feed?driver_ref=ann" => """{"feed":[{"round_number":1,"driver_name":"Ann","body":"Only mine."}]}""",
                _ => "{}"
            };
            return Task.FromResult<JsonElement?>(JsonDocument.Parse(json).RootElement.Clone());
        }
        async Task Until(Func<bool> done) { for (var i = 0; i < 100 && !done(); i++) await Task.Delay(20); }
        static string Head(object? item) => ((item as TreeViewItem)?.Header as TextBlock)?.Text ?? "";

        var page = _pages["championship"];
        _champTreeFixture = Answer;
        try
        {
            Navigate("championship");
            var tree = (TreeView)FindNamed(page, "champ_tree")!;
            var rows = (StackPanel)FindNamed(page, "champ_tree_detail")!;
            bool Shows(string text) => rows.Children.OfType<TextBlock>().Any(t => t.Text?.Contains(text) == true);
            await Until(() => tree.Items.Count == 1);
            check("champ_tree_ui_lists_season", Head(tree.Items[0]).Contains("Fixture Cup"));
            check("champ_tree_ui_replaces_local_view", tree.IsEffectivelyVisible && FindNamed(page, "champ_local_details")?.IsEffectivelyVisible != true);
            check("champ_tree_ui_loads_only_the_first_level", asked.Count == 1);
            var season = (TreeViewItem)tree.Items[0]!;
            tree.SelectedItem = season;
            await Until(() => Shows("Ann"));
            check("champ_tree_ui_standings_on_select", Shows("Ann") && ((TextBlock)FindNamed(page, "champ_tree_title")!).Text?.Contains("GT3") == true);
            season.IsExpanded = true;
            await Until(() => season.Items.Count == 3);
            check("champ_tree_ui_season_opens", season.Items.Count == 3 && Head(season.Items[1]).Contains("Spa") && Head(season.Items[2]).Contains(L.Get("ui.bet.not_planned")));
            var raced = (TreeViewItem)season.Items[1]!;
            raced.IsExpanded = true;
            await Until(() => Head(raced.Items[0]).Contains("1:36.960"));
            check("champ_tree_ui_round_opens_laps", Head(raced.Items[0]).Contains("1:36.960"));
            var opened = asked.Count;
            raced.IsExpanded = false; raced.IsExpanded = true; await Task.Delay(40);
            check("champ_tree_ui_opens_once", asked.Count == opened);
            tree.SelectedItem = season.Items[0];
            await Until(() => Shows("Won it."));
            var picker = (ComboBox)FindNamed(page, "champ_tree_driver")!;
            check("champ_tree_ui_story_with_picker", Shows("Won it.") && picker.IsVisible && picker.ItemCount == 2 && picker.SelectedIndex == 0);
            picker.SelectedIndex = 1;
            await Until(() => Shows("Only mine."));
            check("champ_tree_ui_story_follows_one_driver", Shows("Only mine.") && !Shows("Won it.") && picker.SelectedIndex == 1);
        }
        finally
        {
            _champTreeFixture = null;
            _champWindowsRefresh?.Invoke();
            _champTreeLoad?.Invoke();
        }
        check("champ_tree_ui_gone_without_server", FindNamed(page, "champ_local_details")?.IsVisible == true);
    }
}
