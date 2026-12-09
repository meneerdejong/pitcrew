using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// "Hey Jack / Carlo / Fred" instead of the note button (WakeWordService, 24 October 2026). A switch with the voice-note
/// settings, kept at once; the listener runs while it is on and talking back can answer (its Whisper installed), on the voice
/// notes' microphone. Off by default: it listens to the microphone all the time.
///
/// Each coach can have words of the driver's own instead of "hey Jack" (10 November 2026, the owner: "it doesn't need to be Hey
/// Jack, Carlo or Fred"): written in the model's word pieces into a keywords file of the app's own (WakeWordService.BuildKeywords).
/// The model is English, so the words must be letters A to Z; an empty box is the coach's own "hey ...".
/// </summary>
public partial class MainWindow
{
    private WakeWordService? _wakeWord;
    private System.Threading.CancellationTokenSource? _wakeWordStart;
    private bool _wakeWordOn;
    private string _wakeWordState = "";
    private readonly Dictionary<string, string> _wakePhrases = new();   // coach → the driver's own words ("" or absent: "hey ...")
    private string? _wakeKeywordsInUse;                                 // what the running listener was made with

    private string WakeKeywordsFile => Path.Combine(AppLog.Folder, WakeWordService.FolderName, "keywords.txt");

    /// <summary>The driver's own wake words for this coach, or null for the coach's "hey ...".</summary>
    private string? WakePhraseOf(string coach)
    {
        lock (_wakePhrases) return _wakePhrases.TryGetValue(coach, out var phrase) && phrase.Length > 0 ? phrase : null;
    }

    private TextBox WakePhraseBox(string coach) => coach switch { "Jack" => WakePhraseJack, "Carlo" => WakePhraseCarlo, _ => WakePhraseFred };

    /// <summary>The keywords for the phrases now, or null with the coach whose words the listener can't hear.</summary>
    private string? WakeKeywords(out string? unusable)
    {
        Dictionary<string, string?> phrases;
        lock (_wakePhrases) phrases = Coaches.ToDictionary(c => c, c => (string?)_wakePhrases.GetValueOrDefault(c));
        if (phrases.Values.All(string.IsNullOrWhiteSpace)) { unusable = null; return WakeWordService.DefaultKeywords; }
        return WakeWordService.BuildKeywords(phrases, WakeWordFolder, out unusable);
    }

    private string WakeWordFolder => Path.Combine(_ttsService.ModelsPath, WakeWordService.FolderName);

    /// <summary>The listener on or off, as the switch, talking back and the microphone say; and the line under the switch.</summary>
    private void ApplyWakeWord()
    {
        if (WakeWordCheck == null) return;
        _wakeWordStart?.Cancel();
        _wakeWordStart?.Dispose();
        _wakeWordStart = null;
        bool installed = _ttsService.ModelsPath.Length > 0 && WakeWordService.IsInstalled(WakeWordFolder);
        bool want = _wakeWordOn && !Replaying && installed && SpeechModelReady;   // "Hey Jack" goes to the coaches whatever the button does
        if (!want)
        {
            _wakeWord?.Stop();
            ShowWakeWordStatus(!_wakeWordOn ? "" : !installed ? "ui.voicenote.wake_word_missing" : "ui.voicenote.wake_word_needs_talkback");
            return;
        }
        var keywords = WakeKeywords(out var unusable);
        if (keywords == null)
        {
            _wakeWord?.Stop();
            ShowWakeWordStatus("ui.voicenote.wake_phrase_unusable", unusable!);
            return;
        }
        if (_wakeWord != null && keywords != _wakeKeywordsInUse)
        {
            // Other words: a spotter made with them (the model loads once per listener)
            _wakeWord.Dispose();
            _wakeWord = null;
        }
        if (_wakeWord == null)
        {
            string? file = null;
            if (keywords != WakeWordService.DefaultKeywords)
            {
                try { WakeWordService.WriteKeywordsFile(WakeKeywordsFile, keywords); file = WakeKeywordsFile; }
                catch (Exception ex)
                {
                    LogAction("WakeWord", $"keywords file: {ex.Message}");
                    ShowWakeWordStatus("ui.voicenote.wake_word_mic");
                    return;
                }
            }
            _wakeKeywordsInUse = keywords;
            LogAction("WakeWord", $"listening for {string.Join(", ", Coaches.Select(c => $"{c}: {WakePhraseOf(c) ?? "hey " + c}"))}");
            _wakeWord = new WakeWordService(_voiceNotes, WakeWordFolder)
            {
                CoachSpeech = () => (_ttsService.IsSpeaking, _ttsService.SecondsSinceSpeechEnded),
                Keywords = keywords,
                KeywordsFile = file,
            };
            _wakeWord.OnWoken += coach => Dispatcher.BeginInvoke(() => LogAction("WakeWord", $"note for {coach}"));
            _wakeWord.OnFailed += _ => Dispatcher.BeginInvoke(() => ShowWakeWordStatus("ui.voicenote.wake_word_mic"));
        }
        _wakeWord.InputDevice = InputDeviceCombo.SelectedItem is ComboBoxItem item && item.Tag is int idx ? idx : -1;
        _wakeWord.InputDeviceName = (InputDeviceCombo.SelectedItem as ComboBoxItem)?.Content?.ToString();
        var wake = _wakeWord;
        var start = _wakeWordStart = new System.Threading.CancellationTokenSource();
        var startToken = start.Token;
        Task.Run(() =>
        {
            bool listening = wake.Start(startToken);
            Dispatcher.BeginInvoke(() =>
            {
                if (!startToken.IsCancellationRequested)
                    ShowWakeWordStatus(listening ? "ui.voicenote.wake_word_listening" : "ui.voicenote.wake_word_mic");
            });
        });
    }

    /// <summary>Another microphone: the listener starts again on it.</summary>
    private void RestartWakeWord()
    {
        if (_wakeWord?.IsListening != true) return;
        _wakeWord.Stop();
        ApplyWakeWord();
    }

    private void ShowWakeWordStatus(string key, string? arg = null)
    {
        _wakeWordState = key;
        if (WakeWordStatusText == null) return;
        WakeWordStatusText.Text = key.Length == 0 ? ""
            : key == "ui.voicenote.wake_word_listening"
                ? L.Get("ui.voicenote.wake_word_listening_for", string.Join(" · ", Coaches.Select(c => $"\"{WakePhraseOf(c) ?? "hey " + c}\"")))
            : arg != null ? L.Get(key, arg) : L.Get(key);
        WakeWordStatusText.Visibility = key.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>The switch from the profile's settings (with the other voice-note settings); the listener once the microphone
    /// list is filled in.</summary>
    private void RestoreWakeWordSettings()
    {
        _wakeWordOn = _localStore.GetCoachSetting("ui_voicenote_wake_word") == "true";
        WakeWordCheck.IsChecked = _wakeWordOn;
        lock (_wakePhrases)
            foreach (var coach in Coaches)
                _wakePhrases[coach] = (_localStore.GetCoachSetting($"ui_wake_phrase_{coach.ToLowerInvariant()}") ?? "").Trim();
        foreach (var coach in Coaches)
        {
            var box = WakePhraseBox(coach);
            box.Text = WakePhraseOf(coach) ?? "";
            SetPlaceholder(box, "hey " + coach);
        }
        WakePhrasePanel.IsEnabled = _wakeWordOn;
        Dispatcher.BeginInvoke(ApplyWakeWord);
    }

    private void WakeWord_Changed(object sender, RoutedEventArgs e)
    {
        if (_isRestoringSettings || WakeWordCheck == null) return;
        _wakeWordOn = WakeWordCheck.IsChecked == true;
        WakePhrasePanel.IsEnabled = _wakeWordOn;
        SaveUiSetting("voicenote_wake_word", _wakeWordOn ? "true" : "false");
        LogAction("WakeWord", _wakeWordOn ? "on" : "off");
        ShowTalkRouteHint();   // the speech model's download shows with it
        ApplyWakeWord();
    }

    /// <summary>A phrase is kept when the box is left or Enter is pressed (it saves itself, MainWindow.AutoSave).</summary>
    private void WakePhrase_LostFocus(object sender, RoutedEventArgs e) => KeepWakePhrase(sender as TextBox);

    private void WakePhrase_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        KeepWakePhrase(sender as TextBox);
    }

    private void KeepWakePhrase(TextBox? box)
    {
        if (box is not { Tag: string coach } || _isRestoringSettings) return;
        string phrase = string.Join(' ', box.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        // The coach's own "hey ..." typed in: that is the default, not words of the driver's own
        if (phrase.Equals("hey " + coach, StringComparison.OrdinalIgnoreCase)) phrase = "";
        box.Text = phrase;
        lock (_wakePhrases)
        {
            if (_wakePhrases.GetValueOrDefault(coach, "") == phrase) return;
            _wakePhrases[coach] = phrase;
        }
        SaveUiSetting($"wake_phrase_{coach.ToLowerInvariant()}", phrase);
        LogAction("WakeWord", $"{coach}: {(phrase.Length == 0 ? "hey " + coach : phrase)}");
        ApplyWakeWord();
    }

    /// <summary>The coach's default words, grey in an empty box.</summary>
    private static void SetPlaceholder(TextBox box, string text)
    {
        var hint = new System.Windows.Media.VisualBrush(new TextBlock
        {
            Text = text, FontSize = box.FontSize, Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x60, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(4, 2, 0, 0),
        })
        { Stretch = System.Windows.Media.Stretch.None, AlignmentX = System.Windows.Media.AlignmentX.Left };
        var normal = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF));
        void Show() => box.Background = box.Text.Length == 0 && !box.IsKeyboardFocused ? hint : normal;
        box.TextChanged += (_, _) => Show();
        box.GotKeyboardFocus += (_, _) => Show();
        box.LostKeyboardFocus += (_, _) => Show();
        Show();
    }
}
