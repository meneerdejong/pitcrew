using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private LinuxVrOverlayService _vr = new();
    private readonly VrSettings _vrPreferences;
    private readonly VrHudView _vrHud = new();
    private readonly VrSurfaceCapture _vrHudCapture = new(), _vrDashboardCapture = new();
    private readonly DispatcherTimer _vrTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly DispatcherTimer _vrSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly TextBlock _vrStatus = new() { TextWrapping = TextWrapping.Wrap };
    private VrPointerBridge _vrPointer = null!;
    private CancellationTokenRegistration _vrProfileRegistration;
    private CancellationToken _vrProfile;
    private volatile bool _vrPublishing;
    private bool _vrTickBusy, _vrOptionsDirty = true, _vrSettingsDirty;
    private bool _vrDashboardWasShown;
    private bool _vrQuitHandled;
    private long _vrBindingRevision, _vrDashboardGeneration, _vrLayoutRevision;
    private DateTime _vrNextAttempt, _vrLastDashboard;
    private PixelSize _vrDashboardPixels;
    private Size _vrDashboardDips;
    private string _vrCoachLine = "";
    private TextBox? _vrKeyboardField;
    private CancellationToken _vrKeyboardProfile;
    private long _vrKeyboardGeneration;
    private long _vrKeyboardRequestId, _vrKeyboardSequence;
    private long _vrAccountBlankRequest;
    private bool _vrKeyboardWasSecret;
    private long _vrClearedGeneration, _vrLastHudRevision;
    private bool _vrDashboardDirty = true;
    private DateTime _vrOptionsRetry, _vrDashboardAnimateUntil;
    private long _vrAcknowledgedLayoutRevision;

    private void InitializeVr()
    {
        _vr.StatusChanged += OnVrStatus;
        _vr.DashboardInput += OnVrDashboardInput;
        _vr.KeyboardResult += OnVrKeyboardResult;
        _vr.DashboardFrameSubmitted += OnVrDashboardFrameSubmitted;
        _vrPointer.TextBoxSelected = OpenVrKeyboard;
        _vrSaveTimer.Tick += (_, _) => TryAction(SaveVrPreferences);
        _vrTimer.Tick += async (_, _) => await VrTickAsync();
        _editFlushers.Add(_ =>
        {
            try { SaveVrPreferences(); }
            catch (IOException error) { System.Diagnostics.Debug.WriteLine(error.Message); }
            return Task.CompletedTask;
        });
        _translations.Add(RefreshVrStatus);
        SizeChanged += (_, _) => InvalidateVrLayout();
        PropertyChanged += (_, change) => { if (change.Property == WindowStateProperty) InvalidateVrLayout(); };
        LayoutUpdated += (_, _) => _vrDashboardDirty = true;
    }

    private Control VrPage()
    {
        CheckBox MachineCheck(string key, string name, Func<bool> get, Action<bool> set)
        {
            var box = new CheckBox { Name = name, IsChecked = get() };
            _translations.Add(() => box.Content = UiLabel(key)); box.Content = UiLabel(key);
            box.IsCheckedChanged += (_, _) =>
            {
                if (_closing) return;
                set(box.IsChecked == true); VrPreferencesChanged();
            };
            return box;
        }
        Control Position(string key, string name, float minimum, float maximum, Func<float> get, Action<float> set)
        {
            var value = new TextBlock { MinWidth = 55, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            var slider = new Slider { Name = name, Minimum = minimum, Maximum = maximum, Value = get(), Width = 330 };
            void Caption() => value.Text = slider.Value.ToString("0.00", L.Culture);
            slider.PropertyChanged += (_, change) =>
            {
                if (change.Property != Slider.ValueProperty) return;
                Caption(); if (_closing) return;
                set((float)slider.Value); VrPreferencesChanged();
            };
            Caption(); _translations.Add(Caption);
            return Stack(Label(key), Row(slider, value));
        }
        var preview = new Viewbox { Child = _vrHud, Stretch = Stretch.Uniform, MaxWidth = VrHudView.SurfaceWidth,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
        return Scroll(Stack(
            Section("x.vr_overlay", Label("ui.linux.vr_runtime_hint"),
                MachineCheck("x.enable_vr_overlay", "vr_enabled", () => _vrPreferences.Enabled, x => _vrPreferences.Enabled = x),
                MachineCheck("x.dashboard_in_the_steamvr_menu", "vr_dashboard", () => _vrPreferences.DashboardEnabled, x => _vrPreferences.DashboardEnabled = x),
                MachineCheck("ui.linux.vr_world_locked", "vr_world_locked", () => _vrPreferences.WorldLocked, x => _vrPreferences.WorldLocked = x)),
            Section("x.overlay_position",
                Position("x.size", "vr_width", .3f, 2f, () => _vrPreferences.OverlayWidthMeters, x => _vrPreferences.OverlayWidthMeters = x),
                Position("x.distance", "vr_distance", .5f, 5f, () => _vrPreferences.OverlayDistance, x => _vrPreferences.OverlayDistance = x),
                Position("x.height_offset", "vr_height", -1.5f, 1.5f, () => _vrPreferences.OverlayHeightOffset, x => _vrPreferences.OverlayHeightOffset = x),
                Position("x.transparency", "vr_alpha", .1f, 1f, () => _vrPreferences.OverlayAlpha, x => _vrPreferences.OverlayAlpha = x),
                AsyncButton("x.reposition_overlay", async _ => { await _vr.RecenterAsync(); if (_vr.IsSessionActive) SetStatus(L.Get("ui.vr.overlay_repositioned")); })),
            Section("x.vr_status", _vrStatus, Label("ui.linux.vr_dashboard_input_hint"), preview)));
    }

    private void VrPreferencesChanged()
    {
        _vrSettingsDirty = true; _vrOptionsDirty = true; _vrNextAttempt = default;
        _vrSaveTimer.Stop(); _vrSaveTimer.Start();
        if (!_vrPreferences.Enabled)
        { _vrPublishing = false; _vrPointer.Cancel(); ClearVrKeyboardBinding(); }
        else if (!_vrPreferences.DashboardEnabled) { _vrPointer.Cancel(); ClearVrKeyboardBinding(); }
    }
    private void SaveVrPreferences()
    {
        _vrSaveTimer.Stop();
        if (!_vrSettingsDirty) return;
        if (!_vrPreferences.TrySave(null, out var error))
        { System.Diagnostics.Debug.WriteLine(error); throw new IOException(L.Get("bug.save_failed", "vr_settings.json")); }
        _vrSettingsDirty = false;
    }
    private LinuxVrOverlayOptions VrOptions() => new()
    {
        HudWidthMeters = _vrPreferences.OverlayWidthMeters, HudDistance = _vrPreferences.OverlayDistance,
        HudHeightOffset = _vrPreferences.OverlayHeightOffset, HudAlpha = _vrPreferences.OverlayAlpha,
        WorldLocked = _vrPreferences.WorldLocked, DashboardEnabled = _vrPreferences.DashboardEnabled
    };

    private async Task VrTickAsync()
    {
        if (_closing || _vrTickBusy) return;
        _vrTickBusy = true;
        try
        {
            if (_vrOptionsDirty)
            {
                if (DateTime.UtcNow < _vrOptionsRetry) return;
                _vrOptionsDirty = false;
                if (!_vrPreferences.Enabled) { await _vr.StopAsync(); return; }
                try { await _vr.ApplyOptionsAsync(VrOptions()); }
                catch (Exception error)
                {
                    _vrOptionsDirty = true; _vrOptionsRetry = DateTime.UtcNow.AddMilliseconds(500);
                    System.Diagnostics.Debug.WriteLine("Linux VR preferences: " + error.GetType().Name);
                    SetStatus(L.Get("ui.vr.overlay_init_failed")); return;
                }
                if (_vr.IsSessionActive && !_vrPublishing && _vrAccountBlankRequest == 0) await ResetVrContentAsync();
            }
            if (_closing || !_vrPreferences.Enabled) return;
            if (_vr.QuitRequested && !_vrQuitHandled)
            {
                _vrQuitHandled = true; _vrPublishing = false; _vrPointer.Cancel(); ClearVrKeyboardBinding();
                _vrNextAttempt = DateTime.UtcNow.AddSeconds(15);
            }
            if (!_vr.IsSessionActive)
            {
                // The native backend probes an already-running server; this watcher never launches SteamVR.
                if (_host.OfflineMode || DateTime.UtcNow < _vrNextAttempt) return;
                _vrNextAttempt = DateTime.UtcNow.AddSeconds(5);
                if (!await _vr.StartAsync(_lifetime.Token)) return;
                _vrQuitHandled = false;
                await ResetVrContentAsync();
            }
            if (!_vrPublishing || _closing || !_vrPreferences.Enabled) return;
            var token = _vrProfile; var generation = _vr.ContentGeneration;
            if (!Current(token) || token != _profile || token != _host.ProfileToken) return;
            if (!_host.UseProfile(token, host => _vrHud.Update(host.Frame, host.ModeSnapshot, _vrCoachLine))) return;
            if (_vrLastHudRevision != _vrHud.Revision)
            {
                var hud = _vrHudCapture.CaptureHud(_vrHud, out var hudSize);
                if (!Current(token) || generation != _vr.ContentGeneration) return;
                if (_vr.UpdateHudTexture(hud, hudSize.Width, hudSize.Height, generation)) _vrLastHudRevision = _vrHud.Revision;
            }
            var dashboardShown = _vr.IsDashboardShown && _vrPreferences.DashboardEnabled && IsVisible;
            if (!dashboardShown && _vrDashboardWasShown) { _vrPointer.Cancel(); ClearVrKeyboardBinding(); }
            _vrDashboardWasShown = dashboardShown;
            if (dashboardShown && Bounds.Width >= 1 && Bounds.Height >= 1
                && DateTime.UtcNow - _vrLastDashboard >= TimeSpan.FromMilliseconds(140))
            {
                if (!_vrDashboardDirty && DateTime.UtcNow >= _vrDashboardAnimateUntil
                    && DateTime.UtcNow - _vrLastDashboard < TimeSpan.FromSeconds(1)) return;
                UpdateLayout();
                var dips = Bounds.Size;
                var pixels = _vrDashboardCapture.Capture(this, 1280, 900, out var size);
                if (!Current(token) || token != _host.ProfileToken || generation != _vr.ContentGeneration) return;
                if (_vr.UpdateDashboardTexture(pixels, size.Width, size.Height, generation, Interlocked.Read(ref _vrLayoutRevision)))
                { _vrDashboardPixels = size; _vrDashboardDips = dips; _vrDashboardGeneration = generation; _vrLastDashboard = DateTime.UtcNow; _vrDashboardDirty = false; }
            }
        }
        catch (OperationCanceledException) when (_closing || _lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!_closing)
            {
                System.Diagnostics.Debug.WriteLine("Linux VR: " + error);
                _vrNextAttempt = DateTime.UtcNow.AddSeconds(5);
                await _vr.StopAsync(); SetStatus(L.Get("ui.vr.overlay_init_failed"));
            }
        }
        finally { _vrTickBusy = false; }
    }

    private void OnVrStatus(LinuxVrStatus _) => Dispatcher.UIThread.Post(() => { if (!_closing) RefreshVrStatus(); });
    private void RefreshVrStatus() => _vrStatus.Text = _vr.Status.Kind switch
    {
        LinuxVrStatusKind.Active => L.Get("ui.vr.status_connected"),
        LinuxVrStatusKind.Error => L.Get("ui.vr.overlay_init_failed"),
        LinuxVrStatusKind.HeadsetUnavailable => L.Get("ui.vr.status_not_detected"),
        LinuxVrStatusKind.Stopped => L.Get("ui.vr.overlay_deactivated"),
        _ => L.Get("ui.linux.vr_runtime_unavailable")
    };

    private void BindVrProfile()
    {
        _vrProfileRegistration.Dispose(); _vrPublishing = false;
        _vrProfile = _profile;
        var boundProfile = _vrProfile;
        _vrProfileRegistration = _vrProfile.Register(() =>
        {
            _vrPublishing = false;
            // Cancellation fires synchronously under the host's profile lock. Start the native privacy barrier now,
            // without reading host state or waiting for Dispatcher to process the profile notification.
            _ = ClearVrAfterRevocationAsync(boundProfile);
        });
        _ = ResetVrContentAsync();
    }
    private async Task ClearVrAfterRevocationAsync(CancellationToken revokedProfile)
    {
        try { await _vr.ClearContentAsync(); }
        catch (ObjectDisposedException) { }
        catch (Exception error) { System.Diagnostics.Debug.WriteLine("VR clear failed: " + error.GetType().Name); }
        Dispatcher.UIThread.Post(() =>
        { if (!_closing && _vrProfile == revokedProfile) { _vrPointer.Cancel(); ClearVrKeyboardBinding(); _vrHud.Clear(); } });
    }
    private void InvalidateVrLayout()
    {
        if (_closing) return;
        Interlocked.Increment(ref _vrLayoutRevision); Interlocked.Exchange(ref _vrAcknowledgedLayoutRevision, 0);
        _vrDashboardGeneration = 0; _vrLastDashboard = default; _vrDashboardDirty = true;
        _vrPointer.Cancel();
    }
    private async Task ResetVrContentAsync()
    {
        var revision = ++_vrBindingRevision; var token = _profile;
        _vrPublishing = false; _vrPointer.Cancel(); ClearVrKeyboardBinding(); _vrCoachLine = "";
        _vrHud.Clear(); _vrHudCapture.Clear(); _vrDashboardCapture.Clear();
        _vrDashboardGeneration = 0; _vrLastDashboard = default; _vrLastHudRevision = 0; _vrDashboardDirty = true;
        Interlocked.Exchange(ref _vrAcknowledgedLayoutRevision, 0);
        try
        {
            await _vr.ClearContentAsync();
            if (!_closing && revision == _vrBindingRevision && Current(token) && token == _host.ProfileToken)
            { _vrClearedGeneration = _vr.ContentGeneration; _vrProfile = token; _vrPublishing = _vrPreferences.Enabled && _vrAccountBlankRequest == 0; }
        }
        catch (ObjectDisposedException) { }
        catch (Exception error)
        { System.Diagnostics.Debug.WriteLine("Linux VR: " + error); if (!_closing) SetStatus(L.Get("ui.vr.overlay_init_failed")); }
    }

    private void OnVrDashboardFrameSubmitted(LinuxVrDashboardFrameSubmitted frame)
    {
        if (frame.Generation == _vr.ContentGeneration && frame.LayoutRevision == Interlocked.Read(ref _vrLayoutRevision))
            Interlocked.Exchange(ref _vrAcknowledgedLayoutRevision, frame.LayoutRevision);
    }

    private void OnVrDashboardInput(LinuxVrDashboardInput input)
    {
        var token = _vrProfile;
        var layout = Interlocked.Read(ref _vrAcknowledgedLayoutRevision);
        Dispatcher.UIThread.Post(() =>
        {
            if (_closing || !_vrPublishing || layout == 0 || layout != Interlocked.Read(ref _vrLayoutRevision)
                || !Current(token) || token != _host.ProfileToken || token != _profile
                || input.Generation != _vr.ContentGeneration || input.Generation != _vrDashboardGeneration
                || input.Width != _vrDashboardPixels.Width || input.Height != _vrDashboardPixels.Height
                || !_vr.IsDashboardShown || !_vrPreferences.DashboardEnabled || Bounds.Size != _vrDashboardDips)
            { if (!_closing) _vrPointer.Cancel(); return; }
            _vrPointer.Dispatch(input, _vrDashboardDips, _vrDashboardPixels); _vrDashboardDirty = true;
            _vrDashboardAnimateUntil = DateTime.UtcNow.AddMilliseconds(350);
        });
    }
    private void OpenVrKeyboard(TextBox field)
    {
        if (_closing || !_vrPublishing || !_vr.IsDashboardShown) return;
        var token = _vrProfile; var generation = _vr.ContentGeneration;
        if (!Current(token) || token != _profile || token != _host.ProfileToken) return;
        ClearVrKeyboardBinding();
        _vrKeyboardField = field; _vrKeyboardProfile = token; _vrKeyboardGeneration = generation;
        var requestId = ++_vrKeyboardSequence; _vrKeyboardRequestId = requestId;
        var secret = field.PasswordChar != '\0';
        _vrKeyboardWasSecret = secret;
        var initial = secret ? "" : field.Text ?? "";
        var maximum = field.MaxLength > 0 ? Math.Min(field.MaxLength, 8192) : 8192;
        if (initial.Length > maximum) { ClearVrKeyboardBinding(); return; }
        field.PropertyChanged += OnVrKeyboardFieldChanged;
        field.DetachedFromVisualTree += OnVrKeyboardFieldDetached;
        _ = ShowVrKeyboardAsync(initial, secret, field.AcceptsReturn, maximum, generation, requestId);
    }
    private void OnVrKeyboardFieldChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        // A live text/binding/provider edit supersedes the keyboard's initial snapshot.
        // Layout, translation and focus changes alone do not supersede it.
        if (sender is TextBox field && field == _vrKeyboardField && (change.Property == TextBox.TextProperty
            || change.Property == TextBox.PasswordCharProperty || change.Property == TextBox.IsReadOnlyProperty
            || change.Property == TextBox.MaxLengthProperty || change.Property == TextBox.AcceptsReturnProperty
            || !field.IsEffectivelyEnabled)) ClearVrKeyboardBinding();
    }
    private void OnVrKeyboardFieldDetached(object? sender, VisualTreeAttachmentEventArgs _) => ClearVrKeyboardBinding();
    private void ClearVrKeyboardBinding()
    {
        var field = _vrKeyboardField;
        if (field == null) return;
        var generation = _vrKeyboardGeneration; var request = _vrKeyboardRequestId;
        _vrKeyboardField = null;
        field.PropertyChanged -= OnVrKeyboardFieldChanged;
        field.DetachedFromVisualTree -= OnVrKeyboardFieldDetached;
        _ = CancelVrKeyboardAsync(generation, request);
    }
    private async Task CancelVrKeyboardAsync(long generation, long request)
    {
        try { await _vr.CancelKeyboardAsync(generation, request); }
        catch (ObjectDisposedException) { }
        catch (Exception error) { System.Diagnostics.Debug.WriteLine("Linux VR keyboard cancellation: " + error.GetType().Name); }
    }
    private async Task ShowVrKeyboardAsync(string initial, bool secret, bool multiline, int maximum, long generation, long requestId)
    {
        try { await _vr.ShowKeyboardAsync(initial, secret, multiline, maximum, generation, requestId); }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine("Linux VR: " + error.GetType().Name);
            if (!_closing && requestId == _vrKeyboardRequestId && generation == _vr.ContentGeneration
                && Current(_vrKeyboardProfile)) SetStatus(L.Get("ui.vr.overlay_init_failed"));
        }
    }
    private void OnVrKeyboardResult(LinuxVrKeyboardResult result) => Dispatcher.UIThread.Post(() =>
    {
        var field = _vrKeyboardField;
        if (_closing || field == null || !_vrPublishing || !_vr.IsDashboardShown
            || !Current(_vrKeyboardProfile) || _vrKeyboardProfile != _host.ProfileToken
            || result.Generation != _vrKeyboardGeneration || result.Generation != _vr.ContentGeneration
            || result.RequestId != _vrKeyboardRequestId
            || (field.PasswordChar != '\0') != _vrKeyboardWasSecret
            || !field.GetVisualAncestors().Contains(this) || !field.IsEffectivelyVisible || !field.IsEffectivelyEnabled || field.IsReadOnly) return;
        if (result.Canceled) { ClearVrKeyboardBinding(); return; }
        var maximum = field.MaxLength > 0 ? Math.Min(field.MaxLength, 8192) : 8192;
        if (result.Text.Length > maximum) { ClearVrKeyboardBinding(); return; }
        ClearVrKeyboardBinding();
        field.Text = result.Text; field.CaretIndex = result.Text.Length; _vrDashboardDirty = true;
    });

    private async Task ShutdownVrAsync()
    {
        _vrPublishing = false; _vrTimer.Stop(); _vrSaveTimer.Stop(); _vrProfileRegistration.Dispose();
        _vrPointer.Cancel(); ClearVrKeyboardBinding();
        _vr.StatusChanged -= OnVrStatus; _vr.DashboardInput -= OnVrDashboardInput; _vr.KeyboardResult -= OnVrKeyboardResult;
        _vr.DashboardFrameSubmitted -= OnVrDashboardFrameSubmitted;
        try { await _vr.ClearContentAsync(); } finally { await _vr.DisposeAsync(); }
        _vrPointer.Dispose(); _vrHudCapture.Dispose(); _vrDashboardCapture.Dispose();
    }

    private async Task BlankVrBeforeAccountChangeAsync()
    {
        ++_vrBindingRevision; _vrPublishing = false;
        _vrPointer.Cancel(); ClearVrKeyboardBinding(); _vrHud.Clear();
        _vrHudCapture.Clear(); _vrDashboardCapture.Clear(); _vrDashboardGeneration = 0;
        await _vr.ClearContentAsync();
        _vrClearedGeneration = _vr.ContentGeneration;
    }

    private async Task FinishVrAccountChangeAsync(long request)
    {
        if (_vrAccountBlankRequest != request) return;
        _vrAccountBlankRequest = 0;
        if (_closing || !Current(_profile) || _profile != _host.ProfileToken) return;
        if (_vrClearedGeneration == _vr.ContentGeneration)
        { _vrProfile = _profile; _vrPublishing = _vrPreferences.Enabled; _vrDashboardDirty = true; }
        else await ResetVrContentAsync();
    }
}
