using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace PitCrewSharp.App;

/// <summary>
/// What counts down to the corner, and the brake meter: Jack's settings for the brake point.
///
/// One choice for the count-down since 15 December 2026 (the owner: the checkboxes cluttered the card, "it needs to feel
/// natural and intuitive"): Jack's words, the brake trainer's beeps, or nothing. They were two checkboxes while the one
/// switched the other off. The beeps' volume shows only with the beeps, the timing with either count-down.
///
/// The brake meter (the brake trainer, 13 December 2026) is apart from it: a row on top of the HUD (full and mini) with the
/// brake pedal against the green zone of the corner's target trace (BrakeMeterControl, CoachingEngine.BrakeMeterNow): the peak
/// at the brake point, then the bleed-off to the apex. The row is there while the meter is on, so the HUD keeps its height; the
/// meter itself is hidden between braking zones. The VR overlay renders the whole window, so it is in the headset too.
///
/// Every setting saves itself.
/// </summary>
public partial class MainWindow
{
    private const string CountdownJack = "jack", CountdownBeeps = "beeps", CountdownOff = "off";
    private bool _brakeTrainerOn;

    private string CountdownChoice => (CountdownCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? CountdownJack;

    private void CountdownCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_coachingEngine == null || _isRestoringSettings) return;   // during InitializeComponent, or RestoreBrakeTrainer
        ApplyBrakeTrainer();
        SaveUiSetting("countdown", CountdownChoice);
        // Also read by a Linux app of before 0.8.9, which had Jack's words only
        SaveUiSetting("jack_countdown", (CountdownChoice == CountdownJack).ToString());
    }

    private void BrakeTrainerCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_coachingEngine == null || _isRestoringSettings) return;
        ApplyBrakeTrainer();
        SaveUiSetting("brake_trainer", (BrakeTrainerCheck.IsChecked == true).ToString());
    }

    /// <summary>The beeps' volume next to the coaches'; a beep at every step lets the player hear it.</summary>
    private void BeepVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_coachingEngine == null) return;
        int percent = (int)Math.Round(BeepVolume.Value);
        BeepVolumeLabel.Text = $"{percent}%";
        _coachingEngine.BrakeBeepVolume = percent / 100f;
        if (_isRestoringSettings) return;
        _coachingEngine.PreviewBrakeBeep();
        SaveUiSetting("beep_volume", percent.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// From the settings restore: the saved choices. Before 15 December 2026 the beeps were a checkbox under the brake trainer
    /// (on by default with it) that took the count-down over from Jack: the same choice here.
    /// </summary>
    private void RestoreBrakeTrainer()
    {
        bool Saved(string key, bool otherwise) => _localStore.GetCoachSetting(key) is { } value
            ? value.Equals("True", StringComparison.OrdinalIgnoreCase) : otherwise;
        bool meter = Saved("ui_brake_trainer", false);
        string choice = _localStore.GetCoachSetting("ui_countdown")
            ?? (meter && Saved("ui_brake_trainer_sound", true) ? CountdownBeeps
                : Saved("ui_jack_countdown", true) ? CountdownJack : CountdownOff);

        bool restoring = _isRestoringSettings;
        _isRestoringSettings = true;
        try
        {
            BrakeTrainerCheck.IsChecked = meter;
            CountdownCombo.SelectedItem = CountdownCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == choice)
                ?? CountdownCombo.Items[0];
            if (int.TryParse(_localStore.GetCoachSetting("ui_beep_volume"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int volume))
                BeepVolume.Value = Math.Clamp(volume, (int)BeepVolume.Minimum, (int)BeepVolume.Maximum);
        }
        finally { _isRestoringSettings = restoring; }
        ApplyBrakeTrainer();
    }

    private void ApplyBrakeTrainer()
    {
        string choice = CountdownChoice;
        bool beeps = choice == CountdownBeeps;
        _brakeTrainerOn = BrakeTrainerCheck.IsChecked == true;
        if (_coachingEngine != null)
        {
            _coachingEngine.CornerCountdownEnabled = choice == CountdownJack;
            _coachingEngine.BrakeTrainerSound = beeps;
            _coachingEngine.BrakeTrainerEnabled = _brakeTrainerOn || beeps;   // the beeps follow the same target as the meter
        }
        BeepVolumeRow.Visibility = beeps ? Visibility.Visible : Visibility.Collapsed;
        JackCueShiftRow.Visibility = choice == CountdownOff ? Visibility.Collapsed : Visibility.Visible;
        BrakeMeter.State = null;
        BrakeMeter.Visibility = _brakeTrainerOn ? Visibility.Hidden : Visibility.Collapsed;
        ApplyBrakeMeterLayout(_miniHudMode);
    }

    /// <summary>The meter's row in the full or the mini HUD (ApplyMiniLayout): the HUD's own side margins.</summary>
    private void ApplyBrakeMeterLayout(bool mini)
    {
        BrakeMeter.Margin = mini ? new Thickness(8, 4, 6, -3) : new Thickness(12, 6, 12, -4);
        BrakeMeter.Height = mini ? 14 : 16;
    }

    /// <summary>Every HUD frame (UpdateUI): the meter, or hidden outside a braking zone.</summary>
    private void ShowBrakeMeter()
    {
        if (!_brakeTrainerOn) return;
        var state = _coachingEngine?.BrakeMeterNow;
        BrakeMeter.State = state;
        BrakeMeter.Visibility = state != null ? Visibility.Visible : Visibility.Hidden;
    }
}
