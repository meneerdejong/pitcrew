using System;
using System.Globalization;
using System.Collections.Generic;
using System.Threading.Tasks;
using PitCrewSharp.Services;

namespace PitCrewSharp.App;

/// <summary>
/// Housekeeping after a profile's database is opened: old screenshots go, and telemetry older than 30 days is trimmed to
/// each session's fastest valid lap (<see cref="TelemetryRetention"/>). Once per database per run of the app, in the
/// background, a little after the start so it never competes with the login and the first screens.
/// </summary>
public partial class MainWindow
{
    private readonly HashSet<string> _retentionDone = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The last session the ratings catch-up looked at (a coach setting, so per database).</summary>
    private const string RatingsCheckedKey = "local_ratings_checked_upto";

    private void StartRetention(string dbPath)
    {
        if (string.IsNullOrEmpty(dbPath) || !_retentionDone.Add(dbPath)) return;
        var coaching = OfflineCoaching;   // made here, on the UI thread
        var profileToken = _profileSync.ProfileToken;
        long ratingsCheckedUpTo = long.TryParse(_localStore.GetCoachSetting(RatingsCheckedKey), out var upTo) ? upTo : 0;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(20));
            try
            {
                if (_screenshotService != null)
                {
                    var (files, bytes) = _screenshotService.PurgeOlderThan(TimeSpan.FromDays(1));
                    if (files > 0) LogAction("Retention", $"{files} old screenshots removed ({bytes / 1048576.0:N0} MB)");
                }
                // Compacting rewrites the whole file and holds the write lock meanwhile: not while a game is running or a
                // session is recorded, checked again right before it starts (bug report #6).
                bool mayCompact() => _localStore.CurrentSessionId == 0 && !_memoryReader.IsConnected;
                var r = TelemetryRetention.Run(dbPath, apply: true, vacuum: mayCompact(),
                    log: msg => LogAction("Retention", msg), mayCompact: mayCompact);
                if (r.Sessions > 0 || r.WaitingForSync > 0)
                    LogAction("Retention", $"{r.Rows:N0} telemetry rows from {r.Sessions} sessions older than " +
                        $"{TelemetryRetention.KeepDays} days (fastest lap kept in {r.KeptLaps}), {r.WaitingForSync} wait for " +
                        $"upload; {r.BytesBefore / 1048576.0:N0} -> {r.BytesAfter / 1048576.0:N0} MB");
                if (r.PicturePasses > 0)
                    LogAction("Retention", $"old pictures emptied in {r.PicturePasses:N0} corner passes; " +
                        $"{r.BytesBefore / 1048576.0:N0} -> {r.BytesAfter / 1048576.0:N0} MB");
            }
            catch (Exception ex)
            {
                LogAction("RetentionError", ex.Message);
            }

            // The local driver ratings of the sessions driven before they were kept (OfflineCoachingService)
            try
            {
                var currentId = await Dispatcher.InvokeAsync(() => _localStore.GetDatabasePath() == dbPath ? _localStore.CurrentSessionId : 0);
                var (counted, last) = coaching.CatchUpRatings(ratingsCheckedUpTo, currentId, CancellationToken.None);
                if (last > ratingsCheckedUpTo)
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (!profileToken.IsCancellationRequested && _localStore.GetDatabasePath() == dbPath)
                            _localStore.SaveCoachSetting(RatingsCheckedKey, last.ToString(CultureInfo.InvariantCulture));
                    });
                if (counted > 0) LogAction("LocalRatings", $"{counted} earlier sessions counted in the local ratings (up to session {last})");
            }
            catch (Exception ex)
            {
                LogAction("LocalRatingsError", ex.Message);
            }
        });
    }
}
