// Offline regression checks: only unique temporary profiles and fake HTTP, never a game, microphone or real account.
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PitCrewSharp.Services;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

var root = Path.Combine(Path.GetTempPath(), "pitcrew-sync-safety-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
Environment.SetEnvironmentVariable(AppLog.FolderVariable, Path.Combine(root, "logs"));
int passed = 0, failed = 0;
void Check(string name, bool okay) { Console.WriteLine($"{(okay ? "PASS" : "FAIL")} {name}"); if (okay) passed++; else failed++; }
JsonElement Json(string value) => JsonDocument.Parse(value).RootElement.Clone();
long Scalar(string folder, string sql)
{
    using var db = new SqliteConnection($"Data Source={Path.Combine(folder, "telemetry.db")}"); db.Open();
    using var cmd = db.CreateCommand(); cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar());
}
void Execute(string folder, string sql)
{
    using var db = new SqliteConnection($"Data Source={Path.Combine(folder, "telemetry.db")}"); db.Open();
    using var cmd = db.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
}
var server = Json("""{"id":101,"track_name":"Fixture","car_name":"Fixture","session_type":"Practice","started_at":"2026-10-24T10:00:00Z","total_telemetry":3,"total_laps":1}""");
var first = Json("""[{"timestamp":"2026-10-24T10:00:01Z","lap":1,"speed":100},{"timestamp":"2026-10-24T10:00:02Z","lap":1,"speed":101}]""");
var last = Json("""[{"timestamp":"2026-10-24T10:00:03Z","lap":1,"speed":102}]""");
var laps = Json("""[{"lap_number":1,"lap_time":60,"valid":1,"timestamp":"2026-10-24T10:01:00Z"}]""");
try
{
    var gate = new ProfileSyncGate();
    using (var firstLease = gate.TryBegin())
    {
        Check("first sync enters", firstLease != null);
        Check("second sync cannot enter", gate.TryBegin() == null);
        var old = firstLease!.Token;
        gate.ChangeProfile();
        Check("profile switch cancels old sync", old.IsCancellationRequested);
        Check("new profile token is independent", !gate.ProfileToken.IsCancellationRequested);
        Check("new sync waits for old continuation to finish", gate.TryBegin() == null);
    }
    using (var next = gate.TryBegin()) Check("next profile can sync after old lease ends", next != null);

    string folder = Path.Combine(root, "download-profile");
    int local;
    using (var store = new LocalTelemetryStore())
    {
        Check("temporary database initializes", store.Initialize(folder));
        var progress = store.PrepareSessionPull(server); local = progress.LocalId;
        Check("new pull is incomplete", local > 0 && !progress.Complete && progress.Offset == 0);
        store.InsertPulledTelemetry(local, first, expectedOffset: 0, nextAfterId: 20);
        Check("frame insert and offset persist together", store.GetPullOffset(local) == 2 && Scalar(folder, "SELECT COUNT(*) FROM telemetry") == 2);
        Check("downloaded data is never queued for upload", store.GetSyncStats().UnsyncedSessions == 0 && store.GetSyncStats().UnsyncedTelemetry == 0);
        bool staleRejected = false;
        try { store.InsertPulledTelemetry(local, first, expectedOffset: 0); } catch (InvalidOperationException) { staleRejected = true; }
        Check("stale batch cannot duplicate downloaded frames", staleRejected && Scalar(folder, "SELECT COUNT(*) FROM telemetry") == 2);
    }
    using (var store = new LocalTelemetryStore())
    {
        Check("database reopens after simulated crash", store.Initialize(folder));
        var resumed = store.PrepareSessionPull(server);
        Check("same session resumes at committed offset", resumed.LocalId == local && resumed.Offset == 2 && resumed.AfterId == 20 && !resumed.Complete);
        bool failedBatch = false;
        try { store.InsertPulledTelemetry(local, Json("""[{"timestamp":"one"},{"timestamp":"two","lap":2147483648}]"""), expectedOffset: 2); }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException) { failedBatch = true; }
        Check("bad page rolls back all rows and progress", failedBatch && store.GetPullOffset(local) == 2 && Scalar(folder, "SELECT COUNT(*) FROM telemetry") == 2);
        store.InsertPulledTelemetry(local, last, expectedOffset: 2, nextAfterId: 30);
        Check("finished frames still wait for laps", !store.PrepareSessionPull(server).Complete && store.GetPullOffset(local) == 3);
        store.InsertPulledLapTimes(local, laps, completePull: true);
        Check("laps and completed marker commit together", store.PrepareSessionPull(server).Complete && Scalar(folder, "SELECT COUNT(*) FROM lap_times") == 1);
        store.InsertPulledLapTimes(local, laps, completePull: true);
        Check("retrying lap completion does not duplicate laps", Scalar(folder, "SELECT COUNT(*) FROM lap_times") == 1);
        Execute(folder, "DELETE FROM telemetry WHERE id = (SELECT MAX(id) FROM telemetry); UPDATE sessions SET pull_completed=1,pull_offset=0");
        var repair = store.PrepareSessionPull(server);
        Check("managed incomplete copy is detected and safely restarted", !repair.Complete && repair.Offset == 0 && Scalar(folder, "SELECT COUNT(*) FROM telemetry") == 0);
        store.InsertPulledTelemetry(local, first, 0); store.InsertPulledTelemetry(local, last, 2); store.InsertPulledLapTimes(local, laps, true);
        Execute(folder, "UPDATE sessions SET telemetry_trimmed_at='2026-10-24'; DELETE FROM telemetry");
        Check("intentional retention is not redownloaded", store.PrepareSessionPull(server).Complete && Scalar(folder, "SELECT COUNT(*) FROM telemetry") == 0);
    }

    string protectedFolder = Path.Combine(root, "protected-local");
    using (var store = new LocalTelemetryStore())
    {
        store.Initialize(protectedFolder);
        int id = store.StartSession("Local richer track", "Local richer car", "Practice");
        store.SaveTelemetry(new TelemetryRecord { Lap = 1, WorldPosition = new float[] { 123, 0, 0 }, Speed = 100 });
        store.EndSession();
        store.MarkTelemetrySynced(store.GetUnsyncedTelemetry(id).Select(x => x.LocalId).ToList());
        store.MarkSessionSynced(id, 101);
        var protectedPull = store.PrepareSessionPull(server);
        Check("larger duplicate server count cannot erase own rich frames", protectedPull.Complete
            && Scalar(protectedFolder, "SELECT COUNT(*) FROM telemetry") == 1
            && Scalar(protectedFolder, "SELECT world_pos_x FROM telemetry LIMIT 1") == 123);
        Execute(protectedFolder, "UPDATE sessions SET sync_origin='legacy', client_session_id=NULL");
        Check("unknown legacy origin is never treated as a disposable download", store.PrepareSessionPull(server).Complete
            && Scalar(protectedFolder, "SELECT COUNT(*) FROM telemetry") == 1);
    }

    // AC and ACC's tyres off the track go to the server (27 October 2026): its safety rating judged neither game
    string tyresFolder = Path.Combine(root, "tyres-out");
    using (var store = new LocalTelemetryStore())
    {
        store.Initialize(tyresFolder);
        int id = store.StartSession("Monza", "Ferrari 488 GT3", "Race");
        store.SaveTelemetry(new TelemetryRecord { Lap = 1, Speed = 100, TyresOut = 3 });
        store.SaveTelemetry(new TelemetryRecord { Lap = 1, Speed = 100, TyresOut = -1 });
        store.EndSession();
        var rows = store.GetUnsyncedTelemetry(id);
        using var tyresApi = new PitCrewApiClient(new FakeHttp());
        var json = tyresApi.PrepareTelemetryBatch(101, rows).Json;
        Check("tyres out travel with the telemetry upload, unknown ones are left out", rows.Count == 2
            && rows[0].TyresOut == 3 && rows[1].TyresOut == null
            && json.Split("\"tyres_out\":3").Length == 2 && json.Split("\"tyres_out\"").Length == 2);
    }

    string recordingFolder = Path.Combine(root, "closing-recording");
    using (var store = new LocalTelemetryStore())
    {
        store.Initialize(recordingFolder);
        var hooks = new RecordingHooks();
        var recorder = new SessionRecorder(store, () => "Fixture game", hooks);
        var frame = new TelemetryData { TrackName = "Fixture", CarName = "Fixture", TrackLength = 3000,
            GameState = GameState.IngamePlaying, SessionState = SessionState.Practice };
        recorder.Classify(frame); recorder.Frame(frame);
        store.SaveTelemetry(new TelemetryRecord { Lap = 1, Speed = 100 });
        Check("fixture has an active real recorder", recorder.SessionId > 0 && store.CurrentSessionId > 0);
        recorder.EndSession(); // The same operation called by the forced-expiry lifecycle, before Initialize.
        store.Initialize(Path.Combine(root, "next-recording-profile"));
        Check("forced profile change closes old recording before replacing store", recorder.SessionId == 0
            && hooks.Ended == 1 && Scalar(recordingFolder, "SELECT COUNT(*) FROM sessions WHERE ended_at IS NOT NULL") == 1
            && Scalar(recordingFolder, "SELECT COUNT(*) FROM telemetry") == 1);
    }

    // ACC shut down from a race and RaceRoom started (26 October 2026): the race never saw a menu, so it never ended, its
    // upload was never completed and the server kept its 13 laps pending.
    string switchFolder = Path.Combine(root, "game-switch");
    using (var store = new LocalTelemetryStore())
    {
        store.Initialize(switchFolder);
        var hooks = new RecordingHooks();
        var recorder = new SessionRecorder(store, () => "Assetto Corsa Competizione", hooks);
        var frame = new TelemetryData { TrackName = "Zandvoort", CarName = "bmw_m4_gt3", Speed = 100, WorldPosition = new float[] { 1, 0, 0 },
            GameState = GameState.IngamePlaying, SessionState = SessionState.Race };
        recorder.Classify(frame); recorder.Frame(frame); recorder.SaveTelemetryIfLive(frame);
        int raceId = recorder.SessionId;
        store.MarkSessionSynced(raceId, 202);
        Execute(switchFolder, "UPDATE telemetry SET synced = 1");
        Check("a race still open waits with its upload completion", raceId > 0 && store.GetReadyUploadCompletions().Count == 0);
        recorder.ForgetSessionForNewGame();
        Check("another game closes the open race and queues its upload completion", recorder.SessionId == 0 && hooks.Ended == 1
            && Scalar(switchFolder, "SELECT COUNT(*) FROM sessions WHERE ended_at IS NOT NULL") == 1
            && store.GetReadyUploadCompletions().SingleOrDefault().ServerId == 202);
        recorder.ForgetSessionForNewGame();
        Check("a game switch without a session ends nothing", hooks.Ended == 1);

        // RaceRoom's race of 26 October began behind the pace car and was stored as a "FormationLap" session
        frame.SessionState = SessionState.FormationLap;
        recorder.Classify(frame); recorder.Frame(frame); recorder.SaveTelemetryIfLive(frame);
        frame.SessionState = SessionState.Race;
        frame.WorldPosition = new float[] { 2, 0, 0 };
        recorder.Classify(frame); recorder.Frame(frame); recorder.SaveTelemetryIfLive(frame);
        Check("a race that starts with a formation lap is stored as one race", recorder.SessionType == "Race"
            && Scalar(switchFolder, $"SELECT COUNT(*) FROM sessions WHERE id = {recorder.SessionId} AND session_type = 'Race'") == 1
            && Scalar(switchFolder, "SELECT COUNT(*) FROM sessions") == 2);
    }

    // The race that was already left open (the app closed or crashed during it): it ends at its last frame when the database opens
    string crashedFolder = Path.Combine(root, "left-open");
    int leftOpen;
    using (var store = new LocalTelemetryStore())
    {
        store.Initialize(crashedFolder);
        var recorder = new SessionRecorder(store, () => "Assetto Corsa Competizione", new RecordingHooks());
        var frame = new TelemetryData { TrackName = "Zandvoort", CarName = "bmw_m4_gt3", Speed = 100, WorldPosition = new float[] { 1, 0, 0 },
            GameState = GameState.IngamePlaying, SessionState = SessionState.Race };
        recorder.Classify(frame); recorder.Frame(frame); recorder.SaveTelemetryIfLive(frame);
        leftOpen = recorder.SessionId;
        store.MarkSessionSynced(leftOpen, 303);
    }
    Execute(crashedFolder, "UPDATE telemetry SET synced = 1");
    using (var store = new LocalTelemetryStore())
    {
        store.Initialize(crashedFolder);
        Check("a recording left open ends at its last frame when the database opens, and its upload can complete",
            Scalar(crashedFolder, $"SELECT COUNT(*) FROM sessions WHERE id = {leftOpen} AND ended_at = (SELECT MAX(timestamp) FROM telemetry)") == 1
            && store.GetReadyUploadCompletions().SingleOrDefault().ServerId == 303);
    }

    string firstProfile = Path.Combine(root, "delayed-A"), secondProfile = Path.Combine(root, "delayed-B");

    string expiringFolder = Path.Combine(root, "expiring-recording"), anonymousFolder = Path.Combine(root, "after-expiry-anonymous");
    using (var store = new LocalTelemetryStore())
    {
        store.Initialize(expiringFolder);
        var boundary = new RecordingProfileSwitch();
        var hooks = new RecordingHooks { Cleared = () => { if (boundary.SessionCleared()) store.Initialize(anonymousFolder); } };
        var recorder = new SessionRecorder(store, () => "Fixture", hooks);
        var frame = new TelemetryData { TrackName = "Fixture", CarName = "Fixture", Speed = 100, WorldPosition = new float[] { 1, 0, 0 },
            GameState = GameState.IngamePlaying, SessionState = SessionState.Race };
        recorder.Classify(frame); recorder.Frame(frame); recorder.SaveTelemetryIfLive(frame);
        int originalId = recorder.SessionId;
        Check("expiry defers storage switch for a running recorder", boundary.Request(originalId) && boundary.IsDeferred);
        frame.WorldPosition = new float[] { 2, 0, 0 };
        recorder.Classify(frame); recorder.Frame(frame); recorder.SaveTelemetryIfLive(frame);
        Check("post-expiry live frames remain in the original session and profile", recorder.SessionId == originalId
            && store.GetDatabasePath() == Path.Combine(expiringFolder, "telemetry.db")
            && Scalar(expiringFolder, "SELECT COUNT(*) FROM sessions") == 1
            && Scalar(expiringFolder, "SELECT COUNT(*) FROM telemetry") == 2 && !Directory.Exists(anonymousFolder));
        frame.GameState = GameState.FrontEnd;
        recorder.Classify(frame); recorder.Frame(frame); recorder.EndIfInMenu(frame);
        Check("natural menu boundary closes the full race before switching storage", !boundary.IsDeferred && recorder.SessionId == 0
            && store.GetDatabasePath() == Path.Combine(anonymousFolder, "telemetry.db")
            && Scalar(expiringFolder, "SELECT COUNT(*) FROM sessions WHERE ended_at IS NOT NULL") == 1
            && Scalar(expiringFolder, "SELECT COUNT(*) FROM telemetry") == 2
            && Scalar(anonymousFolder, "SELECT COUNT(*) FROM telemetry") == 0);
    }

    string ratingsA = Path.Combine(root, "ratings-A"), ratingsB = Path.Combine(root, "ratings-B");
    using (var store = new LocalTelemetryStore())
    using (var ratingAi = new AiChatService(new FakeHttp()))
    {
        store.Initialize(ratingsA); int a = store.StartSession("A", "A", "Practice");
        store.SaveTelemetry(new TelemetryRecord { Lap = 1, Speed = 100 }); store.SaveLapTime(1, 60, 20, 20, 20, true); store.EndSession();
        var coaching = new OfflineCoachingService(store, ratingAi);
        var releaseRatings = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayedRating = Task.Run(async () => { await releaseRatings.Task; return coaching.RecordSessionRatings(a); });
        store.Initialize(ratingsB); int b = store.StartSession("B", "B", "Practice");
        store.SaveTelemetry(new TelemetryRecord { Lap = 1, Speed = 50 }); store.SaveLapTime(1, 90, 30, 30, 30, true); store.EndSession();
        releaseRatings.SetResult();
        Check("queued offline rating stays bound to A after the writer switches to matching ID in B", a == b && await delayedRating
            && Scalar(ratingsA, "SELECT COUNT(*) FROM local_rating_history") == 1
            && Scalar(ratingsB, "SELECT COUNT(*) FROM local_rating_history") == 0);
    }

    using (var store = new LocalTelemetryStore())
    using (var api = new PitCrewApiClient(new FakeHttp()))
    {
        var http = new FakeHttp { DelaySessions = true };
        using var delayedApi = new PitCrewApiClient(http);
        await delayedApi.LoginAsync("A", "synthetic-password");
        store.Initialize(firstProfile); int aId = store.StartSession("A", "A", "Practice"); store.EndSession();
        var aSession = store.GetUnsyncedSessions().Single();
        var bound = new ProfileSyncGate(); using var lease = bound.TryBegin()!;
        bool marked = false;
        async Task ApplyDelayed()
        {
            var result = await delayedApi.SyncSessionAsync(aSession, new(), new(), lease.Token);
            lease.Token.ThrowIfCancellationRequested();
            store.StoreServerSessionId(aSession.LocalId, result.ServerSessionId);
            marked = true;
        }
        var work = ApplyDelayed();
        await http.SessionStarted.Task;
        bound.ChangeProfile();
        store.Initialize(secondProfile); int bId = store.StartSession("B", "B", "Practice");
        store.SaveTelemetry(new TelemetryRecord { Lap = 1, WorldPosition = new float[] { 456, 0, 0 }, Speed = 100 }); store.EndSession();
        http.SessionReply.SetResult(FakeHttp.Reply(HttpStatusCode.Created, "{\"session_id\":101}"));
        try { await work; } catch (OperationCanceledException) { }
        Check("real delayed API response cannot mutate overlapping row in switched SQLite store", aId == bId && !marked
            && Scalar(secondProfile, "SELECT COUNT(*) FROM sessions WHERE server_id IS NOT NULL") == 0
            && Scalar(secondProfile, "SELECT world_pos_x FROM telemetry LIMIT 1") == 456);
    }

    string outbound = Path.Combine(root, "outbound-profile");
    string clientId;
    using (var store = new LocalTelemetryStore())
    {
        store.Initialize(outbound); store.StartSession("Fixture", "Fixture", "Practice"); store.EndSession();
        clientId = store.GetUnsyncedSessions().Single().ClientSessionId;
        Check("outgoing session gets a stable UUID", Guid.TryParseExact(clientId, "N", out _));
    }
    using (var store = new LocalTelemetryStore())
    {
        store.Initialize(outbound); Check("session UUID survives restart", store.GetUnsyncedSessions().Single().ClientSessionId == clientId);
    }

    var handler = new FakeHttp();
    using (var api = new PitCrewApiClient(handler))
    {
        await api.LoginAsync("A", "synthetic-password");
        var session = new SyncSession { ClientSessionId = clientId, Track = "Fixture", Car = "Fixture", SessionType = "Practice" };
        var created = await api.SyncSessionAsync(session, new(), new());
        Check("create response keeps existing wire shape", created.Success && created.ServerSessionId == 101);
        Check("create sends persisted client identity", handler.Bodies.Last().Contains($"\"client_session_id\":\"{clientId}\""));
        string resetFolder = Path.Combine(root, "reset-snapshot");
        using (var store = new LocalTelemetryStore())
        {
            store.Initialize(resetFolder); int resetId = store.StartSession("Reset", "Fixture", "Practice");
            store.SaveTelemetry(new TelemetryRecord { Lap = 1, Speed = 100 }); store.EndSession(); store.MarkSessionSynced(resetId, 101);
            var original = store.GetTelemetryUploadBatch(resetId, 101, 2, api.PrepareTelemetryBatch)!;
            Execute(resetFolder, "CREATE TRIGGER fail_snapshot_reset BEFORE DELETE ON pending_telemetry_batches BEGIN SELECT RAISE(ABORT, 'fixture'); END");
            bool rolledBack = false;
            try { store.ResetSyncStatus(); } catch { rolledBack = true; }
            Check("failed reset rolls back session IDs, completion flags and snapshot together", rolledBack
                && Scalar(resetFolder, "SELECT server_id FROM sessions") == 101
                && Scalar(resetFolder, "SELECT upload_completion_pending FROM sessions") == 1 && store.HasPendingTelemetryBatches());
            Execute(resetFolder, "DROP TRIGGER fail_snapshot_reset");
            store.ResetSyncStatus();
            Check("successful reset atomically clears snapshots and completion state", !store.HasPendingTelemetryBatches()
                && Scalar(resetFolder, "SELECT COUNT(*) FROM sessions WHERE server_id IS NOT NULL OR upload_completion_pending<>0 OR synced<>0") == 0
                && store.GetUnsyncedTelemetry(resetId).Count == 1);
            store.StoreServerSessionId(resetId, 202);
            var afterReset = store.GetTelemetryUploadBatch(resetId, 202, 2, api.PrepareTelemetryBatch)!;
            Check("reset can prepare the same frames for a newly assigned server session", afterReset.ServerId == 202 && afterReset.Key != original.Key);
            store.StoreServerSessionId(resetId, 303);
            var rebound = store.GetTelemetryUploadBatch(resetId, 303, 2, api.PrepareTelemetryBatch)!;
            Check("outdated snapshot is rebuilt instead of permanently blocking sync", rebound.ServerId == 303 && rebound.Key != afterReset.Key
                && Json(rebound.Json).GetProperty("session_id").GetInt32() == 303);
        }
        var batch = new List<SyncTelemetry> { new() { LocalId = 1, Timestamp = "2026-10-24T10:00:00Z", Speed = 100 } };
        await api.SendTelemetryBatchAsync(101, batch); string firstBody = handler.Bodies.Last();
        await api.SendTelemetryBatchAsync(101, batch); string retryBody = handler.Bodies.Last();
        var firstKey = Json(firstBody).GetProperty("client_batch_id").GetString();
        Check("batch retry keeps the exact idempotency key", firstKey == Json(retryBody).GetProperty("client_batch_id").GetString() && UpdateDownloadPolicy.IsSha256(firstKey));
        batch[0].Speed = 101; await api.SendTelemetryBatchAsync(101, batch);
        Check("frame identity keeps its key independently of serialization", firstKey == Json(handler.Bodies.Last()).GetProperty("client_batch_id").GetString());
        batch[0].LocalId = 2; await api.SendTelemetryBatchAsync(101, batch);
        Check("different persisted frame IDs get a different key", firstKey != Json(handler.Bodies.Last()).GetProperty("client_batch_id").GetString());
        string snapshotFolder = Path.Combine(root, "upload-snapshot");
        TelemetryUploadBatch savedBatch;
        int snapshotSession;
        using (var store = new LocalTelemetryStore())
        {
            store.Initialize(snapshotFolder); snapshotSession = store.StartSession("Snapshot", "Fixture", "Practice");
            for (int n = 0; n < 3; n++) store.SaveTelemetry(new TelemetryRecord { Lap = 1, Speed = 100 + n });
            savedBatch = store.GetTelemetryUploadBatch(snapshotSession, 101, 2, api.PrepareTelemetryBatch)!;
            store.SaveTelemetry(new TelemetryRecord { Lap = 1, Speed = 103 }); // A newly recorded row cannot extend a pending retry.
            store.SaveLapTime(1, 60, 20, 20, 20, true);
            store.EndSession(); store.MarkSessionSynced(snapshotSession, 101);
            Check("completion is blocked while frames and laps await acknowledgement", store.GetReadyUploadCompletions().Count == 0);
            Execute(snapshotFolder, "DELETE FROM telemetry WHERE id=" + savedBatch.RowIds[0]
                + "; UPDATE telemetry SET speed=999 WHERE id=" + savedBatch.RowIds[1]);
        }
        using (var store = new LocalTelemetryStore())
        {
            store.Initialize(snapshotFolder);
            var retry = store.GetTelemetryUploadBatch(snapshotSession, 101, 2000,
                (_, _) => throw new Exception("A pending batch must not be rebuilt"))!;
            Check("restart and retention preserve exact batch key, boundaries and wire payload", retry.Key == savedBatch.Key
                && retry.Json == savedBatch.Json && retry.RowIds.SequenceEqual(savedBatch.RowIds) && retry.RowIds.Count == 2);
            handler.BatchCount = 2;
            Check("persisted retry sends original payload after local mutation", await api.SendPreparedTelemetryBatchAsync(retry)
                && handler.Bodies.Last() == savedBatch.Json);
            store.CompleteTelemetryUploadBatch(snapshotSession, retry);
            Check("acknowledgement marks remaining original rows and clears snapshot atomically", !store.HasPendingTelemetryBatches()
                && store.GetUnsyncedTelemetry(snapshotSession).Count == 2);
            var following = store.GetTelemetryUploadBatch(snapshotSession, 101, 2, api.PrepareTelemetryBatch)!;
            Check("following batch contains only later frame IDs", following.RowIds.All(x => x > savedBatch.RowIds.Max()) && following.Key != savedBatch.Key);
            bool staleAck = false;
            try { store.CompleteTelemetryUploadBatch(snapshotSession, savedBatch); } catch (InvalidOperationException) { staleAck = true; }
            Check("stale acknowledgement cannot mark another pending batch", staleAck && store.HasPendingTelemetryBatches()
                && store.GetUnsyncedTelemetry(snapshotSession).Count == 2);
            Execute(snapshotFolder, "DELETE FROM telemetry");
            Check("retention of all rows still leaves pending upload discoverable", store.HasPendingTelemetryBatches()
                && store.GetPartialSyncedSessions().Any(x => x.LocalId == snapshotSession));
            store.CompleteTelemetryUploadBatch(snapshotSession, following);
            Check("acknowledgement also completes a fully retained batch", !store.HasPendingTelemetryBatches()
                && store.GetTelemetryUploadBatch(snapshotSession, 101, 2, api.PrepareTelemetryBatch) == null);
            Check("frame completion still waits for lap acknowledgement", store.GetReadyUploadCompletions().Count == 0);
            store.MarkLapTimesSynced(store.GetUnsyncedLapTimes(snapshotSession).Select(x => x.LocalId).ToList());
            Check("all acknowledged frames and laps queue completion", store.GetReadyUploadCompletions().Single().ServerId == 101);
        }
        using (var store = new LocalTelemetryStore())
        {
            store.Initialize(snapshotFolder);
            Check("completion request survives a restart", store.GetReadyUploadCompletions().Single().LocalId == snapshotSession);
            handler.CompletionStatus = HttpStatusCode.ServiceUnavailable;
            Check("failed completion remains queued for retry", !await api.CompleteSessionUploadAsync(101)
                && store.GetReadyUploadCompletions().Count == 1);
            handler.CompletionStatus = HttpStatusCode.NotFound;
            Check("old server without completion endpoint remains compatible", await api.CompleteSessionUploadAsync(101));
            store.MarkUploadCompletionSent(snapshotSession, 101);
            Check("acknowledged completion clears durable queue", store.GetReadyUploadCompletions().Count == 0);
            handler.CompletionStatus = HttpStatusCode.OK;
        }
        handler.BatchCount = 0;
        Check("partial server acknowledgement is not marked complete", !await api.SendTelemetryBatchAsync(101, batch));
        handler.BatchCount = 1;
        var oldRequest = api.PostJsonAsync("/delayed", new { fixture = true });
        await handler.DelayedStarted.Task;
        await api.LoginAsync("B", "synthetic-password");
        handler.DelayedReply.SetResult(FakeHttp.Reply(HttpStatusCode.Unauthorized, "{\"error\":\"Token expired\"}"));
        await oldRequest;
        Check("late 401 from A does not expire B", api.IsLoggedIn && api.Username == "B" && api.AuthToken == "synthetic-B");
        api.InvalidateSession("synthetic-A");
        Check("revocation of A cannot expire B", api.IsLoggedIn && api.AuthToken == "synthetic-B");
        int expired = 0; api.OnTokenExpired += (_, _) => expired++;
        await api.PostJsonAsync("/expired", new { fixture = true });
        Check("current 401 expires identity exactly once", !api.IsLoggedIn && expired == 1);
        using var cancelledLogin = new CancellationTokenSource();
        var login = api.LoginAsync("Slow", "synthetic-password", cancelledLogin.Token);
        await handler.SlowLoginStarted.Task;
        cancelledLogin.Cancel();
        handler.SlowLoginReply.SetResult(FakeHttp.Reply(HttpStatusCode.OK, "{\"token\":\"never-store\",\"username\":\"Slow\"}"));
        var cancelled = await login;
        Check("cancelled login cannot resurrect signed-out account", !cancelled.Success && !api.IsLoggedIn);
    }

    var ai = new AiChatService(new FakeHttp());
    ai.Configure("openai", "synthetic-key-A"); ai.ElevenLabsApiKey = "synthetic-voice-A";
    ai.ElevenLabsVoices["Jack"] = "voice-A"; ai.CustomTtsApiKey = "synthetic-custom-A";
    ai.ResetProfileSettings();
    Check("profile reset removes AI credentials", !ai.IsConfigured && !ai.HasApiKey && ai.Provider == "none");
    Check("profile reset removes cloud voice credentials", ai.ElevenLabsApiKey == "" && ai.ElevenLabsVoices.Count == 0 && ai.CustomTtsApiKey == "");
    Check("missing next-profile settings cannot inherit previous provider", !await ai.LoadSettingsAsync(Path.Combine(root, "absent.json")) && !ai.IsConfigured);
    ai.Configure("ollama", "", "http://127.0.0.1:11434", "synthetic-model-B");
    ai.CustomTtsApiUrl = "https://fixture.invalid/tts"; ai.CustomTtsApiKey = "synthetic-custom-B";
    string bSettings = Path.Combine(root, "B-ai.json"); await ai.SaveSettingsAsync(bSettings);
    ai.ResetProfileSettings(); await ai.LoadSettingsAsync(bSettings);
    Check("different profile loads only its own provider and cloud voice settings", ai.Provider == "ollama"
        && !ai.HasApiKey && ai.OllamaModel == "synthetic-model-B" && ai.CustomTtsApiKey == "synthetic-custom-B"
        && ai.ElevenLabsApiKey == "" && ai.ElevenLabsVoices.Count == 0);

    string users = Path.Combine(root, "Users"), oldFolder = "old@example.test";
    Directory.CreateDirectory(Path.Combine(users, oldFolder)); UserFolders.AddAlias(users, "renamed", oldFolder);
    Check("renamed account resolves original folder", UserFolders.FolderName("renamed", users) == oldFolder);
    UserFolders.RemoveAliasesForFolder(users, oldFolder);
    Check("alias cleanup removes renamed mapping", UserFolders.FolderName("renamed", users) == "renamed");

    var voice = new VoiceChatManager();
    typeof(VoiceChatManager).GetField("_isTalking", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(voice, true);
    // The room the driver is in (the field is _roomChannelId since the Sound tab took a team room next to it, 10 November 2026)
    typeof(VoiceChatManager).GetField("_roomChannelId", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(voice, 7);
    typeof(VoiceChatManager).GetMethod("PauseForDisconnect", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(voice, null);
    Check("network disconnect remembers channel for reconnect", voice.CurrentChannelId == 7);
    Check("network disconnect immediately closes transmission gate", !(bool)typeof(VoiceChatManager).GetField("_isTalking", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(voice)!);
    voice.SetAudioMode(AudioMode.OpenMic); voice.SetMuted(false);
    Check("mode or unmute while disconnected cannot reopen transmission", !(bool)typeof(VoiceChatManager).GetField("_isTalking", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(voice)!);
    voice.StopForIdentityChange();
    Check("identity change synchronously clears voice channel", voice.CurrentChannelId == null);
    Check("identity change synchronously closes transmission gate", !(bool)typeof(VoiceChatManager).GetField("_isTalking", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(voice)!);
    voice.Dispose();
    var signaling = new SignalingService();
    typeof(SignalingService).GetField("_isConnected", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(signaling, true);
    await signaling.DisconnectAsync();
    Check("signaling detaches locally before network shutdown", !signaling.IsConnected);
    signaling.Dispose();

    // Deleting a session (SessionDeletion, 22 November 2026): here and on the server, the server first
    {
        string delFolder = Path.Combine(root, "delete-session");
        using var store = new LocalTelemetryStore();
        store.Initialize(delFolder);
        int keep = store.StartSession("Keep", "Fixture", "Practice");
        store.SaveTelemetry(new TelemetryRecord { Lap = 1, Speed = 90 }); store.SaveLapTime(1, 61f, null, null, null, true); store.EndSession();
        int gone = store.StartSession("Gone", "Fixture", "Practice");
        store.SaveTelemetry(new TelemetryRecord { Lap = 1, Speed = 100 }); store.SaveTelemetry(new TelemetryRecord { Lap = 1, Speed = 101 });
        store.SaveLapTime(1, 60f, null, null, null, true); store.EndSession();
        store.MarkSessionSynced(gone, 202);
        var http = new DeleteHttp();
        using var api = new PitCrewApiClient(http);
        await api.LoginAsync("A", "synthetic-password");
        object? Use(Func<LocalTelemetryStore, object?> f) => f(store);
        int keepAlive()
        {
            int id = store.StartSession("Plain", "Fixture", "Practice");
            store.SaveTelemetry(new TelemetryRecord { Lap = 1, Speed = 100 }); store.EndSession();
            store.StoreServerSessionId(id, 606);
            return id;
        }

        http.DeleteStatus = HttpStatusCode.InternalServerError;
        var serverDown = await SessionDeletion.DeleteAsync(api, Use, gone, 0);
        Check("server failure deletes nothing here", serverDown.Outcome == SessionDeletion.Outcome.ServerFailed
            && Scalar(delFolder, $"SELECT COUNT(*) FROM sessions WHERE id = {gone}") == 1 && http.Deleted.SequenceEqual(new[] { 202 }));

        http.DeleteStatus = HttpStatusCode.OK;
        var ok = await SessionDeletion.DeleteAsync(api, Use, gone, 0);
        Check("synced session goes from the server by its server id, then from here", ok.Success && http.Deleted.Last() == 202
            && Scalar(delFolder, $"SELECT COUNT(*) FROM sessions WHERE id = {gone}") == 0
            && Scalar(delFolder, $"SELECT COUNT(*) FROM telemetry WHERE session_id = {gone}") == 0
            && Scalar(delFolder, $"SELECT COUNT(*) FROM lap_times WHERE session_id = {gone}") == 0);
        Check("the other session is untouched", Scalar(delFolder, $"SELECT COUNT(*) FROM telemetry WHERE session_id = {keep}") == 1
            && Scalar(delFolder, $"SELECT COUNT(*) FROM lap_times WHERE session_id = {keep}") == 1);

        int calls = http.Deleted.Count;
        var unsynced = await SessionDeletion.DeleteAsync(api, Use, keep, 0);
        Check("an unsynced session is deleted here without asking the server", unsynced.Success && http.Deleted.Count == calls
            && Scalar(delFolder, "SELECT COUNT(*) FROM sessions") == 0);

        int live = store.StartSession("Live", "Fixture", "Practice");
        var recording = await SessionDeletion.DeleteAsync(api, Use, live, 0);
        Check("the session being recorded is not deleted", recording.Outcome == SessionDeletion.Outcome.Recording
            && Scalar(delFolder, $"SELECT COUNT(*) FROM sessions WHERE id = {live}") == 1);
        store.EndSession();

        // A server from before session deletion answers a plain 404 page: nothing is deleted here
        http.DeleteStatus = HttpStatusCode.NotFound; http.PlainNotFound = true;
        store.MarkSessionSynced(live, 303);
        var oldServer = await SessionDeletion.DeleteAsync(api, Use, live, 0);
        Check("a server without session deletion deletes nothing here", oldServer.Outcome == SessionDeletion.Outcome.ServerFailed
            && Scalar(delFolder, $"SELECT COUNT(*) FROM sessions WHERE id = {live}") == 1);
        http.PlainNotFound = false;
        var already = await SessionDeletion.DeleteAsync(api, Use, live, 0);
        Check("already gone on the server still deletes here", already.Success && Scalar(delFolder, "SELECT COUNT(*) FROM sessions") == 0);

        // Deleted on the website: the server refuses the upload (410) and the sync stops offering it, keeping it here
        int website = store.StartSession("Website", "Fixture", "Practice");
        store.SaveTelemetry(new TelemetryRecord { Lap = 1, Speed = 100 }); store.EndSession();
        var session = store.GetUnsyncedSessions().Single(s => s.LocalId == website);
        http.SessionsGone = true;
        var refused = await api.SyncSessionAsync(session, new(), new());
        Check("upload of a deleted session is refused as deleted", !refused.Success && refused.Error == PitCrewApiClient.SessionDeleted);
        store.ForgetServerCopy(website);
        Check("a session deleted on the website is not offered again and stays here",
            store.GetUnsyncedSessions().All(s => s.LocalId != website) && store.GetPartialSyncedSessions().All(s => s.LocalId != website)
            && store.GetSessionsWithUnsyncedLapTimes().All(s => s.LocalId != website)
            && Scalar(delFolder, $"SELECT COUNT(*) FROM telemetry WHERE session_id = {website}") == 1);

        // Deleted on the website halfway through the upload: the batch answers "Session not found" and the sync keeps it here
        int half = store.StartSession("Half", "Fixture", "Practice");
        store.SaveTelemetry(new TelemetryRecord { Lap = 1, Speed = 100 }); store.SaveLapTime(1, 60f, null, null, null, true); store.EndSession();
        store.StoreServerSessionId(half, 505);
        http.BatchGone = true;
        var halfBatch = store.GetTelemetryUploadBatch(half, 505, 10, api.PrepareTelemetryBatch)!;
        bool halfSent = await api.SendPreparedTelemetryBatchAsync(halfBatch);
        Check("a batch for a session gone from the server marks it deleted", !halfSent && api.WasDeletedOnServer(505) && !api.WasDeletedOnServer(506));
        store.ForgetServerCopy(half);
        Check("after that it is no longer resumed and stays here", store.GetPartialSyncedSessions().All(x => x.LocalId != half)
            && Scalar(delFolder, $"SELECT COUNT(*) FROM telemetry WHERE session_id = {half}") == 1);
        http.BatchGone = false; http.PlainNotFound = true;
        Check("a plain 404 page does not count as deleted", !await api.SendPreparedTelemetryBatchAsync(
            store.GetTelemetryUploadBatch(keepAlive(), 606, 10, api.PrepareTelemetryBatch)!) && !api.WasDeletedOnServer(606));
        http.PlainNotFound = false;

        using var offline = new PitCrewApiClient(new DeleteHttp());
        store.MarkSessionSynced(website, 404);
        var needsLogin = await SessionDeletion.DeleteAsync(offline, Use, website, 0);
        Check("a synced session needs a login to be deleted", needsLogin.Outcome == SessionDeletion.Outcome.NeedsLogin
            && Scalar(delFolder, $"SELECT COUNT(*) FROM sessions WHERE id = {website}") == 1);
    }

    Check("untrusted update scheme is rejected", !UpdateDownloadPolicy.IsTrustedUrl("http://pit.pitcrewdrive.nl/a.msi"));
    Check("untrusted update host is rejected", !UpdateDownloadPolicy.IsTrustedUrl("https://pit.pitcrewdrive.nl.evil.test/a.msi"));
    Check("URL credentials are rejected", !UpdateDownloadPolicy.IsTrustedUrl("https://fixture@pit.pitcrewdrive.nl/a.msi"));
    Check("trusted HTTPS update is accepted", UpdateDownloadPolicy.IsTrustedUrl("https://pit.pitcrewdrive.nl/downloads/a.msi"));
    var installer = Encoding.UTF8.GetBytes("synthetic installer bytes");
    string hash = Convert.ToHexString(SHA256.HashData(installer));
    var downloads = new DownloadHttp(installer);
    using var downloadClient = new HttpClient(downloads);
    downloadClient.DefaultRequestHeaders.Authorization = new("Bearer", "must-not-leave-api");
    var path = await UpdateDownloadPolicy.DownloadVerifiedAsync(downloadClient, "https://pit.pitcrewdrive.nl/a.msi", hash, Path.Combine(root, "updates"));
    Check("verified installer downloaded to generated safe name", path != null && Path.GetDirectoryName(path) == Path.Combine(root, "updates") && path.EndsWith(".msi"));
    Check("download never sends account token", downloads.Authorizations.All(x => x == null));
    Check("hash mismatch refuses installation", await UpdateDownloadPolicy.DownloadVerifiedAsync(downloadClient, "https://pit.pitcrewdrive.nl/a.msi", new string('0',64), Path.Combine(root,"bad-update")) == null);
    Check("failed verification leaves no installer", Directory.GetFiles(Path.Combine(root,"bad-update")).Length == 0);
    downloads.RedirectTo = "https://evil.test/a.msi";
    int before = downloads.Authorizations.Count;
    Check("redirect to untrusted host refused", await UpdateDownloadPolicy.DownloadVerifiedAsync(downloadClient, "https://pit.pitcrewdrive.nl/a.msi", hash, Path.Combine(root,"redirect")) == null && downloads.Authorizations.Count == before + 1);
    Check("missing release hash refuses automatic download", await UpdateDownloadPolicy.DownloadVerifiedAsync(downloadClient, "https://pit.pitcrewdrive.nl/a.msi", null, root) == null);
    using var progressing = new HttpClient(new SlowDownloadHttp(installer, TimeSpan.FromMilliseconds(25)));
    Check("progressing download may exceed one stall interval", await UpdateDownloadPolicy.DownloadVerifiedAsync(progressing,
        "https://pit.pitcrewdrive.nl/a.msi", hash, Path.Combine(root, "progressing-update"),
        stallTimeout: TimeSpan.FromMilliseconds(100)) != null);
    using var stalled = new HttpClient(new SlowDownloadHttp(installer, TimeSpan.FromSeconds(1)));
    bool stalledCancelled = false;
    try { await UpdateDownloadPolicy.DownloadVerifiedAsync(stalled, "https://pit.pitcrewdrive.nl/a.msi", hash,
        Path.Combine(root, "stalled-update"), stallTimeout: TimeSpan.FromMilliseconds(50)); }
    catch (OperationCanceledException) { stalledCancelled = true; }
    Check("stalled read cancels and removes its partial installer", stalledCancelled
        && Directory.GetFiles(Path.Combine(root, "stalled-update")).Length == 0);
}
finally
{
    LocalTelemetryStore.ReleaseFileHandles();
    Console.WriteLine($"{passed} passed, {failed} failed; temporary evidence {root}");
}
return failed == 0 ? 0 : 1;

sealed class FakeHttp : HttpMessageHandler
{
    public List<string> Bodies { get; } = new();
    public int BatchCount { get; set; } = 1;
    public HttpStatusCode CompletionStatus { get; set; } = HttpStatusCode.OK;
    public bool DelaySessions { get; set; }
    public TaskCompletionSource SessionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<HttpResponseMessage> SessionReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource SlowLoginStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<HttpResponseMessage> SlowLoginReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource DelayedStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<HttpResponseMessage> DelayedReply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public static HttpResponseMessage Reply(HttpStatusCode code, string json) => new(code) { Content = new StringContent(json,Encoding.UTF8,"application/json") };
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        string body = "";
        if (request.Content != null)
        {
            if (request.Content.Headers.ContentEncoding.Contains("gzip"))
            { using var zip = new GZipStream(await request.Content.ReadAsStreamAsync(token), CompressionMode.Decompress); using var reader = new StreamReader(zip); body = await reader.ReadToEndAsync(token); }
            else body = await request.Content.ReadAsStringAsync(token);
        }
        Bodies.Add(body);
        if (request.RequestUri!.AbsolutePath == "/api/login")
        { var name = JsonDocument.Parse(body).RootElement.GetProperty("username").GetString(); if (name == "Slow") { SlowLoginStarted.SetResult(); return await SlowLoginReply.Task; } return Reply(HttpStatusCode.OK,$"{{\"token\":\"synthetic-{name}\",\"username\":\"{name}\",\"user_id\":1}}"); }
        if (request.RequestUri.AbsolutePath == "/api/sessions" && DelaySessions) { SessionStarted.SetResult(); return await SessionReply.Task; }
        if (request.RequestUri.AbsolutePath == "/api/sessions") return Reply(HttpStatusCode.Created,"{\"session_id\":101}");
        if (request.RequestUri.AbsolutePath.EndsWith("/complete")) return Reply(CompletionStatus,"{}");
        if (request.RequestUri.AbsolutePath == "/delayed") { DelayedStarted.SetResult(); return await DelayedReply.Task; }
        if (request.RequestUri.AbsolutePath == "/expired") return Reply(HttpStatusCode.Unauthorized,"{\"error\":\"Token expired\"}");
        return Reply(HttpStatusCode.OK,$"{{\"success\":true,\"count\":{BatchCount}}}");
    }
}

sealed class DownloadHttp(byte[] content) : HttpMessageHandler
{
    public List<string?> Authorizations { get; } = new();
    public string? RedirectTo { get; set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Authorizations.Add(request.Headers.Authorization?.ToString());
        var response = new HttpResponseMessage(RedirectTo == null ? HttpStatusCode.OK : HttpStatusCode.Found)
        { Content = new ByteArrayContent(content), RequestMessage = request };
        if (RedirectTo != null) response.Headers.Location = new Uri(RedirectTo);
        return Task.FromResult(response);
    }
}

sealed class SlowDownloadHttp(byte[] content, TimeSpan delay) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StreamContent(new SlowReadStream(content, delay)), RequestMessage = request });
}

sealed class SlowReadStream(byte[] content, TimeSpan delay) : MemoryStream(content)
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await Task.Delay(delay, cancellationToken);
        return await base.ReadAsync(buffer[..Math.Min(4, buffer.Length)], cancellationToken);
    }
}

sealed class RecordingHooks : SessionRecorder.IHooks
{
    public int Ended { get; private set; }
    public Action? Cleared { get; init; }
    public void Log(string action, string detail) { }
    public void SessionStarting(TelemetryData t) { }
    public void SessionStarted(TelemetryData t, int sessionId) { }
    public void LapSaved(TelemetryData t, int storedLap, bool valid, bool first) { }
    public void LapCountChangedUnsaved(TelemetryData t) { }
    public void SessionClosing() { }
    public void SessionEnding(int sessionId) { }
    public void SessionEnded(int sessionId, int records) => Ended++;
    public void SessionCleared() => Cleared?.Invoke();
    public void TelemetrySaved(int records) { }
    public void SetupSaved(TelemetryData t) { }
}

sealed class DeleteHttp : HttpMessageHandler
{
    public HttpStatusCode DeleteStatus { get; set; } = HttpStatusCode.OK;
    public bool SessionsGone { get; set; }
    public List<int> Deleted { get; } = new();
    public bool PlainNotFound { get; set; }
    public bool BatchGone { get; set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/api/login") return Task.FromResult(FakeHttp.Reply(HttpStatusCode.OK, "{\"token\":\"synthetic-A\",\"username\":\"A\",\"user_id\":1}"));
        if (request.Method == HttpMethod.Delete && path.StartsWith("/api/sessions/"))
        {
            Deleted.Add(int.Parse(path["/api/sessions/".Length..]));
            if (PlainNotFound) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<html>Not Found</html>") });
            return Task.FromResult(FakeHttp.Reply(DeleteStatus, DeleteStatus == HttpStatusCode.OK ? "{\"success\":true}" : "{\"error\":\"fixture\"}"));
        }
        if (path == "/api/telemetry/batch" && BatchGone) return Task.FromResult(FakeHttp.Reply(HttpStatusCode.NotFound, "{\"error\":\"Session not found\"}"));
        if (path == "/api/telemetry/batch" && PlainNotFound) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<html>Not Found</html>") });
        if (path == "/api/sessions" && SessionsGone) return Task.FromResult(FakeHttp.Reply(HttpStatusCode.Gone, "{\"error\":\"Session was deleted\",\"deleted\":true}"));
        return Task.FromResult(FakeHttp.Reply(HttpStatusCode.OK, "{\"success\":true,\"session_id\":101}"));
    }
}
