using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    private void SmokeSyncProgressUi(Action<string, bool> check)
    {
        Navigate("account");
        _username.Text = "sync-ui-fixture";
        SetStatus("stale-sync-message");
        RenderSyncProgress(new(DesktopSyncStage.Downloading, 0, 0, 0, 8000), force: true);
        check("sync_ui_shows_download_progress_with_no_uploads", _syncProgressText.Text == L.Get("ui.sync.cache_progress", 0, 8000));
        check("sync_hud_replaces_stale_message_with_live_download", _latestStatus == _syncProgressText.Text);
        check("sync_ui_does_not_ask_to_start_an_active_download", !_incompleteDownloadsText.IsVisible);
        check("sync_ui_offers_cancel_for_a_background_download", _cancelSynchronization.IsVisible && _cancelSynchronization.IsEnabled);
        RenderSyncProgress(new(DesktopSyncStage.Failed, 0, 0, 0, 8000), force: true);
        check("sync_ui_does_not_call_an_interrupted_download_complete", _syncProgressText.Text == L.Get("ui.sync.download_failed") && !_cancelSynchronization.IsVisible);
        check("sync_progress_does_not_recreate_account_edits", _username.Text == "sync-ui-fixture");
        _lastSyncResult = new(0, 0, 0, 0, 0, [], CurrentWaits: true);
        RenderSyncResult();
        check("sync_result_shows_recording_waits_near_controls", _syncResultText.Text == L.Get("ui.sync.current_waits")
            && _syncResultText.Parent != null);
        _lastSyncResult = new(0, 0, 0, 0, 0, ["fixture error"], CurrentWaits: true);
        RenderSyncResult();
        check("sync_result_keeps_error_when_recording_waits", _syncResultText.Text!.Contains("fixture error")
            && _syncResultText.Text.Contains(L.Get("ui.sync.current_waits")));
        _lastSyncResult = null; _syncResultText.Text = "";
        _username.Text = "";
        RefreshSyncProgress(force: true); Ready();
    }
}
