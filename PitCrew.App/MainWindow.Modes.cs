using System;
using System.Windows;
using System.Windows.Controls;

using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// De HUD-modus: race (rondedelta, gaten, brandstof), drift (ketting en punten), destructie
/// (sloop en stunts, voor monstertrucks) of rally (proeftijd, tussentijden, staat van de auto).
/// Elke modus heeft een paneel in de volle HUD (kolom 9) en een blok in de mini-HUD (boven de
/// pedalen). Automatisch kiest per game en auto: BeamNG drift, of destructie als de wielen zo
/// groot zijn als die van een monstertruck; DiRT Rally 2.0 en Richard Burns Rally rally; de andere
/// games race. De speler kan altijd zelf kiezen: in de instellingen of met de modusknop in de HUD,
/// die de modi rondloopt.
/// </summary>
public partial class MainWindow
{
    private enum HudModeSetting { Auto = 0, Race = 1, Drift = 2, Destruction = 3, Rally = 4 }
    private enum HudMode { Race, Drift, Destruction, Rally }

    /// <summary>Wielstraal (m) vanaf waar het een monstertruck is: 66"-banden zijn ~0,84 m.</summary>
    private const float MonsterWheelRadius = 0.7f;

    private HudModeSetting _hudModeSetting = HudModeSetting.Auto;
    private HudMode? _hudModeShown;
    private bool _hudModeShownMini;
    private bool _hudModeShownAuto;

    private HudMode EffectiveHudMode => _hudModeSetting switch
    {
        HudModeSetting.Race => HudMode.Race,
        HudModeSetting.Drift => HudMode.Drift,
        HudModeSetting.Destruction => HudMode.Destruction,
        HudModeSetting.Rally => HudMode.Rally,
        _ => AutoHudMode(),
    };

    private HudMode AutoHudMode() => _currentGameType switch
    {
        // Een rallymissie van BeamNG (de koppeling met PCB4 meldt de proef): de rally-HUD.
        "BNG" when _memoryReader is IRallyStageSource { TimesStages: true } => HudMode.Rally,
        // Een race van het spel met ronden (Time Trials): de race-HUD.
        "BNG" when _memoryReader is BeamNGUdpReader { InGameRace: true } => HudMode.Race,
        "BNG" => (_memoryReader as IVehicleStateSource)?.WheelRadius >= MonsterWheelRadius
            ? HudMode.Destruction : HudMode.Drift,
        // Rallycross in DiRT Rally 2.0 is rondjes rijden: de race-HUD.
        "DR2" or "RBR" or "ACR" => _memoryReader is IRallyStageSource { TimesStages: false } ? HudMode.Race : HudMode.Rally,
        _ => HudMode.Race,
    };

    // ─── instelling ───────────────────────────────────────────────────────

    // In de volgorde van HudModeSetting.
    private static readonly string[] HudModeKeys = { "ui.drift.mode_auto", "ui.drift.mode_race", "ui.drift.mode_drift",
                                                      "ui.drift.mode_destruction", "ui.drift.mode_rally" };

    private void FillDriftModeCombo()
    {
        if (DriftModeCombo.Items.Count > 0) return;
        foreach (var key in HudModeKeys)
            DriftModeCombo.Items.Add(new ComboBoxItem { Content = L.Get(key) });
        DriftModeCombo.SelectedIndex = (int)_hudModeSetting;
    }

    /// <summary>Na een taalwissel: de keuzes in de instellingen en de tooltip van de modusknop.</summary>
    private void RelabelHudModes()
    {
        if (DriftModeCombo.Items.Count == HudModeKeys.Length)
        {
            for (int i = 0; i < HudModeKeys.Length; i++)
                if (DriftModeCombo.Items[i] is ComboBoxItem item) item.Content = L.Get(HudModeKeys[i]);
            // Het gekozen item staat als kopie in het vak: opnieuw kiezen om dat te verversen.
            _isRestoringSettings = true;
            try
            {
                DriftModeCombo.SelectedIndex = -1;
                DriftModeCombo.SelectedIndex = (int)_hudModeSetting;
            }
            finally
            {
                _isRestoringSettings = false;
            }
        }
        if (_hudModeShown is { } mode) LabelHudModeButton(mode, _hudModeSetting == HudModeSetting.Auto);
    }

    private void LabelHudModeButton(HudMode mode, bool auto)
    {
        HudModeButton.Content = ModeGlyph(mode);
        HudModeButton.Opacity = auto ? 0.6 : 1.0;
        HudModeButton.ToolTip = auto
            ? L.Get("ui.mode.tooltip_auto", ModeName(mode))
            : L.Get("ui.mode.tooltip", ModeName(mode));
    }

    private void RestoreDriftModeSetting()
    {
        var saved = _localStore.GetCoachSetting("ui_drift_mode");
        if (saved != null && int.TryParse(saved, out var index) && Enum.IsDefined(typeof(HudModeSetting), index))
            _hudModeSetting = (HudModeSetting)index;
        _isRestoringSettings = true;
        try
        {
            FillDriftModeCombo();
            DriftModeCombo.SelectedIndex = (int)_hudModeSetting;
        }
        finally
        {
            _isRestoringSettings = false;
        }
        ApplyHudModeVisibility();
    }

    private void DriftModeCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_debugRecorder == null || _isRestoringSettings || DriftModeCombo.SelectedIndex < 0) return;
        SetHudModeSetting((HudModeSetting)DriftModeCombo.SelectedIndex, fromHud: false);
    }

    /// <summary>De modusknop in de HUD: automatisch, race, drift, destructie, rally, en weer rond.</summary>
    private void HudModeButton_Click(object sender, RoutedEventArgs e)
    {
        var next = (HudModeSetting)(((int)_hudModeSetting + 1) % 5);
        SetHudModeSetting(next, fromHud: true);
    }

    private void SetHudModeSetting(HudModeSetting setting, bool fromHud)
    {
        _hudModeSetting = setting;
        SaveUiSetting("drift_mode", ((int)setting).ToString());
        LogAction("HudMode", $"{setting}{(fromHud ? " (HUD)" : "")}");
        if (fromHud && DriftModeCombo.Items.Count > 0)
        {
            _isRestoringSettings = true;
            try { DriftModeCombo.SelectedIndex = (int)setting; }
            finally { _isRestoringSettings = false; }
        }
        ApplyHudModeVisibility();
        if (fromHud)
        {
            var mode = EffectiveHudMode;
            ShowChat(setting == HudModeSetting.Auto
                ? L.Get("ui.mode.switched_auto", ModeName(mode))
                : L.Get("ui.mode.switched", ModeName(mode)));
        }
    }

    private static string ModeName(HudMode mode) => L.Get(mode switch
    {
        HudMode.Drift => "ui.drift.mode_drift",
        HudMode.Destruction => "ui.drift.mode_destruction",
        HudMode.Rally => "ui.drift.mode_rally",
        _ => "ui.drift.mode_race",
    });

    private static string ModeGlyph(HudMode mode) => mode switch
    {
        HudMode.Drift => "🌀",
        HudMode.Destruction => "💥",
        HudMode.Rally => "⛰",
        _ => "🏁",
    };

    // ─── HUD ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Het paneel van de modus in kolom 9 (volle HUD) of het blok boven de pedalen (mini-HUD);
    /// de rest dicht. Goedkoop als er niets veranderde: elke tik aangeroepen.
    /// </summary>
    private void ApplyHudModeVisibility()
    {
        var mode = EffectiveHudMode;
        bool auto = _hudModeSetting == HudModeSetting.Auto;
        if (_hudModeShown == mode && _hudModeShownMini == _miniHudMode && _hudModeShownAuto == auto) return;
        bool modeChanged = _hudModeShown != mode;
        _hudModeShown = mode;
        _hudModeShownMini = _miniHudMode;
        _hudModeShownAuto = auto;

        bool full = !_miniHudMode;
        Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        HudCol9.Visibility = Show(full && mode == HudMode.Race);
        DriftPanel.Visibility = Show(full && mode == HudMode.Drift);
        DestructionPanel.Visibility = Show(full && mode == HudMode.Destruction);
        RallyPanel.Visibility = Show(full && mode == HudMode.Rally);
        MiniTimerPanel.Visibility = Show(_miniHudMode && mode == HudMode.Race);
        MiniDriftPanel.Visibility = Show(_miniHudMode && mode == HudMode.Drift);
        MiniDestructionPanel.Visibility = Show(_miniHudMode && mode == HudMode.Destruction);
        MiniRallyPanel.Visibility = Show(_miniHudMode && mode == HudMode.Rally);

        LabelHudModeButton(mode, auto);
        if (full) FitFullWidth();   // each mode's panel in column 9 has its own width (MainWindow.HudRail.cs)

        if (modeChanged)
        {
            if (mode == HudMode.Drift) ResetDriftPanel();
            if (mode == HudMode.Destruction) ResetDestructionPanel();
            if (mode == HudMode.Rally) ResetRallyPanel();
            LogAction("HudModeShown", mode.ToString());
        }
    }

    /// <summary>Per tik, na HandleSession: de modus bijwerken en de telling van elke modus laten lopen.</summary>
    private void UpdateModes(TelemetryData t)
    {
        ApplyHudModeVisibility();
        var mode = EffectiveHudMode;
        UpdateDrift(t, mode == HudMode.Drift);
        UpdateDestruction(t, mode == HudMode.Destruction);
        UpdateRally(t, mode == HudMode.Rally);
    }

    /// <summary>Alles afsluiten wat loopt (bij het sluiten van de app).</summary>
    private void FinishModeRuns()
    {
        try { FinishDriftRun(); } catch (Exception ex) { LogAction("DriftRunCloseError", ex.Message); }
        try { FinishDestructionRun(); } catch (Exception ex) { LogAction("DestructionRunCloseError", ex.Message); }
        try { EndRallySession(); } catch (Exception ex) { LogAction("RallyCloseError", ex.Message); }
    }
}
