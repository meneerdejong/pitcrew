using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private readonly ComboBox _champClass = new() { MinWidth = 270, ItemsSource = VehicleClasses.All };
    private readonly NumericUpDown _champCount = new() { Minimum = 1, Maximum = 30, Value = 20, Width = 100 };
    private readonly NumericUpDown _champLevel = new() { Minimum = 1, Maximum = 10, Value = 5, Width = 100 };
    private readonly NumericUpDown _champRounds = new() { Minimum = 1, Maximum = 50, Value = 5, Width = 100 };
    private readonly StackPanel _calendarRows = new() { Spacing = 7 };
    private readonly List<SeasonRound> _calendarDraft = new();
    private readonly TextBlock _standings = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBlock _champStatus = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly TextBlock _champSyncStatus = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Name = "champ_sync_status" };
    private WrapPanel _pendingResultControls = null!;
    private string _calendarSeason = "";
    private Button _randomCalendar = null!, _clearCalendar = null!;
    private Control ChampionshipPage()
    {
        _champClass.SelectedIndex = 0;
        _champRounds.ValueChanged += (_, _) => { if (CanEdit) ResizeCalendar(); };
        var generate = AsyncButton("x.generate_field", async token =>
        {
            if (_host.IsRecording) { SetStatus(L.Get("ui.account.finish_recording")); return; }
            if (_champClass.SelectedItem is not VehicleClass vehicle) return;
            if (_host.Championship.Snapshot.Season is { } current && current.Calendar.Any(r => !r.Completed)
                && !await ConfirmAsync("x.championship", "ui.career.replace_championship")) return;
            if (!Current(token)) return;
            _host.UseProfile(token, h => h.Championship.Generate(vehicle.FileName, (int)(_champCount.Value ?? 20), (int)(_champLevel.Value ?? 5), _calendarDraft, L.Lang, h.Api.Username));
            LoadChampionshipForm();
        }); generate.Name = "champ_generate";
        var start = Button("x.start_championship", () => { if (_host.IsRecording) SetStatus(L.Get("ui.account.finish_recording")); else { _host.UseProfile(_profile, h => h.Championship.Start()); _ = _host.SyncChampionshipAsync(_profile); RefreshChampionship(); } });
        start.Name = "champ_start";
        _pendingResultControls = Row(Button("ui.linux.continue", () => { _host.UseProfile(_profile, h => h.Championship.ConfirmPendingResult(true)); LoadChampionshipForm(); }),
            Button("x.cancel", () => { _host.UseProfile(_profile, h => h.Championship.ConfirmPendingResult(false)); LoadChampionshipForm(); }));
        var export = AsyncButton("x.to_game_folder", async token =>
        {
            if (_host.OfflineMode) return;
            if (ProcessCheck.AnyRunning(["AMS2AVX", "AMS2"])) { SetStatus(L.Get("ui.rally.close_game_first", "AMS2")); return; }
            var folder = Ams2Install.CustomAiDriversDir();
            if (folder == null) { SetStatus(L.Get("ui.champ.export_no_install")); return; }
            Services.Desktop.DesktopChampionshipController? controller = null;
            if (!_host.UseProfile(token, h => controller = h.Championship)) return;
            await Task.Run(() => controller!.ExportXml(folder), token);
            if (Current(token)) RefreshChampionship();
        });
        var exportFolder = AsyncButton("ui.linux.choose_folder", async token =>
        {
            if (_host.OfflineMode) return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = L.Get("x.to_game_folder"), AllowMultiple = false });
            if (!Current(token) || folders.Count == 0 || folders[0].TryGetLocalPath() is not { } folder) return;
            if (ProcessCheck.AnyRunning(["AMS2AVX", "AMS2"])) { SetStatus(L.Get("ui.rally.close_game_first", "AMS2")); return; }
            Services.Desktop.DesktopChampionshipController? controller = null;
            if (!_host.UseProfile(token, h => controller = h.Championship)) return;
            await Task.Run(() => controller!.ExportXml(folder), token); if (Current(token)) RefreshChampionship();
        });
        var fill = Button("x.fill_randomly", FillCalendar);
        fill.Name = "champ_fill";
        _randomCalendar = fill;
        var clear = Button("x.clear", ClearCalendar); clear.Name = "champ_clear";
        _clearCalendar = clear;
        _profileRefresh.Add(LoadChampionshipForm); _translations.Add(RefreshChampionship);
        var builder = Stack(Section("x.championship", Label("ui.champ.pick_class_hint"), _champClass,
                Row(Label("x.field"), _champCount, Label("x.level_2"), _champLevel, Label("x.races"), _champRounds),
                Row(generate, export, exportFolder, start), _champStatus,
                AsyncButton("ui.champ.sync.now", async token => { await _host.SyncChampionshipAsync(token); RefreshChampionship(); }), _champSyncStatus, _pendingResultControls),
            Section("x.calendar", CalendarHeading(), _calendarRows, Row(fill, clear)), Section("x.ranking", _standings),
            AcAiPanel(), DedicatedServerPanel(), WindowsCareerPanel());
        return Scroll(WindowsChampionshipLayout(builder));
    }
    private void LoadChampionshipForm()
    {
        var snapshot = _host.Championship.Snapshot; var old = _refreshing; _refreshing = true;
        try
        {
            _calendarDraft.Clear();
            _calendarSeason = snapshot.Season?.SeasonId ?? "";
            if (snapshot.Season is { } season)
            {
                _champClass.SelectedItem = VehicleClasses.FindByFileName(season.VehicleClassName);
                _champCount.Value = season.Drivers.Count; _champLevel.Value = season.DifficultyLevel; _champRounds.Value = Math.Max(1, season.Calendar.Count);
                _calendarDraft.AddRange(season.Calendar);
            }
            ResizeCalendar(); RefreshChampionship();
        }
        finally { _refreshing = old; }
    }
    private void ResizeCalendar()
    {
        var count = (int)(_champRounds.Value ?? 5);
        while (_calendarDraft.Count > count && !_calendarDraft[^1].Completed) _calendarDraft.RemoveAt(_calendarDraft.Count - 1);
        while (_calendarDraft.Count < count) _calendarDraft.Add(new SeasonRound { RoundNumber = _calendarDraft.Count + 1, Laps = 10 });
        CalendarControls();
        SaveCalendarDraft();
    }
    private void SaveCalendarDraft()
    {
        if (CanEdit && _champClass.SelectedItem is VehicleClass vehicle && _host.Championship.Snapshot.Season?.VehicleClassName == vehicle.FileName)
            TryAction(() => _host.UseProfile(_profile, h => h.Championship.UpdateCalendar(_calendarDraft)));
    }
    private void RefreshChampionship()
    {
        if (_host.Championship == null) return;
        var state = _host.Championship.Snapshot;
        _champStatus.Text = _host.Championship.Status;
        _champSyncStatus.Text = _host.ChampionshipSyncText;
        _champSyncStatus.Foreground = _host.ChampionshipSync.State is Services.Desktop.ChampionshipSyncState.UpToDate or Services.Desktop.ChampionshipSyncState.Idle ? Teal : Red;
        _pendingResultControls.IsVisible = _host.Championship.HasPendingResult;
        _champRounds.IsEnabled = !_host.Championship.HasPendingResult;
        _randomCalendar.IsEnabled = _clearCalendar.IsEnabled = !_host.Championship.HasPendingResult;
        if (state.Season?.SeasonId == _calendarSeason)
        {
            var old = _refreshing; _refreshing = true;
            for (var i = 0; i < _calendarDraft.Count && i < _calendarRows.Children.Count; i++)
            {
                var round = state.Season.Calendar.FirstOrDefault(r => r.RoundNumber == _calendarDraft[i].RoundNumber);
                if (round == null) continue;
                _calendarDraft[i].Completed = round.Completed;
                if (_calendarRows.Children[i] is Panel row)
                {
                    if (row.Children[0] is TextBlock label) label.Text = round.RoundNumber + (round.Completed ? " ✓" : "");
                    foreach (var control in row.Children.Skip(1)) control.IsEnabled = !round.Completed && !_host.Championship.HasPendingResult;
                }
            }
            _refreshing = old;
        }
        _standings.Text = state.Season is not { } season ? L.Get("ui.champ.generate_first") :
            L.Get("x.round") + " " + season.CurrentRound + "/" + season.Calendar.Count + "\n" +
            string.Join("\n", season.Drivers.OrderByDescending(d => d.ChampionshipPoints).Select((d, i) => $"{i + 1}. {d.Name}  ·  {d.ChampionshipPoints}  ·  {d.RaceSkill:0.000}")) +
            "\n\n" + season.Player.Name + "  ·  " + season.Player.ChampionshipPoints;
        RefreshWindowsCareerPanel();
        _champWindowsRefresh?.Invoke();
    }
    private async Task<bool> ConfirmAsync(string titleKey, string messageKey)
    {
        var dialog = new Window { Title = L.Get(titleKey), Width = 480, Height = 260, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Navy };
        var yes = new Button { Content = L.Get("ui.linux.continue") }; var no = new Button { Content = L.Get("x.cancel") };
        yes.Click += (_, _) => dialog.Close(true); no.Click += (_, _) => dialog.Close(false);
        dialog.Content = new Border { Padding = new Thickness(22), Child = Stack(new TextBlock { Text = L.Get(messageKey), TextWrapping = Avalonia.Media.TextWrapping.Wrap }, Row(yes, no)) };
        return await dialog.ShowDialog<bool>(this);
    }
}
