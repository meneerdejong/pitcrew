#if DEBUG
using Avalonia.Controls;
using Avalonia.Interactivity;
using PitCrewSharp.Services.Desktop;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.LinuxApp;

public sealed partial class MainWindow
{
    // Real routed buttons and interaction state, with offline, in-memory replies only.
    private async Task SmokeLinuxUpdateRaceAsync(Action<string, bool> check)
    {
        if (!_host.OfflineMode || Program.Option("--smoke-test") == null)
            throw new InvalidOperationException("The update fixture requires the isolated offline smoke host.");
        Navigate("settings");
        var page = _pages["settings"];
        var checkButton = FindNamed(page, "linux_update_check") as Button;
        var downloadButton = FindNamed(page, "linux_update_download") as Button;
        var status = FindNamed(page, "linux_update_status") as TextBlock;
        var downloadStatus = FindNamed(page, "linux_update_download_status") as TextBlock;
        if (checkButton == null || downloadButton == null || status == null || downloadStatus == null)
        { check("linux_update_race_controls_exist", false); return; }

        static TaskCompletionSource<T> Pending<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateCheck = Pending<LinuxUpdateResult>();
        var staleProfileCheck = Pending<LinuxUpdateResult>();
        var closingCheck = Pending<LinuxUpdateResult>();
        var deferredPicker = Pending<string?>();
        var download = Pending<string>();
        var staleProfileDownload = Pending<string>();
        var available = new LinuxUpdateResult(LinuxUpdateState.Available, "9.0.1", "fixture-only", new string('a', 64));
        int checks = 0, finishedChecks = 0, downloads = 0, pickerCalls = 0;
        var deliveredProgress = new List<int>();
        IProgress<int>? activeProgress = null;
        bool originalClosing = _closing;
        async Task<bool> Until(Func<bool> predicate)
        {
            for (var i = 0; i < 250 && !predicate(); i++) await Task.Delay(20);
            return predicate();
        }
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Avalonia.Controls.Button.ClickEvent));
        static async Task<string> WaitForCancellation(CancellationToken token)
        { await Task.Delay(Timeout.InfiniteTimeSpan, token); return "unreachable"; }
        async Task SimulateFailedClose()
        {
            var drained = _linuxUpdatePublicationGate.BeginCloseAsync();
            foreach (var scope in _linuxUpdateScopes.ToArray()) scope.Cancel();
            await drained;
            _linuxUpdatePublicationGate.ResumeAfterFailedClose();
        }
        _linuxUpdateSmokeFakes = new LinuxUpdateSmokeFakes(
            _ => (++checks) switch
            {
                1 or 4 or 6 or 7 => Task.FromResult(available),
                2 => lateCheck.Task,
                3 => staleProfileCheck.Task,
                5 => closingCheck.Task,
                _ => Task.FromResult(new LinuxUpdateResult(LinuxUpdateState.Unknown))
            },
            _ => ++pickerCalls == 4 ? deferredPicker.Task : Task.FromResult<string?>("synthetic-folder"),
            (_, folder, progress, cancellation) =>
            {
                if (folder != "synthetic-folder") throw new InvalidOperationException("Unexpected fixture folder");
                activeProgress = progress;
                progress.Report(37);
                return ++downloads switch
                {
                    1 => download.Task,
                    2 => staleProfileDownload.Task,
                    3 => WaitForCancellation(cancellation),
                    _ => Task.FromException<string>(new InvalidOperationException("Unexpected fixture download"))
                };
            },
            () => finishedChecks++,
            value => deliveredProgress.Add(value));

        try
        {
            var pageVisible = await Until(() => checkButton.IsEffectivelyVisible);
            check("linux_update_race_settings_page_visible", pageVisible && ReferenceEquals(_settingsBody.Content, page));
            Click(checkButton);
            var firstFinished = await Until(() => finishedChecks == 1 && downloadButton.IsEffectivelyVisible);
            check("linux_update_race_initial_check", firstFinished && checks == 1 && checkButton.IsEnabled &&
                checkButton.IsEffectivelyVisible && downloadButton.IsEffectivelyVisible);

            Click(checkButton);
            var secondStarted = await Until(() => checks == 2 && !checkButton.IsEnabled);
            Click(downloadButton);
            var downloadStarted = await Until(() => downloads == 1 && downloadStatus.Text == L.Get("ui.linux.update_progress", 37));
            check("linux_update_race_download_starts_during_check", secondStarted && downloadStarted && pickerCalls == 1);
            lateCheck.TrySetResult(new LinuxUpdateResult(LinuxUpdateState.Unknown));
            var secondFinished = await Until(() => finishedChecks == 2);
            check("linux_update_race_late_check_keeps_progress_and_button_disabled", secondFinished && !checkButton.IsEnabled &&
                downloadButton.IsVisible && downloadStatus.Text == L.Get("ui.linux.update_progress", 37));
            Click(checkButton); // Deliberately route an event even though the actual control is disabled.
            await Task.Delay(60);
            check("linux_update_race_disabled_check_cannot_restart", checks == 2 && !checkButton.IsEnabled &&
                downloadStatus.Text == L.Get("ui.linux.update_progress", 37));
            download.TrySetResult("/synthetic/PitCrew-test.tar.gz");
            var downloadFinished = await Until(() => checkButton.IsEnabled &&
                downloadStatus.Text == L.Get("ui.linux.update_downloaded", "/synthetic/PitCrew-test.tar.gz"));
            check("linux_update_race_controls_recover_after_download", downloadFinished);

            Click(checkButton);
            var profileCheckStarted = await Until(() => checks == 3);
            var previousProfile = _host.ProfileToken;
            await _host.LogoutAsync(); RefreshProfile();
            staleProfileCheck.TrySetResult(available);
            var profileCheckFinished = await Until(() => finishedChecks == 3);
            check("linux_update_race_profile_switch_rejects_old_check", profileCheckStarted && profileCheckFinished &&
                previousProfile.IsCancellationRequested && status.Text == "" && !downloadButton.IsVisible);

            Click(checkButton);
            var newProfileReady = await Until(() => finishedChecks == 4 && downloadButton.IsVisible);
            Click(downloadButton);
            var profileDownloadStarted = await Until(() => downloads == 2 && activeProgress != null);
            previousProfile = _host.ProfileToken;
            await _host.LogoutAsync(); RefreshProfile();
            activeProgress?.Report(88);
            staleProfileDownload.TrySetResult("/synthetic/stale.tar.gz");
            var profileDownloadFinished = await Until(() => checkButton.IsEnabled);
            var staleProgressDelivered = await Until(() => deliveredProgress.Contains(88));
            check("linux_update_race_profile_switch_rejects_old_download", newProfileReady && profileDownloadStarted &&
                profileDownloadFinished && staleProgressDelivered && previousProfile.IsCancellationRequested && status.Text == "" &&
                downloadStatus.Text == "" && !downloadButton.IsVisible);

            Click(checkButton);
            var closingCheckStarted = await Until(() => checks == 5);
            _closing = true; // Exercise the real closing guard without destroying the smoke window/report.
            closingCheck.TrySetResult(available);
            var closingCheckFinished = await Until(() => finishedChecks == 5);
            check("linux_update_race_closing_rejects_old_check", closingCheckStarted && closingCheckFinished &&
                status.Text == "" && downloadStatus.Text == "" && !downloadButton.IsVisible);

            _closing = false; RefreshProfile();
            Click(checkButton);
            var closeDownloadReady = await Until(() => finishedChecks == 6 && downloadButton.IsVisible);
            Click(downloadButton);
            var closeDownloadStarted = await Until(() => downloads == 3);
            await SimulateFailedClose();
            var closeDownloadFinished = await Until(() => checkButton.IsEnabled);
            check("linux_update_close_attempt_cancels_without_false_error", closeDownloadReady && closeDownloadStarted &&
                closeDownloadFinished && downloadStatus.Text == "" && !_profile.IsCancellationRequested);

            RefreshProfile(); Click(checkButton);
            var pickerReady = await Until(() => finishedChecks == 7 && downloadButton.IsVisible);
            Click(downloadButton);
            var pickerStarted = await Until(() => pickerCalls == 4);
            await SimulateFailedClose();
            check("linux_update_uncancellable_picker_stays_pending", pickerReady && pickerStarted && !checkButton.IsEnabled && !deferredPicker.Task.IsCompleted);
            deferredPicker.TrySetResult("synthetic-folder");
            var pickerFinished = await Until(() => checkButton.IsEnabled);
            check("linux_update_stale_picker_cannot_start_download", pickerFinished && downloads == 3 && downloadStatus.Text == "");
        }
        finally
        {
            _closing = originalClosing;
            lateCheck.TrySetResult(new LinuxUpdateResult(LinuxUpdateState.Unknown));
            staleProfileCheck.TrySetResult(new LinuxUpdateResult(LinuxUpdateState.Unknown));
            closingCheck.TrySetResult(new LinuxUpdateResult(LinuxUpdateState.Unknown));
            deferredPicker.TrySetResult(null);
            _linuxUpdatePublicationGate.ResumeAfterFailedClose();
            download.TrySetCanceled(); staleProfileDownload.TrySetCanceled();
            _linuxUpdateSmokeFakes = null;
            RefreshProfile();
        }
    }
}
#endif
