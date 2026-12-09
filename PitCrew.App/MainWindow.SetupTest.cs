using System.Windows;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Services;

namespace PitCrewSharp.App;

/// <summary>
/// The setup test card on Carlo's tab (9 December 2026, text in <see cref="SetupTestCard"/>): which change Carlo advised,
/// whether PitCrew saw it go into the car, how far the measuring is, and the verdict with what it rests on. The last verdict
/// stays on the card between runs of the app (ui_setup_test_last).
/// </summary>
public partial class MainWindow
{
    private const string SetupTestSetting = "ui_setup_test_last";

    private void InitSetupTest()
    {
        try
        {
            if (_localStore.GetCoachSetting(SetupTestSetting) is { Length: > 0 } last)
            {
                var parts = last.Split('\u001F');
                SetupTestText.Text = parts[0];
                ShowSetupTestCorners(parts.Length > 1 ? parts[1] : "");
            }
        }
        catch (Exception ex)
        {
            LogAction("SetupTestLoadError", ex.Message);
        }
        _coachingEngine.OnSetupTest += (_, test) => Dispatcher.BeginInvoke(() => ShowSetupTest(test));
    }

    /// <summary>What Jack's current focus rests on, on his tab (Services/JackEvidenceCard): a new focus, or a pass of it.</summary>
    private void InitJackEvidence() =>
        _coachingEngine.OnJackEvidence += (_, _) => Dispatcher.BeginInvoke(() =>
            DashJackEvidenceText.Text = JackEvidenceCard.Text(_coachingEngine.JackEvidence, _coachingEngine.JackEvidenceSince));

    private void ShowSetupTest(SetupTest test)
    {
        var (main, corners) = SetupTestCard.Text(test, _coachingEngine.CarloPhrases);
        SetupTestText.Text = main;
        ShowSetupTestCorners(corners);
        if (test.State != SetupTestState.Done) return;
        try { _localStore.SaveCoachSetting(SetupTestSetting, main + '\u001F' + corners); }
        catch (Exception ex) { LogAction("SetupTestSaveError", ex.Message); }
    }

    private void ShowSetupTestCorners(string text)
    {
        SetupTestCornersText.Text = text;
        SetupTestCornersText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }
}
