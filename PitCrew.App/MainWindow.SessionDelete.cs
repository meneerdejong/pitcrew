using System.Windows;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Deleting a session from the dashboard's session list (22 November 2026, asked on overtake.gg): a ✕ on each row, after
/// a question that names the session. It goes from this PC and from the server (SessionDeletion); the session being
/// recorded has no ✕. The list shows the ten newest, and all of them on "Show all sessions", so an old one can go too.
/// </summary>
public partial class MainWindow
{
    private bool _showAllDashSessions;

    private void ShowDashSessions()
    {
        DashSessionList.ItemsSource = (_showAllDashSessions ? _allSessions : _allSessions.Take(10)).ToList();
        int count = _allSessions.Count(s => !s.IsLive);
        DashSessionsShowAll.Visibility = _allSessions.Count > 10 ? Visibility.Visible : Visibility.Collapsed;
        DashSessionsShowAll.Text = _showAllDashSessions ? L.Get("ui.session_delete.show_fewer") : L.Get("ui.session_delete.show_all", count);
    }

    private void DashSessionsShowAll_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _showAllDashSessions = !_showAllDashSessions;
        ShowDashSessions();
    }

    private async void DashSessionDelete_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;   // not also a click on the row (which opens the session)
        if ((sender as FrameworkElement)?.DataContext is not DashboardSession s || s.IsLive) return;

        string when = DateTime.TryParse(s.Date, out var at) ? at.ToString("g", L.Culture) : s.Date;
        if (MessageBox.Show(this, L.Get("ui.session_delete.confirm", s.TrackDisplayName, s.Car, when),
                L.Get("ui.session_delete.title"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        // The list holds server ids, or this PC's ids when the dashboard works offline; a negative id is an unsynced local one
        int localId = _dashboardUsesLocalSessions ? s.Id : s.Id < 0 ? -s.Id : 0;
        int serverId = _dashboardUsesLocalSessions || s.Id < 0 ? 0 : s.Id;
        LogAction("SessionDelete", $"asked: local {localId}, server {serverId}, {s.Track} {s.Car} {s.Date}");
        SessionDeletion.Result result;
        try
        {
            result = await SessionDeletion.DeleteAsync(_apiClient, use => use(_localStore), localId, serverId);
        }
        catch (Exception ex)
        {
            LogAction("SessionDelete", "failed: " + ex.Message);
            ShowChat(L.Get("ui.session_delete.server_failed", ex.Message));
            return;
        }
        LogAction("SessionDelete", $"{result.Outcome} {result.Error}");
        ShowChat(result.Message);
        if (!result.Success) return;

        _allSessions.RemoveAll(x => x.Id == s.Id);
        if (_dashboardSelectedSessionId == s.Id) _dashboardSelectedSessionId = 0;
        ShowDashSessions();
        _ = LoadDashboardDataAsync();   // the tracks, combos and stats without it
    }
}
