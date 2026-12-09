using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media.Imaging;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    /// <summary>Real Avalonia pixels/input with an explicitly fake VR transport; not a compositor/headset test.</summary>
    private async Task SmokeVrAsync(string destination, Action<string, bool> check)
    {
        var backend = new SmokeVrBackend();
        _vrTimer.Stop(); _vrProfileRegistration.Dispose(); ++_vrBindingRevision; _vrPublishing = false;
        _vr.StatusChanged -= OnVrStatus; _vr.DashboardInput -= OnVrDashboardInput; _vr.KeyboardResult -= OnVrKeyboardResult;
        _vr.DashboardFrameSubmitted -= OnVrDashboardFrameSubmitted;
        await _vr.DisposeAsync();
        _vr = new LinuxVrOverlayService(backend);
        _vr.StatusChanged += OnVrStatus; _vr.DashboardInput += OnVrDashboardInput; _vr.KeyboardResult += OnVrKeyboardResult;
        _vr.DashboardFrameSubmitted += OnVrDashboardFrameSubmitted;
        _vrPreferences.Enabled = _vrPreferences.DashboardEnabled = true;
        check("vr_smoke_preferences_are_isolated", _vrPreferences.StoragePath.StartsWith(
            Path.GetFullPath(_host.DataRoot) + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        _vrOptionsDirty = true; _vrQuitHandled = false;
        BindVrProfile(); Navigate("vr");
        await _vr.ApplyOptionsAsync(VrOptions());
        check("vr_fake_transport_explicit", await _vr.StartAsync() && backend.ClientLibraryPath == "fake-ui-transport");
        await ResetVrContentAsync(); _vrTimer.Start();

        async Task Wait(Func<bool> condition)
        { var until = DateTime.UtcNow.AddSeconds(5); while (!condition() && DateTime.UtcNow < until) await Task.Delay(20); }
        async Task Ready()
        {
            await Wait(() => _vrPublishing && _vrDashboardGeneration == _vr.ContentGeneration
                && backend.LastDashboardGeneration == _vr.ContentGeneration
                && Interlocked.Read(ref _vrAcknowledgedLayoutRevision) == Interlocked.Read(ref _vrLayoutRevision));
        }
        LinuxVrDashboardInput At(LinuxVrDashboardInputKind kind, Point p, float scroll = 0) => new(kind,
            (float)(p.X * _vrDashboardPixels.Width / _vrDashboardDips.Width),
            (float)(p.Y * _vrDashboardPixels.Height / _vrDashboardDips.Height), scroll,
            _vrDashboardGeneration, _vrDashboardPixels.Width, _vrDashboardPixels.Height);
        Point Centre(Control control) => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), this)
            ?? throw new InvalidOperationException("VR test target is not attached.");
        async Task Click(Control control)
        {
            control.BringIntoView(); await Task.Delay(180); await Ready();
            var p = Centre(control); backend.Input.Enqueue(At(LinuxVrDashboardInputKind.Move, p));
            backend.Input.Enqueue(At(LinuxVrDashboardInputKind.Down, p)); backend.Input.Enqueue(At(LinuxVrDashboardInputKind.Up, p));
            await Task.Delay(160);
        }
        async Task<bool> ClickKeyboard(TextBox field)
        {
            var before = _vrKeyboardSequence;
            await Click(field);
            await Wait(() => _vrKeyboardRequestId > before && _vrKeyboardField == field
                && backend.LastKeyboardRequest == _vrKeyboardRequestId);
            return _vrKeyboardRequestId > before && _vrKeyboardField == field
                && backend.LastKeyboardRequest == _vrKeyboardRequestId;
        }

        await Ready();
        check("vr_actual_hud_and_dashboard_pixels", backend.HudFrames > 0 && backend.DashboardFrames > 0);
        var pixels = _vrHudCapture.CaptureHud(_vrHud, out var size);
        var colour = (100 * size.Width + 633) * 4;
        check("vr_rgba_straight_alpha", Math.Abs(pixels[colour] - 11) <= 1 && Math.Abs(pixels[colour + 1] - 19) <= 1
            && Math.Abs(pixels[colour + 2] - 36) <= 1 && pixels[colour + 3] == 236);
        check("vr_round_corners_transparent", pixels[3] == 0);
        pixels = _vrHudCapture.CaptureHud(_vrHud, out _);
        check("vr_reused_surface_clears_alpha", pixels[colour + 3] == 236);
        var halfAlpha = _vrHudCapture.CaptureDrawing(context => context.DrawRectangle(
            new SolidColorBrush(Color.FromArgb(128, 128, 0, 0)), null, new Rect(0, 0, 2, 2)), new PixelSize(2, 2)).ToArray();
        // 128 is stored as premultiplied 64; Skia's integer inverse can round back to 127.
        // One quantisation step is valid. A still-premultiplied value (64) remains a hard failure.
        check("vr_half_alpha_is_unpremultiplied", Math.Abs(halfAlpha[0] - 128) <= 1
            && halfAlpha[1] == 0 && halfAlpha[2] == 0 && halfAlpha[3] == 128);
        _vrHud.Update(new TelemetryData { Speed = 99, Gear = 5 }, _host.ModeSnapshot, "Profile A fixture");
        _vrHudCapture.CaptureHud(_vrHud, out _); _vrHudCapture.Clear(); _vrHud.Clear();
        var cleared = (byte[])_vrHudCapture.CaptureHud(_vrHud, out _).Clone();
        using (var freshCapture = new VrSurfaceCapture())
            check("vr_privacy_clear_has_no_previous_pixels", cleared.SequenceEqual(freshCapture.CaptureHud(new VrHudView(), out _)));
        using (var image = new RenderTargetBitmap(size))
        {
            using (var context = image.CreateDrawingContext()) _vrHud.Render(context);
            image.Save(Path.Combine(Path.GetDirectoryName(destination)!, "vr-hud-fake-transport.png"), PngBitmapEncoderOptions.Default);
        }

        var world = (CheckBox)FindNamed(_pages["vr"], "vr_world_locked")!;
        await File.WriteAllTextAsync(destination + ".vr-diagnostics.json", System.Text.Json.JsonSerializer.Serialize(new
        {
            HalfAlpha = halfAlpha.Take(4).ToArray(), Pointer = _vrPointer.Describe(Centre(world)),
            Generation = _vr.ContentGeneration, DisplayGeneration = _vrDashboardGeneration,
            FramePixels = _vrDashboardPixels, FrameDips = _vrDashboardDips, WindowSize = Bounds.Size
        }));
        var wasWorld = _vrPreferences.WorldLocked;
        await Click(world);
        check("vr_pointer_checkbox_autosaves", _vrPreferences.WorldLocked != wasWorld);
        await Click(world);
        check("vr_pointer_checkbox_restores", _vrPreferences.WorldLocked == wasWorld);

        var width = (Slider)FindNamed(_pages["vr"], "vr_width")!;
        width.BringIntoView(); await Task.Delay(100); await Ready();
        var originalWidth = width.Value;
        var thumb = width.GetVisualDescendants().OfType<Thumb>().First(); var start = Centre(thumb);
        backend.Input.Enqueue(At(LinuxVrDashboardInputKind.Move, start));
        backend.Input.Enqueue(At(LinuxVrDashboardInputKind.Down, start));
        await Wait(() => _vrPointer.HasCapture);
        check("vr_pointer_real_capture", _vrPointer.HasCapture);
        var finish = start + new Vector(75, 0);
        backend.Input.Enqueue(At(LinuxVrDashboardInputKind.Move, finish));
        backend.Input.Enqueue(At(LinuxVrDashboardInputKind.Up, finish));
        await Task.Delay(150);
        check("vr_pointer_slider_drag", width.Value > originalWidth + .1 && !_vrPointer.HasCapture);
        width.Value = originalWidth;

        var scroll = (ScrollViewer)_pages["vr"]; scroll.Offset = default;
        await Task.Delay(100); await Ready();
        var scrollPoint = scroll.TranslatePoint(new Point(scroll.Bounds.Width - 25, 140), this)!.Value;
        backend.Input.Enqueue(At(LinuxVrDashboardInputKind.Move, scrollPoint));
        backend.Input.Enqueue(At(LinuxVrDashboardInputKind.Scroll, default, -4));
        await Task.Delay(150);
        check("vr_pointer_scroll", scroll.Offset.Y > 0);
        scroll.Offset = default;

        await Click(_navigation["settings"]);
        check("vr_pointer_navigation", _route == "settings");
        var language = (ComboBox)FindNamed(_pages["settings"], "settings_language")!;
        await Click(language);
        check("vr_pointer_opens_dropdown", language.IsDropDownOpen);
        var item = this.GetVisualDescendants().OfType<ComboBoxItem>().FirstOrDefault(i => i.IsEffectivelyVisible && i.Content is Choice { Id: "nl" });
        check("vr_dropdown_in_captured_surface", item != null);
        if (item != null) await Click(item);
        check("vr_pointer_selects_dropdown", _host.Settings.Language == "nl");
        language.IsDropDownOpen = false; _host.UpdateSettings(s => s.Language = "en");

        Navigate("account"); await Task.Delay(100); await Ready();
        _password.Text = "old-vr-fixture-secret";
        await Click(_password); await Wait(() => backend.LastKeyboardRequest > 0);
        var oldRequest = backend.LastKeyboardRequest;
        check("vr_keyboard_secret_starts_empty", backend.LastKeyboardPassword && backend.LastKeyboardInitial == "");
        await Click(_username); await Wait(() => backend.LastKeyboardRequest != oldRequest);
        var currentRequest = backend.LastKeyboardRequest; var expectedName = _username.Text;
        backend.Keyboard.Enqueue(new LinuxVrKeyboardResult("late-vr-fixture-secret", _vr.ContentGeneration, false, oldRequest));
        await Task.Delay(150);
        check("vr_old_keyboard_request_cannot_touch_other_field", _username.Text == expectedName);
        backend.Keyboard.Enqueue(new LinuxVrKeyboardResult("VR fixture name", _vr.ContentGeneration, false, currentRequest));
        await Wait(() => _username.Text == "VR fixture name");
        check("vr_current_keyboard_updates_field", _username.Text == "VR fixture name");
        var resizeOpened = await ClickKeyboard(_username); var resizeRequest = _vrKeyboardRequestId;
        var savedWidth = Width; Width -= 20; await Task.Delay(100); InvalidateVrLayout();
        OnVrKeyboardResult(new LinuxVrKeyboardResult("resize keyboard fixture", _vr.ContentGeneration, false, resizeRequest));
        await Wait(() => _username.Text == "resize keyboard fixture");
        check("vr_keyboard_survives_layout_resize", resizeOpened && _username.Text == "resize keyboard fixture");
        Width = savedWidth; await Task.Delay(100); await Ready();
        var reboundOpened = await ClickKeyboard(_username); var reboundRequest = _vrKeyboardRequestId;
        _username.Text = "rebound provider fixture";
        await Wait(() => backend.LastCanceledKeyboard == reboundRequest);
        OnVrKeyboardResult(new LinuxVrKeyboardResult("superseded fixture", _vr.ContentGeneration, false, reboundRequest));
        await Task.Delay(70);
        check("vr_keyboard_binding_change_cancels_owned_dialog", reboundOpened && _vrKeyboardField == null
            && backend.LastCanceledKeyboard == reboundRequest && _username.Text == "rebound provider fixture");
        var detachedOpened = await ClickKeyboard(_username); var detachedRequest = _vrKeyboardRequestId;
        Navigate("vr"); await Wait(() => backend.LastCanceledKeyboard == detachedRequest);
        check("vr_keyboard_navigation_cancels_owned_dialog", detachedOpened && _vrKeyboardField == null && backend.LastCanceledKeyboard == detachedRequest);
        // The dashboard beneath PaintBooth remains attached to preserve its WebView, so a hidden
        // field no longer generates the detach event that normally cancels the VR keyboard.
        Navigate("dashboard");
        var hiddenDashboardField = new TextBox { Text = "before paintbooth", Width = 200, Height = 30, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        _dashboardBody.Content = hiddenDashboardField; InvalidateVrLayout(); await Task.Delay(100); await Ready();
        var hiddenOpened = await ClickKeyboard(hiddenDashboardField); var hiddenRequest = _vrKeyboardRequestId;
        Navigate("paintbooth"); await Wait(() => backend.LastCanceledKeyboard == hiddenRequest);
        OnVrKeyboardResult(new LinuxVrKeyboardResult("late hidden text", _vr.ContentGeneration, false, hiddenRequest));
        await Task.Delay(70);
        check("vr_keyboard_paintbooth_navigation_cancels_hidden_field", hiddenOpened && _vrKeyboardField == null
            && backend.LastCanceledKeyboard == hiddenRequest && hiddenDashboardField.Text == "before paintbooth");
        Navigate("account"); await Task.Delay(100); await Ready();
        _username.Text = "inert fixture"; _vrKeyboardField = _username; _vrKeyboardProfile = _profile;
        _vrKeyboardGeneration = _vr.ContentGeneration; _vrKeyboardRequestId = ++_vrKeyboardSequence;
        _vrKeyboardWasSecret = false;
        OnVrKeyboardResult(new LinuxVrKeyboardResult("old request", _vr.ContentGeneration, false, oldRequest));
        await Task.Delay(70);
        check("vr_root_rejects_already_queued_old_keyboard", _username.Text == "inert fixture");
        ClearVrKeyboardBinding();
        var other = new Window { Width = 180, Height = 100, Title = "Isolated VR input fixture", Content = new TextBox() };
        other.Show(); other.Activate(); await Task.Delay(100);
        var inactiveOpened = await ClickKeyboard(_username);
        var wasInactive = !IsActive;
        var textRequest = _vrKeyboardRequestId;
        OnVrKeyboardResult(new LinuxVrKeyboardResult("inactive window fixture", _vr.ContentGeneration, false, textRequest));
        await Wait(() => _username.Text == "inactive window fixture");
        check("vr_keyboard_does_not_require_game_focus_transfer", inactiveOpened && wasInactive && _username.Text == "inactive window fixture");
        other.Close(); Activate();

        _vrAccountBlankRequest = ++_accountClickGeneration;
        var blankRequest = _vrAccountBlankRequest;
        await BlankVrBeforeAccountChangeAsync();
        BindVrProfile();
        _vrOptionsDirty = true; await VrTickAsync();
        check("vr_account_blank_survives_rebind_and_tick", !_vrPublishing && !_vrOptionsDirty);
        await FinishVrAccountChangeAsync(blankRequest);
        check("vr_account_blank_owner_can_release", _vrPublishing && _vrAccountBlankRequest == 0);

        Navigate("vr"); scroll.Offset = default; width.BringIntoView(); await Task.Delay(100); await Ready();
        start = Centre(width.GetVisualDescendants().OfType<Thumb>().First());
        backend.Input.Enqueue(At(LinuxVrDashboardInputKind.Down, start)); await Wait(() => _vrPointer.HasCapture);
        var staleGeneration = _vr.ContentGeneration; var oldProfile = _host.ProfileToken;
        var staleInput = At(LinuxVrDashboardInputKind.Up, Centre(world)); var beforeClear = backend.Clears;
        _host.ProcessFrame(new TelemetryData { Timestamp = DateTime.UtcNow, GameState = GameState.Exited });
        check("vr_profile_fixture_finished_recording", !_host.IsRecording);
        await _host.LogoutAsync();
        await Wait(() => _profile == _host.ProfileToken && _vrPublishing && backend.Clears > beforeClear);
        check("vr_profile_revocation_clears_surface_and_capture", oldProfile.IsCancellationRequested
            && _vr.ContentGeneration != staleGeneration && !_vrPointer.HasCapture && backend.Clears > beforeClear);
        check("vr_old_render_is_rejected", !_vr.UpdateHudTexture(new byte[16], 2, 2, staleGeneration));
        var worldBeforeStale = _vrPreferences.WorldLocked;
        OnVrDashboardInput(staleInput with { Kind = LinuxVrDashboardInputKind.Down }); OnVrDashboardInput(staleInput);
        await Task.Delay(100);
        check("vr_old_controller_input_is_rejected", _vrPreferences.WorldLocked == worldBeforeStale);
        await Ready();
        var wrongDimensions = At(LinuxVrDashboardInputKind.Down, Centre(world)) with { Width = _vrDashboardPixels.Width + 1 };
        OnVrDashboardInput(wrongDimensions); await Task.Delay(70);
        check("vr_stale_dimensions_are_rejected", !_vrPointer.HasCapture);

        await ShutdownVrAsync();
        check("vr_shutdown_releases_transport", backend.Disposed && !_vr.IsSessionActive && !_vr.UpdateHudTexture(new byte[16], 2, 2));
    }
}
