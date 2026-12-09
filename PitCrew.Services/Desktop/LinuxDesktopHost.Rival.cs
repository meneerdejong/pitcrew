using System.Globalization;
using System.Text.Json;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.Timing;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

public sealed record DeltaRival(string Name, int UserId, int SessionId, string Track, string Car, float BestLap);
public enum DeltaRivalLoad { Loaded, Estimated, OtherTrack, Stale }

public sealed partial class LinuxDesktopHost
{
    private DeltaRival? _rival;
    private LapTrace? _rivalTrace;
    private float _othersBestLap;
    private string _deltaTrack = "";
    private float _deltaTrackLength;
    private long _rivalLoad;
    public DeltaRival? Rival { get { lock (_state) return _rival; } }
    public int RivalTracePoints { get { lock (_state) return _rivalTrace?.Count ?? 0; } }

    private void RestoreRival()
    {
        _rival = null; _rivalTrace = null; _othersBestLap = 0; _deltaTrack = ""; _deltaTrackLength = 0; _rivalLoad++;
        var name = Store.GetCoachSetting("ui_delta_player_name");
        if (!string.IsNullOrEmpty(name) && int.TryParse(Store.GetCoachSetting("ui_delta_player_user_id"), out var user)
            && int.TryParse(Store.GetCoachSetting("ui_delta_player_session_id"), out var session)
            && float.TryParse(Store.GetCoachSetting("ui_delta_player_best_lap"), NumberStyles.Float, CultureInfo.InvariantCulture, out var lap))
            _rival = new(name, user, session, Store.GetCoachSetting("ui_delta_player_track") ?? "", Store.GetCoachSetting("ui_delta_player_car") ?? "", lap);
    }

    /// <summary>The chosen rival's session was on the track of this session (or there is no session yet to tell).</summary>
    private bool RivalDrivenHere() => _rival == null || string.IsNullOrEmpty(_rival.Track) || string.IsNullOrEmpty(_deltaTrack)
        || string.Equals(_rival.Track, _deltaTrack, StringComparison.OrdinalIgnoreCase);

    /// <summary>The chosen driver's lap where it was driven here, and without one the fastest lap of the others here, as a lap time.</summary>
    private void ApplyRival()
    {
        var chosen = _rival is { SessionId: > 0, BestLap: > 0 };
        var here = chosen && RivalDrivenHere();
        _delta.OtherPlayer = here ? _rivalTrace : null;
        _delta.OtherPlayerLapTime = here ? _rival!.BestLap : chosen ? 0f : _othersBestLap;
    }

    public bool SetRival(CancellationToken profile, DeltaRival rival)
    {
        lock (_state)
        {
            if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || rival.BestLap <= 0) return false;
            _rival = rival; _rivalTrace = null; _rivalLoad++;
            Store.SaveCoachSetting("ui_delta_player_name", rival.Name);
            Store.SaveCoachSetting("ui_delta_player_user_id", rival.UserId.ToString(CultureInfo.InvariantCulture));
            Store.SaveCoachSetting("ui_delta_player_best_lap", rival.BestLap.ToString("F4", CultureInfo.InvariantCulture));
            Store.SaveCoachSetting("ui_delta_player_track", rival.Track);
            Store.SaveCoachSetting("ui_delta_player_car", rival.Car);
            Store.SaveCoachSetting("ui_delta_player_session_id", rival.SessionId.ToString(CultureInfo.InvariantCulture));
            ApplyRival();
        }
        Notify();
        return true;
    }

    /// <summary>
    /// The rival's fastest valid lap of the chosen session from the server, made into a trace the way the delta makes your own laps.
    /// Without a usable one the delta spreads the lap time over your own lap.
    /// </summary>
    public async Task<DeltaRivalLoad> LoadRivalTraceAsync(CancellationToken profile)
    {
        PitCrewApiClient api; DeltaRival rival; long request; float fallbackLength;
        lock (_state)
        {
            if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || _rival == null) return DeltaRivalLoad.Stale;
            if (!RivalDrivenHere()) return DeltaRivalLoad.OtherTrack;
            api = _api; rival = _rival; request = _rivalLoad; fallbackLength = _deltaTrackLength;
        }
        var reply = await api.GetCommunityLapTraceAsync(rival.UserId, rival.SessionId);
        var (trace, lapTime) = ReadTrace(reply, fallbackLength);
        lock (_state)
        {
            if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || request != _rivalLoad) return DeltaRivalLoad.Stale;
            if (trace == null) return DeltaRivalLoad.Estimated;
            _rivalTrace = trace;
            _rival = rival with { BestLap = lapTime };
            Store.SaveCoachSetting("ui_delta_player_best_lap", lapTime.ToString("F4", CultureInfo.InvariantCulture));
            ApplyRival();
        }
        Notify();
        return DeltaRivalLoad.Loaded;
    }

    private static (LapTrace? Trace, float LapTime) ReadTrace(JsonElement? reply, float fallbackLength)
    {
        if (reply is not { ValueKind: JsonValueKind.Object } json || !json.TryGetProperty("trace", out var points) || points.ValueKind != JsonValueKind.Array) return (null, 0);
        static float Number(JsonElement parent, string name) => parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetSingle() : 0;
        var lapTime = Number(json, "lap_time");
        var length = Number(json, "track_length");
        if (length <= 0) length = fallbackLength;
        var frames = new List<(float Distance, float Time)>();
        foreach (var point in points.EnumerateArray())
            if (point.ValueKind == JsonValueKind.Array && point.GetArrayLength() >= 2 && point[0].ValueKind == JsonValueKind.Number && point[1].ValueKind == JsonValueKind.Number)
                frames.Add((point[0].GetSingle(), point[1].GetSingle()));
        // Assetto Corsa sessions recorded before 28 September 2026 hold the place on the track's spline (0..1), not metres.
        if (length > 100 && frames.Count > 0 && frames.Max(f => f.Distance) <= 1.01f) frames = frames.Select(f => (f.Distance * length, f.Time)).ToList();
        var trace = LapTrace.FromFrames(frames, length, lapTime);
        return trace == null || trace.Irregular || (length > 0 && trace.EndDistance - trace.StartDistance < length * 0.9f) ? (null, 0) : (trace, lapTime);
    }

    private readonly ReferenceLapStore _referenceLaps = new();

    /// <summary>
    /// The lap Jack compares your corners with: in the dry the archive's reference lap for this combination, which needs no login,
    /// otherwise the fastest lap on record here. A record in other conditions is no yardstick, so "none" clears the old one.
    /// </summary>
    private void QueueCornerRival(TelemetryData frame, int sessionId, bool wet)
    {
        var profile = ProfileToken; var api = _api; var engine = Engine; var loggedIn = _api.IsLoggedIn && !OfflineMode;
        var game = GameName; var track = frame.TrackName ?? ""; var variation = frame.TrackVariation ?? ""; var car = frame.CarName ?? ""; var length = frame.TrackLength;
        bool Current() => !_disposed && !profile.IsCancellationRequested && profile == ProfileToken && ReferenceEquals(engine, Engine) && CurrentSessionId == sessionId;
        QueueWork(async () =>
        {
            // What the night knows, from the server into the player's own Reference folder (12 November 2026): the reference
            // lap and the car's ideal lap for this car and track, and what every car holds. A miss changes nothing.
            if (loggedIn)
            {
                try
                {
                    if (!wet) await _referenceLaps.SyncAsync(api, game, track, variation, car);
                    await _referenceLaps.SyncCarLimitsAsync(api);
                    await _referenceLaps.SyncTrackLimitsAsync(api);
                }
                catch (Exception error) when (error is IOException or HttpRequestException or TaskCanceledException) { Log(error.Message); }
            }
            // Where this game takes the lap on this track and layout (the night's track limits, TrackVerdicts): about the
            // game and the track, whatever the car and the weather. Nothing in the folder: Jack says nothing about it.
            var verdicts = await Task.Run(() => _referenceLaps.LoadTrackVerdicts(game, track, variation));
            lock (_state) if (Current()) engine.SetCornerTrackVerdicts(verdicts);
            if (!wet && _referenceLaps.Available)
            {
                var loaded = await Task.Run(() => _referenceLaps.Find(game, track, variation, car) is { } info ? _referenceLaps.Load(info) : null);
                if (loaded != null)
                    using (loaded)
                        if (RivalLap.Samples(loaded.Points, loaded.Info.LapTime, length) is { } reference)
                        {
                            // And what the car itself can do on that line (the night's ideal lap), when there is one
                            var carLap = await Task.Run(() => _referenceLaps.LoadIdeal(loaded.Info));
                            // And the lap made of every driver's fastest corners (the night's combined lap)
                            var fieldLap = await Task.Run(() => _referenceLaps.LoadCombined(loaded.Info));
                            lock (_state)
                                if (Current())
                                {
                                    engine.SetCornerRival("reference", loaded.Info.LapTime, reference, own: false, group: true);
                                    engine.SetCornerCarLap(carLap);
                                    engine.SetCornerFieldLap(fieldLap);
                                }
                            return;
                        }
            }
            if (!loggedIn) return;
            if (await api.GetGlobalFastestLapAsync(track, car, game, variation, wet: wet) is not { ValueKind: JsonValueKind.Object } json) return;
            if (json.TryGetProperty("no_data", out var none) && none.ValueKind == JsonValueKind.True)
            {
                lock (_state) if (Current()) engine.SetCornerRival("", 0, Array.Empty<CoachSample>());
                return;
            }
            if (!json.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array) return;
            var lapTime = json.TryGetProperty("lap_time", out var time) && time.ValueKind == JsonValueKind.Number ? time.GetSingle() : 0;
            var name = json.TryGetProperty("username", out var user) && user.ValueKind == JsonValueKind.String ? user.GetString() ?? "" : "";
            // The player's own lap from an earlier session: Jack says "your own", not the player's name.
            var own = json.TryGetProperty("user_id", out var id) && id.ValueKind == JsonValueKind.Number && api.UserId is int me && id.GetInt32() == me;
            var lap = RivalLap.Samples(points, lapTime, length);
            if (lap == null || lapTime <= 0 || name.Length == 0) return;
            lock (_state) if (Current()) engine.SetCornerRival(name, lapTime, lap, own);
        });
    }

    private void StartRivalForSession(TelemetryData frame, long generation)
    {
        _deltaTrack = frame.TrackName ?? ""; _deltaTrackLength = frame.TrackLength;
        _othersBestLap = 0;
        ApplyRival();
        if (_rival is { SessionId: > 0 } && !RivalDrivenHere()) AddMessage("PitCrew", L.Get("ui.delta.other_track", _rival.Track));
        if (OfflineMode || !_api.IsLoggedIn) return;
        var profile = ProfileToken; var api = _api; var track = frame.TrackName ?? ""; var car = frame.CarName ?? "";
        var needTrace = _rival is { SessionId: > 0 } && _rivalTrace == null;
        QueueWork(async () =>
        {
            if (needTrace) await LoadRivalTraceAsync(profile);
            var others = await api.GetOtherPlayersBestLapAsync(track, car);
            lock (_state)
            {
                if (_disposed || profile.IsCancellationRequested || profile != ProfileToken || generation != _deltaGeneration) return;
                _othersBestLap = others ?? 0;
                ApplyRival();
            }
            Notify();
        });
    }
}
