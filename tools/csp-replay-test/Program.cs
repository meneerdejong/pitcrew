using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

int passed = 0;
void Check(bool value, string name)
{ if (!value) throw new InvalidOperationException(name); Console.WriteLine("PASS " + name); passed++; }
const string sample = """
{"m":"PCA1","s":7,"wl":0.4,"wn":0.4,"tl":null,"rf":{"v":1,"replay":true,"paused":false,
 "started":true,"track":"monza","layout":"","sessionIndex":2,"session":"race","trackLength":5793,"focus":1,
 "cars":[{"i":0,"id":"bmw_m3_e30","name":"Ada One","rank":1,"laps":4,"spline":0.6,"speedKmh":180,
 "world":[10,2,30],"active":true,"connected":true,"pit":false},
 {"i":1,"id":"bmw_m3_e30","name":"Bram Two","rank":2,"laps":4,"spline":0.5,"speedKmh":170,
 "world":[20,2,40],"active":true,"connected":true,"pit":false}]}}
""";
TelemetryData Native(string track = "monza", string layout = "") => new()
{
    GameState = GameState.IngameReplay, TrackName = track, TrackVariation = layout, TrackLength = 5793,
    PlayerName = "Native Player", Speed = 333, Throttle = .77f,
    Replay = new ReplayTelemetry { Active = true, PlaybackSpeed = .5f, PositionSeconds = 12.5 },
};
Check(AcProximityServer.TryParse(sample, out var proximity, out var limits, out var snapshot)
    && proximity.HasWall && limits == null && snapshot?.Cars.Count == 2, "CSP RF1 coexists with legacy proximity and absent TL1");
var native = Native();
Check(snapshot != null && AcReplayFieldMessage.TryApply(snapshot, native) && native.Participants.Length == 2,
    "CSP named replay field joins the matching canonical native track/layout");
Check(native.Participants[0] is { Name: "Ada One", VehicleId: "AC:0:bmw_m3_e30", RacePosition: 1, LapsCompleted: 4, Speed: 50 }
    && native.Participants[0].CurrentLapDistance > 3475, "CSP preserves native vehicle identity, name, rank, laps and speed units");
Check(native.Replay is { FocusId: "AC:1:bmw_m3_e30", FocusWorldPosition: [20, 2, 40], FieldAvailable: true,
    PlaybackSpeed: .5f, PositionSeconds: 12.5 }, "CSP focus follows the explicit index and retains native replay time/multiplier");
Check(native.PlayerName == "Native Player" && native.Speed == 333 && native.Throttle == .77f
    && native.Replay is { VehicleTelemetryAvailable: false, InputsAvailable: false, WheelTelemetryAvailable: false },
    "CSP field enrichment does not merge camera identity with player physics");
Check(native.Participants.All(p => p.CarClass.Length == 0 && p.RaceState == RaceState.Racing),
    "CSP does not invent autoklassen, individual finishes or retirements");
Check(!AcReplayFieldMessage.TryApply(snapshot!, Native("spa")) && !AcReplayFieldMessage.TryApply(snapshot!, Native(layout: "wrong")),
    "CSP replay from another track or layout cannot enrich the current native frame");
var live = Native(); live.GameState = GameState.IngamePlaying; live.Replay = new ReplayTelemetry { Active = false };
Check(!AcReplayFieldMessage.TryApply(snapshot!, live), "delayed CSP replay packets cannot enter live driving");
var shortTrack = Native(); shortTrack.TrackLength = 0;
Check(AcReplayFieldMessage.TryApply(snapshot!, shortTrack) && shortTrack.TrackLength == 5793,
    "matching CSP track length can fill an absent native spline length");
var wrongLength = Native(); wrongLength.TrackLength = 7000;
Check(!AcReplayFieldMessage.TryApply(snapshot!, wrongLength), "inconsistent canonical-track lengths reject the CSP snapshot");

foreach (string bad in new[]
{
    sample.Replace("\"replay\":true", "\"replay\":false"),
    sample.Replace("\"paused\":false", "\"paused\":\"false\""),
    sample.Replace("\"sessionIndex\":2", "\"sessionIndex\":-1"),
    sample.Replace("\"layout\":\"\"", "\"layout\":null"),
    sample.Replace("Bram Two", "Ada One"),
    sample.Replace("\"i\":1", "\"i\":0"),
})
{
    Check(AcProximityServer.TryParse(bad, out var old, out _, out var invalid) && old.HasWall && invalid == null,
        "invalid/ambiguous CSP RF1 disables only the replay extension");
}
Check(AcProximityServer.TryParse(sample.Replace("\"speedKmh\":170", "\"speedKmh\":1e300"), out _, out _, out var partial)
    && partial?.Cars.Count == 1, "overflowing car measurements cannot enter the replay field");
var single = Native(); AcReplayFieldMessage.TryApply(partial!, single);
Check(single.Replay?.FieldAvailable == false, "one validated driver is not a named competitive field");
var pausedJson = sample.Replace("\"paused\":false", "\"paused\":true");
AcProximityServer.TryParse(pausedJson, out _, out _, out var paused);
var pausedFrame = Native(); AcReplayFieldMessage.TryApply(paused!, pausedFrame);
Check(pausedFrame.GameState == GameState.IngamePaused, "explicit CSP pause heartbeat keeps replay paused");
var prestartJson = sample.Replace("\"started\":true", "\"started\":false");
AcProximityServer.TryParse(prestartJson, out _, out _, out var prestart);
var grid = Native(); AcReplayFieldMessage.TryApply(prestart!, grid);
Check(grid.RaceState == RaceState.NotStarted && grid.Participants.All(p => p.RaceState == RaceState.NotStarted),
    "a replay grid is not a started race without the native started flag");
using (var doc = JsonDocument.Parse(sample))
{
    var root = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(sample)!;
    var rf = JsonSerializer.Deserialize<Dictionary<string, object>>(root["rf"].GetRawText())!;
    rf["cars"] = Enumerable.Repeat(root["rf"].GetProperty("cars")[0], AcReplayFieldMessage.MaxCars + 1).ToArray();
    string oversized = JsonSerializer.Serialize(new { m = "PCA1", rf });
    Check(AcProximityServer.TryParse(oversized, out _, out _, out var rejected) && rejected == null,
        "oversized CSP car arrays are bounded before iteration");
}

// ── The field while the player drives (PCA1-LF1, 11 November 2026): AC's own shared memory has no other cars ──────────────
const string liveSample = """
{"m":"PCA1","s":8,"wl":0.4,"wn":0.4,"tl":null,"rf":null,"lf":{"v":1,"replay":false,"started":true,"track":"monza","layout":"",
 "trackLength":5793,"cars":[
 {"i":0,"id":"bmw_m3_e30","name":"Ada One","rank":2,"laps":4,"spline":0.5,"speedKmh":180,"world":[100,2,300],"vel":[0,0,50],
  "best":112345,"last":113000,"active":true,"connected":true,"pit":false},
 {"i":1,"id":"bmw_m3_e30","name":"Bram Two","rank":1,"laps":4,"spline":0.5005,"speedKmh":187.2,"world":[103,2,301],"vel":[0,0,52],
  "best":0,"active":true,"connected":true,"pit":false},
 {"i":2,"id":"alfa_gta","name":"Cas Three","rank":3,"laps":3,"spline":0.1,"speedKmh":0,"world":[500,2,900],
  "active":true,"connected":true,"pit":true}]}}
""";
// The game's own frame: the player a little further on than in the app's picture (the two are not read at one moment)
TelemetryData Driving(string track = "monza") => new()
{
    GameState = GameState.IngamePlaying, SessionState = SessionState.Race, RaceState = RaceState.Racing, TrackName = track,
    TrackVariation = "", TrackLength = 5793, PlayerName = "from shared memory", Speed = 50, Position = 2,
    WorldPosition = new[] { 101f, 2f, 310f }, WorldVelocity = new[] { 0f, 0f, 50f }, WorldMirrored = true,
};
bool Near(float a, float b) => Math.Abs(a - b) < 0.01f;
Check(AcProximityServer.TryParse(liveSample, out var liveProximity, out _, out var noReplay, out var liveField)
    && liveProximity.HasWall && noReplay == null && liveField is { Named: true, Cars.Count: 3 }, "CSP LF1 rides along with the proximity message");
Check(AcProximityServer.TryParse(sample, out _, out _, out _, out var noLive) && noLive == null
    && AcProximityServer.TryParse(liveSample, out _, out _, out var stillNoReplay) && stillNoReplay == null,
    "a replay message holds no live field and a live message no replay field");
var driving = Driving();
Check(AcLiveFieldMessage.TryApply(liveField!, driving, 0.1f) && driving.Participants.Length == 3 && driving.NumParticipants == 3,
    "the live field joins a frame of driving on the same track");
Check(driving.Participants[0] is { Name: "Ada One", VehicleId: "AC:0:bmw_m3_e30", RacePosition: 2, WorldPosition: [101, 2, 310] }
    && driving.PlayerName == "Ada One" && Near(driving.Participants[0].FastestLapTime, 112.345f),
    "the player's own car keeps the game's position and gets the name the field knows it by");
Check(driving.Participants[1] is { Name: "Bram Two", RacePosition: 1, FastestLapTime: 0 } other
    && Near(other.WorldPosition[0], 104f) && Near(other.WorldPosition[2], 311.2f) && Near(other.Speed, 52f),
    $"another car lies where it was beside the player, moved on by its own speed: {string.Join(" ", driving.Participants[1].WorldPosition)}");
Check(driving.Participants[2].PitMode == PitMode.InPit && driving.Participants.All(p => p.RaceState == RaceState.Racing)
    && driving is { Speed: 50, Position: 2, SessionState: SessionState.Race, GameState: GameState.IngamePlaying },
    "the pits are known; the player's own car, session and race state are left as the game gave them");
var late = Driving();
Check(AcLiveFieldMessage.TryApply(liveField!, late, 30f) && Near(late.Participants[1].WorldPosition[2], 311f + 2f * AcLiveFieldMessage.MaxAheadSeconds),
    "an old picture is not moved on for longer than a quarter of a second");
var inReplay = Driving(); inReplay.GameState = GameState.IngameReplay;
var pausedDriving = Driving(); pausedDriving.GameState = GameState.IngamePaused;
var elsewhere = Driving(); elsewhere.WorldPosition = new[] { 101f, 2f, 600f };
Check(!AcLiveFieldMessage.TryApply(liveField!, inReplay, 0) && !AcLiveFieldMessage.TryApply(liveField!, pausedDriving, 0)
    && !AcLiveFieldMessage.TryApply(liveField!, Driving("spa"), 0) && !AcLiveFieldMessage.TryApply(liveField!, elsewhere, 0)
    && inReplay.Participants.Length == 0 && elsewhere.Participants.Length == 0,
    "no live field in a replay, in a pause, on another track, or when the player is somewhere else than in the picture");
AcProximityServer.TryParse(liveSample.Replace("Bram Two", "Ada One"), out _, out _, out _, out var twins);
var nameless = Driving();
Check(twins is { Named: false } && AcLiveFieldMessage.TryApply(twins, nameless, 0) && nameless.Participants.Length == 0
    && nameless.OtherCars is [{ Id: "AC:1", X: 104, Z: 311 }, { Id: "AC:2" }] && nameless.PlayerName == "from shared memory",
    "two cars with one name: the cars by where they are only, no participants");
foreach (string bad in new[]
{
    liveSample.Replace("\"replay\":false", "\"replay\":true"),
    liveSample.Replace("{\"i\":0,", "{\"i\":7,"),
    liveSample.Replace("\"layout\":\"\"", "\"layout\":null"),
    liveSample.Replace("[103,2,301]", "[103,2]").Replace("[500,2,900]", "\"far\""),
})
    Check(AcProximityServer.TryParse(bad, out var kept, out _, out _, out var none) && kept.HasWall && none == null,
        "a live field that does not read is left out, the rest of the message stays");

// The spotter on it: a car that stays 3 m beside the player for two seconds is a car alongside, and shows in the glow
{
    var spotter = new PitCrewSharp.Core.Coaching.RaceSpotter();
    var heard = new List<string>();
    bool glow = false;
    AcLiveFieldSnapshot? picture = null;
    double pictureAt = 0;
    for (int frame = 0; frame <= 120; frame++)
    {
        double now = frame / 60.0;
        float z = 300f + 50f * (float)now;
        if (frame % 4 == 0)   // the app's picture, 15 times a second
        {
            string json = liveSample.Replace("[100,2,300]", FormattableString.Invariant($"[100,2,{z}]"))
                .Replace("[103,2,301]", FormattableString.Invariant($"[103,2,{z + 0.5f}]")).Replace("[0,0,52]", "[0,0,50]").Replace("187.2", "180");
            AcProximityServer.TryParse(json, out _, out _, out _, out picture);
            pictureAt = now;
        }
        var t = Driving();
        t.WorldPosition = new[] { 100f, 2f, z };
        t.LapDistance = 2896f + 50f * (float)now;
        if (!AcLiveFieldMessage.TryApply(picture!, t, (float)(now - pictureAt))) throw new InvalidOperationException("live field refused at frame " + frame);
        foreach (var call in spotter.Update(t, now)) heard.Add(call.Trigger);
        glow |= spotter.Mirror.Count > 0;
    }
    Check(heard.Any(trigger => trigger.Contains("left") || trigger.Contains("right")) && spotter.Alongside && glow,
        $"the spotter calls the car alongside from the live field and the glow shows it: {string.Join(", ", heard)}");
}

// Real WebSocket path proves delivery, age limits and connection cleanup, rather than setting private cache fields.
using (var server = new AcProximityServer())
using (var client = new ClientWebSocket())
{
    Check(server.Start(), "CSP replay WebSocket receiver starts on loopback");
    await client.ConnectAsync(new Uri($"ws://127.0.0.1:{AcProximityServer.Port}/pitcrew"), CancellationToken.None);
    await client.ReceiveAsync(new ArraySegment<byte>(new byte[256]), CancellationToken.None);
    await client.SendAsync(Encoding.UTF8.GetBytes(sample), WebSocketMessageType.Text, true, CancellationToken.None);
    for (int i = 0; i < 20 && server.MessagesReceived == 0; i++) await Task.Delay(10);
    Check(server.TryEnrichReplay(Native()), "fresh named CSP replay field flows through the real receiver");
    Check(!server.TryEnrichReplay(Native("spa")), "real CSP receiver still enforces native identity matching");
    await Task.Delay(600);
    Check(!server.TryEnrichReplay(Native()), "stale CSP field cannot keep race participants current");
    await client.SendAsync(Encoding.UTF8.GetBytes(pausedJson), WebSocketMessageType.Text, true, CancellationToken.None);
    long before = server.MessagesReceived;
    for (int i = 0; i < 20 && server.MessagesReceived == before; i++) await Task.Delay(10);
    var pausedNative = Native();
    Check(server.TryEnrichReplay(pausedNative) && pausedNative.GameState == GameState.IngamePaused,
        "paused picture heartbeats remain explicit pause observations");
    await client.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
    await Task.Delay(30);
    Check(!server.TryEnrichReplay(Native()), "closing a CSP connection discards its replay snapshot");
}
using (var server = new AcProximityServer())
using (var client = new ClientWebSocket())
{
    Check(server.Start(), "the receiver starts again for the live field");
    await client.ConnectAsync(new Uri($"ws://127.0.0.1:{AcProximityServer.Port}/pitcrew"), CancellationToken.None);
    await client.ReceiveAsync(new ArraySegment<byte>(new byte[256]), CancellationToken.None);
    await client.SendAsync(Encoding.UTF8.GetBytes(liveSample), WebSocketMessageType.Text, true, CancellationToken.None);
    for (int i = 0; i < 20 && server.MessagesReceived == 0; i++) await Task.Delay(10);
    var first = Driving();
    Check(server.TryEnrichLive(first) && first.Participants.Length == 3 && server.LiveFieldCars == 3 && !server.TryEnrichReplay(Native()),
        "a live field flows through the real receiver, and is no replay field");
    // The message in between has no field: the last one stays for the frames until the next
    await client.SendAsync(Encoding.UTF8.GetBytes(liveSample.Replace("\"lf\":{", "\"lf\":null,\"was\":{")), WebSocketMessageType.Text, true, CancellationToken.None);
    for (int i = 0; i < 20 && server.MessagesReceived < 2; i++) await Task.Delay(10);
    Check(server.MessagesReceived == 2 && server.TryEnrichLive(Driving()), "the message without a field in between keeps the last field");
    Check(!server.TryEnrichLive(Driving("spa")), "the live field of another track is refused by the real receiver too");
    await Task.Delay(600);
    Check(!server.TryEnrichLive(Driving()) && server.LiveFieldCars == 0, "a live field older than half a second is gone");
    await client.SendAsync(Encoding.UTF8.GetBytes(liveSample), WebSocketMessageType.Text, true, CancellationToken.None);
    for (int i = 0; i < 20 && server.MessagesReceived < 3; i++) await Task.Delay(10);
    await client.SendAsync(Encoding.UTF8.GetBytes(sample), WebSocketMessageType.Text, true, CancellationToken.None);
    for (int i = 0; i < 20 && server.MessagesReceived < 4; i++) await Task.Delay(10);
    Check(!server.TryEnrichLive(Driving()), "a replay that starts ends the live field at once");
    await client.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
}

Console.WriteLine($"{passed} CSP replay-field checks passed.");
return 0;
