using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Voice notes while driving (<see cref="VoiceNoteService"/>): push-to-talk on the note route, or on a voice chat route when you
/// are not in that room (MainWindow.VoiceRoute.cs). Each note keeps the coach lines heard just before it, so a note like "that was not off track" can be matched to
/// the line it is about.
/// </summary>
public partial class MainWindow
{
    private readonly VoiceNoteService _voiceNotes = new();
    private readonly List<(DateTime At, string Coach, string Text)> _heardLines = new();
    private readonly Dictionary<string, string> _lineCoach = new();   // line text -> who said it
    private TelemetryData? _lastTick;

    /// <summary>Called once the window is loaded.</summary>
    private void StartVoiceNotes()
    {
        try
        {
            _voiceNotes.ContextProvider = VoiceNoteContextNow;
            _voiceNotes.OnSaved += (s, e) => Dispatcher.BeginInvoke(() =>
            {
                // A question a coach answered: his answer is in the chat already.
                if (e.Answered == null) ShowChat(L.Get("ui.voicenote.saved", (int)Math.Round(e.Length.TotalSeconds)));
                ShowVoiceNoteCount();
            });
            StartTalkBack();
            _voiceNotes.OnSilent += (s, mic) => Dispatcher.BeginInvoke(() => ShowChat(L.Get("ui.voicenote.silent", mic)));
            _voiceNotes.Start();
            // One talk button for every route: push-to-talk (MainWindow.VoiceRoute.cs)
            StartTalkButtons();
        }
        catch (Exception ex)
        {
            LogAction("VoiceNote", $"start failed: {ex.Message}");
        }
    }

    /// <summary>The routes, the route buttons and "Hey Jack" from the profile's settings (with the other audio settings).</summary>
    private void RestoreVoiceNoteSettings()
    {
        try
        {
            MergeNoteButtonIntoPtt();
            ShowVoiceNoteCount();
            RestoreTalkBackSettings();
            RestoreWakeWordSettings();
        }
        catch (Exception ex)
        {
            LogAction("VoiceNote", $"settings: {ex.Message}");
        }
    }

    /// <summary>A coach line as the coaching engine sends it: who said it.</summary>
    private void RememberCoachLine(string coach, string text)
    {
        lock (_heardLines)
        {
            _lineCoach[text] = coach;
            if (_lineCoach.Count > 200) _lineCoach.Clear();
        }
        // Also as heard: the count-down cues ("Turn 2. 50 percent on the brake") are recorded clips that never pass the voice's
        // OnSpeak, and the line a note was about was missing from it (9 Oct 2026). A spoken line comes back through OnSpeak
        // and then only moves to the moment it was heard.
        RememberHeardLine(text);
    }

    /// <summary>A line as it is heard (the voice starts it, maybe seconds after the coach said it).</summary>
    private void RememberHeardLine(string text)
    {
        lock (_heardLines)
        {
            _lineCoach.TryGetValue(text, out var coach);
            _heardLines.RemoveAll(l => l.Text == text && (DateTime.Now - l.At).TotalSeconds < 60);
            _heardLines.Add((DateTime.Now, coach ?? "", text));
            _heardLines.RemoveAll(l => (DateTime.Now - l.At).TotalMinutes > 3);
            if (_heardLines.Count > 12) _heardLines.RemoveAt(0);
        }
    }

    private VoiceNoteContext VoiceNoteContextNow()
    {
        var now = DateTime.Now;
        var t = _lastTick;
        Dispatcher.Invoke(() =>
        {
            _voiceNotes.InputDevice = InputDeviceCombo.SelectedItem is ComboBoxItem item && item.Tag is int idx ? idx : -1;
            _voiceNotes.InputDeviceName = (InputDeviceCombo.SelectedItem as ComboBoxItem)?.Content?.ToString();
            _voiceNotes.BeepDevice = _ttsService.DeviceNumber;
        });
        var context = new VoiceNoteContext
        {
            Game = _currentGameType.ToString(),
            Track = t == null ? "" : string.IsNullOrEmpty(t.TrackVariation) ? t.TrackName : $"{t.TrackName} {t.TrackVariation}",
            Car = t?.CarName ?? "",
            Session = t?.SessionState.ToString() ?? "",
            Lap = t?.CurrentLap ?? 0,
            LapDistance = t?.LapDistance ?? 0,
            Position = t?.Position ?? 0,
            Language = L.Lang,
        };
        lock (_heardLines)
        {
            foreach (var l in _heardLines.Where(l => (now - l.At).TotalSeconds < 90).TakeLast(6))
                context.RecentLines.Add(new VoiceNoteLine
                {
                    At = l.At, Coach = l.Coach, Text = l.Text, SecondsBefore = Math.Round((now - l.At).TotalSeconds, 1)
                });
        }
        return context;
    }

    // ── Wet or dry: Jack's references (his best runs, the fastest lap on record) are of the same conditions ──
    private const float WetRain = 0.05f;
    private bool _cornerWet;
    private DateTime _cornerWetSince = DateTime.MinValue;

    /// <summary>
    /// Rain that starts or stops in a session loads Jack's references again for the new conditions: on 9 Oct 2026
    /// (Hockenheim, rain all session) he compared every corner with dry runs and a dry record lap. Rain must fall for 90 s
    /// before it is wet, and stay away 180 s before it is dry again (the track needs time to dry); this session's runs of the
    /// other conditions are kept and come back with them (Spa, 18 October: a shower of four minutes).
    /// </summary>
    private void WatchCornerWeather(TelemetryData t)
    {
        if (_currentSessionId <= 0 || t.TrackLength < 500) return;
        bool wet = t.RainDensity > WetRain;
        if (wet == _cornerWet) { _cornerWetSince = DateTime.UtcNow; return; }
        if ((DateTime.UtcNow - _cornerWetSince).TotalSeconds < (wet ? 90 : 180)) return;
        _cornerWet = wet;
        _cornerWetSince = DateTime.UtcNow;
        LogAction("CoachContext", $"now {(wet ? "wet" : "dry")}: loading Jack's references again");
        _coachingEngine.SetCornerWet(wet);
        _ = LoadCornerCoachDataAsync(_memoryReader.GameName ?? "", t.TrackName, t.TrackVariation ?? "", t.CarName, t.TrackLength,
            _currentSessionId, wet);
    }

    private void ShowVoiceNoteCount()
    {
        if (VoiceNoteCountText == null) return;
        VoiceNoteCountText.Text = L.Get("ui.voicenote.count", VoiceNoteService.List().Count);
    }

    private void OpenVoiceNotes_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(VoiceNoteService.Folder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(VoiceNoteService.Folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowChat(ex.Message);
        }
    }
}
