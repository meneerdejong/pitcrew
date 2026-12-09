using System.Data.SQLite;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokeNightProposalsAsync(Action<string, bool> check)
    {
        var root = Path.Combine(_host.DataRoot, "night-proposal-fixtures"); Directory.CreateDirectory(root);
        using var a = new LocalTelemetryStore(); a.Initialize(Path.Combine(root, "a"));
        using var b = new LocalTelemetryStore(); b.Initialize(Path.Combine(root, "b"));
        var responses = new ResponseManager();
        var trigger = responses.GetTriggerTypes("Jack").First(t => responses.DefaultTexts("en", "Jack", t)?.Count > 0);
        var initial = responses.DefaultTexts("en", "Jack", trigger)!.ToList();
        var proposal = new NightProposal("fixture", "2026-11-05", "Jack", trigger, "en", initial[0], "A safe test line", "test");
        check("night_proposal_take_changes_only_one_line", LinuxNightProposals.Take(a, responses, proposal) == "taken"
            && responses.UserTexts("en", "Jack", trigger) is { } changed && changed[0] == proposal.Proposed && changed.Skip(1).SequenceEqual(initial.Skip(1)));
        check("night_proposal_decisions_are_profile_local", LinuxNightProposals.Read(a).ContainsKey(proposal.Id) && !LinuxNightProposals.Read(b).ContainsKey(proposal.Id));
        check("night_proposal_undo_restores_default_layer", LinuxNightProposals.Undo(a, responses, proposal)
            && responses.UserTexts("en", "Jack", trigger) == null && !LinuxNightProposals.Read(a).ContainsKey(proposal.Id));
        LinuxNightProposals.Take(a, responses, proposal);
        LinuxCoachTexts.Set(a, responses, "Jack", "en", trigger, ["Later user edit"]);
        check("night_proposal_undo_preserves_later_user_edit", !LinuxNightProposals.Undo(a, responses, proposal)
            && responses.UserTexts("en", "Jack", trigger)?.SequenceEqual(new[] { "Later user edit" }) == true);
        var stale = proposal with { Id = "stale" };
        check("night_proposal_stale_line_not_applied", LinuxNightProposals.Take(a, responses, stale) == "gone");
        LinuxCoachTexts.Set(a, responses, "Jack", "en", trigger, initial);
        var invalid = proposal with { Id = "invalid", Proposed = "Invalid {99999}" };
        check("night_proposal_invalid_placeholder_refused", LinuxNightProposals.Take(a, responses, invalid) == "refused"
            && responses.UserTexts("en", "Jack", trigger) == null);
        var left = proposal with { Id = "left" };
        check("night_proposal_can_leave_then_take", LinuxNightProposals.Leave(a, left) == "left"
            && LinuxNightProposals.Take(a, responses, left) == "taken");
        LinuxNightProposals.Undo(a, responses, left);
        using (var conn = new SQLiteConnection("Data Source=" + Path.Combine(root, "a", "telemetry.db")))
        {
            conn.Open(); using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER fail_night BEFORE UPDATE ON coach_settings WHEN NEW.setting_key = 'ui_night_proposal_decisions' BEGIN SELECT RAISE(ABORT, 'fixture'); END"; cmd.ExecuteNonQuery();
        }
        var failed = false;
        try { LinuxNightProposals.Take(a, responses, proposal with { Id = "atomic" }); }
        catch (SQLiteException) { failed = true; }
        check("night_proposal_failed_commit_rolls_back_lines_and_cache", failed && responses.UserTexts("en", "Jack", trigger) == null
            && LinuxCoachTexts.Read(a, "Jack").GetValueOrDefault("en")?.ContainsKey(trigger) != true && !LinuxNightProposals.Read(a).ContainsKey("atomic"));

        var nightFolder = Path.Combine(root, "night"); var proposals = Path.Combine(nightFolder, "proposals"); Directory.CreateDirectory(proposals);
        var json = JsonSerializer.Serialize(new { debrief = "Fixture debrief", tekstvoorstellen = new[] { new { coach = "Jack", trigger, taal = "en", huidige_tekst = initial[0], voorstel = "A safe test line", waarom = "Fixture" } } });
        File.WriteAllText(Path.Combine(proposals, "2026-11-05.json"), json);
        check("night_proposal_missing_folder_is_empty", new NightProposalStore(Path.Combine(root, "absent")).All().Count == 0);
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(proposals, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            _nightProposalFixture = new NightProposalStore(nightFolder); Navigate("coaches");
            ((Button)FindNamed(_pages["coaches"], "night_refresh")!).RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            var rows = (StackPanel)FindNamed(_pages["coaches"], "night_proposals")!;
            var take = (Button?)FindNamed(rows, "night_take");
            take?.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            check("night_proposal_ui_take_from_read_only_folder", take != null && _host.Responses.UserTexts("en", "Jack", trigger)?[0] == "A safe test line"
                && !File.Exists(Path.Combine(proposals, "besluiten.json")));
            var undo = (Button?)FindNamed(rows, "night_undo"); undo?.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            check("night_proposal_ui_undo", undo != null && _host.Responses.UserTexts("en", "Jack", trigger) == null);
            var staleButton = (Button?)FindNamed(rows, "night_take"); var previousProfile = _host.ProfileToken;
            await _host.LogoutAsync(); RefreshProfile();
            staleButton?.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
            check("night_proposal_stale_button_after_logout_does_nothing", staleButton != null && previousProfile.IsCancellationRequested
                && _host.Responses.UserTexts("en", "Jack", trigger) == null && LinuxNightProposals.Read(_host.Store).Count == 0);
        }
        finally
        {
            _nightProposalFixture = null;
            if (OperatingSystem.IsLinux()) File.SetUnixFileMode(proposals, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
