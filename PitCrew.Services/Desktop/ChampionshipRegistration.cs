using System.Globalization;
using System.Text.Json;
using PitCrewSharp.Core.Championship;

namespace PitCrewSharp.Services.Desktop;

public enum ChampionshipRegistrationStatus { Registered, AlreadyRegistered, Offline, NoSeason, Stale, Failed, NotEligible }
public sealed record ChampionshipRegistrationResult(ChampionshipRegistrationStatus Status, int ServerSeasonId = 0);

/// <summary>Creates a protected server season, which starts at zero and never takes an overwrite.</summary>
internal static class ChampionshipRegistration
{
    /// <summary>A season already raced cannot become protected: the server could not vouch for its standings.</summary>
    internal static bool Fresh(SeasonState season) => season.CurrentRound == 1 && season.PendingRounds.All(r => r.SeasonId != season.SeasonId)
        && season.Calendar.All(r => !r.Completed) && season.Player is { Races: 0, ChampionshipPoints: 0 }
        && season.Drivers.All(d => d.ChampionshipPoints == 0);

    /// <summary>The body, or "" for a season that cannot be registered. Written once and stored: a retry sends exactly this.</summary>
    internal static string Build(SeasonState season, string language, string playerName)
    {
        var vehicle = VehicleClasses.FindByFileName(season.VehicleClassName);
        if (vehicle == null || string.IsNullOrWhiteSpace(season.SeasonId) || !Fresh(season)) return "";
        var drivers = season.Drivers.Select(d => (object)new
        {
            driver_ref = d.Id.ToString(CultureInfo.InvariantCulture), name = d.Name, country = d.Country,
            language = SeedData.LanguageOfCountry(d.Country) ?? language, points = 0, races = 0, wins = 0, podiums = 0, dnfs = 0,
            skill = d.RaceSkill, morale = d.CurrentMorale, is_player = false,
        }).ToList();
        drivers.Add(new { driver_ref = "player", name = playerName, country = (string?)null, points = 0, races = 0, wins = 0,
            podiums = 0, dnfs = 0, skill = season.Player.Rating, morale = 1f, is_player = true });
        return JsonSerializer.Serialize(new { external_ref = season.SeasonId, name = vehicle.DisplayName, vehicle_class = vehicle.FileName,
            current_round = 1, total_rounds = season.Calendar.Count, difficulty_level = season.DifficultyLevel, drivers });
    }

    internal static string PlayerName(SeasonState season, string? username) =>
        !string.IsNullOrWhiteSpace(season.Player.Name) && season.Player.Name != "Speler" ? season.Player.Name
            : string.IsNullOrWhiteSpace(username) ? "Speler" : username;

    internal static async Task<int> CreateAsync(PitCrewApiClient api, string body)
    {
        using var payload = JsonDocument.Parse(body);
        // A distinct route is essential: an older server must return 404 rather than silently upsert a stale snapshot.
        var (status, reply) = await api.PostJsonWithStatusAsync("/api/championship/secure/seasons", payload.RootElement);
        if (status is not (200 or 201) || reply is not { ValueKind: JsonValueKind.Object } result) return 0;
        return result.TryGetProperty("season_id", out var id) && id.ValueKind == JsonValueKind.Number
            && id.TryGetInt32(out var value) && value > 0 ? value : 0;
    }
}
