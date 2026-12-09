using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

public partial class MainWindow
{
    private bool _profileSwitching;
    private readonly PitCrewSharp.Services.RecordingProfileSwitch _recordingProfileSwitch = new();

    private void HandleForcedSignOut(string message)
    {
        if (_apiClient.IsLoggedIn) return;
        // Keep the ongoing recording in its original profile until its natural session boundary.
        // Network/AI/voice operations stop immediately; the game can still finish saving this driver's race.
        bool deferred = _recordingProfileSwitch.Request(_recorder?.SessionId ?? 0);
        InvalidateProfileOperations(closeRecording: !deferred);
        if (File.Exists(_credentialsPath)) File.Delete(_credentialsPath);
        if (deferred) UpdateLoginUI(false, null);
        else SwitchToAnonymousStorage(profileInvalidated: true);
        ShowChat(message);
    }

    /// <summary>Runs before changing any profile path. Old async continuations cannot mark the next profile's rows.</summary>
    private void InvalidateProfileOperations(bool closeRecording = true)
    {
        if (IsLoaded) SavePendingNow();
        _profileSwitching = true;
        try
        {
            _profileSync.ChangeProfile();
            _deltaGeneration++; _deltaCombination = ""; _delta.Reset(0);
            foreach (var pending in _pendingSaves.Values) pending.Timer.Stop();
            _pendingSaves.Clear();
            _aiTabSaved = null;
            _coachPromptShown = null;
            _coachPrompts.Clear();
            _renderResponsesGeneration++;
            _wakeWordStart?.Cancel();
            _wakeWord?.Stop();
            _voiceChatManager.StopForIdentityChange(); // Synchronous: the microphone is closed before any network await.
            _voiceChatManager.SetAudioMode(PitCrewSharp.Services.AudioMode.PushToTalk);
            _voiceChatManager.SetMuted(false);
            _voiceChatManager.Ptt.SetKeyboardKeyByName("V");
            _wakeWordOn = false;
            _voiceIdentityStopped = _voiceChatManager.DisconnectSignalingAsync();
            if (closeRecording)
            {
                FinishModeRuns();
                if (_recorder?.SessionId > 0) _recorder.EndSession();
            }
            _aiChatService.ResetProfileSettings();
            _ttsService.Stop();
            foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
                _ttsService.SetCoachVoice(coach, PitCrewSharp.Services.TtsService.DefaultVoiceFor(coach));
            _elevenLabsTts.Configure("");
            _elevenLabsTts.CoachVoices.Clear();
            _customApiTts.Configure("", "", "", "huggingface");
            _customApiTts.CoachVoices.Clear();
            _customVoiceRequest++;
            _ttsService.ExternalVoice = null;
            lock (_cornerCoachSent) _cornerCoachSent.Clear();
            if (IsLoaded)
            {
                _isRestoringSettings = true;
                try
                {
                    ClearCustomApiVoices();
                    WakeWordCheck.IsChecked = false;
                    AudioModeCombo.SelectedIndex = 1;
                    AiApiKeyBox.Password = "";
                    ElevenLabsApiKeyBox.Password = "";
                    CustomApiKeyBox.Password = "";
                    CustomApiUrlBox.Text = "";
                    CustomApiModelBox.Text = "";
                    foreach (var (_, box) in CustomApiVoiceBoxes()) box.Text = "";
                    SelectAiProvider("none");
                    CoachResponsesContainer.Children.Clear();
                }
                finally { _isRestoringSettings = false; }
            }
        }
        finally { _profileSwitching = false; }
    }

    private async Task ReloadProfileSettingsAsync()
    {
        var token = _profileSync.ProfileToken;
        try
        {
            await _aiChatService.LoadSettingsAsync(_aiSettingsPath, token);
            token.ThrowIfCancellationRequested();
            _isRestoringSettings = true;
            try
            {
                OllamaUrlBox.Text = _aiChatService.OllamaUrl;
                SelectAiProvider(_aiChatService.Provider);
                AiCalmLinesCheck.IsChecked = _aiChatService.CalmLines;
                AiTalkBackCheck.IsChecked = _aiChatService.TalkBackAi;
                ElevenLabsApiKeyBox.Password = _aiChatService.ElevenLabsApiKey;
                CustomApiUrlBox.Text = _aiChatService.CustomTtsApiUrl;
                CustomApiKeyBox.Password = _aiChatService.CustomTtsApiKey;
                CustomApiModelBox.Text = _aiChatService.CustomTtsModel;
                _elevenLabsTts.Configure(_aiChatService.ElevenLabsApiKey);
                _elevenLabsTts.CoachVoices.Clear();
                foreach (var kv in _aiChatService.ElevenLabsVoices) _elevenLabsTts.CoachVoices[kv.Key] = kv.Value;
                _customApiTts.Configure(_aiChatService.CustomTtsApiUrl, _aiChatService.CustomTtsApiKey,
                    _aiChatService.CustomTtsModel, _aiChatService.CustomTtsPreset);
                _customApiTts.CoachVoices.Clear();
                foreach (var kv in _aiChatService.CustomTtsVoices) _customApiTts.CoachVoices[kv.Key] = kv.Value;
                ApplyExternalVoice();
                foreach (var (coach, box) in CustomApiVoiceBoxes())
                    box.Text = _aiChatService.CustomTtsVoices.GetValueOrDefault(coach, "");
                LoadVoiceSettings();

                string savedLang = _localStore.GetCoachSetting("coaching_lang") ?? "en";
                if (savedLang == "es-ar") { savedLang = "es"; _localStore.SaveCoachSetting("coaching_lang", "es"); }
                LoadCustomPromptsForLanguage(savedLang);
                if (_langPackManager != null)
                {
                    string userDataPath = _apiClient.IsLoggedIn && !string.IsNullOrEmpty(_apiClient.Username)
                        ? Path.Combine(_pitcrewFolder, "Users",
                            PitCrewSharp.Services.UserFolders.FolderName(_apiClient.Username, Path.Combine(_pitcrewFolder, "Users")), "Data")
                        : Path.Combine(_pitcrewFolder, "Data");
                    _langPackManager.Initialize(userDataPath);
                    _langPackManager.SetLanguage(savedLang);
                    if (savedLang != "en" && _langPackManager.LoadCachedPack(savedLang, _localStore))
                        _responseManager.LoadTranslations(savedLang, _localStore.GetTranslations(savedLang));
                }
                LocalizationService.Instance.SetLanguage(savedLang);
                _responseManager.SetLanguage(savedLang);
                _ttsService.Language = savedLang;
                MoveToPiperDefaultsOnce(savedLang);
                // Showing the profile's language must not switch it a second time: LoadVoiceSettings above lowered the guard,
                // and without it CoachingLang_Changed runs the whole switch again (and asks the server for the lines twice).
                _isRestoringSettings = true;
                for (int i = 0; i < CoachingLangCombo.Items.Count; i++)
                {
                    if (CoachingLangCombo.Items[i] is System.Windows.Controls.ComboBoxItem ci && (string)ci.Tag == savedLang)
                    {
                        CoachingLangCombo.SelectedIndex = i;
                        break;
                    }
                }
                _isRestoringSettings = false;
                LoadUserCoachTexts();
                _ = RefreshCoachTextsFromServerAsync(savedLang);
                UpdateLangUI();
                LoadCoachDataFromLocal(_currentCoachPersona);
                _isRestoringSettings = true; // The nested voice editor restores its own guard.
                ElevenLabsPanel.Visibility = _aiChatService.TtsProvider == "elevenlabs"
                    ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
                CustomApiPanel.Visibility = _aiChatService.TtsProvider == "customapi"
                    ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
                var audioMode = _localStore.GetCoachSetting("ui_audio_mode");
                AudioModeCombo.SelectedIndex = audioMode switch { "mute" => 0, "open" or "openmic" => 2, _ => 1 };
                _voiceChatManager.Ptt.SetKeyboardKeyByName(_localStore.GetCoachSetting("ui_ptt_keyboard_key") ?? "V");
                RestoreWakeWordSettings();
                ApplyCalmMoments();
            }
            finally { _isRestoringSettings = false; }
            AiTabLoaded();
            if (_aiChatService.TtsProvider == "customapi") _ = LoadCustomApiVoicesAsync();
        }
        catch (OperationCanceledException) { }
    }

    private void OnTokenExpired(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                // A queued expiry of an old identity must not sign out a later successful login.
                HandleForcedSignOut(L.Get("ui.sync.session_expired"));
            }
            catch (Exception ex) { LogAction("TokenExpired", ex.Message); }
        });
    }
}
