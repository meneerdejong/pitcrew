using System.Windows;
using System.Windows.Threading;
using PitCrewSharp.Services;

namespace PitCrewSharp.App;

/// <summary>
/// The first-ride card on the Overview (9 December 2026, steps in <see cref="FirstRide"/>): hear Jack, go on track, Jack
/// picks a corner, his tab shows the result. Only for a profile that never drove with PitCrew; the steps tick themselves.
/// </summary>
public partial class MainWindow
{
    private DispatcherTimer? _firstRideTimer;

    private void InitFirstRide()
    {
        if (!FirstRide.Wanted(_localStore)) return;
        FirstRideCard.Visibility = Visibility.Visible;
        FirstRideVoiceBtn.Click += (_, _) =>
        {
            _ttsService.Speak(VoiceTestText("Jack"), "Jack");
            _localStore.SaveCoachSetting(FirstRide.VoiceSetting, "1");
            RefreshFirstRide();
        };
        FirstRideJackBtn.Click += (_, _) => DashTabHeader_Click(DashTabJack, new RoutedEventArgs());
        FirstRideHideBtn.Click += (_, _) =>
        {
            _localStore.SaveCoachSetting(FirstRide.Setting, "hidden");
            FirstRideCard.Visibility = Visibility.Collapsed;
            _firstRideTimer?.Stop();
        };
        _coachingEngine.OnJackEvidence += (_, _) => Dispatcher.BeginInvoke(RefreshFirstRide);
        // The game step and a language change have no event of their own: a look every few seconds while the card shows
        _firstRideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _firstRideTimer.Tick += (_, _) => RefreshFirstRide();
        _firstRideTimer.Start();
        RefreshFirstRide();
    }

    private void RefreshFirstRide()
    {
        if (FirstRideCard.Visibility != Visibility.Visible) return;
        var steps = FirstRide.Now(_localStore, _coachingEngine);
        FirstRideStepsText.Text = FirstRide.Text(steps);
        if (!steps.All || _localStore.GetCoachSetting(FirstRide.Setting) == "done") return;
        // Done: the card stays for the rest of this run, with the closing line, and is gone from the next start
        _localStore.SaveCoachSetting(FirstRide.Setting, "done");
        _firstRideTimer?.Stop();
    }
}
