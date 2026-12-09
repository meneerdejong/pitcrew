using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private readonly DesktopDedicatedServer _dedicated = new();

    /// <summary>The password stays in the box for this run, as on Windows: it is never saved.</summary>
    private Control DedicatedServerPanel()
    {
        var host = new TextBox { Name = "champ_server_host", Text = "127.0.0.1:9000", FontSize = 11, Width = 118 };
        var user = new TextBox { Name = "champ_server_user", FontSize = 11, Width = 82 };
        var password = new TextBox { Name = "champ_server_password", FontSize = 11, Width = 82, PasswordChar = '●' };
        var note = new TextBlock { FontSize = 10, Foreground = Brush.Parse("#ffd166"), TextWrapping = TextWrapping.Wrap };
        var status = new TextBlock { Name = "champ_server_status", FontSize = 10, Foreground = Brush.Parse("#80ffffff"), TextWrapping = TextWrapping.Wrap };
        void Translate()
        {
            note.Text = L.Get("x.note_here_you_race_against_the_game_s_st");
            ToolTip.SetTip(host, L.Get("x.address_and_port_of_dedicatedservercmd"));
            ToolTip.SetTip(user, L.Get("x.administrator_name_from_server_cfg_may_b"));
            ToolTip.SetTip(password, L.Get("x.administrator_password_from_server_cfg_m"));
        }
        _translations.Add(Translate); Translate();
        status.Text = L.Get("x.not_connected_yet");
        void Apply() => _dedicated.Configure(host.Text, user.Text, password.Text);
        var connect = AsyncButton("x.connect", async token =>
        {
            Apply(); status.Text = L.Get("ui.champ.connecting");
            var message = await _dedicated.TestAsync(token);
            if (Current(token)) status.Text = message;
        }); connect.Name = "champ_server_connect";
        var prepare = AsyncButton("x.set_up_a_single_session", async token =>
        {
            Apply();
            var season = _host.Championship.Snapshot.Season;
            status.Text = L.Get("ui.champ.preparing", season?.CurrentRound ?? 1);
            var classFile = season?.VehicleClassName ?? (_champClass.SelectedItem as VehicleClass)?.FileName;
            var message = await _dedicated.PrepareAsync(season, _calendarDraft, classFile, (int)(_champCount.Value ?? 20), (int)(_champLevel.Value ?? 5), token);
            if (Current(token)) status.Text = message;
        }); prepare.Name = "champ_server_prepare";
        return Section("x.set_up_a_session_on_the_dedicated_server", note, Row(host, user, password, connect), prepare, status);
    }
}
