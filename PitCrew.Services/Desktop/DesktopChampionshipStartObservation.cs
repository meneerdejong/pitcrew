using System.Globalization;
using System.Text.Json;
using PitCrewSharp.Core.Championship;
using PitCrewSharp.Core.Models;
using PitCrewSharp.Core.SharedMemory;

namespace PitCrewSharp.Services.Desktop;

/// <summary>Preserves exactly what AMS2 reported; this is not proof of a real-world start.</summary>
internal static class DesktopChampionshipStartObservation
{
    internal static ChampionshipSeasonSnapshot CopySeason(SeasonState season)
    {
        var snapshot = new ChampionshipSeasonSnapshot
        {
            SeasonId = season.SeasonId, ServerSeasonId = season.ServerSeasonId,
            VehicleClassName = season.VehicleClassName, CurrentRound = season.CurrentRound,
            DifficultyLevel = season.DifficultyLevel, FixedLevel = season.FixedLevel,
            Drivers = season.Drivers, Calendar = season.Calendar, Feed = season.Feed, Player = season.Player
        };
        return JsonSerializer.Deserialize<ChampionshipSeasonSnapshot>(JsonSerializer.Serialize(snapshot))!;
    }

    private static List<ChampionshipStartParticipant> Participants(SeasonState season, TelemetryData frame)
    {
        var byName = season.Drivers.GroupBy(d => ChampionshipEngine.NameKey(d.Name))
            .ToDictionary(g => g.Key, g => g.ToArray());
        return (frame.Participants ?? []).Select(p =>
        {
            var player = !string.IsNullOrEmpty(frame.PlayerName) && p.Name == frame.PlayerName;
            var found = byName.GetValueOrDefault(ChampionshipEngine.NameKey(p.Name ?? "")) ?? [];
            return new ChampionshipStartParticipant
            {
                Name = p.Name ?? "", Position = p.RacePosition, IsActive = p.IsActive, RaceState = p.RaceState.ToString(),
                DriverRef = player && found.Length == 0 ? "player" : !player && found.Length == 1
                    ? found[0].Id.ToString(CultureInfo.InvariantCulture) : null
            };
        }).ToList();
    }

    private static bool Complete(int reported, List<ChampionshipStartParticipant> rows) =>
        reported > 0 && reported == rows.Count && rows.All(p => p.IsActive && !string.IsNullOrWhiteSpace(p.Name)
            && p.Position > 0) && rows.Select(p => p.Position).Distinct().Count() == rows.Count
            && rows.Select(p => p.Position).Order().SequenceEqual(Enumerable.Range(1, rows.Count));

    internal static ChampionshipStartObservation Before(SeasonState season, TelemetryData frame, int sessionId,
        string game, int round)
    {
        var participants = Participants(season, frame);
        return new ChampionshipStartObservation
        {
            SeasonId = season.SeasonId, RoundNumber = round, LocalSessionId = sessionId, Game = game,
            Track = frame.TrackName ?? "", Variation = frame.TrackVariation ?? "", CarClass = frame.CarClass ?? "",
            PlayerName = frame.PlayerName ?? "", ObservedUtc = DateTime.UtcNow, BeforeReportedCount = frame.NumParticipants,
            Before = participants, BeforeFrameComplete = Complete(frame.NumParticipants, participants),
            SeasonAtObservation = CopySeason(season)
        };
    }

    internal static bool SameContext(ChampionshipStartObservation before, SeasonState season, TelemetryData frame,
        int sessionId, string game, int round) => before.SeasonId == season.SeasonId && before.RoundNumber == round
        && before.LocalSessionId == sessionId && before.Game == game && before.PlayerName == frame.PlayerName
        && before.Track == (frame.TrackName ?? "") && before.Variation == (frame.TrackVariation ?? "")
        && before.CarClass == (frame.CarClass ?? "");

    internal static bool SameBeforeFrame(ChampionshipStartObservation before, TelemetryData frame)
    {
        var participants = frame.Participants ?? [];
        return before.BeforeReportedCount == frame.NumParticipants && before.Before.Count == participants.Length
            && before.Before.Zip(participants).All(pair => pair.First.Name == pair.Second.Name
                && pair.First.Position == pair.Second.RacePosition && pair.First.IsActive == pair.Second.IsActive
                && pair.First.RaceState == pair.Second.RaceState.ToString());
    }

    internal static ChampionshipStartObservation Racing(ChampionshipStartObservation before, SeasonState season,
        TelemetryData frame)
    {
        before.RacingReportedCount = frame.NumParticipants;
        before.Racing = Participants(season, frame);
        before.RacingFrameComplete = Complete(frame.NumParticipants, before.Racing);
        var first = before.Before.Select(p => p.DriverRef).ToList();
        var second = before.Racing.Select(p => p.DriverRef).ToList();
        before.SameMappedField = before.BeforeFrameComplete && before.RacingFrameComplete
            && first.All(r => r != null) && second.All(r => r != null)
            && first.Distinct().Count() == first.Count && second.Distinct().Count() == second.Count
            && first.Order().SequenceEqual(second.Order());
        var expected = season.Drivers.Select(d => d.Id.ToString(CultureInfo.InvariantCulture)).Append("player").Order();
        before.MatchesChampionshipField = before.SameMappedField && second.Order().SequenceEqual(expected);
        return before;
    }
}
