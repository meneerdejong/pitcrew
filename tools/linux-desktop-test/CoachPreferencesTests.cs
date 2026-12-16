using PitCrewSharp.Services.Desktop;

internal static class CoachPreferencesTests
{
    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        var root = Path.Combine(fixture, "coach-preferences");
        await using (var host = new LinuxDesktopHost(root, offline: true))
        {
            host.UpdateSettings(s =>
            {
                s.VoicesEnabled = false;
                s.CoachFrequencies["Jack_Practice"] = 30;
                s.JackCountdownEnabled = false;
                s.JackBrief = true;
                s.JackCueShiftMs = 150;
            });
            host.SetCoachPrompt("Jack", "Sequential restart prompt fixture");
            using (var read = host.Store.CreateReadConnection())
            {
                read.Open(); using var cmd = read.CreateCommand();
                cmd.CommandText = "SELECT setting_value FROM coach_settings WHERE setting_key='jack_system_prompt_en'";
                check("Separate SQLite reader sees a committed prompt", cmd.ExecuteScalar() as string == "Sequential restart prompt fixture", null);
            }
            check("Linux coaching frequencies affect the real engine", host.Engine.GetSessionFrequency("Jack", "Practice") == 30, null);
            check("Linux countdown uses the real corner coach", !host.Engine.CornerCountdownEnabled, null);
            check("Jack's short explanations reach the real corner coach", host.Engine.CornerBriefEnabled, null);
            check("Without the brake trainer there is no meter and no beep", !host.Engine.BrakeTrainerEnabled && host.BrakeMeterNow == null, null);
            host.UpdateSettings(s => { s.BrakeBeeps = true; s.BrakeMeter = true; s.BeepVolume = 150; });
            check("The beeps replace Jack's count-down in the real engine", host.Engine is { BrakeTrainerEnabled: true, BrakeTrainerSound: true, CornerCountdownEnabled: false, BrakeBeepVolume: 1.5f }, null);
            check("An earlier count-down reaches the real corner coach", host.Engine.CornerCueShiftMs == 150, host.Engine.CornerCueShiftMs.ToString());
        }
        await using (var host = new LinuxDesktopHost(root, offline: true))
        {
            check("Coaching frequency survives a new host", host.Settings.CoachFrequencies["Jack_Practice"] == 30 && host.Engine.GetSessionFrequency("Jack", "Practice") == 30, null);
            check("Coach prompt survives a sequential host restart", host.GetCoachPrompt("Jack") == "Sequential restart prompt fixture", null);
            check("Countdown preference survives a new host", !host.Settings.JackCountdownEnabled && !host.Engine.CornerCountdownEnabled, null);
            check("Linux writes the Windows-compatible coaching keys", host.Store.GetCoachSetting("ui_jack_practice_freq") == "30" && host.Store.GetCoachSetting("ui_jack_countdown") == "False", null);
            check("The brake trainer survives a new host, under the keys Windows reads", host.Settings is { BrakeBeeps: true, BrakeMeter: true, BeepVolume: 150 }
                && host.Store.GetCoachSetting("ui_countdown") == "beeps" && host.Store.GetCoachSetting("ui_brake_trainer") == "True"
                && host.Store.GetCoachSetting("ui_beep_volume") == "150", host.Store.GetCoachSetting("ui_countdown"));
            check("Short explanations survive a new host, under the key Windows reads", host.Settings.JackBrief && host.Engine.CornerBriefEnabled
                && host.Store.GetCoachSetting("ui_jack_brief") == "True", null);
            check("The count-down shift survives a new host, under the key Windows reads", host.Settings.JackCueShiftMs == 150 && host.Engine.CornerCueShiftMs == 150
                && host.Store.GetCoachSetting("ui_jack_cue_shift") == "150", host.Store.GetCoachSetting("ui_jack_cue_shift"));
            host.Store.SaveCoachSetting("ui_carlo_qualify_freq", "40");
            host.Store.SaveCoachSetting("ui_jack_cue_shift", "-900");
        }
        await using (var host = new LinuxDesktopHost(root, offline: true))
        {
            check("Linux imports a Windows coaching frequency", host.Settings.CoachFrequencies["Carlo_Qualify"] == 40 && host.Engine.GetSessionFrequency("Carlo", "Qualify") == 40, null);
            check("Unchanged session frequencies retain the Windows default", host.Engine.GetSessionFrequency("Fred", "Race") == 100, null);
            check("A count-down shift out of range is held at the limit", host.Settings.JackCueShiftMs == -300 && host.Engine.CornerCueShiftMs == -300, host.Settings.JackCueShiftMs.ToString());
        }
    }
}
