using System.Windows;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// The Voice Lab (VoiceLabWindow): record the coach lines in your own voice, train a voice on your own graphics card,
/// let a coach speak with it, share it. Opened from Coach settings > voice, under "custom voice".
/// </summary>
public partial class MainWindow
{
    private VoiceLabWindow? _voiceLab;

    private void OpenVoiceLab_Click(object sender, RoutedEventArgs e)
    {
        if (_voiceLab is { IsLoaded: true })
        {
            _voiceLab.Activate();
            return;
        }
        var host = new VoiceLabHost(
            _apiClient,
            () => _memoryReader?.IsConnected == true,
            ImportLabVoice,
            id => _voiceManager.IsAvailable(id),
            UseLabVoiceForCoach,
            _ttsService.VoicesPath,
            _localStore.GetCoachSetting("coaching_lang") ?? "en");
        _voiceLab = new VoiceLabWindow(host) { Owner = this };
        _voiceLab.Closed += (_, _) => _voiceLab = null;
        _voiceLab.Show();
        LogAction("VoiceLab", "Opened");
    }

    private (bool Ok, string VoiceId, string Error) ImportLabVoice(string onnxPath)
    {
        var ok = _voiceManager.ImportVoice(onnxPath, out var voiceId);
        LogAction("VoiceLab", ok ? $"Imported {voiceId}" : $"Import of {onnxPath} refused: {_voiceManager.LastError}");
        if (ok && _currentCoachSubTab == 2) LoadCoachTtsVoice();
        return (ok, voiceId, _voiceManager.LastError);
    }

    /// <summary>The coach speaks with the voice from now on (saved like a choice in the voice list), and says hello.</summary>
    private async void UseLabVoiceForCoach(string coach, string voiceId)
    {
        _ttsService.SetCoachVoice(coach, VoiceTag(voiceId));
        await _aiChatService.SaveSettingsAsync(_aiSettingsPath, GetCurrentCoachVoices());
        if (_currentCoachSubTab == 2) LoadCoachTtsVoice();
        LogAction("VoiceLab", $"{coach} speaks with {voiceId}");
        _ttsService.Speak(VoiceTestText(coach), coach);
    }
}
