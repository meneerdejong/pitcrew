// The generator of golden_requests.txt: points the C# PitCrewApiClient (and SocialClient) at a recording server on
// 127.0.0.1 and makes a scripted tour of every public method that sends a request, with fixed inputs. Each request is
// written as "METHOD path?query | auth | src | ver | ct | enc | body". The Rust test `api::tour` makes the same tour
// with the port and must send the same requests.
//
// Not part of any project in the repository. To run it again: a console project outside the repository
// (net10.0-windows, <Version>0.8.8</Version>, this file as its only source, a ProjectReference to
// PitCrew.Services), then `dotnet run -- <output file>`. It talks to 127.0.0.1 only, with made-up names and tokens.

using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Services;

// A tool's logs stay out of the player's folder; numbers print the same on every PC
var scratch = Path.Combine(Path.GetTempPath(), "pitcrew-golden-" + Environment.ProcessId);
Directory.CreateDirectory(scratch);
Environment.SetEnvironmentVariable("PITCREW_LOG_DIR", Path.Combine(scratch, "logs"));
Directory.CreateDirectory(Path.Combine(scratch, "logs"));
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var server = new RecordingServer();
var lines = new List<string>();
var api = new PitCrewApiClient { BaseUrl = server.Url };

async Task Step(string name, Func<Task> act, params (int Status, string Body)[] answers)
{
    foreach (var (status, body) in answers) server.Push(status, body);
    lines.Add("# " + name);
    try { await act(); }
    catch (Exception e) { lines.Add($"! threw {e.GetType().Name}"); }
    lines.AddRange(server.Take());
    server.ClearScript();
}

// ── Before the login ──
await Step("TestConnection", () => api.TestConnectionAsync(), (200, "{\"status\":\"ok\"}"));
await Step("Register", () => api.RegisterAsync("ann", "ann@example.test", "pw-1"), (200, "{\"user_id\":7,\"message\":\"ok\"}"));
await Step("Login", () => api.LoginAsync("ann", "pw-1"),
    (200, "{\"token\":\"tok-abc123\",\"username\":\"ann\",\"user_id\":7,\"display_name\":\"Ann\"}"));

// ── Update, ratings, analysis ──
await Step("CheckForUpdate", () => api.CheckForUpdateAsync());
await Step("GetRatings", () => api.GetRatingsAsync());
await Step("RunAnalysisAll", () => api.RunAnalysisAllAsync());

// ── Dashboard ──
await Step("GetStats", () => api.GetStatsAsync());
await Step("GetProfile", () => api.GetProfileAsync());
await Step("GetTrackCarCombos", () => api.GetTrackCarCombosAsync());
await Step("GetSessionsList", () => api.GetSessionsListAsync());
await Step("GetAnalysis", () => api.GetAnalysisAsync(12));
await Step("RunAnalysis", () => api.RunAnalysisAsync(12));
await Step("GetCoachAdvice", () => api.GetCoachAdviceAsync("jack", 12));
await Step("GetCornerAnalysis screenshots", () => api.GetCornerAnalysisAsync(12, true));
await Step("GetCornerAnalysis", () => api.GetCornerAnalysisAsync(12));
await Step("GetCornerTraces", () => api.GetCornerTracesAsync(12, 3));

// ── Sessions and telemetry ──
await Step("CreateSession", () => api.CreateSessionAsync("Spa-Francorchamps", "Porsche 963 & Co", "Race",
    gameName: "AMS2", carClass: "LMDh", trackLength: 7004.5f, setupBrakeBias: 56.5f, setupAntiLock: 3,
    setupTyreCompoundFL: "Soft", setupMaxRpm: 1e7f, weatherAmbientTemp: 12345678f, weatherTrackTemp: 0.00001f,
    weatherRainDensity: 123456790f, startedAt: "2026-10-15T15:18:49.6930000Z", clientSessionId: "c-1"),
    (200, "{\"session_id\":41}"));

TelemetryPayload Frame1() => new()
{
    Timestamp = "2026-10-15T15:19:00Z", Lap = 3, LapDistance = 1234.5f, CurrentSector = 1, Position = 4, TyresOut = 2,
    LapTime = 61.25f, Sector1Time = 20.5f, Throttle = 0.75f, Brake = 0f, Steering = -0.125f, Speed = 71.25f, Rpm = 7250f,
    Gear = 4, FuelLevel = 0.5f,
};
TelemetryPayload Frame2() => new() { Lap = 3, LapDistance = 1240f, Speed = 16777216f, Throttle = 1f };
await Step("SendTelemetry", () => api.SendTelemetryAsync(41, Frame1()));
await Step("SendTelemetryBatch payloads", () => api.SendTelemetryBatchAsync(41, new List<TelemetryPayload> { Frame1(), Frame2() }),
    (200, "{\"count\":2}"));

List<SyncTelemetry> Rows() => new()
{
    new SyncTelemetry { LocalId = 11, Timestamp = "2026-10-15T15:19:00.1000000Z", Lap = 1, LapDistance = 10.5f, Speed = 50f },
    new SyncTelemetry { LocalId = 10, Timestamp = "2026-10-15T15:19:00.0000000Z", Lap = 1, LapDistance = 5.25f, TyresOut = 0 },
};
await Step("SendTelemetryBatch rows", () => api.SendTelemetryBatchAsync(41, Rows()), (200, "{\"count\":2}"));
await Step("SendPreparedTelemetryBatch", () => api.SendPreparedTelemetryBatchAsync(api.PrepareTelemetryBatch(41, Rows())),
    (200, "{\"count\":2}"));
await Step("CompleteSessionUpload", () => api.CompleteSessionUploadAsync(41));
await Step("SendDebugBatch", () => api.SendDebugBatchAsync("key-1", new List<DebugFrame>
{
    new()
    {
        FrameType = "telemetry", WallClock = "2026-10-15T15:19:00", ElapsedSeconds = 1.5, TrackName = "Spa", SpeedKph = 120.5f,
        RPM = 7000f, Gear = 4, TyreTemp = new[] { 80f, 81.5f, 79f, 78f }, IsRacing = true, Version = 7, DiagMessage = "hi",
    },
}));
await Step("SubmitBugReport", () => api.SubmitBugReportAsync(new BugReportPayload
{
    Kind = "bug", Area = "ui", Title = "Knop <kapot>", Description = "Regel 1\nRegel 2", Steps = "", AppVersion = "0.8.8",
    OsInfo = "Windows 11", Language = "nl", Game = "AMS2",
    Context = new Dictionary<string, object?> { ["laps"] = 3, ["wet"] = true, ["note"] = null, ["ratio"] = 1.5, ["name"] = "é" },
    Crash = new CrashInfo { Type = "System.Exception", Message = "boom", Stack = "at X", At = "2026-10-15 15:00:00", Version = "0.8.7", Origin = "UI" },
    Logs = new Dictionary<string, string> { ["sync.log"] = "a\nb" },
    ScreenshotJpeg = new byte[] { 0xFF, 0xD8, 0x00, 0x01 },
}), (200, "{\"reference\":\"BR-00042\"}"));

// ── Sync ──
var laps = new List<SyncLapTime>
{
    new() { LocalId = 1, LapNumber = 1, LapTime = 83.457f, Sector1 = 27.5f, Valid = true },
    new() { LocalId = 2, LapNumber = 2, LapTime = 84f, Valid = false },
};
await Step("SyncSession", () => api.SyncSessionAsync(new SyncSession
{
    ClientSessionId = "c-2", LocalId = 5, Track = "Monza", Car = "BMW M4", SessionType = "Practice",
    StartedAt = "2026-10-16 10:00:00", EndedAt = "2026-10-16T10:30:00.5+02:00", TrackLength = 5793f, GameName = "LMU",
    SetupFuelStart = 40.25f,
}, Rows(), laps), (200, "{\"session_id\":42}"), (200, "{\"count\":2}"));
await Step("SendLapTime", () => api.SendLapTimeAsync(42, laps[0]));
await Step("PullSessions", () => api.PullSessionsAsync());
await Step("PullTelemetry", () => api.PullTelemetryAsync(42));
await Step("PullTelemetry cursor", () => api.PullTelemetryAsync(42, 400, 100, default, 9000000000L));
await Step("PullLapTimes", () => api.PullLapTimesAsync(42));

var pass = new CornerPassData
{
    SessionId = 42, LapNumber = 2, CornerNumber = 5, EntryTime = 10.5f, ApexTime = 12.25f, ExitTime = 14f,
    BrakePointDistance = 105.5f, MaxBrakePressure = 0.9f, BrakeDuration = 1.5f, EntrySpeed = 210f, ApexSpeed = 95.5f,
    ExitSpeed = 130f, MinSpeed = 94f, EntryGear = 6, ApexGear = 3, ExitGear = 4, TrailBraking = true, ThrottleOnApex = 0.2f,
    MaxSteering = 0.6f, CoastingDuration = 0.1f,
};
await Step("SyncCornerPasses", () => api.SyncCornerPassesAsync(42, new List<CornerPassData> { pass }, null!));
await Step("SendCornerPasses", () => api.SendCornerPassesAsync(42, new List<CornerPassData> { pass }));
await Step("DeleteSession", () => api.DeleteSessionAsync(42));

// ── Generic calls ──
await Step("GetJson", () => api.GetJsonAsync("/api/betting/books?open=1"));
await Step("GetJsonWithStatus", () => api.GetJsonWithStatusAsync("/api/betting/wallet"));
await Step("PostJsonWithStatus", () => api.PostJsonWithStatusAsync("/api/betting/bets",
    new { amount = 5, note = (string?)null, odds = 1.5, big = 1e15, name = "x" }));
await Step("PostJson", () => api.PostJsonAsync("/api/championship/enter", new { rounds = new[] { 1, 2 }, wet = true }));

// ── Account ──
await Step("ChangeUsername", () => api.ChangeUsernameAsync("ann2"), (200, "{\"token\":\"tok-def456\",\"username\":\"ann2\"}"));
await Step("SetDisplayName", () => api.SetDisplayNameAsync("Ann Two"), (200, "{\"display_name\":\"Ann Two\"}"));
await Step("GetRecoveryCodesLeft", () => api.GetRecoveryCodesLeftAsync(), (200, "{\"remaining\":4}"));
await Step("MakeRecoveryCodes", () => api.MakeRecoveryCodesAsync("pw-1"), (200, "{\"codes\":[\"a\",\"b\"]}"));
await Step("RefreshDisplayName", () => api.RefreshDisplayNameAsync(), (200, "{\"display_name\":\"Ann Two\"}"));
await Step("GetSteamLinkUrl", () => api.GetSteamLinkUrlAsync("nl"));
await Step("GetSteamName", () => api.GetSteamNameAsync());
await Step("UnlinkSteam", () => api.UnlinkSteamAsync());

// ── Coach management ──
await Step("GetCoachPrompt", () => api.GetCoachPromptAsync("Jack"));
await Step("SaveCoachPrompt", () => api.SaveCoachPromptAsync("Jack", "Be \"kind\" <b>"));
await Step("GetCoachResponses", () => api.GetCoachResponsesAsync("Carlo"));
await Step("SaveCoachResponses", () => api.SaveCoachResponsesAsync("Carlo",
    new Dictionary<string, string[]> { ["nl"] = new[] { "Goed zo", "Rem later" } }));
await Step("GetSetupAdvice", () => api.GetSetupAdviceAsync(12));
await Step("GetLapPositions", () => api.GetLapPositionsAsync(12, "best"));

// ── Laps, tracks, leaderboards ──
await Step("GetGlobalFastestLap all", () => api.GetGlobalFastestLapAsync("Spa Francorchamps", "Porsche 963", "AMS2", "Grand Prix", true, false));
await Step("GetGlobalFastestLap", () => api.GetGlobalFastestLapAsync("Spa"));
await Step("GetReferenceLap", () => api.GetReferenceLapAsync("AMS2", "Spa", "GP", "Porsche 963"));
await Step("GetCarLimitsJson", () => api.GetCarLimitsJsonAsync());
await Step("GetTrackInsights", () => api.GetTrackInsightsAsync(new[] { ("AMS2", "Spa", "GP"), ("LMU", "Spa", "") }));
await Step("GetAllTracks", () => api.GetAllTracksAsync());
await Step("GetTrackLaps", () => api.GetTrackLapsAsync("Spa", "GP", "Porsche 963"));
await Step("GetComboLaps", () => api.GetComboLapsAsync("Spa", "Porsche 963", "AMS2"));
await Step("GetTrackCorridor", () => api.GetTrackCorridorAsync(12));
await Step("GetSessionLaps", () => api.GetSessionLapsAsync(12));
await Step("GetTracksList", () => api.GetTracksListAsync());
await Step("GetTrackShape", () => api.GetTrackShapeAsync("Spa", "GP", "AMS2"));
await Step("GetTrackLeaderboard", () => api.GetTrackLeaderboardAsync("Spa", "GP", "Porsche 963", "LMDh"));
await Step("GetLiveries", () => api.GetLiveriesAsync(2, 20, "AMS2", false));
await Step("GetLiveries mine", () => api.GetLiveriesAsync(1, 10, "AMS2", true));
await Step("GetLiveryThumb", () => api.GetLiveryThumbAsync(5));
await Step("DeleteLivery", () => api.DeleteLiveryAsync(5));
await Step("GetRatingHistory", () => api.GetRatingHistoryAsync());
await Step("GetCommunityProfiles", () => api.GetCommunityProfilesAsync());
await Step("GetCommunityUserProfile", () => api.GetCommunityUserProfileAsync(9));
await Step("GetCommunityUserSessions", () => api.GetCommunityUserSessionsAsync(9));
await Step("GetCommunitySessionReport", () => api.GetCommunitySessionReportAsync(9, 12));
await Step("GetCommunityLapTrace", () => api.GetCommunityLapTraceAsync(9, 12));
await Step("GetRealRaces", () => api.GetRealRacesAsync("f1", 2026));
await Step("GetRealRaceReport", () => api.GetRealRaceReportAsync("2026/5", "nl"));
await Step("GetRealRaceReport plain", () => api.GetRealRaceReportAsync("x"));

// ── Benchmarks ──
await Step("GetTrackBenchmark", () => api.GetTrackBenchmarkAsync("Spa", "Porsche 963", "AMS2"));
await Step("GetCornerBenchmarks", () => api.GetCornerBenchmarksAsync("Spa", "Porsche 963"));
await Step("GetSetupBenchmark", () => api.GetSetupBenchmarkAsync("Spa", "Porsche 963", "AMS2", "wet"));
await Step("GetPlayerPercentile", () => api.GetPlayerPercentileAsync("Spa", "Porsche 963", 83.457f, "AMS2"));

// ── Voice chat ──
await Step("GetIceConfig", () => api.GetIceConfigAsync());
await Step("UnlockVoiceChannel", () => api.UnlockVoiceChannelAsync(3, "s3cret"));
await Step("JoinTeamRoom", () => api.JoinTeamRoomAsync("Team Rood", "s3cret"), (200, "{\"channel_id\":8,\"name\":\"Team Rood\"}"));
await Step("GetPublicRoom", () => api.GetPublicRoomAsync(), (200, "{\"channel_id\":1,\"name\":\"Lobby\",\"kind\":\"lobby\"}"));
await Step("CreateVoiceChannel", () => api.CreateVoiceChannelAsync("Kanaal"), (200, "{\"channel_id\":9}"));
await Step("CreateVoiceChannel password", () => api.CreateVoiceChannelAsync("Kanaal", "pw"), (200, "{\"channel_id\":10}"));
await Step("GetVoiceChannels", () => api.GetVoiceChannelsAsync());
await Step("UpdateRacePresence", () => api.UpdateRacePresenceAsync("Ann", "Spa", "Race", new[] { "Ann", "Bob" }));
await Step("UpdateRacePresence lobby", () => api.UpdateRacePresenceAsync("Ann", "Spa", "Race", new[] { "Ann", "Bob" }, "lobby-1"));
await Step("ClearRacePresence", () => api.ClearRacePresenceAsync());
await Step("GetAudioSettings", () => api.GetAudioSettingsAsync());
await Step("SaveAudioSettings", () => api.SaveAudioSettingsAsync(new { MicGain = 1.5, Device = (string?)null, NoiseGate = true }));

// ── Coaching translations ──
await Step("GetAvailableLanguages", () => api.GetAvailableLanguagesAsync());
await Step("GetLanguagePackInfo", () => api.GetLanguagePackInfoAsync("nl"));
await Step("GetTranslations", () => api.GetTranslationsAsync("nl"));
await Step("SyncResponses since", () => api.SyncResponsesAsync("nl", 1700000000L));
await Step("SyncResponses", () => api.SyncResponsesAsync("pt-br"));
await Step("SubmitResponses", () => api.SubmitResponsesAsync(new List<(string, string, string, string)>
{
    ("jack", "brake_late", "nl", "Rem later, één keer"),
}));
await Step("DownloadAudioPack", () => api.DownloadAudioPackAsync("nl", Path.Combine(scratch, "audio"), null, CancellationToken.None),
    (404, "{\"error\":\"none\"}"));

// ── Community and messaging ──
await Step("GetOnlineUsers", () => api.GetOnlineUsersAsync());
await Step("GetConversations", () => api.GetConversationsAsync());
await Step("CreateConversation", () => api.CreateConversationAsync(9));
await Step("GetMessages", () => api.GetMessagesAsync(4));
await Step("SendMessage", () => api.SendMessageAsync(4, "hoi"));
await Step("MarkConversationRead", () => api.MarkConversationReadAsync(4));
await Step("GetRelationships", () => api.GetRelationshipsAsync());
await Step("AddRelationship", () => api.AddRelationshipAsync(9, "friend"));
await Step("RemoveRelationship", () => api.RemoveRelationshipAsync(9));

// ── Leaderboards ──
await Step("GetLeaderboardXp", () => api.GetLeaderboardXpAsync());
await Step("GetLeaderboardSafety", () => api.GetLeaderboardSafetyAsync());
await Step("GetOtherPlayersBestLap", () => api.GetOtherPlayersBestLapAsync("Spa", "Porsche 963"));

// ── Quiz ──
await Step("GetQuizCountries", () => api.GetQuizCountriesAsync());
await Step("GetQuizCategories", () => api.GetQuizCategoriesAsync("NL"));
await Step("StartQuiz", () => api.StartQuizAsync("NL", "Voorrang", "nl"));
await Step("StartQuiz plain", () => api.StartQuizAsync("NL", null, null));
await Step("GetQuizQuestion", () => api.GetQuizQuestionAsync(77, "nl"));
await Step("AnswerQuiz", () => api.AnswerQuizAsync(5, 77, "B"));
await Step("CompleteQuiz", () => api.CompleteQuizAsync(5));
await Step("GetQuizStats", () => api.GetQuizStatsAsync());
await Step("GetQuizLeaderboard", () => api.GetQuizLeaderboardAsync());
await Step("ReportQuizQuestion", () => api.ReportQuizQuestionAsync(77, "wrong", "fout antwoord", "nl"));
await Step("ReportQuizQuestion plain", () => api.ReportQuizQuestionAsync(77, "wrong", "x"));

// ── Setup capabilities (internal: the cache's one request) ──
var capabilities = typeof(PitCrewApiClient).GetMethod("SetupCapabilitiesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
var editType = typeof(PitCrewApiClient).Assembly.GetType("PitCrewSharp.Services.SetupCapabilityEdit")!;
var car = new SetupCapabilityCar("AMS2", "Porsche 963", "LMDh");
await Step("SetupCapabilities read", () => (Task)capabilities.Invoke(api, new object?[] { server.Url, "tok-cap", car, null, CancellationToken.None })!);
await Step("SetupCapabilities edit", () => (Task)capabilities.Invoke(api, new object?[]
{
    server.Url, "tok-cap", car, Activator.CreateInstance(editType, SetupParam.RearWing, Axle.Rear, SetupCapabilityState.Fixed), CancellationToken.None,
})!);

// ── The player's own data, and the end of the account ──
await Step("ExportMyData", () => api.ExportMyDataAsync(Path.Combine(scratch, "export")),
    (200, "{\"rijden\":{\"sessies\":[{\"id\":12,\"telemetrie\":{\"csv\":\"/api/profile/export/sessions/12/telemetry.csv\"}},"
          + "{\"id\":13,\"telemetrie\":{\"csv\":\"https://elsewhere.example/x.csv\"}}]}}"),
    (200, "a,b\n1,2\n"));
await Step("DeleteAccount", () => api.DeleteAccountAsync("pw-1"), (200, "{\"completed\":true}"));

// ── Friends and teams (SocialClient) ──
var social = new SocialClient(() => server.Url + "/", () => "tok-social");
await Step("Social.FindPlayers", () => social.FindPlayersAsync("an n"));
await Step("Social.Friends", () => social.FriendsAsync());
await Step("Social.FriendRequests", () => social.FriendRequestsAsync());
await Step("Social.AskFriend", () => social.AskFriendAsync(9));
await Step("Social.AcceptFriend", () => social.AcceptFriendAsync(31));
await Step("Social.DropFriendRequest", () => social.DropFriendRequestAsync(31));
await Step("Social.RemoveFriend", () => social.RemoveFriendAsync(9));
await Step("Social.MyTeams", () => social.MyTeamsAsync());
await Step("Social.FindTeams", () => social.FindTeamsAsync("rood & wit"));
await Step("Social.TeamMembers", () => social.TeamMembersAsync(6));
await Step("Social.CreateTeam", () => social.CreateTeamAsync("Team Rood", "Snel \"en\" eerlijk"));
await Step("Social.Invite", () => social.InviteAsync(6, 9));
await Step("Social.AskToJoin", () => social.AskToJoinAsync(6));
await Step("Social.JoinTeam", () => social.JoinTeamAsync(6));
await Step("Social.AcceptTeam", () => social.AcceptTeamAsync(15));
await Step("Social.DropTeamInvite", () => social.DropTeamInviteAsync(15));
await Step("Social.Leave", () => social.LeaveAsync(6));
await Step("Social.RemoveMember", () => social.RemoveMemberAsync(6, 9));
await Step("Social.DeleteTeam", () => social.DeleteTeamAsync(6));
await Step("Social.Player", () => social.PlayerAsync(9));
await Step("Social.MyPrivacy", () => social.MyPrivacyAsync());
await Step("Social.SetMyPrivacy", () => social.SetMyPrivacyAsync(new Dictionary<string, bool> { ["stats"] = true, ["teams"] = false }));
await Step("Social.TeamVoice", () => social.TeamVoiceAsync(6));

server.Stop();
var output = args.Length > 0 ? args[0] : "golden_requests.txt";
File.WriteAllText(output, string.Join("\n", lines) + "\n", new UTF8Encoding(false));
Console.WriteLine($"{lines.Count(l => l.StartsWith("# "))} steps, {lines.Count(l => !l.StartsWith("# ") && !l.StartsWith("! "))} requests, "
    + $"{lines.Count(l => l.StartsWith("! "))} exceptions -> {output}");
try { Directory.Delete(scratch, true); } catch (IOException) { }
return 0;

/// <summary>Listens on 127.0.0.1 on a port of the system's choosing, notes each request and plays scripted answers.</summary>
sealed class RecordingServer
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<string> _requests = new();
    private readonly Queue<(int Status, string Body)> _script = new();
    private readonly Thread _thread;
    private volatile bool _stop;

    public string Url { get; }

    public RecordingServer()
    {
        _listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _thread = new Thread(Run) { IsBackground = true };
        _thread.Start();
    }

    public void Push(int status, string body) { lock (_script) _script.Enqueue((status, body)); }
    public void ClearScript() { lock (_script) _script.Clear(); }

    public List<string> Take()
    {
        lock (_requests)
        {
            var copy = new List<string>(_requests);
            _requests.Clear();
            return copy;
        }
    }

    public void Stop()
    {
        _stop = true;
        _listener.Stop();
    }

    private void Run()
    {
        while (!_stop)
        {
            try
            {
                using var client = _listener.AcceptTcpClient();
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                Serve(client.GetStream());
            }
            catch (Exception e) when (e is SocketException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                // A broken connection: on to the next
            }
        }
    }

    private static string ReadLine(Stream stream)
    {
        var bytes = new List<byte>();
        for (int i = 0; i < 1 << 20; i++)
        {
            int b = stream.ReadByte();
            if (b < 0 || b == '\n') break;
            if (b != '\r') bytes.Add((byte)b);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static byte[] ReadExactly(Stream stream, int count)
    {
        var buffer = new byte[count];
        stream.ReadExactly(buffer, 0, count);
        return buffer;
    }

    private void Serve(Stream stream)
    {
        var first = ReadLine(stream).Split(' ');
        if (first.Length < 2) return;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 200; i++)
        {
            var line = ReadLine(stream);
            if (line.Length == 0) break;
            int colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        byte[] body = Array.Empty<byte>();
        if (headers.TryGetValue("Transfer-Encoding", out var transfer) && transfer.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            using var whole = new MemoryStream();
            for (int i = 0; i < 100000; i++)
            {
                int size = Convert.ToInt32(ReadLine(stream).Split(';')[0].Trim(), 16);
                if (size == 0) { ReadLine(stream); break; }
                whole.Write(ReadExactly(stream, size));
                ReadLine(stream);
            }
            body = whole.ToArray();
        }
        else if (headers.TryGetValue("Content-Length", out var length) && int.TryParse(length, out int n) && n > 0)
            body = ReadExactly(stream, n);

        if (headers.TryGetValue("Content-Encoding", out var encoding) && encoding.Equals("gzip", StringComparison.OrdinalIgnoreCase))
        {
            using var unpacked = new MemoryStream();
            using (var zip = new GZipStream(new MemoryStream(body), CompressionMode.Decompress)) zip.CopyTo(unpacked);
            body = unpacked.ToArray();
        }
        string H(string name) => headers.TryGetValue(name, out var v) ? v : "-";
        lock (_requests)
            _requests.Add($"{first[0]} {first[1]} | auth={H("Authorization")} | src={H("X-Client-Source")} | ver={H("X-Client-Version")} "
                          + $"| ct={H("Content-Type")} | enc={H("Content-Encoding")} | {Encoding.UTF8.GetString(body)}");

        (int Status, string Body) answer;
        lock (_script) answer = _script.Count > 0 ? _script.Dequeue() : (200, "{}");
        var payload = Encoding.UTF8.GetBytes(answer.Body);
        var head = $"HTTP/1.1 {answer.Status} Status\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
        stream.Write(Encoding.ASCII.GetBytes(head));
        stream.Write(payload);
        stream.Flush();
    }
}
