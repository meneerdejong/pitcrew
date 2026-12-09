using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.App;

/// <summary>
/// Venster om een probleem te melden. De gebruiker vult in wat er misging; PitCrew voegt
/// desgewenst diagnose en logbestanden toe, en laat vooraf precies zien wat er verstuurd
/// wordt. Versturen vereist een login; opslaan als zipbestand kan altijd, ook als de server
/// niet bereikbaar is of nog niet weet wat een melding is.
/// </summary>
public partial class BugReportWindow : Window
{
    private readonly PitCrewApiClient _api;
    private readonly BugReportInput _seed;
    private readonly string _logFolder;

    private CancellationTokenSource? _cts;
    private bool _busy;
    private bool _sent;
    private int _previewVersion;
    private string _area;
    private string _kind;

    /// <summary>True zodra de melding verstuurd of als bestand opgeslagen is.</summary>
    public bool Completed { get; private set; }

    /// <summary>Het nummer dat de server teruggaf, als de melding verstuurd is.</summary>
    public string? Reference { get; private set; }

    public BugReportWindow(PitCrewApiClient api, BugReportInput seed, string logFolder)
    {
        InitializeComponent();
        _api = api;
        _seed = seed;
        _logFolder = logFolder;
        _area = BugReportAreas.All.Contains(seed.Area) ? seed.Area : BugReportAreas.Other;
        _kind = seed.Crash != null ? BugReportKinds.Crash
            : seed.Kind == BugReportKinds.Feature ? BugReportKinds.Feature : BugReportKinds.Bug;

        MaxHeight = SystemParameters.WorkArea.Height - 40;
        ApplyTexts();
        BuildKindChips();
        BuildAreaChips();
        if (IsFeature) DiagnosticsCheck.IsChecked = false;   // an idea needs no logs

        TitleBox.Text = seed.Title;
        DescriptionBox.Text = seed.Description;
        StepsBox.Text = seed.Steps;

        if (seed.Crash != null)
        {
            CrashBanner.Visibility = Visibility.Visible;
            CrashIntroText.Text = L.Get("bug.crash_intro", seed.Crash.Type);
        }

        if (seed.Screenshot is { Length: > 0 } shot && shot.Length <= BugReportBuilder.MaxScreenshotBytes)
            ScreenshotThumb.Source = LoadImage(shot);
        else
            ScreenshotCheck.Visibility = Visibility.Collapsed;   // geen schermafbeelding: niets om aan te vinken

        // Een wijziging in de tekstvelden hoort ook in het voorbeeld te komen als dat openstaat.
        TitleBox.LostKeyboardFocus += (_, _) => _ = RefreshPreviewAsync();
        DescriptionBox.LostKeyboardFocus += (_, _) => _ = RefreshPreviewAsync();
        StepsBox.LostKeyboardFocus += (_, _) => _ = RefreshPreviewAsync();

        UpdateSendEnabled();
        Loaded += (_, _) => TitleBox.Focus();
        Closing += (_, _) => _cts?.Cancel();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; CancelButton_Click(this, e); }
        };
    }

    private void ApplyTexts()
    {
        Title = L.Get("bug.window_title");
        WindowTitleText.Text = "🐞 " + L.Get("bug.window_title");
        KindLabel.Text = L.Get("bug.field_kind").ToUpperInvariant();
        StepsLabel.Text = L.Get("bug.field_steps").ToUpperInvariant();
        ApplyKindTexts();
        DiagnosticsCheck.Content = L.Get("bug.include_diagnostics");
        DiagnosticsHint.Text = L.Get("bug.include_diagnostics_hint");
        ScreenshotCheck.Content = L.Get("bug.include_screenshot");
        PrivacyNote.Text = L.Get("bug.privacy_note");
        SendButton.Content = L.Get("bug.send");
        SaveButton.Content = L.Get("bug.save_file");
        CancelButton.Content = L.Get("bug.cancel");
        SetPreviewToggleText(open: false);
    }

    private bool IsFeature => _kind == BugReportKinds.Feature;

    /// <summary>The labels that differ between a problem and an idea; an idea has no steps to repeat.</summary>
    private void ApplyKindTexts()
    {
        TitleLabel.Text = L.Get(IsFeature ? "bug.field_title_feature" : "bug.field_title").ToUpperInvariant();
        AreaLabel.Text = L.Get(IsFeature ? "bug.field_area_feature" : "bug.field_area").ToUpperInvariant();
        DescriptionLabel.Text = L.Get(IsFeature ? "bug.field_description_feature" : "bug.field_description").ToUpperInvariant();
        StepsLabel.Visibility = StepsBox.Visibility = IsFeature ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BuildKindChips()
    {
        if (_seed.Crash != null)
        {
            // A report about last time's crash is always a crash report.
            KindLabel.Visibility = KindPanel.Visibility = Visibility.Collapsed;
            return;
        }

        foreach (var kind in new[] { BugReportKinds.Bug, BugReportKinds.Feature })
        {
            var chip = new RadioButton
            {
                Content = L.Get(kind == BugReportKinds.Feature ? "bug.kind_feature" : "bug.kind_bug"),
                Tag = kind,
                GroupName = "bug-kind",
                Style = (Style)FindResource("ChipRadio"),
                IsChecked = kind == _kind,
            };
            chip.Checked += (_, _) =>
            {
                _kind = (string)chip.Tag;
                ApplyKindTexts();
                DiagnosticsCheck.IsChecked = !IsFeature;   // logs by default for a problem, none for an idea
                _ = RefreshPreviewAsync();
            };
            KindPanel.Children.Add(chip);
        }
    }

    private void BuildAreaChips()
    {
        foreach (var area in BugReportAreas.All)
        {
            var chip = new RadioButton
            {
                Content = L.Get("bug.area." + area),
                Tag = area,
                GroupName = "bug-area",
                Style = (Style)FindResource("ChipRadio"),
                IsChecked = area == _area,
            };
            chip.Checked += (_, _) =>
            {
                _area = (string)chip.Tag;
                _ = RefreshPreviewAsync();
            };
            AreaPanel.Children.Add(chip);
        }
    }

    private static BitmapImage LoadImage(byte[] bytes)
    {
        var image = new BitmapImage();
        using var stream = new MemoryStream(bytes);
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;   // de stream mag daarna dicht
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    // ── Invoer ──────────────────────────────────────────────────────────────────────────

    private bool TitleIsValid => TitleBox.Text.Trim().Length >= 3;

    private void UpdateSendEnabled() => SendButton.IsEnabled = !_busy && !_sent && TitleIsValid;

    private void TitleBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateSendEnabled();

    private BugReportInput ReadInput() => new()
    {
        Kind = _kind,
        Area = _area,
        Title = TitleBox.Text,
        Description = DescriptionBox.Text,
        Steps = IsFeature ? "" : StepsBox.Text,
        IncludeDiagnostics = DiagnosticsCheck.IsChecked == true,
        Screenshot = ScreenshotCheck.IsChecked == true ? _seed.Screenshot : null,
        Crash = _seed.Crash,
        Context = _seed.Context,
    };

    private void Options_Changed(object sender, RoutedEventArgs e)
    {
        // De eerste keer loopt dit tijdens InitializeComponent, voordat de velden bestaan.
        if (ScreenshotThumbBorder == null) return;
        ScreenshotThumbBorder.Visibility = ScreenshotCheck.IsChecked == true && ScreenshotThumb.Source != null
            ? Visibility.Visible : Visibility.Collapsed;
        _ = RefreshPreviewAsync();
    }

    // ── Voorbeeld van wat er verstuurd wordt ────────────────────────────────────────────

    private void SetPreviewToggleText(bool open) =>
        PreviewToggle.Content = (open ? "▾ " : "▸ ") + L.Get("bug.preview_toggle");

    private async void PreviewToggle_Click(object sender, RoutedEventArgs e)
    {
        var open = PreviewBox.Visibility != Visibility.Visible;
        PreviewBox.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SetPreviewToggleText(open);
        if (open) await RefreshPreviewAsync();
    }

    private async Task RefreshPreviewAsync()
    {
        if (PreviewBox.Visibility != Visibility.Visible) return;

        var version = ++_previewVersion;
        var input = ReadInput();
        PreviewBox.Text = "…";
        try
        {
            var text = await Task.Run(() => BugReportBuilder.RenderText(BugReportBuilder.Build(input, _logFolder)));
            // Een nieuwere verversing is al onderweg: die wint.
            if (version == _previewVersion) PreviewBox.Text = text;
        }
        catch (Exception ex)
        {
            if (version == _previewVersion) PreviewBox.Text = L.Get("bug.error_unexpected", ex.Message);
        }
    }

    // ── Versturen en opslaan ────────────────────────────────────────────────────────────

    private void SetBusy(bool busy)
    {
        _busy = busy;
        SaveButton.IsEnabled = !busy;
        UpdateSendEnabled();
        CancelButton.Content = L.Get("bug.cancel");
    }

    private void ShowStatus(string text, bool error = false, bool success = false)
    {
        StatusText.Text = text;
        StatusText.Foreground = new SolidColorBrush(success ? Color.FromRgb(0x4E, 0xCD, 0xC4)
            : error ? Color.FromRgb(0xFF, 0x6B, 0x6B) : Color.FromRgb(0xFF, 0xD9, 0x3D));
        StatusText.Visibility = Visibility.Visible;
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

    private async void SendButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _sent) return;
        if (!TitleIsValid)
        {
            ShowStatus(L.Get("bug.error_title_required"), error: true);
            TitleBox.Focus();
            return;
        }

        SetBusy(true);
        ShowStatus(L.Get("bug.sending"));
        _cts = new CancellationTokenSource();

        BugReportSendResult result;
        try
        {
            var input = ReadInput();
            var payload = await Task.Run(() => BugReportBuilder.Build(input, _logFolder), _cts.Token);
            result = await _api.SubmitBugReportAsync(payload, _cts.Token);
        }
        catch (OperationCanceledException)
        {
            result = BugReportSendResult.Failed(BugReportSendError.Cancelled);
        }
        catch (Exception ex)
        {
            SetBusy(false);
            ShowStatus(L.Get("bug.error_unexpected", ex.Message), error: true);
            return;
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
        }

        SetBusy(false);
        if (result.Success)
        {
            _sent = true;
            Completed = true;
            Reference = result.Reference;
            ShowStatus(L.Get("bug.sent", string.IsNullOrEmpty(result.Reference) ? "—" : result.Reference), success: true);
            FormPanel.IsEnabled = false;
            SendButton.Visibility = Visibility.Collapsed;
            SaveButton.Visibility = Visibility.Collapsed;
            CancelButton.Content = L.Get("bug.close");
            UpdateSendEnabled();
        }
        else if (result.Error == BugReportSendError.Cancelled)
        {
            StatusText.Visibility = Visibility.Collapsed;
        }
        else
        {
            ShowStatus(ErrorText(result.Error), error: true);
        }
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;

        var dialog = new SaveFileDialog
        {
            Filter = L.Get("bug.save_filter"),
            DefaultExt = ".zip",
            FileName = $"PitCrew-report-{DateTime.Now:yyyyMMdd-HHmm}.zip",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };
        if (dialog.ShowDialog(this) != true) return;

        SetBusy(true);
        try
        {
            var input = ReadInput();
            var path = dialog.FileName;
            await Task.Run(() => BugReportBuilder.WriteZip(BugReportBuilder.Build(input, _logFolder), path));
            Completed = true;
            ShowStatus(L.Get("bug.saved", path), success: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowStatus(L.Get("bug.save_failed", ex.Message), error: true);
        }
        catch (Exception ex)
        {
            ShowStatus(L.Get("bug.error_unexpected", ex.Message), error: true);
        }
        finally
        {
            SetBusy(false);
        }
    }

    // ── Sluiten ─────────────────────────────────────────────────────────────────────────

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        // Tijdens het versturen breekt dit het versturen af; het venster blijft dan open.
        if (_busy) { _cts?.Cancel(); return; }
        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
