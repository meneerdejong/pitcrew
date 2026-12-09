using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NAudio.Wave;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Localization;
using PitCrewSharp.Services.VoiceLab;

namespace PitCrewSharp.App;

/// <summary>What the Voice Lab needs from the main window.</summary>
public sealed record VoiceLabHost(
    PitCrewApiClient Api,
    Func<bool> IsDriving,
    Func<string, (bool Ok, string VoiceId, string Error)> ImportVoice,
    Func<string, bool> IsVoiceInstalled,
    Action<string, string> UseVoiceForCoach,
    string VoicesFolder,
    string CoachingLanguage);

/// <summary>
/// The Voice Lab (29 October 2026): a player records the coach lines in their own voice, their own graphics card trains
/// a Piper voice from those takes, a coach speaks with it, and if they want it is shared with every PitCrew driver.
///
/// It has to be easy and fun, or nobody makes a voice for the languages PitCrew lacks: the lab checks the PC itself,
/// installs with one button, shows one line at a time with the coach's tone, checks each take at once and moves on,
/// counts milestones, lets the player hear the voice grow while it trains, and shows which languages still wait for one.
///
/// Training outlives the window (see <see cref="Session"/>): it pauses by itself when a game starts and continues after.
/// </summary>
public partial class VoiceLabWindow : Window
{
    private static readonly string[] CoachColors = { "#FFD93D", "#FFFFFF", "#4ECDC4" };
    private static readonly (string Code, string Name)[] LanguageNames =
    {
        ("nl", "Nederlands"), ("en", "English"), ("de", "Deutsch"), ("fr", "Français"), ("es", "Español"),
        ("it", "Italiano"), ("pl", "Polski"), ("ko", "한국어"), ("ru", "Русский"), ("pt", "Português"),
    };
    private static readonly int[] Milestones = { 50, 150, VoiceLabService.MinimumTakes, 600, 900 };

    private readonly VoiceLabHost _host;
    private readonly VoiceLabService _lab = Session.Lab;
    private readonly CommunityVoiceClient _community;
    private readonly VoiceLabRecorder _recorder = new();
    private readonly DispatcherTimer _refresh;
    private WaveOutEvent? _player;
    private AudioFileReader? _playerFile;

    private string _lang;
    private List<VoiceLabLine> _all = new();
    private List<VoiceLabLine> _order = new();
    private int _index;
    private VoiceLabService.GpuInfo? _gpu;
    private bool _busy;
    private DateTime _recordingSince = DateTime.MinValue;
    private bool _breakHinted;
    private string? _exportedVoiceId;
    private string _communityLang;
    private int? _confirmDelete;
    private bool _autoStop = true;
    private VoiceLabLine? _lastKept;   // the take kept last, for "listen" and "redo" (this language)

    /// <summary>Its being there is the auto-stop switch off; a choice for all languages, kept at once.</summary>
    private string AutoStopOffFile => Path.Combine(_lab.Root, "autostop.off");

    public VoiceLabWindow(VoiceLabHost host)
    {
        InitializeComponent();
        _host = host;
        _community = new CommunityVoiceClient(() => host.Api.BaseUrl, () => host.Api.AuthToken);
        _lang = Session.Language ?? (VoiceLabService.Languages.Any(l => l.Code == host.CoachingLanguage) ? host.CoachingLanguage : "en");
        _communityLang = _lang;
        MaxHeight = SystemParameters.WorkArea.Height - 20;
        Session.Host = host;

        _recorder.Level += level => Dispatcher.BeginInvoke(() =>
        {
            StartMeter.Value = level;
            RecordMeter.Value = level;
        });
        // The line is said and a pause followed: stop as the space bar would (the switch under the buttons)
        _recorder.PauseHeard += () => Dispatcher.BeginInvoke(() =>
        {
            if (_autoStop && _recorder.IsRecording && RecordPanel.Visibility == Visibility.Visible) ToggleRecording();
        });
        _autoStop = !File.Exists(AutoStopOffFile);
        AutoStopCheck.IsChecked = _autoStop;
        Session.Progress += OnTrainingEvent;
        _refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _refresh.Tick += (_, _) => { if (TrainPanel.Visibility == Visibility.Visible) ShowTraining(); };
        _refresh.Start();

        // The scripts come with the app: an update brings new ones before anything runs.
        try { if (_lab.IsSetUp) _lab.WriteKit(); } catch { }
        BuildLanguageChips();
        LoadLanguage();
        FillMicrophones();
        _ = CheckPcAsync();
        Closed += (_, _) =>
        {
            Session.Progress -= OnTrainingEvent;
            _refresh.Stop();
            _recorder.Dispose();
            StopPlayback();
        };
    }

    // =================================================================================================================
    // language and project
    // =================================================================================================================

    private void BuildLanguageChips()
    {
        LanguagePanel.Children.Clear();
        foreach (var (code, name) in LanguageNames)
        {
            var chip = new RadioButton
            {
                Content = name, Tag = code, GroupName = "Lang", Style = (Style)FindResource("StepTab"),
                Margin = new Thickness(0, 0, 6, 6), IsChecked = code == _lang,
            };
            chip.Checked += (_, _) =>
            {
                if (_lang == code) return;
                if (_recorder.IsRecording) _recorder.Discard();
                _lang = code;
                LoadLanguage();
            };
            LanguagePanel.Children.Add(chip);
        }
    }

    private string ProjectFile => Path.Combine(_lab.ProjectDir(_lang), "project.json");

    private void LoadLanguage()
    {
        Session.Language = _lang;
        _all = VoiceLabLines.ForProject(_lab.ProjectDir(_lang), _lang);   // the ids the takes were recorded with
        _order = VoiceLabLines.ForRecording(_all);
        _index = Math.Max(0, _order.FindIndex(l => !_lab.HasTake(_lang, l.Id)));
        _exportedVoiceId = null;
        _lastKept = null;
        LastTakeButton.Visibility = RedoLastButton.Visibility = Visibility.Collapsed;
        var name = "";
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ProjectFile));
            if (doc.RootElement.TryGetProperty("name", out var n)) name = n.GetString() ?? "";
            if (doc.RootElement.TryGetProperty("voice_id", out var v)) _exportedVoiceId = v.GetString();
        }
        catch { }
        if (name.Length == 0) name = _host.Api.DisplayName is { Length: > 0 } d ? d : _host.Api.Username ?? "";
        VoiceNameBox.Text = name;
        if (_exportedVoiceId != null && !_host.IsVoiceInstalled(_exportedVoiceId)) _exportedVoiceId = null;
        RefreshAll();
    }

    private string VoiceName => VoiceNameBox.Text.Trim().Length > 0 ? VoiceNameBox.Text.Trim() : L.Get("ui.voicelab.default_name");

    private void SaveProject()
    {
        try
        {
            Directory.CreateDirectory(_lab.ProjectDir(_lang));
            File.WriteAllText(ProjectFile, JsonSerializer.Serialize(new Dictionary<string, string?>
            {
                ["name"] = VoiceNameBox.Text.Trim(), ["voice_id"] = _exportedVoiceId,
            }));
        }
        catch { }
    }

    private void VoiceName_Changed(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) SaveProject();
    }

    private void RefreshAll()
    {
        ShowStartChecks();
        ShowLine();
        ShowTraining();
        ShowUse();
        UpdateTabs();
    }

    private int Takes => _lab.CountTakes(_lang);

    private void UpdateTabs()
    {
        TabTrain.IsEnabled = true;
        TabUse.IsEnabled = _lab.HasCheckpoint(_lang) || _exportedVoiceId != null;
        TabShare.IsEnabled = _exportedVoiceId != null;
    }

    // =================================================================================================================
    // step 1: start
    // =================================================================================================================

    private async Task CheckPcAsync()
    {
        GpuCheckText.Text = L.Get("ui.voicelab.check_gpu_looking");
        _gpu = await VoiceLabService.FindGpuAsync();
        ShowStartChecks();
    }

    private void ShowStartChecks()
    {
        GpuCheckText.Text = _gpu == null
            ? "✗ " + L.Get("ui.voicelab.check_gpu_none")
            : VoiceLabService.CanTrain(_gpu)
                ? "✓ " + L.Get("ui.voicelab.check_gpu_ok", _gpu.Name, _gpu.VramGb.ToString("0.#"))
                : "✗ " + L.Get("ui.voicelab.check_gpu_small", _gpu.Name, _gpu.VramGb.ToString("0.#"));
        var free = VoiceLabService.FreeDiskBytes(_lab.Root);
        DiskCheckText.Text = (free >= VoiceLabService.DiskNeeded || _lab.IsSetUp ? "✓ " : "✗ ")
                             + L.Get("ui.voicelab.check_disk", (free / 1024.0 / 1024 / 1024).ToString("0"));
        var setUp = _lab.IsSetUp;
        SetupCheckText.Text = (setUp ? "✓ " : "• ") + L.Get(setUp ? "ui.voicelab.check_setup_done" : "ui.voicelab.check_setup_needed");
        SetupButton.Visibility = setUp ? Visibility.Collapsed : Visibility.Visible;
        SetupButton.IsEnabled = !_busy && VoiceLabService.CanTrain(_gpu);
    }

    private async void SetupButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        SetupButton.IsEnabled = false;
        SetupProgress.Visibility = Visibility.Visible;
        var progress = new Progress<(int Step, int Percent)>(p =>
        {
            SetupStepText.Text = L.Get("ui.voicelab.setup_step", p.Step, 5, L.Get($"ui.voicelab.setup_step{p.Step}"));
            SetupProgress.Value = ((p.Step - 1) * 100 + p.Percent) / 5.0;
        });
        try
        {
            await Task.Run(() => _lab.SetupAsync(progress, CancellationToken.None));
            SetupStepText.Text = L.Get("ui.voicelab.setup_done");
            Status(L.Get("ui.voicelab.setup_done"));
        }
        catch (Exception ex)
        {
            SetupStepText.Text = L.Get("ui.voicelab.setup_failed", ex.Message);
        }
        finally
        {
            _busy = false;
            SetupProgress.Visibility = Visibility.Collapsed;
            ShowStartChecks();
        }
    }

    private void FillMicrophones()
    {
        MicCombo.Items.Clear();
        var mics = VoiceLabRecorder.Microphones();
        foreach (var m in mics) MicCombo.Items.Add(m);
        if (mics.Count == 0)
        {
            MicCombo.Items.Add(L.Get("ui.voicelab.no_mic"));
            MicCombo.IsEnabled = false;
            MicCombo.SelectedIndex = 0;
            return;
        }
        MicCombo.IsEnabled = true;
        var saved = Session.Microphone;
        MicCombo.SelectedIndex = saved != null && mics.Contains(saved) ? mics.ToList().IndexOf(saved) : 0;
    }

    private int MicDevice => MicCombo.IsEnabled ? MicCombo.SelectedIndex : -1;

    private void MicCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (MicDevice < 0) return;
        Session.Microphone = MicCombo.SelectedItem as string;
        OpenMicrophone();
    }

    private void OpenMicrophone()
    {
        if (MicDevice < 0) return;
        try
        {
            _recorder.Open(MicDevice);
        }
        catch (Exception ex)
        {
            Status(L.Get("ui.voicelab.mic_failed", ex.Message));
        }
    }

    private async void RoomCheck_Click(object sender, RoutedEventArgs e)
    {
        if (MicDevice < 0 || _recorder.IsRecording) return;
        var path = Path.Combine(Path.GetTempPath(), "pitcrew-voicelab-room.wav");
        RoomCheckButton.IsEnabled = false;
        RoomCheckText.Text = L.Get("ui.voicelab.room_check_quiet");
        _recorder.Start(path);
        await Task.Delay(3000);
        var report = _recorder.Stop("");
        _recorder.Discard();
        RoomCheckButton.IsEnabled = true;
        RoomCheckText.Text = report.NoiseDb < -55 ? "✓ " + L.Get("ui.voicelab.room_quiet", report.NoiseDb.ToString("0"))
            : report.NoiseDb < -45 ? "• " + L.Get("ui.voicelab.room_ok", report.NoiseDb.ToString("0"))
            : "✗ " + L.Get("ui.voicelab.room_noisy", report.NoiseDb.ToString("0"));
    }

    // =================================================================================================================
    // step 2: record
    // =================================================================================================================

    private VoiceLabLine? Current => _index >= 0 && _index < _order.Count ? _order[_index] : null;

    private string TakePath(VoiceLabLine line) => Path.Combine(_lab.TakesDir(_lang), line.Id + ".wav");

    private void ShowLine()
    {
        var takes = Takes;
        var total = _all.Count;
        RecordCountText.Text = L.Get("ui.voicelab.record_count", takes, total,
            Math.Max(0, (int)Math.Round(VoiceLabLines.Minutes(_order.Where(l => !_lab.HasTake(_lang, l.Id))))));
        RecordProgress.Maximum = Math.Max(1, total);
        RecordProgress.Value = takes;
        var next = Milestones.FirstOrDefault(m => m > takes);
        RecordMilestoneText.Text = takes >= total ? L.Get("ui.voicelab.milestone_all")
            : takes >= VoiceLabService.MinimumTakes ? L.Get("ui.voicelab.milestone_can_train", total - takes)
            : L.Get("ui.voicelab.milestone_next", next == 0 ? total : next, (next == 0 ? total : next) - takes);
        RecordCoachCounts.Text = string.Join("   ", VoiceLabLines.Coaches.Select(c =>
            $"{c} {_all.Count(l => l.Coach == c && _lab.HasTake(_lang, l.Id))}/{_all.Count(l => l.Coach == c)}"));

        var line = Current;
        if (line == null)
        {
            LineText.Text = L.Get("ui.voicelab.all_recorded");
            CoachChip.Visibility = Visibility.Collapsed;
            ToneHintText.Text = "";
            RecordButton.IsEnabled = false;
            return;
        }
        CoachChip.Visibility = Visibility.Visible;
        var coach = Array.IndexOf(VoiceLabLines.Coaches, line.Coach);
        var color = (Color)ColorConverter.ConvertFromString(CoachColors[Math.Max(0, coach)]);
        CoachChip.Background = new SolidColorBrush(color);
        LineCard.BorderBrush = new SolidColorBrush(Color.FromArgb(0x60, color.R, color.G, color.B));
        CoachChipText.Text = line.Part == 'C' ? L.Get("ui.voicelab.numbers") : line.Coach;
        ToneHintText.Text = L.Get(line.Part == 'C' ? "ui.voicelab.tone_numbers" : $"ui.voicelab.tone_{line.Coach.ToLowerInvariant()}");
        LineText.Text = line.Text;
        RecordButton.IsEnabled = MicDevice >= 0;
        RecordButton.Content = _recorder.IsRecording ? "■  " + L.Get("ui.voicelab.stop") : "●  " + L.Get("ui.voicelab.record");
        PlayButton.IsEnabled = File.Exists(TakePath(line));
    }

    private void ToggleRecording()
    {
        var line = Current;
        if (line == null || MicDevice < 0) return;
        if (!_recorder.IsRecording)
        {
            StopPlayback();
            KeepAnywayButton.Visibility = Visibility.Collapsed;
            try
            {
                _recorder.Start(TakePath(line));
            }
            catch (Exception ex)
            {
                Status(L.Get("ui.voicelab.mic_failed", ex.Message));
                return;
            }
            if (_recordingSince == DateTime.MinValue) _recordingSince = DateTime.Now;
            TakeFeedbackText.Text = L.Get("ui.voicelab.recording_now");
            TakeFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(0xE6, 0x39, 0x46));
            ShowLine();
            return;
        }
        var before = Takes;
        var report = _recorder.Stop(line.Text);
        if (report.Ok)
        {
            _recorder.Keep();
            KeptLast(line);
            Praise(before);
            NextLine();
        }
        else
        {
            TakeFeedbackText.Text = "⚠ " + L.Get($"ui.voicelab.take_{report.Problem}");
            TakeFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x3B));
            KeepAnywayButton.Visibility = report.Problem is "noisy" or "short" ? Visibility.Visible : Visibility.Collapsed;
            ShowLine();
        }
    }

    private static readonly string[] PraiseKeys = { "ui.voicelab.take_ok1", "ui.voicelab.take_ok2", "ui.voicelab.take_ok3", "ui.voicelab.take_ok4" };

    private void Praise(int before)
    {
        var after = before + 1;
        var milestone = Milestones.FirstOrDefault(m => before < m && after >= m);
        TakeFeedbackText.Foreground = new SolidColorBrush(Color.FromRgb(0x4E, 0xCD, 0xC4));
        TakeFeedbackText.Text = milestone switch
        {
            VoiceLabService.MinimumTakes => "🏁 " + L.Get("ui.voicelab.milestone_reached_train", after),
            > 0 => "🏁 " + L.Get("ui.voicelab.milestone_reached", after),
            _ => "✓ " + L.Get(PraiseKeys[Random.Shared.Next(PraiseKeys.Length)]),
        };
        if (after == _all.Count) TakeFeedbackText.Text = "🏆 " + L.Get("ui.voicelab.milestone_all");
        if (!_breakHinted && _recordingSince != DateTime.MinValue && DateTime.Now - _recordingSince > TimeSpan.FromMinutes(20))
        {
            _breakHinted = true;
            Status(L.Get("ui.voicelab.break_hint"));
        }
    }

    private void NextLine()
    {
        var next = _order.FindIndex(_index + 1, l => !_lab.HasTake(_lang, l.Id));
        if (next < 0) next = _order.FindIndex(l => !_lab.HasTake(_lang, l.Id));
        _index = next;
        KeepAnywayButton.Visibility = Visibility.Collapsed;
        ShowLine();
        UpdateTabs();
    }

    private void RecordButton_Click(object sender, RoutedEventArgs e) => ToggleRecording();

    private void KeepAnyway_Click(object sender, RoutedEventArgs e)
    {
        var before = Takes;
        _recorder.Keep();
        if (Current is { } line) KeptLast(line);
        Praise(before);
        NextLine();
    }

    private void KeptLast(VoiceLabLine line)
    {
        _lastKept = line;
        LastTakeButton.Visibility = RedoLastButton.Visibility = Visibility.Visible;
    }

    /// <summary>Listen to the take just kept (the line on screen is the next one by then).</summary>
    private void LastTake_Click(object sender, RoutedEventArgs e)
    {
        if (_lastKept != null && File.Exists(TakePath(_lastKept))) Play(TakePath(_lastKept));
    }

    /// <summary>Back to the line just kept, to say it again; its take stays until the new one is kept.</summary>
    private void RedoLast_Click(object sender, RoutedEventArgs e)
    {
        if (_lastKept == null) return;
        if (_recorder.IsRecording) _recorder.Discard();
        var index = _order.IndexOf(_lastKept);
        if (index < 0) return;
        _index = index;
        TakeFeedbackText.Text = L.Get("ui.voicelab.redo_hint");
        TakeFeedbackText.Foreground = new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF));
        KeepAnywayButton.Visibility = Visibility.Collapsed;
        ShowLine();
    }

    private void AutoStop_Changed(object sender, RoutedEventArgs e)
    {
        if (_recorder == null) return;   // during InitializeComponent
        _autoStop = AutoStopCheck.IsChecked == true;
        try
        {
            if (_autoStop) File.Delete(AutoStopOffFile);
            else { Directory.CreateDirectory(_lab.Root); File.WriteAllText(AutoStopOffFile, ""); }
        }
        catch { }
    }

    private void SkipButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder.IsRecording) _recorder.Discard();
        _recorder.Discard();
        var next = _order.FindIndex(_index + 1, l => !_lab.HasTake(_lang, l.Id));
        _index = next >= 0 ? next : _index;
        TakeFeedbackText.Text = "";
        KeepAnywayButton.Visibility = Visibility.Collapsed;
        ShowLine();
    }

    private void PreviousButton_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder.IsRecording) _recorder.Discard();
        _index = Math.Max(0, _index - 1);
        TakeFeedbackText.Text = File.Exists(TakePath(_order[_index])) ? L.Get("ui.voicelab.redo_hint") : "";
        TakeFeedbackText.Foreground = new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF));
        KeepAnywayButton.Visibility = Visibility.Collapsed;
        ShowLine();
    }

    private void PlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (Current is { } line && File.Exists(TakePath(line))) Play(TakePath(line));
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (RecordPanel.Visibility != Visibility.Visible || e.OriginalSource is TextBox) return;
        switch (e.Key)
        {
            case Key.Space:
            case Key.Enter:
                ToggleRecording();
                e.Handled = true;
                break;
            case Key.P:
                // The line on screen if it has a take, else the one just kept
                if (Current is { } line && File.Exists(TakePath(line))) PlayButton_Click(this, e);
                else LastTake_Click(this, e);
                e.Handled = true;
                break;
            case Key.R:
                RedoLast_Click(this, e);
                e.Handled = true;
                break;
            case Key.S:
            case Key.Right:
                SkipButton_Click(this, e);
                e.Handled = true;
                break;
            case Key.Left:
            case Key.Back:
                PreviousButton_Click(this, e);
                e.Handled = true;
                break;
        }
    }

    // =================================================================================================================
    // step 3: train
    // =================================================================================================================

    private void ShowTraining()
    {
        var takes = Takes;
        var status = _lab.ReadStatus(_lang);
        var training = Session.IsTraining(_lang);
        TrainIntroText.Text = L.Get("ui.voicelab.train_intro", takes, VoiceLabService.MinimumTakes);
        var canTrain = _lab.IsSetUp && takes >= VoiceLabService.MinimumTakes && !training && !Session.IsBusy;
        TrainButton.IsEnabled = canTrain;
        TrainButton.Content = _lab.HasCheckpoint(_lang) ? L.Get("ui.voicelab.train_resume") : L.Get("ui.voicelab.train_start");
        PauseButton.IsEnabled = training;
        ListenNowButton.IsEnabled = _lab.HasCheckpoint(_lang) && !Session.IsSampling;

        if (!_lab.IsSetUp) TrainStateText.Text = L.Get("ui.voicelab.train_need_setup");
        else if (takes < VoiceLabService.MinimumTakes && !_lab.HasCheckpoint(_lang))
            TrainStateText.Text = L.Get("ui.voicelab.train_need_takes", VoiceLabService.MinimumTakes - takes);
        else if (Session.IsBusy && Session.Language == _lang && Session.Preparing)
            TrainStateText.Text = L.Get("ui.voicelab.train_preparing");
        else if (Session.AutoPaused) TrainStateText.Text = L.Get("ui.voicelab.train_paused_driving");
        else if (training) TrainStateText.Text = L.Get("ui.voicelab.train_running");
        else if (status?.State == "finished") TrainStateText.Text = "🏆 " + L.Get("ui.voicelab.train_finished");
        else if (status?.State == "out_of_memory") TrainStateText.Text = L.Get("ui.voicelab.train_oom");
        else if (_lab.HasCheckpoint(_lang)) TrainStateText.Text = L.Get("ui.voicelab.train_paused");
        else TrainStateText.Text = L.Get("ui.voicelab.train_ready");
        if (Session.LastError is { Length: > 0 } error && !training) TrainStateText.Text += "  " + L.Get("ui.voicelab.train_error", error);

        if (status != null && status.Total > 0)
        {
            TrainProgress.Maximum = status.Total;
            TrainProgress.Value = Math.Min(status.Total, status.Step);
            var eta = TimeSpan.FromSeconds(status.EtaSeconds);
            TrainDetailText.Text = L.Get("ui.voicelab.train_detail", status.Step, status.Total, (int)(100.0 * status.Step / status.Total))
                + (training && status.EtaSeconds > 0 ? "  ·  " + L.Get("ui.voicelab.train_eta", (int)eta.TotalHours, eta.Minutes) : "");
        }
        else
        {
            TrainProgress.Value = 0;
            TrainDetailText.Text = "";
        }
    }

    private void TrainButton_Click(object sender, RoutedEventArgs e)
    {
        Session.StartTraining(_lang, _all);
        ShowTraining();
    }

    private void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        Session.Pause();
        Status(L.Get("ui.voicelab.pausing"));
    }

    private async void ListenNow_Click(object sender, RoutedEventArgs e)
    {
        var lines = _all.Where(l => l.Part == 'B').ToList();
        if (lines.Count == 0) return;
        var line = lines[Random.Shared.Next(lines.Count)];
        Status(L.Get("ui.voicelab.listen_making", line.Text));
        ListenNowButton.IsEnabled = false;
        var path = await Session.SampleAsync(_lang, line.Text);
        ListenNowButton.IsEnabled = true;
        if (path != null)
        {
            Status($"{line.Coach}: \"{line.Text}\"");
            Play(path);
        }
        else Status(L.Get("ui.voicelab.listen_failed", _lab.LastError));
    }

    private void OnTrainingEvent(VoiceLabEvent ev) => Dispatcher.BeginInvoke(() =>
    {
        switch (ev.Event)
        {
            case "milestone":
                Status("🔊 " + L.Get("ui.voicelab.train_milestone", ev.Int("step")));
                break;
            case "finished":
                Status("🏆 " + L.Get("ui.voicelab.train_finished"));
                UpdateTabs();
                break;
            case "prepared":
                Status(L.Get("ui.voicelab.prepared", ev.Int("lines"), ev.Double("minutes").ToString("0")));
                break;
        }
        ShowTraining();
    });

    // =================================================================================================================
    // step 4: use
    // =================================================================================================================

    private void ShowUse()
    {
        ExportButton.IsEnabled = _lab.HasCheckpoint(_lang) && !_busy;
        ExportStatusText.Text = _exportedVoiceId != null ? "✓ " + L.Get("ui.voicelab.exported", VoiceName) : "";
        UseForPanel.Children.Clear();
        foreach (var coach in VoiceLabLines.Coaches)
        {
            var button = new Button
            {
                Content = L.Get("ui.voicelab.use_for_coach", coach), Style = (Style)FindResource("LabButton"),
                IsEnabled = _exportedVoiceId != null, Margin = new Thickness(0, 0, 8, 6),
            };
            button.Click += (_, _) =>
            {
                if (_exportedVoiceId == null) return;
                _host.UseVoiceForCoach(coach, _exportedVoiceId);
                Status("✓ " + L.Get("ui.voicelab.used_for", coach));
            };
            UseForPanel.Children.Add(button);
        }
    }

    private async void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Session.IsTraining(_lang)) { Status(L.Get("ui.voicelab.export_pause_first")); return; }
        _busy = true;
        ExportButton.IsEnabled = false;
        ExportStatusText.Text = L.Get("ui.voicelab.exporting");
        var path = await Task.Run(() => _lab.ExportAsync(_lang, VoiceName, CancellationToken.None));
        _busy = false;
        if (path == null)
        {
            ExportStatusText.Text = L.Get("ui.voicelab.export_failed", _lab.LastError);
            ShowUse();
            return;
        }
        var (ok, voiceId, error) = _host.ImportVoice(path);
        if (!ok)
        {
            ExportStatusText.Text = L.Get("ui.voicelab.export_failed", error);
            ShowUse();
            return;
        }
        _exportedVoiceId = voiceId;
        SaveProject();
        ShowUse();
        UpdateTabs();
        Status("✓ " + L.Get("ui.voicelab.exported", VoiceName));
    }

    // =================================================================================================================
    // step 5: share
    // =================================================================================================================

    private void Consent_Changed(object sender, RoutedEventArgs e) => ShareButton.IsEnabled = ConsentBox.IsChecked == true && !_busy;

    private async void ShareButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_host.Api.IsLoggedIn) { ShareStatusText.Text = L.Get("ui.voicelab.share_login"); return; }
        if (ConsentBox.IsChecked != true || _busy) return;
        var onnx = _lab.ExportPath(_lang, VoiceName);
        if (!File.Exists(onnx)) { ShareStatusText.Text = L.Get("ui.voicelab.share_export_first"); return; }
        _busy = true;
        ShareButton.IsEnabled = false;
        ShareProgress.Visibility = Visibility.Visible;
        ShareStatusText.Text = L.Get("ui.voicelab.share_sample");
        // The sample people hear before they download: Fred, because he is the liveliest.
        var fred = _all.Where(l => l.Coach == "Fred" && l.Part == 'B').ToList();
        var sampleText = fred.Count > 0 ? fred[Random.Shared.Next(fred.Count)].Text : _all.First().Text;
        var sample = await Session.SampleAsync(_lang, sampleText);
        if (sample == null)
        {
            ShareStatusText.Text = L.Get("ui.voicelab.listen_failed", _lab.LastError);
            _busy = false;
            ShareProgress.Visibility = Visibility.Collapsed;
            Consent_Changed(this, e);
            return;
        }
        ShareStatusText.Text = L.Get("ui.voicelab.share_uploading");
        var progress = new Progress<int>(p => ShareProgress.Value = p);
        var minutes = _all.Where(l => _lab.HasTake(_lang, l.Id)).Sum(l => l.Text.Split(' ').Length) / 150.0;
        var id = await _community.ShareAsync(onnx, sample, _lang, VoiceName, DescriptionBox.Text.Trim(), Takes, minutes, progress);
        _busy = false;
        ShareProgress.Visibility = Visibility.Collapsed;
        ShareStatusText.Text = id != null ? "✓ " + L.Get("ui.voicelab.shared") : L.Get("ui.voicelab.share_failed", _community.LastError);
        Consent_Changed(this, e);
        await LoadMyVoicesAsync();
    }

    private async Task LoadMyVoicesAsync()
    {
        MyVoicesPanel.Children.Clear();
        if (!_host.Api.IsLoggedIn)
        {
            MyVoicesPanel.Children.Add(Hint(L.Get("ui.voicelab.share_login")));
            return;
        }
        var mine = await _community.ListAsync(mine: true);
        if (mine.Count == 0) MyVoicesPanel.Children.Add(Hint(L.Get("ui.voicelab.my_voices_none")));
        foreach (var voice in mine)
        {
            var status = voice.Status switch
            {
                "approved" => "✓ " + L.Get("ui.voicelab.status_approved", voice.Downloads),
                "rejected" => "✗ " + L.Get("ui.voicelab.status_rejected", voice.ReviewNote),
                _ => "⏳ " + L.Get("ui.voicelab.status_pending"),
            };
            var delete = new Button { Content = L.Get("ui.voicelab.delete"), Style = (Style)FindResource("LabButton") };
            delete.Click += async (_, _) =>
            {
                if (_confirmDelete != voice.Id)
                {
                    _confirmDelete = voice.Id;
                    delete.Content = L.Get("ui.voicelab.delete_confirm");
                    return;
                }
                _confirmDelete = null;
                if (await _community.DeleteAsync(voice.Id)) Status(L.Get("ui.voicelab.deleted", voice.Name));
                await LoadMyVoicesAsync();
            };
            MyVoicesPanel.Children.Add(Row($"{LanguageName(voice.Language)} · {voice.Name}", status, delete));
        }
    }

    // =================================================================================================================
    // community
    // =================================================================================================================

    private async Task LoadCommunityAsync()
    {
        CommunityStatusText.Text = L.Get("ui.voicelab.community_loading");
        var counts = await _community.LanguagesAsync();
        if (counts.Count == 0 && _community.LastError.Length > 0)
        {
            CommunityStatusText.Text = L.Get("ui.voicelab.community_offline");
            return;
        }
        LanguageBoard.Children.Clear();
        foreach (var (code, name) in LanguageNames)
        {
            var n = counts.GetValueOrDefault(code);
            var chip = new RadioButton
            {
                Content = n > 0 ? $"{name}  {n}" : $"{name}  ✦", Tag = code, GroupName = "CommunityLang",
                Style = (Style)FindResource("StepTab"), Margin = new Thickness(0, 0, 6, 6), IsChecked = code == _communityLang,
                ToolTip = n > 0 ? L.Get("ui.voicelab.community_count", n) : L.Get("ui.voicelab.community_wanted_tip"),
            };
            chip.Checked += async (_, _) =>
            {
                _communityLang = code;
                await LoadCommunityListAsync(counts.GetValueOrDefault(code));
            };
            LanguageBoard.Children.Add(chip);
        }
        await LoadCommunityListAsync(counts.GetValueOrDefault(_communityLang));
    }

    private async Task LoadCommunityListAsync(int count)
    {
        CommunityList.Children.Clear();
        var name = LanguageName(_communityLang);
        if (count == 0)
        {
            CommunityStatusText.Text = "✦ " + L.Get("ui.voicelab.community_wanted", name);
            return;
        }
        CommunityStatusText.Text = L.Get("ui.voicelab.community_count_in", count, name);
        foreach (var voice in await _community.ListAsync(_communityLang))
        {
            var localId = CommunityVoiceClient.LocalVoiceId(voice);
            var play = new Button { Content = "▶", Style = (Style)FindResource("LabButton"), ToolTip = L.Get("ui.voicelab.play_sample") };
            play.Click += async (_, _) =>
            {
                var sample = await _community.DownloadSampleAsync(voice);
                if (sample != null) Play(sample);
            };
            var install = new Button { Style = (Style)FindResource("RedButton") };
            void ShowInstalled()
            {
                var installed = _host.IsVoiceInstalled(localId);
                install.Content = installed ? L.Get("ui.voicelab.use_for_coach", "…") : L.Get("ui.voicelab.install");
                install.Tag = installed;
            }
            ShowInstalled();
            install.Click += async (_, _) =>
            {
                if (install.Tag is true)
                {
                    var menu = new ContextMenu();
                    foreach (var coach in VoiceLabLines.Coaches)
                    {
                        var item = new MenuItem { Header = coach };
                        item.Click += (_, _) =>
                        {
                            _host.UseVoiceForCoach(coach, localId);
                            Status("✓ " + L.Get("ui.voicelab.used_for", coach));
                        };
                        menu.Items.Add(item);
                    }
                    menu.PlacementTarget = install;
                    menu.IsOpen = true;
                    return;
                }
                install.IsEnabled = false;
                var progress = new Progress<int>(p => install.Content = $"{p}%");
                var onnx = await _community.DownloadVoiceAsync(voice, Path.Combine(Path.GetTempPath(), "pitcrew-community-voices"), progress);
                var (ok, _, error) = onnx != null ? _host.ImportVoice(onnx) : (false, "", _community.LastError);
                install.IsEnabled = true;
                Status(ok ? "✓ " + L.Get("ui.voicelab.installed", voice.Name) : L.Get("ui.voicelab.install_failed", error));
                ShowInstalled();
            };
            var detail = L.Get("ui.voicelab.community_detail", voice.Maker, (int)Math.Round(voice.Minutes), voice.Downloads)
                         + (voice.Description.Length > 0 ? "\n" + voice.Description : "");
            CommunityList.Children.Add(Row(voice.Name, detail, play, install));
        }
    }

    private static string LanguageName(string code) => LanguageNames.FirstOrDefault(l => l.Code == code).Name ?? code;

    // =================================================================================================================
    // shared bits
    // =================================================================================================================

    private void Step_Checked(object sender, RoutedEventArgs e)
    {
        if (CommunityPanel == null) return;   // the first tab is checked while the window is still being built
        var step = int.Parse((string)((RadioButton)sender).Tag);
        var panels = new FrameworkElement[] { StartPanel, RecordPanel, TrainPanel, UsePanel, SharePanel, CommunityPanel };
        for (var i = 0; i < panels.Length; i++) panels[i].Visibility = i == step ? Visibility.Visible : Visibility.Collapsed;
        if (step == 1)
        {
            OpenMicrophone();
            ShowLine();
            Focus();
        }
        else if (_recorder.IsRecording) _recorder.Discard();
        if (step == 2) ShowTraining();
        if (step == 3) ShowUse();
        if (step == 4)
        {
            ShareButton.IsEnabled = ConsentBox.IsChecked == true && !_busy;
            _ = LoadMyVoicesAsync();
        }
        if (step == 5) _ = LoadCommunityAsync();
    }

    private Border Row(string title, string detail, params Button[] buttons)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = title, Foreground = Brushes.White, FontSize = 13, FontWeight = FontWeights.SemiBold });
        text.Children.Add(Hint(detail));
        grid.Children.Add(text);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var b in buttons) actions.Children.Add(b);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);
        return new Border { Style = (Style)FindResource("Card"), Child = grid };
    }

    private TextBlock Hint(string text) => new() { Text = text, Style = (Style)FindResource("Hint") };

    private void Status(string text) => StatusText.Text = text;

    private void Play(string path)
    {
        StopPlayback();
        try
        {
            _playerFile = new AudioFileReader(path);
            _player = new WaveOutEvent();
            _player.Init(_playerFile);
            _player.Play();
        }
        catch (Exception ex)
        {
            Status(ex.Message);
        }
    }

    private void StopPlayback()
    {
        _player?.Stop();
        _player?.Dispose();
        _player = null;
        _playerFile?.Dispose();
        _playerFile = null;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    // =================================================================================================================
    // the training outlives the window
    // =================================================================================================================

    /// <summary>
    /// One training at a time, owned by the app rather than the window: close the lab and it keeps going. It pauses
    /// when a game starts (the game gets the graphics card) and continues when the game is gone; <see cref="Shutdown"/>
    /// pauses it when PitCrew closes, and the next start in the lab picks up from there.
    /// </summary>
    public static class Session
    {
        public static readonly VoiceLabService Lab = new();
        public static VoiceLabHost? Host;
        public static string? Language;
        public static string? Microphone;
        public static string LastError = "";
        public static bool AutoPaused { get; private set; }
        public static bool Preparing { get; private set; }
        public static bool IsSampling { get; private set; }
        public static event Action<VoiceLabEvent>? Progress;

        private static string? _trainingLang;
        private static IReadOnlyList<VoiceLabLine>? _trainingLines;
        private static Task? _task;
        private static bool _userPaused;
        private static DispatcherTimer? _watch;

        public static bool IsBusy => _task is { IsCompleted: false };
        public static bool IsTraining(string lang) => IsBusy && _trainingLang == lang;

        public static void StartTraining(string lang, IReadOnlyList<VoiceLabLine> lines)
        {
            if (IsBusy) return;
            _trainingLang = lang;
            _trainingLines = lines;
            _userPaused = false;
            AutoPaused = false;
            LastError = "";
            _task = Task.Run(() => RunAsync(lang, lines, prepare: true));
            _watch ??= new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background, (_, _) => Watch(),
                Application.Current.Dispatcher);
            _watch.Start();
        }

        private static async Task RunAsync(string lang, IReadOnlyList<VoiceLabLine> lines, bool prepare)
        {
            try
            {
                Lab.WriteKit();
                if (prepare)
                {
                    // Takes recorded since the last time join the dataset; after a pause for a game it is unchanged.
                    Preparing = true;
                    var prepared = await Lab.PrepareAsync(lang, lines, e => Progress?.Invoke(e), CancellationToken.None);
                    Preparing = false;
                    if (prepared == null)
                    {
                        LastError = Lab.LastError;
                        return;
                    }
                }
                var result = await Lab.TrainAsync(lang, e => Progress?.Invoke(e), CancellationToken.None);
                if (result == null) LastError = Lab.LastError;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
            finally
            {
                Preparing = false;
                Progress?.Invoke(new VoiceLabEvent("stopped", default));
            }
        }

        /// <summary>Every 5 s: a game started -> pause; it stopped again -> carry on.</summary>
        private static void Watch()
        {
            var driving = Host?.IsDriving() == true;
            if (IsBusy && driving && !AutoPaused)
            {
                AutoPaused = true;
                if (_trainingLang != null) Lab.PauseTraining(_trainingLang);
            }
            else if (!IsBusy && AutoPaused && !driving && !_userPaused && _trainingLang != null && _trainingLines != null)
            {
                var lang = _trainingLang;
                var lines = _trainingLines;
                AutoPaused = false;
                _task = Task.Run(() => RunAsync(lang, lines, prepare: false));
            }
            else if (!IsBusy && !AutoPaused)
            {
                _watch?.Stop();
            }
        }

        public static void Pause()
        {
            _userPaused = true;
            AutoPaused = false;
            if (_trainingLang != null) Lab.PauseTraining(_trainingLang);
        }

        public static async Task<string?> SampleAsync(string lang, string text)
        {
            IsSampling = true;
            try { return await Task.Run(() => Lab.SampleAsync(lang, text, CancellationToken.None)); }
            finally { IsSampling = false; }
        }

        /// <summary>PitCrew is closing: let the training save and stop (it resumes from there next time).</summary>
        public static void Shutdown()
        {
            if (IsBusy && _trainingLang != null) Lab.PauseTraining(_trainingLang);
        }
    }
}
