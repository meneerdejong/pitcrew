using Avalonia.Controls;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    // The server saves all four choices together. Keep controls disabled during a
    // request so an older response cannot overwrite a more recent selection.
    private (Func<CancellationToken, Task> Load, Action Reset) SocialPrivacy(
        Views.WindowsSourceLayout source, Action<string> say)
    {
        var boxes = new Dictionary<string, CheckBox>
        {
            ["stats"] = (CheckBox)source.Named["SocialShowStats"],
            ["sessions"] = (CheckBox)source.Named["SocialShowSessions"],
            ["teams"] = (CheckBox)source.Named["SocialShowTeams"],
            ["presets"] = (CheckBox)source.Named["SocialShowPresets"]
        };
        long generation = 0;
        bool filling = false, saving = false;
        Dictionary<string, bool>? saved = null;
        bool Valid(CancellationToken token) => Current(token) && token == _profile && token == _host.ProfileToken;
        void Enable(bool enabled) { foreach (var box in boxes.Values) box.IsEnabled = enabled; }
        void Fill(Dictionary<string, bool> values)
        {
            filling = true;
            try { foreach (var (key, box) in boxes) box.IsChecked = values.GetValueOrDefault(key, true); }
            finally { filling = false; }
        }
        void Reset()
        {
            generation++;
            saving = false;
            saved = null;
            Enable(false);
            Fill(boxes.Keys.ToDictionary(key => key, _ => false));
        }
        async Task Load(CancellationToken token)
        {
            if (saving) return;
            var request = ++generation;
            Enable(false);
            saved = null;
            var client = SocialFor(token);
            if (client == null) return;
            var values = await client.MyPrivacyAsync();
            if (!Valid(token) || request != generation) return;
            if (values == null) { say("ui.social.failed"); return; }
            saved = boxes.Keys.ToDictionary(key => key, key => values.GetValueOrDefault(key, true));
            Fill(saved);
            Enable(true);
        }
        async Task Save(CancellationToken token)
        {
            if (!Valid(token) || saved == null || saving) return;
            var client = SocialFor(token);
            if (client == null) { Reset(); return; }
            var previous = saved;
            var values = boxes.ToDictionary(pair => pair.Key, pair => pair.Value.IsChecked == true);
            var request = ++generation;
            saving = true;
            Enable(false);
            try
            {
                var ok = await client.SetMyPrivacyAsync(values);
                if (!Valid(token) || request != generation) return;
                if (ok) saved = values;
                else { Fill(previous); say("ui.social.failed"); }
            }
            finally
            {
                if (Valid(token) && request == generation) { saving = false; Enable(saved != null); }
            }
        }
        foreach (var box in boxes.Values)
            box.IsCheckedChanged += (_, _) => { if (!filling && saved != null && !saving) _ = Guarded(Save); };
        Reset();
        return (Load, Reset);
    }
}
