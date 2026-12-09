using System.Windows;
using System.Windows.Input;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// The fourth place the voice button can talk to: the game's own chat (7 November 2026). Hold the button and say the message;
/// PitCrew opens the game's chat with the key the player chose (C in Le Mans Ultimate), types what Whisper heard and sends it
/// with Enter. Until 10 November it first asked "send it?" and waited for a spoken yes; the owner tried it in the game and
/// wanted it sent straight away.
/// </summary>
public partial class MainWindow
{
    private int _gameChatKey;                 // virtual key; 0 = not chosen
    private bool _gameChatChoosingKey;

    private void RestoreGameChatKey()
    {
        _gameChatKey = int.TryParse(_localStore.GetCoachSetting("ui_game_chat_key"), out int vk) ? vk : 0;
        ShowGameChatKey();
    }

    private void ShowGameChatKey()
    {
        if (GameChatKeyText == null) return;
        GameChatKeyText.Text = _gameChatKey == 0 ? L.Get("ui.game_chat.key_none")
            : L.Get("ui.game_chat.key", KeyInterop.KeyFromVirtualKey(_gameChatKey).ToString());
        GameChatPanel.Visibility = _talkRoute == TalkRoute.GameChat ? Visibility.Visible : Visibility.Collapsed;
    }

    private void GameChatChooseKey_Click(object sender, RoutedEventArgs e)
    {
        _gameChatChoosingKey = true;
        GameChatKeyText.Text = L.Get("ui.game_chat.press");
        PreviewKeyDown -= GameChatKeyChosen;
        PreviewKeyDown += GameChatKeyChosen;
    }

    private void GameChatKeyChosen(object sender, KeyEventArgs e)
    {
        if (!_gameChatChoosingKey) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.None or Key.ImeProcessed) return;
        e.Handled = true;
        _gameChatChoosingKey = false;
        PreviewKeyDown -= GameChatKeyChosen;
        if (key != Key.Escape)
        {
            _gameChatKey = KeyInterop.VirtualKeyFromKey(key);
            SaveUiSetting("game_chat_key", _gameChatKey.ToString());
            LogAction("GameChatKey", key.ToString());
        }
        ShowGameChatKey();
    }

    /// <summary>On the note's worker thread: types the message in the game's chat and sends it. Null when this is not ours.</summary>
    private VoiceNoteHeard? GameChatHeard(float[] samples, int rate)
    {
        string lang = L.Lang;
        if (!_speechRecognizer.IsInstalled(lang))
        {
            Dispatcher.BeginInvoke(() => ShowChat(L.Get("ui.game_chat.no_model")));
            return null;
        }
        string heard = _speechRecognizer.Transcribe(samples, rate, lang).Trim();

        if (heard.Length == 0) { Dispatcher.BeginInvoke(() => ShowChat(L.Get("ui.game_chat.not_heard"))); return null; }
        if (_gameChatKey == 0) { Dispatcher.BeginInvoke(() => ShowChat(L.Get("ui.game_chat.no_key"))); return new VoiceNoteHeard(heard, null); }
        if (!GameChatTyper.SomethingElseInFront(out _))
        {
            Dispatcher.BeginInvoke(() => ShowChat(L.Get("ui.game_chat.no_game")));
            return new VoiceNoteHeard(heard, null);
        }

        GameChatTyper.OpenAndType(_gameChatKey, heard);
        System.Threading.Thread.Sleep(80);   // the last characters reach the chat box before Enter does
        GameChatTyper.Enter();
        LogAction("GameChat", $"sent \"{heard}\"");
        Dispatcher.BeginInvoke(() => ShowChat(L.Get("ui.game_chat.sent", heard)));
        return new VoiceNoteHeard(heard, "game chat sent");
    }
}
