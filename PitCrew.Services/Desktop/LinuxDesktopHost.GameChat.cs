using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

/// <summary>
/// The fourth place the voice button talks to on Linux too: the game's own chat (Windows: PitCrew.App/MainWindow.GameChat.cs). Hold
/// the button and say the message; PitCrew opens the game's chat with the chosen key, types what was heard and sends it with Enter
/// straight away, as on Windows since 10 November 2026 (before, it asked for a yes first). Typing goes through X11 (<see cref="X11ChatTyper"/>).
/// </summary>
public sealed partial class LinuxDesktopHost
{
    public static bool GameChatAvailable => X11ChatTyper.Available;

    private void Say(string message)
    {
        lock (_state) if (!_disposed) AddMessage("PitCrew", message);
        Notify();
    }

    /// <summary>On the note's worker thread: the message to type and send.</summary>
    private VoiceNoteHeard? GameChatHeard(SpeechRecognizer recognizer, float[] samples, int rate, string language, CancellationToken profile)
    {
        if (!recognizer.IsInstalled(language)) { Say(L.Get("ui.game_chat.no_model")); return null; }
        string heard = recognizer.Transcribe(samples, rate, language).Trim();
        if (profile.IsCancellationRequested) return null;

        if (heard.Length == 0) { Say(L.Get("ui.game_chat.not_heard")); return null; }
        string key = Settings.GameChatKey;
        if (key.Length == 0) { Say(L.Get("ui.game_chat.no_key")); return new VoiceNoteHeard(heard, null); }
        if (!X11ChatTyper.Available || !X11ChatTyper.SomethingElseInFront(out var front))
        {
            Say(L.Get("ui.game_chat.no_game"));
            return new VoiceNoteHeard(heard, null);
        }
        if (!X11ChatTyper.OpenAndType(key, heard)) { Say(L.Get("ui.game_chat.no_game")); return new VoiceNoteHeard(heard, null); }

        Thread.Sleep(80);
        X11ChatTyper.Enter();
        Log($"GameChat: sent \"{heard}\" in {front}");
        Say(L.Get("ui.game_chat.sent", heard));
        return new VoiceNoteHeard(heard, "game chat sent");
    }
}
