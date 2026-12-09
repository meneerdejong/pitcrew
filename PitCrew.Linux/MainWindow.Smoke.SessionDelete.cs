using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using PitCrewSharp.Services;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    /// <summary>
    /// The ✕ on a row of the overview's session list (22 November 2026): a "no" keeps the session, a "yes" deletes it from
    /// this PC; the smoke profile is offline, so there is no server copy to delete first. A session of its own is made for
    /// this, so the other checks keep theirs.
    /// </summary>
    private async Task SmokeSessionDeleteAsync(Action<string, bool> check)
    {
        int id = 0;
        _host.UseProfile(_profile, h =>
        {
            if (h.Store.CurrentSessionId != 0) return;   // a recording is running: not this check's to end
            id = h.Store.StartSession("Delete smoke circuit", "Delete smoke car", "Practice");
            h.Store.SaveLapTime(1, 61f, null, null, null, true);
            h.Store.EndSession();
        });
        check("session_delete_fixture_session_made", id > 0);
        if (id <= 0) return;

        var previousFixture = _sessionDeleteConfirmFixture;
        var previousShowAll = _overviewShowAll;
        try
        {
            _overviewShowAll = true; RefreshOverview();
            Avalonia.Controls.Button? Delete() => _overviewRecent.GetLogicalDescendants().OfType<Avalonia.Controls.Button>().FirstOrDefault(b => b.Name == "overview_session_delete_" + id);
            check("session_delete_button_on_its_row", Delete() != null);

            string? asked = null;
            _sessionDeleteConfirmFixture = (title, text) => { asked = text; return Task.FromResult(false); };
            Delete()?.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            await Task.Delay(150);
            check("session_delete_no_keeps_it", _host.GetSessions().Any(s => s.Id == id) && asked?.Contains("Delete smoke circuit") == true);

            _sessionDeleteConfirmFixture = (_, _) => Task.FromResult(true);
            Delete()?.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            for (int i = 0; i < 20 && _host.GetSessions().Any(s => s.Id == id); i++) await Task.Delay(50);
            check("session_delete_yes_removes_it_and_its_laps", !_host.GetSessions().Any(s => s.Id == id) && _host.GetLaps(id).Count == 0);
            check("session_delete_row_gone", Delete() == null);
        }
        finally
        {
            _sessionDeleteConfirmFixture = previousFixture;
            _overviewShowAll = previousShowAll; RefreshOverview();
        }
    }
}
