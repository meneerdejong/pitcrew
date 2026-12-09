using System.Globalization;

namespace PitCrewSharp.Services.Desktop;

/// <summary>
/// The housekeeping of Windows' MainWindow.Retention.cs: old screenshots go, telemetry older than 30 days is trimmed to each
/// session's fastest valid lap (<see cref="TelemetryRetention"/>) and the local ratings catch up. Once per database per run of
/// the app, in the background, a little after the start so it never competes with the login and the first screens.
/// </summary>
public sealed partial class LinuxDesktopHost
{
    private readonly HashSet<string> _retentionDone = new(StringComparer.Ordinal);

    /// <summary>The last session the ratings catch-up looked at (a coach setting, so per database), as on Windows.</summary>
    private const string RatingsCheckedKey = "local_ratings_checked_upto";

    private readonly TimeSpan _retentionDelay;
    private TaskCompletionSource _retentionFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Done when the housekeeping of the current database has run, or was cut short by closing the app.</summary>
    public Task RetentionFinished { get { lock (_state) return _retentionFinished.Task; } }

    /// <summary>Compacting rewrites the whole file and holds the write lock meanwhile: not while a game runs or a session records.</summary>
    private bool MayCompact()
    {
        lock (_state) return !_disposed && Store.CurrentSessionId == 0 && _activeReader?.IsConnected != true;
    }

    private void StartRetention()
    {
        var path = Store.GetDatabasePath();
        if (string.IsNullOrEmpty(path) || !_retentionDone.Add(path)) return;
        var coaching = _offline;
        var profile = ProfileToken;
        var finished = _retentionFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        long checkedUpTo = long.TryParse(Store.GetCoachSetting(RatingsCheckedKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var upTo) ? upTo : 0;
        QueueWork(async () =>
        {
            try { await Task.Delay(_retentionDelay, _lifetime.Token); }
            catch (OperationCanceledException) { finished.TrySetResult(); throw; }
            try
            {
                var (files, bytes) = _screenshots.PurgeOlderThan(TimeSpan.FromDays(1));
                if (files > 0) Log($"Retention: {files} old screenshots removed ({bytes / 1048576.0:N0} MB)");
                var result = TelemetryRetention.Run(path, apply: true, vacuum: MayCompact(), log: message => Log("Retention: " + message), mayCompact: MayCompact);
                if (result.Sessions > 0 || result.WaitingForSync > 0)
                    Log($"Retention: {result.Rows:N0} telemetry rows from {result.Sessions} sessions older than {TelemetryRetention.KeepDays} days " +
                        $"(fastest lap kept in {result.KeptLaps}), {result.WaitingForSync} wait for upload; {result.BytesBefore / 1048576.0:N0} -> {result.BytesAfter / 1048576.0:N0} MB");
                if (result.PicturePasses > 0)
                    Log($"Retention: old pictures emptied in {result.PicturePasses:N0} corner passes; {result.BytesBefore / 1048576.0:N0} -> {result.BytesAfter / 1048576.0:N0} MB");
            }
            catch (Exception error) when (error is not OperationCanceledException) { Log("RetentionError: " + error.Message); }

            // The local driver ratings of the sessions driven before they were kept (OfflineCoachingService)
            try
            {
                long current;
                lock (_state) current = Store.GetDatabasePath() == path ? Store.CurrentSessionId : 0;
                var (counted, last) = coaching.CatchUpRatings(checkedUpTo, current, _lifetime.Token);
                if (last > checkedUpTo)
                    lock (_state)
                        if (!_disposed && !profile.IsCancellationRequested && Store.GetDatabasePath() == path)
                            Store.SaveCoachSetting(RatingsCheckedKey, last.ToString(CultureInfo.InvariantCulture));
                if (counted > 0) Log($"LocalRatings: {counted} earlier sessions counted in the local ratings (up to session {last})");
            }
            catch (Exception error) when (error is not OperationCanceledException) { Log("LocalRatingsError: " + error.Message); }
            finally { finished.TrySetResult(); }
        });
    }
}
