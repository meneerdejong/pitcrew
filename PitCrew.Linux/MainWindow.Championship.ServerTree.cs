using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Func<string, Task<JsonElement?>>? _champTreeFixture;
    private Action? _champTreeLoad;

    private bool ServerChampionshipsAvailable => !_host.OfflineMode && _host.Api.IsLoggedIn || _host.OfflineMode && _champTreeFixture != null;

    private static IBrush ChampToneBrush(ServerChampTone tone) => Brush.Parse(tone switch
    {
        ServerChampTone.Muted => "#60ffffff",
        ServerChampTone.Yellow => "#ffd166",
        ServerChampTone.Teal => "#4ecdc4",
        ServerChampTone.Purple => "#c77dff",
        _ => "#c0ffffff"
    });

    private static readonly FontFamily ChampMono = new("DejaVu Sans Mono, Liberation Mono, monospace");

    /// <summary>The two panes of Windows' championship tab, on the server's data. <see cref="_champTreeLoad"/> reloads them.</summary>
    private Control ServerChampionshipPane()
    {
        var heading = new TextBlock { FontSize = 12, FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#4ecdc4"), Margin = new Thickness(0, 0, 0, 6) };
        var note = new TextBlock { Name = "champ_tree_note", FontSize = 11, Foreground = Brush.Parse("#60ffffff"), TextWrapping = TextWrapping.Wrap };
        var tree = new TreeView { Name = "champ_tree", FontSize = 11 };
        var title = new TextBlock { Name = "champ_tree_title", FontSize = 12, FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#ffd166"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        var picker = new ComboBox { Name = "champ_tree_driver", FontSize = 11, MinWidth = 220, Margin = new Thickness(0, 0, 0, 10), IsVisible = false };
        var rows = new StackPanel { Name = "champ_tree_detail", Spacing = 2 };
        var left = new Border { Background = Brush.Parse("#08ffffff"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12), Margin = new Thickness(0, 0, 8, 0), Child = new StackPanel { Children = { heading, note, tree } } };
        var right = new Border { Background = Brush.Parse("#08ffffff"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12), Child = new StackPanel { Children = { title, picker, rows } } };
        var pane = new Grid { ColumnDefinitions = new ColumnDefinitions("300,*") }; pane.Children.Add(left); Grid.SetColumn(right, 1); pane.Children.Add(right);
        void Translate() { heading.Text = L.Get("x.championships"); }
        _translations.Add(Translate); Translate();

        long load = 0, selection = 0; var filling = false; ServerChampNode? shown = null;
        bool Live(CancellationToken token) => Current(token) && token == _profile;
        ServerChampionshipTree Reader(CancellationToken token) => new(path =>
        {
            if (_host.OfflineMode && _champTreeFixture != null) return _champTreeFixture(path);
            Task<JsonElement?>? pending = null;
            return _host.UseProfile(token, h => pending = h.Api.GetJsonAsync(path)) ? pending! : Task.FromResult<JsonElement?>(null);
        });
        TreeViewItem Item(ServerChampNode node)
        {
            var item = new TreeViewItem
            {
                Header = new TextBlock { Text = node.Header, FontFamily = ChampMono, FontSize = 11, Foreground = ChampToneBrush(node.Tone), FontWeight = node.Bold ? FontWeight.SemiBold : FontWeight.Normal },
                Tag = node, Padding = new Thickness(2, 3)
            };
            if (!node.Opens) return item;
            item.Items.Add(new TreeViewItem { Header = new TextBlock { Text = L.Get("x.loading"), FontSize = 11, Foreground = ChampToneBrush(ServerChampTone.Muted) } });
            var filled = false;
            item.PropertyChanged += (_, change) =>
            {
                if (change.Property != TreeViewItem.IsExpandedProperty || !item.IsExpanded || filled) return;
                filled = true; _ = Guarded(_ => Fill(item, node));
            };
            return item;
        }
        async Task Fill(TreeViewItem item, ServerChampNode node)
        {
            var token = _profile; var request = load;
            var reader = Reader(token);
            var children = node.Kind == ServerChampKind.Season ? await reader.LoadSeasonAsync(node, _host.Championship.Snapshot.Season) : await reader.LoadLapsAsync(node);
            if (!Live(token) || request != load) return;
            item.Items.Clear();
            foreach (var child in children) item.Items.Add(Item(child));
        }
        void ShowDetail(ServerChampDetail detail, string? driverRef)
        {
            title.Text = detail.Title; rows.Children.Clear();
            foreach (var line in detail.Lines)
                rows.Children.Add(new TextBlock
                {
                    Text = line.Text, Foreground = ChampToneBrush(line.Tone), FontSize = line.Size, FontWeight = line.Bold ? FontWeight.SemiBold : FontWeight.Normal,
                    FontFamily = line.Wrap ? FontFamily.Default : ChampMono, TextWrapping = line.Wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, Margin = new Thickness(0, 0, 0, line.Wrap ? 8 : 0)
                });
            filling = true;
            picker.IsVisible = detail.Drivers != null;
            picker.ItemsSource = detail.Drivers?.Select(d => d.Name).ToArray();
            if (detail.Drivers != null) picker.SelectedIndex = Math.Max(0, detail.Drivers.ToList().FindIndex(d => d.Reference == (driverRef ?? "")));
            picker.Tag = detail.Drivers;
            filling = false;
        }
        async Task Select(ServerChampNode node, string? driverRef)
        {
            var token = _profile; var request = ++selection; shown = node;
            var detail = await Reader(token).LoadDetailAsync(node, driverRef);
            if (detail != null && Live(token) && request == selection) ShowDetail(detail, driverRef);
        }
        tree.SelectionChanged += (_, _) => { if (tree.SelectedItem is TreeViewItem { Tag: ServerChampNode node }) _ = Guarded(_ => Select(node, null)); };
        picker.SelectionChanged += (_, _) =>
        {
            if (filling || shown is not { Kind: ServerChampKind.Feed } node || picker.Tag is not IReadOnlyList<ServerChampDriver> drivers || picker.SelectedIndex < 0) return;
            var reference = drivers[picker.SelectedIndex].Reference;
            _ = Guarded(_ => Select(node, reference.Length == 0 ? null : reference));
        };
        async Task Load()
        {
            var token = _profile; var request = ++load; selection++; shown = null;
            tree.Items.Clear(); rows.Children.Clear(); picker.IsVisible = false; title.Text = L.Get("x.select_a_championship"); note.Text = L.Get("x.loading"); note.IsVisible = true;
            if (!ServerChampionshipsAvailable) { note.Text = L.Get("ui.bet.none_yet"); return; }
            var (seasons, message) = await Reader(token).LoadSeasonsAsync();
            if (!Live(token) || request != load) return;
            note.Text = message ?? ""; note.IsVisible = message != null;
            foreach (var season in seasons) tree.Items.Add(Item(season));
        }
        _champTreeLoad = () => _ = Guarded(_ => Load());
        return pane;
    }
}
