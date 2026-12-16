// The raw frames a ParticipantTracker was given, small enough to keep: what the tracker reads of a frame and nothing
// else (the track length, the session, the player's name and place, and per participant the name, vehicle, class,
// place, laps, pit mode, race state, best and last lap, lap distance and speed).
//
// The file is gzip over:
//   "PCFR1", dt (f64), the simulation's speed step up and down per frame (f32, f32; 0: none)
//   records until tag 0:
//     tag 1: StartSession    position (varint), track length (f32), race (u8)
//     tag 2: Update          position (varint), the cells that changed (count, then id + value), then one byte per
//                            participant (speed op | distance op << 2) and after those the values the ops ask for
//   position: the number of lines the tape had when the call was made (the call comes before that line is played).
//
// Cells: 0 track length (f32), 1 session state, 2 player name, 3 player position, 4 number of participants, and for
// participant i from 16 + 16 * i: active, name, vehicle id, class, race position, laps completed, pit mode, race state,
// fastest lap (f32), last lap (f32). Whole numbers are zigzag varints, text is a length and UTF-8.
//
// Speed op: 0 as the frame before, 1 the frame before plus the step up, 2 plus the step down, 3 a value (f32).
// Every frame each participant's driven distance (a double, 0 at first) goes on by speed * dt. Distance op: 0 the lap
// distance of the frame before, 1 the driven distance on the lap, 2 a value (f32), 3 a new driven distance (f64) and
// that on the lap. "On the lap": (float)(d % length, plus length when negative), as the simulation does.
using System.IO.Compression;
using System.Text;
using PitCrewSharp.Core.Models;

sealed class FrameWriter
{
    private readonly MemoryStream _bytes = new();
    private readonly BinaryWriter _out;
    private readonly double _dt;
    private readonly float _up, _down;

    private sealed class Car
    {
        public readonly string[] Cells = { "0", "", "", "", "0", "0", "0", "0", "00000000", "00000000" };
        public float Speed, Distance;
        public double Driven;
    }

    private readonly List<Car> _cars = new();
    private readonly string[] _head = { "00000000", "0", "", "0", "0" };
    private float _trackLength;
    public int Updates, Raw;

    public FrameWriter(double dt, float up, float down)
    {
        _dt = dt;
        _up = up;
        _down = down;
        _out = new BinaryWriter(_bytes, Encoding.UTF8);
        _out.Write(Encoding.ASCII.GetBytes("PCFR1"));
        _out.Write(dt);
        _out.Write(up);
        _out.Write(down);
    }

    private static string H(float f) => BitConverter.SingleToInt32Bits(f).ToString("x8");
    private static bool Same(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    private void Varint(ulong v)
    {
        while (v >= 0x80) { _out.Write((byte)(v | 0x80)); v >>= 7; }
        _out.Write((byte)v);
    }

    private void Whole(long v) => Varint((ulong)((v << 1) ^ (v >> 63)));

    private void Text(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        Varint((ulong)bytes.Length);
        _out.Write(bytes);
    }

    public void Start(int position, float trackLength, bool isRace)
    {
        _out.Write((byte)1);
        Varint((ulong)position);
        _out.Write(trackLength);
        _out.Write((byte)(isRace ? 1 : 0));
    }

    private float OnLap(double driven)
    {
        double d = driven % _trackLength;
        return (float)(d < 0 ? d + _trackLength : d);
    }

    public void Update(int position, TelemetryData t, double[]? driven)
    {
        Updates++;
        _out.Write((byte)2);
        Varint((ulong)position);

        var changes = new List<(int Cell, string Value)>();
        var head = new[] { H(t.TrackLength), ((int)t.SessionState).ToString(), t.PlayerName ?? "", t.Position.ToString(), t.Participants.Length.ToString() };
        for (int k = 0; k < head.Length; k++)
            if (head[k] != _head[k]) changes.Add((k, _head[k] = head[k]));
        _trackLength = t.TrackLength;
        while (_cars.Count > t.Participants.Length) _cars.RemoveAt(_cars.Count - 1);
        while (_cars.Count < t.Participants.Length) _cars.Add(new Car());
        for (int i = 0; i < t.Participants.Length; i++)
        {
            var p = t.Participants[i];
            var now = new[]
            {
                p.IsActive ? "1" : "0", p.Name ?? "", p.VehicleId ?? "", p.CarClass ?? "", p.RacePosition.ToString(), p.LapsCompleted.ToString(),
                ((int)p.PitMode).ToString(), ((int)p.RaceState).ToString(), H(p.FastestLapTime), H(p.LastLapTime),
            };
            for (int k = 0; k < now.Length; k++)
                if (now[k] != _cars[i].Cells[k]) changes.Add((16 + 16 * i + k, _cars[i].Cells[k] = now[k]));
        }
        Varint((ulong)changes.Count);
        foreach (var (cell, value) in changes)
        {
            Varint((ulong)cell);
            int k = cell < 16 ? cell : (cell - 16) % 16;
            bool text = cell == 2 || cell >= 16 && k is 1 or 2 or 3;
            bool real = cell == 0 || cell >= 16 && k is 8 or 9;
            if (text) Text(value);
            else if (real) _out.Write(Convert.ToInt32(value, 16));
            else Whole(long.Parse(value));
        }

        var ops = new byte[_cars.Count];
        var values = new MemoryStream();
        var w = new BinaryWriter(values);
        for (int i = 0; i < _cars.Count; i++)
        {
            var c = _cars[i];
            var p = t.Participants[i];
            int speedOp;
            if (Same(p.Speed, c.Speed)) speedOp = 0;
            else if (_up != 0 && Same(p.Speed, c.Speed + _up)) speedOp = 1;
            else if (_down != 0 && Same(p.Speed, c.Speed + _down)) speedOp = 2;
            else { speedOp = 3; w.Write(p.Speed); Raw++; }
            c.Speed = p.Speed;

            c.Driven += c.Speed * _dt;
            int distanceOp;
            if (Same(p.CurrentLapDistance, c.Distance)) distanceOp = 0;
            else if (Same(p.CurrentLapDistance, OnLap(c.Driven))) distanceOp = 1;
            else if (driven != null && Same(p.CurrentLapDistance, OnLap(driven[i])))
            {
                distanceOp = 3;
                c.Driven = driven[i];
                w.Write(c.Driven);
            }
            else { distanceOp = 2; w.Write(p.CurrentLapDistance); Raw++; }
            c.Distance = p.CurrentLapDistance;
            ops[i] = (byte)(speedOp | distanceOp << 2);
        }
        _out.Write(ops);
        _out.Write(values.ToArray());
    }

    public void Save(string path)
    {
        _out.Write((byte)0);
        _out.Flush();
        using var file = File.Create(path);
        using var zip = new GZipStream(file, CompressionLevel.SmallestSize);
        zip.Write(_bytes.GetBuffer(), 0, (int)_bytes.Length);
        Console.WriteLine($"  {Path.GetFileName(path)}: {Updates} frames, {Raw} values written out, {_bytes.Length / 1024} KB before gzip");
    }
}
