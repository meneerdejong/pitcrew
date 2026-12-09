using PitCrewSharp.Services;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokeDisplayNameAsync(Action<string, bool> check)
    {
        var token = _profile;
        var original = _host.Store.GetCoachSetting("display_name") ?? "";
        var calls = new List<string>();
        var release = new TaskCompletionSource<(bool, string?, string?, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _savedDisplayName = "A"; _displayNameUncertain = false; _displayName.Text = "B";
            _displayNameFixture = name => { calls.Add(name); return calls.Count == 1 ? release.Task : Task.FromResult((true, (string?)null, (string?)null, name)); };
            var first = SaveDisplayNameAsync(token); _displayName.Text = "A";
            var flush = SaveDisplayNameAsync(token, requireSuccess: true);
            release.SetResult((true, null, null, "B")); await first; await flush;
            check("display_name_flush_waits_and_saves_latest_edit", calls.SequenceEqual(["B", "A"]) && _savedDisplayName == "A" && _host.Engine.PlayerSpokenName == "A");

            calls.Clear(); _displayName.Text = "B";
            var releaseFlush = new TaskCompletionSource<(bool, string?, string?, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            _displayNameFixture = name => { calls.Add(name); return calls.Count == 1 ? releaseFlush.Task : Task.FromResult((true, (string?)null, (string?)null, name)); };
            var pendingFlush = SaveDisplayNameAsync(token, requireSuccess: true); _displayName.Text = "C";
            releaseFlush.SetResult((true, null, null, "B")); await pendingFlush;
            check("display_name_flush_includes_edits_made_during_request", calls.SequenceEqual(["B", "C"]) && _savedDisplayName == "C");

            calls.Clear(); _displayName.Text = "B";
            _displayNameFixture = name => { calls.Add(name); return Task.FromResult((false, (string?)null, (string?)null, "")); };
            await SaveDisplayNameAsync(token); _displayName.Text = "C";
            _displayNameFixture = name => { calls.Add(name); return Task.FromResult((true, (string?)null, (string?)null, name)); };
            await SaveDisplayNameAsync(token, requireSuccess: true);
            check("display_name_retries_after_uncertain_server_result", calls.SequenceEqual(["B", "C"]) && !_displayNameUncertain);

            _displayName.Text = "name@example.invalid"; var blocked = false;
            try { await SaveDisplayNameAsync(token, requireSuccess: true); }
            catch (InvalidOperationException) { blocked = true; }
            check("display_name_invalid_flush_preserves_input", blocked && _displayName.Text == "name@example.invalid");
            _displayName.Text = "B"; blocked = false;
            _displayNameFixture = _ => Task.FromResult((false, (string?)null, (string?)null, ""));
            try { await SaveDisplayNameAsync(token, requireSuccess: true); }
            catch (InvalidOperationException) { blocked = true; }
            check("display_name_failed_flush_preserves_input", blocked && _displayName.Text == "B" && _displayNameUncertain);

            var path = _displayNameProfilePath!;
            _displayName.Text = "unsaved draft"; RememberDisplayNameDraft();
            check("display_name_preserves_uncertain_profile_draft", _displayNameDrafts.GetValueOrDefault(path) == "unsaved draft");
            _displayNameDrafts.Remove(path);

            calls.Clear(); _displayName.Text = "D";
            _displayNameFixture = name => { calls.Add(name); return Task.FromResult((true, (string?)null, (string?)null, name)); };
            using var connection = LocalTelemetryDatabase.CreateConnection(_host.Store.GetDatabasePath(), readOnly: false);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TRIGGER display_name_fixture_fail BEFORE INSERT ON coach_settings WHEN NEW.setting_key = 'display_name' BEGIN SELECT RAISE(ABORT, 'fixture'); END";
            command.ExecuteNonQuery();
            var localFailure = false;
            try { await SaveDisplayNameAsync(token, requireSuccess: true); }
            catch (Exception) { localFailure = true; }
            finally { command.CommandText = "DROP TRIGGER display_name_fixture_fail"; command.ExecuteNonQuery(); }
            _displayName.Text = "C"; await SaveDisplayNameAsync(token, requireSuccess: true);
            check("display_name_local_write_failure_retries_server", localFailure && calls.SequenceEqual(["D", "C"]) && !_displayNameUncertain);
        }
        finally
        {
            _displayNameFixture = null; _savedDisplayName = original; _displayNameUncertain = false;
            _host.UseProfile(token, h => { h.Store.SaveCoachSetting("display_name", original); h.Engine.PlayerSpokenName = original; });
            var previous = _refreshing; _refreshing = true;
            try { _displayName.Text = original; _displayNameStatus.Text = ""; } finally { _refreshing = previous; }
        }
    }
}
