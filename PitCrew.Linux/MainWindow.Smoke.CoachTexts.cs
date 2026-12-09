using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokeCoachTextsAsync(Action<string, bool> check)
    {
        var root = Path.Combine(_host.DataRoot, "coach-text-fixtures");
        Directory.CreateDirectory(root);
        using var a = new LocalTelemetryStore(); a.Initialize(Path.Combine(root, "a"));
        using var b = new LocalTelemetryStore(); b.Initialize(Path.Combine(root, "b"));
        var responses = new ResponseManager();
        var trigger = responses.GetTriggerTypes("Jack").First(t => responses.DefaultTexts("en", "Jack", t)?.Count > 0);
        var defaults = responses.DefaultTexts("en", "Jack", trigger)!.ToList();
        check("coach_text_user_lines_save_and_activate", LinuxCoachTexts.Set(a, responses, "Jack", "en", trigger, ["Test line"])
            && responses.UserTexts("en", "Jack", trigger)?.SequenceEqual(new[] { "Test line" }) == true);
        check("coach_text_invalid_placeholder_is_not_saved", !LinuxCoachTexts.Set(a, responses, "Jack", "en", trigger, ["Invalid {999999}"])
            && responses.UserTexts("en", "Jack", trigger)?.SequenceEqual(new[] { "Test line" }) == true);
        LinuxCoachTexts.Load(b, responses);
        check("coach_text_profile_switch_clears_user_cache", responses.UserTexts("en", "Jack", trigger) == null);
        LinuxCoachTexts.Load(a, responses);
        check("coach_text_profile_restore_loads_saved_lines", responses.UserTexts("en", "Jack", trigger)?.SequenceEqual(new[] { "Test line" }) == true);
        check("coach_text_empty_override_silences_trigger", LinuxCoachTexts.Set(a, responses, "Jack", "en", trigger, [])
            && responses.UserTexts("en", "Jack", trigger) is { Count: 0 });
        check("coach_text_default_removes_override", LinuxCoachTexts.Set(a, responses, "Jack", "en", trigger, defaults)
            && responses.UserTexts("en", "Jack", trigger) == null);
        a.SaveCoachSetting("jack_coach_texts", "{broken");
        try { LinuxCoachTexts.Set(a, responses, "Jack", "en", trigger, ["Must not replace broken data"]); }
        catch (System.Text.Json.JsonException) { }
        check("coach_text_corrupt_json_preserved", a.GetCoachSetting("jack_coach_texts") == "{broken");
        var registry = new CoachTextDrafts(); var key = ("Jack", "en", trigger);
        registry.For("profile-a")[key] = "Draft during expiry";
        using var expired = new CancellationTokenSource(); expired.Cancel(); var wrote = false;
        var accepted = _host.UseProfile(expired.Token, _ => wrote = true);
        check("coach_text_expired_profile_draft_isolated_and_recoverable", !accepted && !wrote
            && !registry.For("profile-b").ContainsKey(key) && registry.For("profile-a")[key] == "Draft during expiry");

        Navigate("coaches");
        var editor = (Avalonia.Controls.TextBox)FindNamed(_pages["coaches"], "coach_text_editor")!;
        var original = editor.Text; var oldProfile = _host.ProfileToken;
        var beforeLogout = _host.Store.GetCoachSetting("jack_coach_texts");
        editor.Text = "Unsent draft during logout";
        await _host.LogoutAsync(); RefreshProfile();
        check("coach_text_logout_keeps_unsent_editor_draft", oldProfile.IsCancellationRequested && editor.Text == "Unsent draft during logout"
            && _host.Store.GetCoachSetting("jack_coach_texts") == beforeLogout);
        editor.Text = original; await FlushEditsAsync();
    }
}
