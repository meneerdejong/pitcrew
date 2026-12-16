using Avalonia.Controls;
using Avalonia.Threading;
using PitCrewSharp.LinuxApp.Views;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private WindowsSourceLayout _windowsCoachControls = null!;

    // The three coach cards are built from the same XAML as Windows; settings still use the real Linux host.
    private Control WindowsCoachControlsPage()
    {
        var layout = _windowsCoachControls = new WindowsSourceLayout(update => _translations.Add(update));
        var root = layout.Build("TabContent6");
        root.IsVisible = true; // Windows initially hides this tab until it is selected.

        void BindCheck(string name, Func<bool> read, Action<bool> write)
        {
            var box = (CheckBox)layout.Named[name];
            _profileRefresh.Add(() => box.IsChecked = read());
            box.IsCheckedChanged += (_, _) => { if (CanEdit) TryAction(() => write(box.IsChecked == true)); };
        }
        BindCheck("JackEnabledCheck", () => _host.Settings.JackEnabled, value => UpdatePreferences(s => s.JackEnabled = value));
        BindCheck("CarloEnabledCheck", () => _host.Settings.CarloEnabled, value => UpdatePreferences(s => s.CarloEnabled = value));
        BindCheck("FredEnabledCheck", () => _host.Settings.FredEnabled, value => UpdatePreferences(s => s.FredEnabled = value));
        // What counts down to the corner, and the brake meter: as on Windows (MainWindow.BrakeTrainer)
        var countdown = (ComboBox)layout.Named["CountdownCombo"];
        void ShowCountdownRows()
        {
            layout.Named["BeepVolumeRow"].IsVisible = _host.Settings.BrakeBeeps;
            layout.Named["JackCueShiftRow"].IsVisible = _host.Settings.BrakeBeeps || _host.Settings.JackCountdownEnabled;
        }
        _profileRefresh.Add(() =>
        {
            string choice = _host.Settings.BrakeBeeps ? "beeps" : _host.Settings.JackCountdownEnabled ? "jack" : "off";
            countdown.SelectedItem = countdown.Items.OfType<WindowsSourceChoice>().First(c => (string?)c.Tag == choice);
            ShowCountdownRows();
        });
        countdown.SelectionChanged += (_, _) =>
        {
            if (!CanEdit || countdown.SelectedItem is not WindowsSourceChoice choice) return;
            TryAction(() => UpdatePreferences(s => (s.JackCountdownEnabled, s.BrakeBeeps) = ((string?)choice.Tag == "jack", (string?)choice.Tag == "beeps")));
            ShowCountdownRows();
        };
        BindCheck("BrakeTrainerCheck", () => _host.Settings.BrakeMeter, value => { UpdatePreferences(s => s.BrakeMeter = value); ApplyBrakeMeter(); });
        {
            // The beeps' volume: a beep at every step, saved a quarter of a second after the last move
            var slider = (Slider)layout.Named["BeepVolume"];
            var label = (TextBlock)layout.Named["BeepVolumeLabel"];
            slider.TickFrequency = 10; slider.IsSnapToTickEnabled = true;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            var profile = _profile; var draft = 100; var dirty = false;
            void Save()
            {
                timer.Stop();
                if (dirty && _host.UpdateSettings(profile, s => s.BeepVolume = draft)) dirty = false;
            }
            timer.Tick += (_, _) => TryAction(Save);
            _editFlushers.Add(token => { if (token == profile) Save(); return Task.CompletedTask; });
            _profileRefresh.Add(() =>
            {
                timer.Stop(); dirty = false; profile = _profile;
                slider.Value = _host.Settings.BeepVolume;
                label.Text = _host.Settings.BeepVolume + "%";
            });
            slider.PropertyChanged += (_, e) =>
            {
                if (!CanEdit || e.Property != Slider.ValueProperty) return;
                profile = _profile; draft = (int)slider.Value; dirty = true;
                label.Text = draft + "%";
                TryAction(() => _host.UseProfile(profile, h => { h.Engine.BrakeBeepVolume = draft / 100f; h.Engine.PreviewBrakeBeep(); }));
                timer.Stop(); timer.Start();
            };
        }
        BindCheck("JackBriefCheck", () => _host.Settings.JackBrief, value => UpdatePreferences(s => s.JackBrief = value));
        BindCheck("SpotterCheck", () => _host.Settings.SpotterEnabled, value => UpdatePreferences(s => s.SpotterEnabled = value));
        BindCheck("SpotterGlowCheck", () => _host.Settings.SpotterGlow, value => UpdatePreferences(s => s.SpotterGlow = value));

        foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
        foreach (var (suffix, session) in new[] { ("P", "Practice"), ("Q", "Qualify"), ("R", "Race"), ("TT", "TimeAttack") })
        {
            var setting = coach + "_" + session;
            var slider = (Slider)layout.Named[coach + "Freq" + suffix];
            var percent = (TextBlock)layout.Named[coach + "Freq" + suffix + "Label"];
            slider.TickFrequency = 10; slider.IsSnapToTickEnabled = true;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            var profile = _profile; var draft = 100; var dirty = false;
            void Save()
            {
                timer.Stop();
                if (dirty && _host.UpdateSettings(profile, s => s.CoachFrequencies[setting] = draft)) dirty = false;
            }
            timer.Tick += (_, _) => TryAction(Save);
            _editFlushers.Add(token => { if (token == profile) Save(); return Task.CompletedTask; });
            _profileRefresh.Add(() =>
            {
                timer.Stop(); dirty = false; profile = _profile;
                slider.Value = _host.Settings.CoachFrequencies.GetValueOrDefault(setting, 100);
                percent.Text = ((int)slider.Value).ToString() + "%";
            });
            slider.PropertyChanged += (_, e) =>
            {
                if (!CanEdit || e.Property != Slider.ValueProperty) return;
                profile = _profile; draft = (int)slider.Value; dirty = true;
                percent.Text = draft + "%";
                TryAction(() => _host.UseProfile(profile, h => h.Engine.SetSessionFrequency(coach, session, draft)));
                timer.Stop(); timer.Start();
            };
        }
        // Jack's count-down earlier or later: the same slider as Windows, saved a quarter of a second after the last move.
        {
            var slider = (Slider)layout.Named["JackCueShift"];
            var label = (TextBlock)layout.Named["JackCueShiftLabel"];
            slider.TickFrequency = 50; slider.IsSnapToTickEnabled = true;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            var profile = _profile; var draft = 0; var dirty = false;
            void Save()
            {
                timer.Stop();
                if (dirty && _host.UpdateSettings(profile, s => s.JackCueShiftMs = draft)) dirty = false;
            }
            timer.Tick += (_, _) => TryAction(Save);
            _editFlushers.Add(token => { if (token == profile) Save(); return Task.CompletedTask; });
            _profileRefresh.Add(() =>
            {
                timer.Stop(); dirty = false; profile = _profile;
                slider.Value = _host.Settings.JackCueShiftMs;
                label.Text = CueShiftText(_host.Settings.JackCueShiftMs);
            });
            slider.PropertyChanged += (_, e) =>
            {
                if (!CanEdit || e.Property != Slider.ValueProperty) return;
                profile = _profile; draft = (int)slider.Value; dirty = true;
                label.Text = CueShiftText(draft);
                TryAction(() => _host.UseProfile(profile, h => h.Engine.CornerCueShiftMs = draft));
                timer.Stop(); timer.Start();
            };
        }
        return Scroll(root);
    }

    private static string CueShiftText(int ms) => (ms > 0 ? "+" : "") + ms.ToString(System.Globalization.CultureInfo.InvariantCulture) + " ms";
}
