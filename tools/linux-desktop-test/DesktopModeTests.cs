using System.Net;
using System.Numerics;
using System.Text;
using PitCrewSharp.Core.Destruction;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using PitCrewSharp.Services.Desktop;

internal static class DesktopModeTests
{
    public static async Task Run(string fixture, Action<string, bool, string?> check)
    {
        try
        {
            using var store = new LocalTelemetryStore();
            store.Initialize(Path.Combine(fixture, "mode-profile-a"));
            int session = store.StartSession("Circuit", "Car", "Practice", gameName: "Synthetic");
            object state = new();
            using var tts = new TtsService();
            var engine = new CoachingEngine(new ResponseManager(), tts) { TtsEnabled = false };
            var http = new ModeHttp();
            using var firstApi = new PitCrewApiClient(http);
            await firstApi.LoginAsync("A", "synthetic");
            using var secondApi = new PitCrewApiClient(new ModeHttp());
            await secondApi.LoginAsync("B", "synthetic");
            var api = firstApi;
            using var firstProfile = new CancellationTokenSource();
            using var secondProfile = new CancellationTokenSource();
            var profile = firstProfile;
            using var modes = new DesktopModeController(store, engine, state, () => api, () => profile.Token, () => session, () => false);
            var reader = new ModeReader();
            var now = DateTime.UtcNow;
            TelemetryData Frame(int i) => new() { Timestamp = now.AddSeconds(i * .05), GameState = GameState.IngamePlaying,
                CarName = "Car", TrackName = "Circuit", Speed = 30, Throttle = .8f, LocalVelocity = [12, 0, -25], TrackLength = 1000 };
            for (int i = 0; i < 61; i++) modes.Process(Frame(i), reader, "Drift");
            check("Desktop drift feeds the real Core scorer", modes.Snapshot.DriftPoints + modes.Snapshot.ChainPoints > 1 && modes.Snapshot.DriftSeconds > 1, null);
            modes.Apply(reader, "Destruction");
            var drift = store.GetUnsyncedDriftRuns().Single();
            check("Changing mode durably closes the full drift run", drift.TotalPoints > 1 && drift.DurationSeconds >= 3 && drift.SessionId == session, null);
            for (int i = 61; i < 81; i++)
            {
                reader.Stunt = new StuntFrame(i * .05f, new Vector3(i, 0, 1), new Vector3(20, 0, 0), Vector3.UnitX, Vector3.UnitZ,
                    15, true, VehicleDamage.None, float.NaN, 0, (i - 61) * 1000, i >= 70 ? 1 : 0);
                modes.Process(Frame(i), reader, "Destruction");
            }
            modes.FinishRuns(); modes.FinishRuns();
            var destruction = store.GetUnsyncedDestructionRuns().Single();
            check("Desktop destruction persists actual damage dealt and wreck score once", destruction.DestructionPoints >= 1500 && destruction.CarsWrecked == 1, null);
            reader.Stunt = null;
            for (int i = 81; i <= 101; i++)
            {
                var frame = Frame(i); frame.CurrentLapTime = (i - 81) * 2.5f; frame.LapDistance = (i - 81) * 50;
                if (i == 101) { frame.LapsCompleted = 1; frame.LastLapTime = 50; }
                modes.Process(frame, reader, "Rally");
            }
            modes.FinishRuns(); modes.FinishRuns();
            var rally = store.GetUnsyncedRallyStages().Single();
            check("Desktop rally stores the real game-timed stage exactly once", rally.StageTime == 50 && rally.GameTimed && rally.StageLength == 1000, null);
            modes.Apply(reader, "Race");
            check("Desktop Race disables all alternative scorer flags", !engine.DriftMode && !engine.DestructionMode && !engine.RallyMode, null);
            using var beamng = new BeamNGUdpReader(); modes.Apply(beamng, "Auto");
            check("Desktop Auto applies the established BeamNG drift default", modes.EffectiveMode == DesktopHudMode.Drift && modes.Snapshot.Automatic, null);

            // Complete a real delayed HTTP request after both API and underlying SQLite profile change.
            http.Delay = true;
            var uploading = modes.UploadPendingAsync();
            await http.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            lock (state)
            {
                firstProfile.Cancel(); api = secondApi; profile = secondProfile;
                modes.ResetForProfile();
                store.Initialize(Path.Combine(fixture, "mode-profile-b"));
                session = store.StartSession("Circuit", "Car", "Practice"); store.EndSession();
                store.SaveDriftRun(new DriftRunRecord { ExternalRef = drift.ExternalRef, SessionId = session, TotalPoints = 123, StartedAtUtc = now });
            }
            http.Reply.TrySetResult(Response());
            await uploading;
            check("A new profile cannot display the previous profile's mode score", modes.Snapshot.DriftPoints == 0 && modes.Snapshot.DestructionPoints == 0 && modes.Snapshot.RallyTime == 0, null);
            check("A late mode upload cannot acknowledge an overlapping run in the new profile", store.GetUnsyncedDriftRuns().Count == 1, null);
            check("A persisted mode upload resumes with the new profile identity", await modes.UploadPendingAsync() == 1 && store.GetUnsyncedDriftRuns().Count == 0, null);
            store.Initialize(Path.Combine(fixture, "mode-profile-a"));
            check("An interrupted mode upload remains durable in its original profile", store.GetUnsyncedDriftRuns().Count == 1 && store.GetUnsyncedDestructionRuns().Count == 1 && store.GetUnsyncedRallyStages().Count == 1, null);

            var identityHttp = new ModeHttp { Delay = true };
            using var identityApi = new PitCrewApiClient(identityHttp);
            await identityApi.LoginAsync("C", "synthetic"); api = identityApi;
            var identityUpload = modes.UploadPendingAsync();
            await identityHttp.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            lock (state)
            {
                // Deliberately leave the token live: this tests the independent API identity ACK guard.
                api = secondApi;
                store.Initialize(Path.Combine(fixture, "mode-profile-c"));
                session = store.StartSession("Circuit", "Car", "Practice"); store.EndSession();
                store.SaveDriftRun(new DriftRunRecord { ExternalRef = drift.ExternalRef, SessionId = session, TotalPoints = 456, StartedAtUtc = now });
            }
            identityHttp.Reply.TrySetResult(Response());
            await identityUpload;
            check("API identity replacement independently blocks a late ACK with an uncancelled token", store.GetUnsyncedDriftRuns().Count == 1, null);

            // An actual SQLite failure preserves the completed score for an exact retry.
            modes.ResetForProfile();
            session = store.StartSession("Recovery", "Car", "Practice");
            for (int i = 0; i < 41; i++) modes.Process(Frame(i), reader, "Drift");
            using var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                { DataSource = store.GetDatabasePath() }.ConnectionString);
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TRIGGER reject_mode_save BEFORE INSERT ON drift_runs BEGIN SELECT RAISE(ABORT, 'synthetic save failure'); END";
            command.ExecuteNonQuery();
            bool rejected = false;
            try { modes.Apply(reader, "Race"); } catch (Exception) { rejected = true; }
            command.CommandText = "DROP TRIGGER reject_mode_save"; command.ExecuteNonQuery();
            modes.Apply(reader, "Race"); modes.FinishRuns();
            check("A real SQLite save failure can retry the finished score without loss or double save", rejected && store.GetUnsyncedDriftRuns().Count == 2 && store.GetUnsyncedDriftRuns().All(r => r.TotalPoints > 1), null);

            for (int i = 0; i <= 11; i++)
            {
                var frame = Frame(i); frame.TrackName = "Late stage"; frame.CurrentLapTime = 30 + i; frame.LapDistance = 600 + i * 20;
                if (i == 11) { frame.LapsCompleted = 1; frame.LastLapTime = 41; }
                modes.Process(frame, reader, "Rally");
            }
            modes.FinishRuns();
            check("Joining a rally already in progress still stores a valid start timestamp", store.GetUnsyncedRallyStages().Single().StartedAtUtc >= now.AddSeconds(-1), null);
            var launch = Frame(0); launch.TrackName = "Boundary"; launch.CurrentLapTime = .1f; launch.LapDistance = 10;
            modes.Process(launch, reader, "Rally");
            var running = Frame(1); running.TrackName = "Boundary"; running.CurrentLapTime = 1; running.LapDistance = 50;
            modes.Process(running, reader, "Rally");
            check("The boundary fixture has an already-running real rally tracker", modes.Snapshot.RallyTime > 0, null);
            var finish = Frame(2); finish.GameState = GameState.FrontEnd; finish.CurrentLapTime = 20;
            finish.TrackName = "Boundary"; finish.LapsCompleted = 1; finish.LastLapTime = 20; finish.LapDistance = 1000;
            finish.ViewingOtherCar = true;
            modes.Apply(reader, "Rally", finish);
            check("A spectator's menu result cannot finish the driver's rally stage", !store.GetUnsyncedRallyStages().Any(s => s.TrackName == "Boundary") && modes.Snapshot.RallyTime == 1, null);
            finish.ViewingOtherCar = false;
            modes.Apply(reader, "Rally", finish, allowBoundaryScoring: false);
            check("A rejected menu boundary cannot bypass the explicit scoring guard", !store.GetUnsyncedRallyStages().Any(s => s.TrackName == "Boundary") && modes.Snapshot.RallyTime == 1, null);
            modes.Apply(reader, "Rally", finish); modes.FinishRuns();
            check("A result first reported on the menu boundary is saved before session closure", store.GetUnsyncedRallyStages().Any(s => s.TrackName == "Boundary" && s.StageTime == 20 && s.GameTimed && s.Distance == 1000), null);
        }
        catch (Exception error) { check("Desktop mode integration", false, error.ToString()); }
        CheckPlayerFreshness(fixture, check);
        CheckDuplicateClock(fixture, check);
    }

    private static void CheckPlayerFreshness(string fixture, Action<string, bool, string?> check)
    {
        try
        {
            using var store = new LocalTelemetryStore();
            store.Initialize(Path.Combine(fixture, "mode-player-freshness"));
            int session = store.StartSession("Fresh circuit", "Car", "Practice");
            using var tts = new TtsService();
            var engine = new CoachingEngine(new ResponseManager(), tts) { TtsEnabled = false };
            using var api = new PitCrewApiClient(new ModeHttp());
            using var modes = new DesktopModeController(store, engine, new(), () => api, () => CancellationToken.None, () => session, () => true);
            using var reader = new ModeReader();
            var now = DateTime.UtcNow;
            TelemetryData Frame(int index, bool other = false) => new() { Timestamp = now.AddSeconds(index * .05),
                GameState = GameState.IngamePlaying, ViewingOtherCar = other, Speed = 30, Throttle = .8f,
                LocalVelocity = [12, 0, -25], TrackName = "Fresh circuit", CarName = "Car" };
            for (int i = 0; i <= 40; i++) modes.Process(Frame(i), reader, "Drift");
            double before = modes.Snapshot.DriftSeconds;
            for (int i = 41; i <= 60; i++) modes.Process(Frame(i, other: true), reader, "Drift", allowScoring: false, preserveDuplicateClock: true);
            check("Spectating another car cannot add its drift points to the driver's active run", before > 1 && modes.Snapshot.DriftSeconds == before, null);
            for (int i = 61; i <= 80; i++) modes.Process(Frame(i), reader, "Drift", allowScoring: false);
            check("Repeated or rejected recorder frames cannot add mode score", modes.Snapshot.DriftSeconds == before, null);
            modes.Process(Frame(81), reader, "Drift");
            check("Resuming valid data does not charge elapsed spectator/stale time as drift", modes.Snapshot.DriftSeconds == before, null);
            modes.Process(Frame(82), reader, "Drift");
            check("Fresh player frames resume the existing valid drift run", modes.Snapshot.DriftSeconds > before, null);
        }
        catch (Exception error) { check("Mode player/freshness boundaries", false, error.ToString()); }
    }

    private static void CheckDuplicateClock(string fixture, Action<string, bool, string?> check)
    {
        try
        {
            DesktopModeSnapshot Simulate(string mode, bool duplicates)
            {
                using var store = new LocalTelemetryStore();
                store.Initialize(Path.Combine(fixture, "mode-clock-" + mode + "-" + duplicates));
                int session = store.StartSession("Clock circuit", "Car", "Practice");
                using var tts = new TtsService();
                var engine = new CoachingEngine(new ResponseManager(), tts) { TtsEnabled = false };
                using var api = new PitCrewApiClient(new ModeHttp());
                using var modes = new DesktopModeController(store, engine, new(), () => api, () => CancellationToken.None, () => session, () => true);
                using var reader = new ModeReader { TimesStages = false };
                var start = DateTime.UtcNow;
                TelemetryData Frame(double seconds) => new() { Timestamp = start.AddSeconds(seconds),
                    GameState = GameState.IngamePlaying, Speed = 30, Throttle = .8f, LocalVelocity = [12, 0, -25],
                    TrackName = "Clock circuit", CarName = "Car" };
                for (int i = 0; i <= 50; i++)
                {
                    if (duplicates && i > 0)
                        modes.Process(Frame(i * .1 - .05), reader, mode, allowScoring: false, preserveDuplicateClock: true);
                    modes.Process(Frame(i * .1), reader, mode);
                }
                return modes.Snapshot;
            }

            var drift = Simulate("Drift", false);
            var driftWithDuplicates = Simulate("Drift", true);
            check("Extra valid duplicate polls preserve elapsed drift time and points between fresh packets",
                drift.DriftSeconds > 4 && drift.DriftPoints + drift.ChainPoints > 1
                && Math.Abs(drift.DriftSeconds - driftWithDuplicates.DriftSeconds) < .00001
                && Math.Abs(drift.DriftPoints + drift.ChainPoints - driftWithDuplicates.DriftPoints - driftWithDuplicates.ChainPoints) < .00001,
                $"fresh={drift.DriftSeconds:F3}s/{drift.DriftPoints + drift.ChainPoints:F3}; duplicate={driftWithDuplicates.DriftSeconds:F3}s/{driftWithDuplicates.DriftPoints + driftWithDuplicates.ChainPoints:F3}");
            var rally = Simulate("Rally", false);
            var rallyWithDuplicates = Simulate("Rally", true);
            check("Extra valid duplicate polls preserve self-timed rally elapsed time and integrated distance",
                rally.RallyTime > 4 && rally.RallyDistance > 100
                && Math.Abs(rally.RallyTime - rallyWithDuplicates.RallyTime) < .00001
                && Math.Abs(rally.RallyDistance - rallyWithDuplicates.RallyDistance) < .00001,
                $"fresh={rally.RallyTime:F3}s/{rally.RallyDistance:F3}m; duplicate={rallyWithDuplicates.RallyTime:F3}s/{rallyWithDuplicates.RallyDistance:F3}m");
        }
        catch (Exception error) { check("Mode duplicate polling clock", false, error.ToString()); }
    }

    private static HttpResponseMessage Response(string json = "{\"success\":true}") => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private sealed class ModeHttp : HttpMessageHandler
    {
        public bool Delay;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<HttpResponseMessage> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/api/login") return Task.FromResult(Response("{\"token\":\"synthetic-token\",\"username\":\"fixture\",\"user_id\":1}"));
            if (Delay) { Started.TrySetResult(); return Reply.Task; }
            return Task.FromResult(Response());
        }
    }
    private sealed class ModeReader : ITelemetryReader, IVehicleStateSource, IRallyStageSource
    {
        public bool IsConnected => true;
        public string GameName => "Synthetic";
        public event EventHandler<bool>? ConnectionChanged { add { } remove { } }
        public bool TryConnect() => true;
        public void Disconnect() { }
        public TelemetryData? ReadTelemetry() => null;
        public VehicleDamage? Damage => VehicleDamage.None;
        public StuntFrame? Stunt { get; set; }
        public float WheelRadius => .8f;
        public bool TimesStages { get; set; } = true;
        public bool ReportsDamage => true;
        public void Dispose() { }
    }
}
