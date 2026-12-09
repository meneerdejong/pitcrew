using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private async Task SmokeUiEditsAsync(Action<string, bool> check)
    {
        _host.ProcessFrame(new TelemetryData { GameState = GameState.FrontEnd });
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Navigate("championship");
        var start = FindNamed(_pages["championship"], "champ_start") as Button;
        start?.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        check("start_without_season_no_crash", start != null && _host.Championship.Snapshot.Season == null && !_closing
            && _latestStatus == Services.Localization.L.Get("ui.champ.export_no_champ"));
        Select(_provider, "openai");
        _aiKey.Text = "native-offline-test-only"; _aiModel.Text = "native-smoke-model";
        _promptEditors["Jack"].Text = "Native smoke prompt";
        await FlushEditsAsync(); // The same flush called by the window-X; no artificial LostFocus.
        check("unfocused_ai_edits_flushed", _host.Ai.HasApiKey && _host.Ai.Model == "native-smoke-model");
        check("unfocused_prompt_flushed", _host.Ai.GetPrompt("Jack", "en") == "Native smoke prompt");
        using (var restored = new AiChatService())
        {
            await restored.LoadSettingsAsync(Path.Combine(_host.ProfileDirectory, "ai_settings.json"));
            check("ai_flush_survives_restart", restored.HasApiKey && restored.Model == "native-smoke-model");
        }
        // Check the flushed bytes with an independent read-only connection. Opening another writer here
        // is not a restart and runs migrations against the still-running host. Sequential host restart
        // (including this same prompt key) is covered by CoachPreferencesTests.
        using (var read = _host.Store.CreateReadConnection())
        {
            read.Open(); using var cmd = read.CreateCommand();
            cmd.CommandText = "SELECT setting_value FROM coach_settings WHERE setting_key = @key";
            cmd.Parameters.AddWithValue("@key", "jack_system_prompt_en");
            var diskPrompt = cmd.ExecuteScalar() as string;
            check("prompt_flush_is_readable_from_disk", diskPrompt == "Native smoke prompt");
        }
        Select(_provider, "anthropic"); await SaveAiFormAsync();
        check("provider_drafts_never_cross_provider", !_host.Ai.HasApiKey);
        Select(_provider, "openai"); await SaveAiFormAsync();
        check("typed_provider_key_preserved", _host.Ai.HasApiKey);
        _promptEditors["Jack"].Text = "Correct antwoord <img src=x>";
        _host.UpdateSettings(s => s.Language = "nl");
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        check("prompt_user_text_survives_locale", _promptEditors["Jack"].Text == "Correct antwoord <img src=x>");
        check("default_prompt_changes_language", _promptEditors["Carlo"].Text == _host.Ai.GetPrompt("Carlo", "nl"));
        _host.UpdateSettings(s => s.Language = "en");
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        await FlushEditsAsync();
        await UpdateAiAsync(_profile, ai => ai.Configure("none", ""));
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel(); _profile = cancelled.Token;
            var volume = _host.Settings.Volume;
            UpdatePreferences(s => s.Volume = .01f);
            _aiKey.Text = "stale-edit-must-not-save"; _aiDirty = true; await SaveAiFormAsync();
            check("stale_forms_cannot_write_settings_or_keys", _host.Settings.Volume == volume && !_host.Ai.HasApiKey);
            bool called = false; await Guarded(token => { called = true; return Task.CompletedTask; });
            check("stale_async_actions_use_form_identity", !called);
        }
        RefreshProfile(); _aiDirty = false;
    }
}
