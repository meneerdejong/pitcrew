using PitCrewSharp.Core.Championship;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

/// <summary>Puts the current championship round on an AMS2 dedicated server, as Windows' MainWindow.Championship does. Joining stays with the player.</summary>
public sealed class DesktopDedicatedServer(HttpClient? http = null)
{
    private const int PracticeMinutes = 15;
    private const int QualifyingMinutes = 10;

    private readonly Ams2DedicatedServer _server = new(http);

    public string Address => $"{_server.Host}:{_server.Port}";

    public void Configure(string? address, string? user, string? password)
    {
        var parts = (address ?? "").Trim().Split(':', 2);
        _server.Host = parts[0].Length > 0 ? parts[0] : "127.0.0.1";
        _server.Port = parts.Length > 1 && int.TryParse(parts[1], out var port) ? port : 9000;
        _server.User = user?.Trim();
        _server.Password = password;
    }

    public async Task<string> TestAsync(CancellationToken token = default) => (await _server.PingAsync(token)).Message;

    public async Task<string> PrepareAsync(SeasonState? season, IReadOnlyList<SeasonRound> calendar, string? classFile, int fallbackDrivers, int level, CancellationToken token = default)
    {
        if (string.IsNullOrEmpty(classFile)) return L.Get("ui.champ.pick_class_first");
        var rounds = season?.Calendar is { Count: > 0 } own ? own : calendar;
        var number = season?.CurrentRound ?? 1;
        var round = rounds.FirstOrDefault(r => r.RoundNumber == number) ?? rounds.FirstOrDefault();
        if (round == null) return L.Get("ui.champ.calendar_empty");
        if (string.IsNullOrWhiteSpace(round.TrackKey)) return L.Get("ui.champ.round_no_circuit", round.RoundNumber);
        var result = await _server.PrepareRoundAsync(round.TrackKey, classFile,
            aiDrivers: season?.Drivers.Count ?? fallbackDrivers,
            raceLaps: round.HasRace ? round.Laps : 10,
            practice: round.HasPractice ? PracticeMinutes : 0,
            qualifying: round.HasQualifying ? QualifyingMinutes : 0,
            difficulty: Ams2DedicatedServer.DifficultyFromLevel(level), token);
        var display = VehicleClasses.FindByFileName(classFile)?.DisplayName ?? classFile;
        return result.Ok ? L.Get("ui.champ.round_ready", round.RoundNumber, round.TrackDisplay, display) : result.Message;
    }
}
