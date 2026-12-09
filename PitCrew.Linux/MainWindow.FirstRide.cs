using Avalonia.Controls;
using Avalonia.Threading;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

/// <summary>
/// The first-ride card on the Overview, as on Windows (Services/FirstRide.cs): hear Jack, go on track, Jack picks a corner,
/// his tab shows the result. Only for a profile that never drove with PitCrew; the steps tick themselves.
/// </summary>
public sealed partial class MainWindow
{
    private DispatcherTimer? _firstRideTimer;

    private void InitializeFirstRideCard()
    {
        var layout = _overviewLayout;
        var card = layout.Named["FirstRideCard"];
        var steps = (TextBlock)layout.Named["FirstRideStepsText"];
        void Refresh()
        {
            if (!card.IsVisible) return;
            var now = FirstRide.Now(_host.Store, _host.Engine);
            steps.Text = FirstRide.Text(now);
            if (now.All && _host.Store.GetCoachSetting(FirstRide.Setting) != "done")
            {
                _host.Store.SaveCoachSetting(FirstRide.Setting, "done");
                _firstRideTimer?.Stop();
            }
        }
        card.IsVisible = !_host.OfflineMode && FirstRide.Wanted(_host.Store);
        if (!card.IsVisible) return;
        ((Button)layout.Named["FirstRideVoiceBtn"]).Click += (_, _) =>
        {
            _host.UseProfile(_profile, h => h.Tts.Speak(L.Get("ui.voice.test_jack"), "Jack", true));
            _host.Store.SaveCoachSetting(FirstRide.VoiceSetting, "1");
            Refresh();
        };
        ((Button)layout.Named["FirstRideJackBtn"]).Click += (_, _) => Navigate("jack");
        ((Button)layout.Named["FirstRideHideBtn"]).Click += (_, _) =>
        {
            _host.Store.SaveCoachSetting(FirstRide.Setting, "hidden");
            card.IsVisible = false;
            _firstRideTimer?.Stop();
        };
        // The steps have no event that reaches this window: a look every few seconds while the card shows
        _firstRideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _firstRideTimer.Tick += (_, _) => Refresh();
        _firstRideTimer.Start();
        Refresh();
    }
}
