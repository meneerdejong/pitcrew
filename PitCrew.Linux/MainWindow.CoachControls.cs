using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private Control CoachControlsPage()
    {
        var panel = Stack();
        foreach (var coach in new[] { "Jack", "Carlo", "Fred" })
        {
            var key = coach switch { "Jack" => "x.jack_driving_coach", "Carlo" => "x.carlo_race_engineer_2", _ => "x.fred_commentator" };
            var content = Stack(Check(key,
                () => coach == "Jack" ? _host.Settings.JackEnabled : coach == "Carlo" ? _host.Settings.CarloEnabled : _host.Settings.FredEnabled,
                value => UpdatePreferences(s => { if (coach == "Jack") s.JackEnabled = value; else if (coach == "Carlo") s.CarloEnabled = value; else s.FredEnabled = value; })));
            foreach (var (session, label) in new[] { ("Practice", "ui.session.practice"), ("Qualify", "ui.session.qualify"), ("Race", "ui.session.race"), ("TimeAttack", "ui.session.time_attack") })
            {
                var setting = coach + "_" + session;
                var slider = new Slider { Minimum = 0, Maximum = 100, TickFrequency = 10, IsSnapToTickEnabled = true, MinWidth = 160, Name = "frequency_" + setting };
                var percent = new TextBlock { Width = 42, VerticalAlignment = VerticalAlignment.Center };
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
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("130,*,50"), ColumnSpacing = 12 };
                row.Children.Add(Label(label, 11)); Grid.SetColumn(slider, 1); row.Children.Add(slider); Grid.SetColumn(percent, 2); row.Children.Add(percent);
                content.Children.Add(row);
            }
            if (coach == "Jack") content.Children.Add(Check("x.countdown_to_the_braking_point_turn_in_a", () => _host.Settings.JackCountdownEnabled,
                value => UpdatePreferences(s => s.JackCountdownEnabled = value)));
            if (coach == "Jack") content.Children.Add(Check("ui.coach.jack_brief", () => _host.Settings.JackBrief,
                value => UpdatePreferences(s => s.JackBrief = value)));
            if (coach == "Jack")
            {
                // The count-down earlier (right) or later: a headset that delays the sound. Saved a quarter of a second after the last move.
                var slider = new Slider { Minimum = -300, Maximum = 300, TickFrequency = 50, IsSnapToTickEnabled = true, MinWidth = 160, Name = "jack_cue_shift" };
                var value = new TextBlock { Width = 56, VerticalAlignment = VerticalAlignment.Center };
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
                    value.Text = CueShiftText(_host.Settings.JackCueShiftMs);
                });
                slider.PropertyChanged += (_, e) =>
                {
                    if (!CanEdit || e.Property != Slider.ValueProperty) return;
                    profile = _profile; draft = (int)slider.Value; dirty = true;
                    value.Text = CueShiftText(draft);
                    TryAction(() => _host.UseProfile(profile, h => h.Engine.CornerCueShiftMs = draft));
                    timer.Stop(); timer.Start();
                };
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("130,*,56"), ColumnSpacing = 12 };
                var caption = Label("ui.coach.jack_cue_shift", 11); caption.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
                row.Children.Add(caption); Grid.SetColumn(slider, 1); row.Children.Add(slider); Grid.SetColumn(value, 2); row.Children.Add(value);
                content.Children.Add(row);
            }
            panel.Children.Add(Section(key, content));
        }
        panel.Children.Add(Section("x.spotter", Check("x.spotter_spoken", () => _host.Settings.SpotterEnabled, value => UpdatePreferences(s => s.SpotterEnabled = value)),
            Check("x.carlo_spotter_glow", () => _host.Settings.SpotterGlow, value => UpdatePreferences(s => s.SpotterGlow = value))));
        return Scroll(panel);
    }
}
