using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PitCrewSharp.Core.Models;

namespace PitCrewSharp.Core.SharedMemory;

/// <summary>
/// Read-only subset of Kunos' Broadcasting SDK protocol 4. Only registration, entry-list and track-data requests are sent;
/// camera, replay and game-control commands are deliberately absent. Uses an already enabled local configuration.
///
/// Live too since 26 October 2026: the names, places and laps of the whole field, the track length and the session phase
/// (formation lap, green flag) for Fred's commentary and the race state. Before, the field came only in a replay, and the
/// configuration was never read at all: ACC writes broadcasting.json as UTF-16 without a byte-order mark, which parsed as
/// UTF-8 into a JSON error on every attempt.
/// </summary>
public sealed class AccBroadcastClient : IDisposable
{
    private sealed record Entry(int Number, string[] Drivers, int Model);
    private sealed record Car(DateTime At, int Driver, int Rank, int Laps, float Spline, float Speed, float X, float Y,
        int Location, float Best, float Last);
    private readonly string _config;
    private readonly Dictionary<int, Entry> _entries = new();
    private readonly Dictionary<int, Car> _cars = new();
    private HashSet<int> _entryIds = new();
    private UdpClient? _socket;
    private DateTime _lastAttempt, _lastUpdate, _lastEntryRequest;
    private int _connection = -1, _event, _session, _focus = -1;
    private bool _registered, _replay;
    private double? _replaySeconds;
    private SessionState _kind;
    private int _phase;
    private string _track = "";
    private float _length;
    private bool _needEntries;

    public AccBroadcastClient(string? configPath = null) => _config = configPath
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Assetto Corsa Competizione", "Config", "broadcasting.json");

    public void Poll(DateTime now)
    {
        if (_socket == null && (now - _lastAttempt).TotalSeconds >= 5)
        {
            _lastAttempt = now;
            try
            {
                if (!File.Exists(_config) || new FileInfo(_config).Length > 65536) return;
                using var doc = JsonDocument.Parse(ReadConfig(_config));
                var root = doc.RootElement;
                if (!root.TryGetProperty("updListenerPort", out var p) || !p.TryGetInt32(out int port) || port is <= 0 or > 65535) return;
                string password = root.TryGetProperty("connectionPassword", out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? "" : "";
                if (Encoding.UTF8.GetByteCount(password) > 4096) return;
                _socket = new UdpClient(AddressFamily.InterNetwork);
                _socket.Connect(IPAddress.Loopback, port);
                Send(Register(password));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or SocketException or InvalidOperationException)
            { Reset(); return; }
        }
        if (_socket == null) return;
        try
        {
            for (int i = 0; i < 128 && _socket.Available > 0; i++)
            {
                IPEndPoint? source = null;
                ProcessPacket(_socket.Receive(ref source), now);
            }
            if (_registered && _needEntries && (now - _lastEntryRequest).TotalSeconds >= 1)
            { _needEntries = false; _lastEntryRequest = now; Request(10); }
            // A stale subscription must reconnect, not leave old race state in the next replay.
            if ((now - (_lastUpdate != default ? _lastUpdate : _lastAttempt)).TotalSeconds > 10) Reset();
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException) { Reset(); }
    }

    /// <summary>The configuration as text: ACC writes it as UTF-16 little-endian without a byte-order mark.</summary>
    internal static string ReadConfig(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 2 && (bytes[0] == 0xFF && bytes[1] == 0xFE || bytes[0] == 0xFE && bytes[1] == 0xFF
                                  || bytes[0] == 0xEF && bytes[1] == 0xBB))
            return new StreamReader(new MemoryStream(bytes), true).ReadToEnd();
        if (bytes.Length >= 2 && bytes[0] != 0 && bytes[1] == 0) return Encoding.Unicode.GetString(bytes);
        return Encoding.UTF8.GetString(bytes);
    }

    private static byte[] Register(string password)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        writer.Write((byte)1); writer.Write((byte)4);
        WriteText(writer, "PitCrew replay commentary"); WriteText(writer, password); writer.Write(250);
        WriteText(writer, ""); // no command password; no game-control command exists in this client
        return stream.ToArray();
    }
    private static void WriteText(BinaryWriter writer, string value)
    { var bytes = Encoding.UTF8.GetBytes(value); writer.Write((ushort)bytes.Length); writer.Write(bytes); }
    private void Send(byte[] bytes) => _socket?.Send(bytes, bytes.Length);
    private void Request(byte command)
    {
        if (!_registered) return;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        writer.Write(command); writer.Write(_connection); Send(stream.ToArray());
    }

    /// <summary>Protocol decoder exposed for byte-fixture regression tests. Invalid/truncated datagrams are ignored.</summary>
    public bool ProcessPacket(byte[] packet, DateTime now)
    {
        if (packet.Length is < 1 or > 65507) return false;
        try
        {
            using var stream = new MemoryStream(packet, false);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            switch (reader.ReadByte())
            {
                case 1:
                {
                    int connection = reader.ReadInt32(); bool success = reader.ReadByte() != 0;
                    reader.ReadByte(); Text(reader); // read-only status and error are never logged (could contain server text)
                    if (!success || connection < 0) return false;
                    _connection = connection; _registered = true;
                    Request(10); Request(11);
                    return true;
                }
                case 4:
                {
                    int connection = reader.ReadInt32(); int count = reader.ReadUInt16();
                    if (!_registered || connection != _connection || count > 128) return false;
                    var ids = new HashSet<int>();
                    for (int i = 0; i < count; i++) ids.Add(reader.ReadUInt16());
                    _entryIds = ids; _entries.Clear(); _cars.Clear();
                    return true;
                }
                case 6:
                {
                    int id = reader.ReadUInt16(); int model = reader.ReadByte(); Text(reader);
                    int number = reader.ReadInt32(); reader.ReadByte(); reader.ReadByte(); reader.ReadUInt16();
                    int count = reader.ReadByte();
                    if (!_registered || !_entryIds.Contains(id) || count > 16) return false;
                    var names = new string[count];
                    for (int i = 0; i < count; i++)
                    {
                        string first = Text(reader), last = Text(reader); Text(reader); reader.ReadByte(); reader.ReadUInt16();
                        names[i] = (first + " " + last).Trim();
                    }
                    _entries[id] = new(number, names, model);
                    return true;
                }
                case 2:
                {
                    int ev = reader.ReadUInt16(), session = reader.ReadUInt16(); int type = reader.ReadByte(), phase = reader.ReadByte();
                    Finite(reader.ReadSingle()); Finite(reader.ReadSingle());
                    int focus = reader.ReadInt32(); Text(reader); Text(reader); Text(reader);
                    bool replay = reader.ReadByte() != 0;
                    double? position = replay ? Finite(reader.ReadSingle()) / 1000d : null;
                    if (replay) Finite(reader.ReadSingle());
                    Finite(reader.ReadSingle()); // time of day is not replay position
                    reader.ReadByte(); reader.ReadByte(); reader.ReadByte(); reader.ReadByte(); reader.ReadByte();
                    if (!_registered || position is < 0) return false;
                    bool discontinuity = ev != _event || session != _session || replay != _replay
                        || (position is double next && _replaySeconds is double previous
                            && (next < previous - 0.01 || next - previous > 2));
                    if (discontinuity) _cars.Clear();
                    _event = ev; _session = session; _focus = focus; _replay = replay; _replaySeconds = position;
                    _kind = type switch { 4 or 9 => SessionState.Qualify, 10 => SessionState.Race, 14 => SessionState.Invalid,
                        11 or 12 or 13 => SessionState.TimeAttack, _ => SessionState.Practice };
                    _phase = phase; _lastUpdate = now;
                    return true;
                }
                case 3:
                {
                    int id = reader.ReadUInt16(), driver = reader.ReadUInt16(), driverCount = reader.ReadByte();
                    reader.ReadByte(); float x = Finite(reader.ReadSingle()), y = Finite(reader.ReadSingle()); Finite(reader.ReadSingle());
                    int location = reader.ReadByte(); float speed = reader.ReadUInt16() / 3.6f;
                    int rank = reader.ReadUInt16(); reader.ReadUInt16(); reader.ReadUInt16();
                    float spline = Finite(reader.ReadSingle()); int laps = reader.ReadUInt16(); reader.ReadInt32();
                    float best = Lap(reader), last = Lap(reader); Lap(reader);
                    if (!_registered || rank is < 1 or > 128 || speed > 200 || spline is < 0 or > 1) return false;
                    if (!_entries.TryGetValue(id, out var entry) || driverCount != entry.Drivers.Length || driver >= entry.Drivers.Length)
                    { _needEntries = true; return false; }
                    _cars[id] = new(now, driver, rank, laps, spline, speed, x, y, location, best, last);
                    return true;
                }
                case 5:
                {
                    int connection = reader.ReadInt32(); string track = Text(reader); reader.ReadInt32(); int length = reader.ReadInt32();
                    if (!_registered || connection != _connection || length is < 100 or > 100000 || track.Length == 0) return false;
                    if (_track != track) _cars.Clear();
                    _track = track; _length = length;
                    return true;
                }
                default: return false;
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or ArgumentException or OverflowException)
        { return false; }
    }

    /// <summary>Attach only fresh replay evidence. No field, clock or replay camera is inferred from player physics.</summary>
    public bool Apply(TelemetryData frame, DateTime now)
    {
        if (!_registered || _lastUpdate == default || (now - _lastUpdate).TotalSeconds > 2 || !_replay) return false;
        var cars = _cars.Where(x => (now - x.Value.At).TotalSeconds <= 2 && _entries.ContainsKey(x.Key)).ToList();
        frame.GameState = GameState.IngameReplay;
        // The SDK's session type Replay says nothing about the underlying event. Keep the native kind if one exists.
        if (_phase == 3) frame.SessionState = SessionState.FormationLap;
        else if (_kind != SessionState.Invalid) frame.SessionState = _kind;
        frame.RaceState = _phase is >= 5 and <= 7 ? RaceState.Racing : RaceState.NotStarted;
        if (_track.Length > 0) frame.TrackName = _track;
        if (_length > 0) frame.TrackLength = _length;
        frame.Participants = Field(cars, _length);
        frame.NumParticipants = frame.Participants.Count(p => p.IsActive);
        bool focused = _cars.TryGetValue(_focus, out var focusCar) && (now - focusCar.At).TotalSeconds <= 2;
        frame.Replay = new ReplayTelemetry
        {
            Active = true, PositionSeconds = _replaySeconds, TimelineId = $"ACC:{_event}:{_session}:{_track}",
            FocusId = _focus >= 0 ? "ACC:" + _focus : "",
            FocusWorldPosition = focused ? new[] { focusCar!.X, 0, focusCar.Y } : null,
            FocusDistanceMeters = focused && _length > 0 ? focusCar!.Laps * (double)_length + focusCar.Spline * _length : null,
            FieldAvailable = frame.NumParticipants >= 2 && _length > 0,
            VehicleTelemetryAvailable = false, InputsAvailable = false, WheelTelemetryAvailable = false,
        };
        frame.ViewingOtherCar = true;
        return true;
    }

    /// <summary>The track length Broadcasting gave, 0 before it did.</summary>
    public float TrackLength => _registered ? _length : 0;

    /// <summary>
    /// While driving: the field around the player and the session phase, from fresh updates only. The player's own car stays
    /// as shared memory has it (physics, laps, place); the frame's length is only filled where the track was not known.
    /// </summary>
    public bool ApplyLive(TelemetryData frame, DateTime now)
    {
        if (!_registered || _replay || _lastUpdate == default || (now - _lastUpdate).TotalSeconds > 2) return false;
        float length = frame.TrackLength > 0 ? frame.TrackLength : _length;
        var cars = _cars.Where(x => (now - x.Value.At).TotalSeconds <= 2 && _entries.ContainsKey(x.Key)).ToList();
        if (cars.Count > 0)
        {
            frame.Participants = Field(cars, length);
            frame.NumParticipants = Math.Max(frame.NumParticipants, frame.Participants.Count(p => p.IsActive));
            var me = frame.Participants.FirstOrDefault(p => p.IsActive && p.Name == frame.PlayerName)
                     ?? frame.Participants.FirstOrDefault(p => p.IsActive && p.RacePosition == frame.Position);
            if (me != null && string.IsNullOrEmpty(frame.CarClass)) frame.CarClass = me.CarClass;
        }
        if (frame.TrackLength <= 0 && _length > 0) frame.TrackLength = _length;
        // The phase says what shared memory cannot: the formation lap, and whether the green flag has come.
        if (frame.SessionState == SessionState.Race && _kind == SessionState.Race && _phase == 3)
            frame.SessionState = SessionState.FormationLap;
        if (frame.GameState == GameState.IngamePlaying && _phase is >= 1 and <= 4) frame.RaceState = RaceState.NotStarted;
        return true;
    }

    private ParticipantData[] Field(List<KeyValuePair<int, Car>> cars, float length) => cars.Select(item =>
    {
        var car = item.Value; var entry = _entries[item.Key];
        string name = entry.Drivers[car.Driver];
        return new ParticipantData
        {
            VehicleId = "ACC:" + item.Key,
            Name = name, CarName = "", CarClass = ClassOf(entry.Model), IsActive = name.Length > 0,
            RacePosition = car.Rank, LapsCompleted = car.Laps, CurrentLap = car.Laps + 1,
            CurrentLapDistance = length > 0 ? car.Spline * length : -1,
            WorldPosition = new[] { car.X, 0, car.Y }, Speed = car.Speed, RaceState = RaceState.Racing,
            PitMode = car.Location is 2 or 3 or 4 ? PitMode.InPit : PitMode.None,
            FastestLapTime = car.Best, LastLapTime = car.Last,
        };
    }).ToArray();

    /// <summary>
    /// The class of an ACC car model id (Broadcasting's carModelType), for the class battles of a mixed grid: GT4 50-61, GT2
    /// 80-86, the one-make cups, GT3 for the rest.
    /// </summary>
    public static string ClassOf(int model) => model switch
    {
        >= 50 and <= 61 => "GT4",
        >= 80 and <= 86 => "GT2",
        9 or 28 => "CUP",
        18 => "ST",
        26 => "CHL",
        27 => "TCX",
        _ => "GT3",
    };

    private static string Text(BinaryReader reader)
    {
        int bytes = reader.ReadUInt16();
        if (bytes > 4096 || bytes > reader.BaseStream.Length - reader.BaseStream.Position) throw new IOException("Invalid broadcast text.");
        return Encoding.UTF8.GetString(reader.ReadBytes(bytes));
    }
    private static float Finite(float value) => float.IsFinite(value) ? value : throw new IOException("Invalid broadcast number.");
    private static float Lap(BinaryReader reader)
    {
        int time = reader.ReadInt32(); reader.ReadUInt16(); reader.ReadUInt16(); int splits = reader.ReadByte();
        if (splits > 8) throw new IOException("Invalid lap splits.");
        for (int i = 0; i < splits; i++) reader.ReadInt32();
        reader.ReadByte(); reader.ReadByte(); reader.ReadByte(); reader.ReadByte();
        return time is > 0 and < int.MaxValue ? time / 1000f : 0;
    }
    public void Reset()
    {
        _socket?.Dispose(); _socket = null; _registered = false; _connection = -1;
        _entries.Clear(); _entryIds.Clear(); _cars.Clear(); _lastUpdate = default;
        _track = ""; _length = 0; _focus = -1; _replaySeconds = null; _replay = false;
    }
    public void Dispose() => Reset();
}
