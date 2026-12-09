using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace PitCrewSharp.App;

/// <summary>
/// Every setting is kept the moment it changes (24 October 2026, the owner: "I want it to save everywhere automatically").
/// The Save buttons of the AI tab, the cloud voices, the coach editor, VR and the display name are gone: a provider picked
/// but never saved had left the coaches without AI, and Codex questions became notes. Typing (a key, a URL, a model) is
/// saved after a short pause, a line of the coach editor and the display name when they are left, a switch or a slider at
/// once. Nothing is saved while PitCrew itself fills a tab in (_isRestoringSettings, or before the tab was loaded): what a
/// control shows then is not the driver's choice (the voice chat devices were overwritten that way on every start).
/// </summary>
public partial class MainWindow
{
    /// <summary>Typing is saved after this pause; a later key starts the wait again.</summary>
    private const double TypingPauseSeconds = 0.8;

    private readonly Dictionary<string, (DispatcherTimer Timer, Action Save)> _pendingSaves = new();

    /// <summary>Runs <paramref name="save"/> once the changes to <paramref name="what"/> have paused.</summary>
    private void SaveSoon(string what, Action save, double seconds = TypingPauseSeconds)
    {
        if (!_pendingSaves.TryGetValue(what, out var pending))
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (_pendingSaves.TryGetValue(what, out var current) && ReferenceEquals(current.Timer, timer)) current.Save();
            };
            pending = (timer, save);
        }
        _pendingSaves[what] = (pending.Timer, save);
        pending.Timer.Stop();
        pending.Timer.Start();
    }

    /// <summary>What still waits for its pause is saved now, and the line being edited (the settings closed, PitCrew closing).</summary>
    private void SavePendingNow()
    {
        foreach (var (timer, save) in _pendingSaves.Values.Where(p => p.Timer.IsEnabled).ToList())
        {
            timer.Stop();
            try { save(); }
            catch (Exception ex) { LogAction("AutoSave", $"failed: {ex.Message}"); }
        }
        // A box that still has the keyboard does not get its LostFocus when the panel closes
        SaveCoachPromptIfChanged();
        SaveCoachLinesIfChanged();
        SaveDisplayNameIfChanged();
    }

    /// <summary>At start, after InitializeComponent: the controls that save themselves. Attached here, not in the XAML, so the
    /// XAML's own default values never fire them.</summary>
    private void StartAutoSave()
    {
        // The AI tab (the provider list and the key box call AiTabChanged from their own handlers)
        AiModelCombo.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => AiTabChanged()));
        AiModelCombo.SelectionChanged += (_, _) => AiTabChanged();
        OllamaUrlBox.TextChanged += (_, _) => AiTabChanged();
        AiCalmLinesCheck.Click += (_, _) => AiTabChanged();
        AiTalkBackCheck.Click += (_, _) => AiTabChanged();

        // The cloud voices
        ElevenLabsApiKeyBox.PasswordChanged += (_, _) =>
        {
            if (!_isRestoringSettings) SaveSoon("elevenlabs", () => _ = SaveElevenLabsKeyAsync(), 1.0);
        };
        CustomApiUrlBox.TextChanged += (_, _) => CustomApiChanged();
        CustomApiModelBox.TextChanged += (_, _) => CustomApiChanged();
        CustomApiKeyBox.PasswordChanged += (_, _) => CustomApiChanged();

        // The coach editor: the prompt when it is left (the lines: CreateResponseRow)
        CoachPromptBox.LostFocus += (_, _) => SaveCoachPromptIfChanged();

        // VR (the overlay switch saved itself already; the sliders call VrTabChanged)
        VrDashboardCheck.Click += (_, _) => VrTabChanged();
        VrAutoAudioCheck.Click += (_, _) => VrTabChanged();

        // The display name, on the server, when the box is left (and on Enter)
        DisplayNameBox.LostFocus += (_, _) => SaveDisplayNameIfChanged();
    }

    // ── The AI tab ──

    /// <summary>The AI tab as it was last saved or filled in from the saved settings; null before that.</summary>
    private string? _aiTabSaved;

    private string AiTabNow() => string.Join("\n", GetSelectedAiProvider(), AiModelCombo.Text.Trim(), AiApiKeyBox.Password,
        OllamaUrlBox.Text.Trim(), AiCalmLinesCheck.IsChecked == true, AiTalkBackCheck.IsChecked == true);

    /// <summary>After the saved AI settings are in the tab: from now on a change is the driver's.</summary>
    private void AiTabLoaded() => _aiTabSaved = AiTabNow();

    private void AiTabChanged()
    {
        if (_aiTabSaved == null || _isRestoringSettings) return;
        SaveSoon("ai", () =>
        {
            if (AiTabNow() != _aiTabSaved) _ = SaveAiSettingsAsync();
        });
    }

    // ── Custom TTS API ──

    private void CustomApiChanged()
    {
        if (_isRestoringSettings || _aiChatService == null) return;
        ClearCustomApiVoices();
        SaveSoon("customapi", () => _ = SaveCustomApiAsync(), 1.0);
    }

    // ── VR ──

    /// <summary>The VR tab shows the saved VR settings (InitializeVrSettings): from now on a change is the driver's.</summary>
    private bool _vrTabLoaded;

    private void VrTabChanged()
    {
        if (!_vrTabLoaded || _isRestoringSettings) return;
        SaveSoon("vr", SaveVrSettings, 0.5);
    }

    // ── The display name ──

    private void SaveDisplayNameIfChanged()
    {
        if (DisplayNameBox == null) return;
        if (DisplayNameBox.Text.Trim() == _displayNameShown) return;
        _displayNameShown = DisplayNameBox.Text.Trim();   // tried once; a refused name is shown in the status line
        SaveDisplayName();
    }
}
