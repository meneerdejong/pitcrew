using System.Diagnostics;
using System.Text.Json;

namespace PitCrewSharp.Core.SharedMemory.RaceRoom;

/// <summary>
/// Car and class names for RaceRoom's numbers. The API gives a car only as model and class ids, and a session is only recorded
/// with a car name: on 26 October 2026 RaceRoom was recognised but no session ever started, so no coach said a word. The game
/// ships the names itself in GameData\General\r3e-data.json (360 cars, 104 classes), next to RRRE64.exe.
/// </summary>
public sealed class RaceRoomNames
{
    private readonly Dictionary<int, string> _cars;
    private readonly Dictionary<int, string> _classes;

    public RaceRoomNames(Dictionary<int, string> cars, Dictionary<int, string> classes)
    { _cars = cars; _classes = classes; }

    /// <summary>No names: cars and classes go by their number.</summary>
    public static readonly RaceRoomNames None = new(new(), new());

    public int CarCount => _cars.Count;
    public bool IsUniqueCarName(string name) =>
        _cars.Values.Count(car => string.Equals(car, name, StringComparison.OrdinalIgnoreCase)) == 1;

    /// <summary>The car's name, or "RaceRoom car 1234" when the file does not have it; "" for no car (-1 in the menus).</summary>
    public string Car(int modelId) => modelId < 0 ? "" : _cars.TryGetValue(modelId, out var name) ? name : $"RaceRoom car {modelId}";

    public string Class(int classId) => classId < 0 ? "" : _classes.TryGetValue(classId, out var name) ? name : $"R3E-{classId}";

    /// <summary>The names from the game's own data file, or <see cref="None"/> when it cannot be found or read.</summary>
    public static RaceRoomNames Load(Action<string>? log = null)
    {
        foreach (var path in Candidates())
        {
            try
            {
                if (!File.Exists(path)) continue;
                using var stream = File.OpenRead(path);
                using var doc = JsonDocument.Parse(stream);
                var names = new RaceRoomNames(Names(doc.RootElement, "cars"), Names(doc.RootElement, "classes"));
                log?.Invoke($"{names._cars.Count} cars, {names._classes.Count} classes from {path}");
                return names;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                log?.Invoke($"{path}: {ex.Message}");
            }
        }
        log?.Invoke("r3e-data.json not found, cars go by their number");
        return None;
    }

    /// <summary>"cars"/"classes": an object of id -> { "Name": ... }.</summary>
    internal static Dictionary<int, string> Names(JsonElement root, string section)
    {
        var result = new Dictionary<int, string>();
        if (!root.TryGetProperty(section, out var items) || items.ValueKind != JsonValueKind.Object) return result;
        foreach (var item in items.EnumerateObject())
            if (int.TryParse(item.Name, out int id) && item.Value.ValueKind == JsonValueKind.Object
                && item.Value.TryGetProperty("Name", out var name) && name.ValueKind == JsonValueKind.String
                && name.GetString() is { Length: > 0 } text)
                result[id] = text.Trim();
        return result;
    }

    private static IEnumerable<string> Candidates()
    {
        // Next to the running game first: a Steam library on another drive
        foreach (var process in RaceRoomSharedMemoryReader.ProcessNames)
        {
            string? exe = null;
            try
            {
                var running = Process.GetProcessesByName(process);
                try { exe = running.FirstOrDefault()?.MainModule?.FileName; }
                finally { foreach (var p in running) p.Dispose(); }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
            if (exe != null && Path.GetDirectoryName(exe) is { } dir)
            {
                yield return Path.Combine(dir, "GameData", "General", "r3e-data.json");
                yield return Path.Combine(dir, "..", "GameData", "General", "r3e-data.json");
            }
        }
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (programs.Length > 0)
            yield return Path.Combine(programs, "Steam", "steamapps", "common", "raceroom racing experience", "Game", "GameData", "General", "r3e-data.json");
    }
}
