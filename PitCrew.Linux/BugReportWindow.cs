using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

/// <summary>
/// The window of Windows' BugReportWindow: the player says what went wrong, PitCrew adds diagnostics and logs if wanted and shows
/// beforehand exactly what goes along. Sending needs a login; saving as a zip file always works.
/// </summary>
internal sealed class BugReportWindow : Window
{
    private static readonly IBrush Muted = new SolidColorBrush(Color.Parse("#99ffffff"));
    private readonly BugReportInput _seed;
    private readonly string _logFolder;
    private readonly Func<BugReportPayload, CancellationToken, Task<BugReportSendResult>> _send;
    private readonly Func<string, Task<string?>> _pickZip;
    private readonly TextBlock _titleLabel = Field(), _areaLabel = Field(), _descriptionLabel = Field(), _stepsLabel = Field();
    private CancellationTokenSource? _cancellation;
    private bool _busy, _sent;
    private int _previewVersion;
    private string _area, _kind;
    internal TextBox TitleBox { get; } = new() { MaxLength = 200 };
    internal TextBox DescriptionBox { get; } = new() { MaxLength = 10000, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 80 };
    internal TextBox StepsBox { get; } = new() { MaxLength = 5000, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 60 };
    internal TextBox PreviewBox { get; } = new() { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 200, IsVisible = false };
    internal CheckBox DiagnosticsCheck { get; } = new() { IsChecked = true };
    internal CheckBox ScreenshotCheck { get; } = new() { IsChecked = false };
    internal Button SendButton { get; } = new();
    internal Button SaveButton { get; } = new();
    internal Button CancelButton { get; } = new();
    internal Button PreviewToggle { get; } = new() { Background = Brushes.Transparent, Foreground = new SolidColorBrush(Color.Parse("#4ECDC4")) };
    internal TextBlock StatusText { get; } = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false, FontSize = 11 };
    internal StackPanel Form { get; } = new() { Spacing = 8 };
    internal Border CrashBanner { get; } = new() { Background = new SolidColorBrush(Color.Parse("#30E63946")), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 8), IsVisible = false };
    internal bool Completed { get; private set; }
    internal string? Reference { get; private set; }

    private static TextBlock Field() => new() { FontSize = 11, FontWeight = FontWeight.Bold, Foreground = Muted };

    internal BugReportWindow(BugReportInput seed, string logFolder, Func<BugReportPayload, CancellationToken, Task<BugReportSendResult>> send, Func<string, Task<string?>> pickZip)
    {
        _seed = seed; _logFolder = logFolder; _send = send; _pickZip = pickZip;
        _area = BugReportAreas.All.Contains(seed.Area) ? seed.Area : BugReportAreas.Other;
        _kind = seed.Crash != null ? BugReportKinds.Crash : seed.Kind == BugReportKinds.Feature ? BugReportKinds.Feature : BugReportKinds.Bug;
        Title = L.Get("bug.window_title"); Width = 580; SizeToContent = SizeToContent.Height; CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; Background = MainWindow.Navy;
        Name = "bug_report_window"; MaxHeight = 800;

        var heading = new TextBlock { Text = "🐞 " + L.Get("bug.window_title"), FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White };
        Form.Children.Add(heading);
        if (seed.Crash != null)
        {
            CrashBanner.Child = new TextBlock { Text = L.Get("bug.crash_intro", seed.Crash.Type), TextWrapping = TextWrapping.Wrap, FontSize = 11 };
            CrashBanner.IsVisible = true;
            Form.Children.Add(CrashBanner);
        }
        else
        {
            // A report about last time's crash is always a crash report.
            Form.Children.Add(Field(L.Get("bug.field_kind")));
            Form.Children.Add(Chips("bug-kind", [BugReportKinds.Bug, BugReportKinds.Feature], _kind,
                kind => L.Get(kind == BugReportKinds.Feature ? "bug.kind_feature" : "bug.kind_bug"), kind =>
                {
                    _kind = kind; ApplyKindTexts(); DiagnosticsCheck.IsChecked = !IsFeature; _ = RefreshPreviewAsync();   // logs for a problem, none for an idea
                }));
        }
        Form.Children.Add(_titleLabel); Form.Children.Add(TitleBox);
        Form.Children.Add(_areaLabel);
        Form.Children.Add(Chips("bug-area", BugReportAreas.All, _area, area => L.Get("bug.area." + area), area => { _area = area; _ = RefreshPreviewAsync(); }));
        Form.Children.Add(_descriptionLabel); Form.Children.Add(DescriptionBox);
        Form.Children.Add(_stepsLabel); Form.Children.Add(StepsBox);
        DiagnosticsCheck.Content = L.Get("bug.include_diagnostics");
        Form.Children.Add(DiagnosticsCheck);
        Form.Children.Add(new TextBlock { Text = L.Get("bug.include_diagnostics_hint"), FontSize = 10, Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(20, 0, 0, 0) });
        if (seed.Screenshot is { Length: > 0 } shot && shot.Length <= BugReportBuilder.MaxScreenshotBytes)
        {
            ScreenshotCheck.Content = L.Get("bug.include_screenshot");
            using var stream = new MemoryStream(shot);
            var thumbnail = new Image { Source = new Bitmap(stream), Height = 80, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(20, 0, 0, 0), IsVisible = false };
            Form.Children.Add(ScreenshotCheck); Form.Children.Add(thumbnail);
            ScreenshotCheck.IsCheckedChanged += (_, _) => { thumbnail.IsVisible = ScreenshotCheck.IsChecked == true; _ = RefreshPreviewAsync(); };
        }
        DiagnosticsCheck.IsCheckedChanged += (_, _) => _ = RefreshPreviewAsync();
        SetPreviewToggleText(open: false);
        PreviewToggle.Click += async (_, _) =>
        {
            PreviewBox.IsVisible = !PreviewBox.IsVisible;
            SetPreviewToggleText(PreviewBox.IsVisible);
            if (PreviewBox.IsVisible) await RefreshPreviewAsync();
        };
        Form.Children.Add(PreviewToggle); Form.Children.Add(PreviewBox);
        Form.Children.Add(new TextBlock { Text = L.Get("bug.privacy_note"), FontSize = 10, Foreground = Muted, TextWrapping = TextWrapping.Wrap });

        ApplyKindTexts();
        if (IsFeature) DiagnosticsCheck.IsChecked = false;   // an idea needs no logs
        TitleBox.Text = seed.Title; DescriptionBox.Text = seed.Description; StepsBox.Text = seed.Steps;
        TitleBox.TextChanged += (_, _) => UpdateSendEnabled();
        foreach (var box in new[] { TitleBox, DescriptionBox, StepsBox }) box.LostFocus += (_, _) => _ = RefreshPreviewAsync();

        SendButton.Content = L.Get("bug.send"); SaveButton.Content = L.Get("bug.save_file"); CancelButton.Content = L.Get("bug.cancel");
        SendButton.Background = MainWindow.Red; SendButton.Foreground = Brushes.White;
        SendButton.Click += async (_, _) => await SendAsync();
        SaveButton.Click += async (_, _) => await SaveAsync();
        CancelButton.Click += (_, _) => CancelOrClose();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { SendButton, SaveButton, CancelButton } };
        Content = new ScrollViewer { Content = new Border { Padding = new Thickness(18), Child = new StackPanel { Spacing = 10, Children = { Form, StatusText, buttons } } } };
        UpdateSendEnabled();
        Opened += (_, _) => TitleBox.Focus();
        Closing += (_, _) => _cancellation?.Cancel();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; CancelOrClose(); } };
    }

    private static TextBlock Field(string text) { var field = Field(); field.Text = text.ToUpperInvariant(); return field; }

    private static WrapPanel Chips(string group, IEnumerable<string> values, string selected, Func<string, string> caption, Action<string> changed)
    {
        var panel = new WrapPanel();
        foreach (var value in values)
        {
            var chip = new RadioButton { Content = caption(value), GroupName = group, IsChecked = value == selected, Margin = new Thickness(0, 0, 10, 2) };
            chip.IsCheckedChanged += (_, _) => { if (chip.IsChecked == true) changed(value); };
            panel.Children.Add(chip);
        }
        return panel;
    }

    private bool IsFeature => _kind == BugReportKinds.Feature;

    /// <summary>The labels that differ between a problem and an idea; an idea has no steps to repeat.</summary>
    private void ApplyKindTexts()
    {
        _titleLabel.Text = L.Get(IsFeature ? "bug.field_title_feature" : "bug.field_title").ToUpperInvariant();
        _areaLabel.Text = L.Get(IsFeature ? "bug.field_area_feature" : "bug.field_area").ToUpperInvariant();
        _descriptionLabel.Text = L.Get(IsFeature ? "bug.field_description_feature" : "bug.field_description").ToUpperInvariant();
        _stepsLabel.Text = L.Get("bug.field_steps").ToUpperInvariant();
        _stepsLabel.IsVisible = StepsBox.IsVisible = !IsFeature;
    }

    private bool TitleIsValid => (TitleBox.Text ?? "").Trim().Length >= 3;
    private void UpdateSendEnabled() => SendButton.IsEnabled = !_busy && !_sent && TitleIsValid;

    private BugReportInput ReadInput() => new()
    {
        Kind = _kind, Area = _area, Title = TitleBox.Text ?? "", Description = DescriptionBox.Text ?? "", Steps = IsFeature ? "" : StepsBox.Text ?? "",
        IncludeDiagnostics = DiagnosticsCheck.IsChecked == true, Screenshot = ScreenshotCheck.IsChecked == true ? _seed.Screenshot : null,
        Crash = _seed.Crash, Context = _seed.Context,
    };

    private void SetPreviewToggleText(bool open) => PreviewToggle.Content = (open ? "▾ " : "▸ ") + L.Get("bug.preview_toggle");

    internal async Task RefreshPreviewAsync()
    {
        if (!PreviewBox.IsVisible) return;
        var version = ++_previewVersion;
        var input = ReadInput();
        PreviewBox.Text = "…";
        try
        {
            var text = await Task.Run(() => BugReportBuilder.RenderText(BugReportBuilder.Build(input, _logFolder)));
            if (version == _previewVersion) PreviewBox.Text = text;   // a newer refresh wins
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        { if (version == _previewVersion) PreviewBox.Text = L.Get("bug.error_unexpected", error.Message); }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy; SaveButton.IsEnabled = !busy; UpdateSendEnabled(); CancelButton.Content = L.Get("bug.cancel");
    }

    private void ShowStatus(string text, bool error = false, bool success = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = new SolidColorBrush(Color.Parse(success ? "#4ECDC4" : error ? "#FF6B6B" : "#FFD93D"));
        StatusText.IsVisible = true;
    }

    private static string ErrorText(BugReportSendError error) => error switch
    {
        BugReportSendError.NotLoggedIn => L.Get("bug.error_not_logged_in"),
        BugReportSendError.NotSupported => L.Get("bug.error_not_supported"),
        BugReportSendError.RateLimited => L.Get("bug.error_rate_limited"),
        BugReportSendError.TooLarge => L.Get("bug.error_too_large"),
        BugReportSendError.Network => L.Get("bug.error_network"),
        _ => L.Get("bug.error_server"),
    };

    internal async Task SendAsync()
    {
        if (_busy || _sent) return;
        if (!TitleIsValid) { ShowStatus(L.Get("bug.error_title_required"), error: true); TitleBox.Focus(); return; }
        SetBusy(true);
        ShowStatus(L.Get("bug.sending"));
        var cancellation = _cancellation = new CancellationTokenSource();
        BugReportSendResult result;
        try
        {
            var input = ReadInput();
            var payload = await Task.Run(() => BugReportBuilder.Build(input, _logFolder), cancellation.Token);
            result = await _send(payload, cancellation.Token);
        }
        catch (OperationCanceledException) { result = BugReportSendResult.Failed(BugReportSendError.Cancelled); }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            SetBusy(false); ShowStatus(L.Get("bug.error_unexpected", error.Message), error: true); return;
        }
        finally { _cancellation = null; cancellation.Dispose(); }
        SetBusy(false);
        if (result.Success)
        {
            _sent = true; Completed = true; Reference = result.Reference;
            ShowStatus(L.Get("bug.sent", string.IsNullOrEmpty(result.Reference) ? "—" : result.Reference), success: true);
            Form.IsEnabled = false; SendButton.IsVisible = false; SaveButton.IsVisible = false;
            CancelButton.Content = L.Get("bug.close"); UpdateSendEnabled();
        }
        else if (result.Error == BugReportSendError.Cancelled) StatusText.IsVisible = false;
        else ShowStatus(ErrorText(result.Error), error: true);
    }

    internal async Task SaveAsync()
    {
        if (_busy) return;
        var path = await _pickZip($"PitCrew-report-{DateTime.Now:yyyyMMdd-HHmm}.zip");
        if (path == null) return;
        SetBusy(true);
        try
        {
            var input = ReadInput();
            await Task.Run(() => BugReportBuilder.WriteZip(BugReportBuilder.Build(input, _logFolder), path));
            Completed = true;
            ShowStatus(L.Get("bug.saved", path), success: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ShowStatus(L.Get("bug.save_failed", error.Message), error: true); }
        finally { SetBusy(false); }
    }

    private void CancelOrClose()
    {
        // While sending this stops the sending; the window stays open.
        if (_busy) { _cancellation?.Cancel(); return; }
        Close();
    }
}
