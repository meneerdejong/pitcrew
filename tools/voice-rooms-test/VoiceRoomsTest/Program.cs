// Tests the voice rooms (lobby ids, race presence heartbeat, team rooms) without a game or a server.
//
//   VoiceRoomsTest     all tests
using System.Net;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;
using PitCrewSharp.Services;
using RoomAccess = PitCrewSharp.Services.PitCrewApiClient.RoomAccess;

int passed = 0, failed = 0;

void Check(string name, bool ok, string? detail = null)
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}" + (!ok && detail != null ? $"\n        {detail}" : ""));
}

void Section(string title) => Console.WriteLine($"\n== {title}");

bool IsId(string? id) => id != null && id.Length == 24 && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

// ---------------------------------------------------------------------------------------------------------------------
Section("Lobby id per game");

var acIni = new[] { "[REMOTE]", "ACTIVE=1", "SERVER_IP=203.0.113.7", "SERVER_PORT=9600", "PASSWORD=secret" };
Check("AC: race.ini gives the same id as before (old and new apps meet in one room)",
    AcOnlineLobby.FromIni(acIni) == OnlineLobby.Id("ac", "203.0.113.7:9600"));
Check("AC: offline race.ini gives none", AcOnlineLobby.FromIni(new[] { "[REMOTE]", "ACTIVE=0" }) == null);

const uint Ip = 0xCB00710B;   // 203.0.113.11 as LMU stores it
var lmu = OnlineLobby.ForLmu(2, 64297, Ip, "PitCrew Cup");
Check("LMU client: an id of 24 hex characters", IsId(lmu), lmu);
Check("LMU: server and client (mode 3) gets the client's id", OnlineLobby.ForLmu(3, 64297, Ip, "PitCrew Cup") == lmu);
Check("LMU: the same server, the same id (trailing spaces in the name do not count)",
    OnlineLobby.ForLmu(2, 64297, Ip, "PitCrew Cup  ") == lmu);
Check("LMU: another port is another server", OnlineLobby.ForLmu(2, 64298, Ip, "PitCrew Cup") != lmu);
Check("LMU: offline (mode 0) and a dedicated server (mode 1) give none",
    OnlineLobby.ForLmu(0, 64297, Ip, "PitCrew Cup") == null && OnlineLobby.ForLmu(1, 64297, Ip, "PitCrew Cup") == null);
var byName = OnlineLobby.ForLmu(2, 0, 0, "PitCrew Cup");
Check("LMU without an address: the server's name", IsId(byName) && byName != lmu);
Check("LMU without address or name: none", OnlineLobby.ForLmu(2, 0, 0, "  ") == null);
Check("LMU and AC never share an id", OnlineLobby.Id("lmu", "203.0.113.7:9600") != OnlineLobby.Id("ac", "203.0.113.7:9600"));
Check("Only a hash leaves the PC: no name or address in the id", !lmu!.Contains("PitCrew") && !lmu.Contains("203"));

// ---------------------------------------------------------------------------------------------------------------------
Section("Race presence: names, lobby id and the 15 s heartbeat");

var server = new FakeServer();
var api = new PitCrewApiClient(server) { BaseUrl = "http://pitcrew.test" };
var detection = new RaceDetectionService();
detection.Initialize(api);
var clock = new DateTime(2026, 10, 26, 20, 0, 0);
detection.Now = () => clock;
var rooms = new List<int>();
detection.OnRaceChannelAvailable += (_, id) => rooms.Add(id);

TelemetryData Frame(string[] names, string? lobby = null) => new()
{
    TrackName = "Spa", PlayerName = "Bob", SessionState = SessionState.Race, OnlineLobbyId = lobby,
    Participants = names.Select(n => new ParticipantData { Name = n, IsActive = true }).ToArray(),
};

async Task<int> Tick(TelemetryData frame, double seconds)
{
    clock = clock.AddSeconds(seconds);
    int before = server.Presence.Count + server.Cleared;
    detection.UpdateParticipants(frame);
    for (int i = 0; i < 50 && server.Presence.Count + server.Cleared == before; i++) await Task.Delay(10);
    await Task.Delay(20);     // the answer is handled after the request
    return server.Presence.Count + server.Cleared - before;
}

var field = new[] { "Ann", "Bob", "Cas" };
server.Room = 33;
Check("first frame of an online session is reported", await Tick(Frame(field, lmu), 0) == 1);
var first = server.Presence[^1];
Check("the report carries the names and the lobby id",
    first.GetProperty("lobby_id").GetString() == lmu && first.GetProperty("participant_names").GetArrayLength() == 3);
Check("the race room the server gave is joined", rooms.SequenceEqual(new[] { 33 }));
Check("nothing new within 5 s", await Tick(Frame(field, lmu), 3) == 0);
Check("unchanged after 6 s: no report yet", await Tick(Frame(field, lmu), 3) == 0);
Check("unchanged after 16 s: the heartbeat report", await Tick(Frame(field, lmu), 10) == 1);
Check("the same room again is not a new event", rooms.Count == 1);
Check("a new driver in the field is reported at once (after 5 s)", await Tick(Frame(field.Append("Dee").ToArray(), lmu), 6) == 1);
server.Room = 40;
Check("still reported every 15 s", await Tick(Frame(field.Append("Dee").ToArray(), lmu), 15) == 1);
Check("a new room from the server is an event", rooms.SequenceEqual(new[] { 33, 40 }));

detection.OnlineLobby = "a1b2c3d4e5f6a1b2c3d4e5f6";   // Assetto Corsa: race.ini, no names in the frames
Check("AC: no names, the lobby id from race.ini is reported", await Tick(Frame(new[] { "Bob" }), 6) == 1);
var ac = server.Presence[^1];
Check("AC: lobby id and no names", ac.GetProperty("lobby_id").GetString() == detection.OnlineLobby
    && ac.GetProperty("participant_names").GetArrayLength() == 0);
detection.OnlineLobby = null;
Check("offline (no field, no server): the presence is cleared", await Tick(Frame(new[] { "Bob" }), 6) == 1 && server.Cleared == 1);
Check("AMS2 field without a lobby id: names only", await Tick(Frame(field), 6) == 1
    && !server.Presence[^1].TryGetProperty("lobby_id", out _));

// ---------------------------------------------------------------------------------------------------------------------
Section("Team-room calls: the password only in the body");

const string Secret = "pit-wall-42";
server.Answer = (HttpStatusCode.OK, "{\"success\":true,\"channel_id\":21,\"name\":\"Team Red\",\"created\":false}");
var joined = await api.JoinTeamRoomAsync("Team Red", Secret);
Check("team room: granted with the room's id and name", joined is { Access: RoomAccess.Granted, ChannelId: 21, Name: "Team Red" });
Check("team room: POST to /api/voice/team-room, nothing in the URL",
    server.Last is { Method: "POST", Path: "/api/voice/team-room" } && !server.Last.Url.Contains(Secret) && server.Last.Url.IndexOf('?') < 0);
Check("team room: the password in the JSON body", server.Last.Body.Contains(Secret));

server.Answer = (HttpStatusCode.Forbidden, "{\"success\":false,\"error\":\"wrong_password\"}");
Check("wrong password", (await api.JoinTeamRoomAsync("Team Red", "nope-nope")).Access == RoomAccess.WrongPassword);
server.Answer = (HttpStatusCode.TooManyRequests, "{\"success\":false}");
Check("too many tries", await api.UnlockVoiceChannelAsync(12, Secret) == RoomAccess.TooManyTries);
Check("unlock: POST to the room's unlock address, password not in it",
    server.Last is { Method: "POST", Path: "/api/voice/channels/12/unlock" } && !server.Last.Url.Contains(Secret));
server.Answer = (HttpStatusCode.OK, "{\"success\":true,\"channel_id\":12}");
Check("unlock: granted", await api.UnlockVoiceChannelAsync(12, Secret) == RoomAccess.Granted);
server.Answer = (HttpStatusCode.OK, "{\"success\":true,\"channel_id\":40,\"name\":\"Race: Spa\",\"kind\":\"race\"}");
var open = await api.GetPublicRoomAsync();
Check("back to the open room: the race room", open is { ChannelId: 40, Kind: "race" } && server.Last.Method == "GET");
server.Answer = (HttpStatusCode.OK, "{\"success\":true,\"channel_id\":7}");
await api.CreateVoiceChannelAsync("Open room");
Check("an open room is made without a password field", !server.Last.Body.Contains("password"));
await api.CreateVoiceChannelAsync("Team Blue", Secret);
Check("a team room is made with its password in the body", server.Last.Body.Contains(Secret) && !server.Last.Url.Contains(Secret));

// ---------------------------------------------------------------------------------------------------------------------
Section("Remembered team room: never plain text");

var settings = new Dictionary<string, string>();
var memory = new TeamRoomMemory(k => settings.TryGetValue(k, out var v) ? v : null, (k, v) => settings[k] = v);
Check("nothing remembered at first", memory.Load() == null && memory.LastName == null);
memory.Save(" Team Red ", Secret);
var stored = settings[TeamRoomMemory.SecretKey];
Check("the stored secret is not the password and does not contain it", stored != Secret && !stored.Contains(Secret));
Check("read back: name and password", memory.Load() is { Name: "Team Red", Password: Secret });
settings[TeamRoomMemory.SecretKey] = Secret;
Check("a password stored in plain text (not by PitCrew) is not used", memory.Load() == null && memory.LastName == "Team Red");
settings[TeamRoomMemory.SecretKey] = Convert.ToBase64String(Encoding.UTF8.GetBytes("not a DPAPI blob at all"));
Check("a secret this user cannot decrypt is not used", memory.Load() == null);
memory.Forget();
Check("forgotten", memory.Load() == null && memory.LastName == null);

Console.WriteLine($"\n{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

/// <summary>Plays the PitCrew server: records what the app sends and answers as told.</summary>
sealed class FakeServer : HttpMessageHandler
{
    public sealed record Request(string Method, string Url, string Path, string Body);

    public readonly List<JsonElement> Presence = new();
    public int Cleared;
    public int? Room;
    public (HttpStatusCode Status, string Json)? Answer;
    public Request Last { get; private set; } = new("", "", "", "");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var url = request.RequestUri!.ToString();
        Last = new Request(request.Method.Method, url, request.RequestUri.AbsolutePath, body);
        string json;
        var status = HttpStatusCode.OK;
        if (Last.Path == "/api/voice/race-presence" && request.Method == HttpMethod.Post)
        {
            lock (Presence) Presence.Add(JsonDocument.Parse(body).RootElement.Clone());
            json = JsonSerializer.Serialize(new { success = true, race_channel_id = Room, pitcrew_users_in_race = Array.Empty<object>() });
        }
        else if (Last.Path == "/api/voice/race-presence" && request.Method == HttpMethod.Delete)
        {
            Interlocked.Increment(ref Cleared);
            json = "{\"success\":true}";
        }
        else if (Answer is { } answer)
        {
            (status, json) = answer;
        }
        else json = "{\"success\":false}";
        return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
