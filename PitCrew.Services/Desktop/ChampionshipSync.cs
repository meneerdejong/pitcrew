using System.Globalization;
using System.Text.Json;
using PitCrewSharp.Core.Championship;

namespace PitCrewSharp.Services.Desktop;

public enum ChampionshipSyncState { Idle, UpToDate, Local, Waiting, ReviewIncomplete, ReviewConflict, Held, TitleTie }
public sealed record ChampionshipSyncStatus(ChampionshipSyncState State, int Round = 0);

/// <summary>
/// Sends a season's results to the server and pays its books, one step at a time so any step can be repeated.
///
/// Money rules. Nothing is paid here: the server pays from the result it holds, in one transaction, and repeating a call pays
/// nothing. No answer is not a refusal, so a round stays queued and the same bytes go again. A refusal is never retried blind:
/// the round goes to a person. A result without a complete field or without a proven start is never settled, and every later
/// step that would depend on it waits, visibly.
/// </summary>
internal sealed class ChampionshipSync(PitCrewApiClient api, DesktopChampionshipController controller, CancellationToken profile, Func<bool> recording, string language)
{
    private const string Root = "/api/championship/secure/seasons";
    private static ChampionshipSyncStatus Waiting() => new(ChampionshipSyncState.Waiting);
    private static bool Answered(int status) => status is >= 200 and < 300;
    private static string Code((int Status, JsonElement? Body) reply) =>
        reply.Body is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString() ?? "" : "";

    private Task<(int Status, JsonElement? Body)> Post(string path, object payload)
    {
        profile.ThrowIfCancellationRequested();
        return api.PostJsonWithStatusAsync(path, payload);
    }

    /// <summary>A complete field: every driver and the player once, in positions 1..n. Mirrors what the server will accept.</summary>
    internal static bool Complete(PendingChampionshipRound round, int fieldSize) =>
        round.ClassificationComplete && round.Results.Count == fieldSize && round.Results.Count(r => r.DriverRef == "player") == 1
        && round.Results.Select(r => r.DriverRef).Distinct().Count() == fieldSize && round.Results.All(r => r.PointsAwarded.HasValue)
        && round.Results.Select(r => r.Position).Order().SequenceEqual(Enumerable.Range(1, fieldSize));

    /// <summary>A start the game itself reported in full, of exactly the championship's field.</summary>
    internal static bool StartProven(PendingChampionshipRound round) => round.StartObservation is
        { BeforeFrameComplete: true, RacingFrameComplete: true, SameMappedField: true, MatchesChampionshipField: true };

    public async Task<ChampionshipSyncStatus> RunAsync()
    {
        if (controller.SyncSeason() is not { } season) return new(ChampionshipSyncState.Idle);
        if (season.ServerSeasonId <= 0 || !season.Server.Protected)
        {
            if (!await RegisterAsync(season)) return season.Server.RegistrationJson.Length == 0 && !ChampionshipRegistration.Fresh(season) ? new(ChampionshipSyncState.Local) : Waiting();
            if (controller.SyncSeason() is not { } registered) return new(ChampionshipSyncState.Idle);
            season = registered;
        }
        var held = 0;
        // A replaced season's rounds stay in the file: they are its only record, and they are never sent under another season.
        foreach (var round in season.PendingRounds.Where(r => r.SeasonId == season.SeasonId).OrderBy(r => r.RoundNumber))
        {
            if (round.SyncState == ChampionshipRoundSync.Review)
                return new(round.ReviewReason == "incomplete" ? ChampionshipSyncState.ReviewIncomplete : ChampionshipSyncState.ReviewConflict, round.RoundNumber);
            if (round.SyncState == ChampionshipRoundSync.Waiting)
            {
                var outcome = await UploadAsync(season, round);
                if (outcome != null) return outcome;
            }
            if (!StartProven(round))
            {
                if (round.SyncState != ChampionshipRoundSync.Held) controller.SetRoundSync(season.SeasonId, round.EventId, ChampionshipRoundSync.Held);
                held = held == 0 ? round.RoundNumber : held;
                continue;
            }
            var settled = await SettleAsync(season, round);
            if (settled != null) return settled;
        }
        // A title rests on every round: one unproven result keeps it open.
        if (held > 0) return new(ChampionshipSyncState.Held, held);
        return await BooksAsync(season);
    }

    private async Task<bool> RegisterAsync(SeasonState season)
    {
        var body = season.Server.RegistrationJson;
        if (body.Length == 0)
        {
            var name = ChampionshipRegistration.PlayerName(season, api.Username);
            body = ChampionshipRegistration.Build(season, language, name);
            if (body.Length == 0 || !controller.UpdateLedger(season.SeasonId, l => { l.RegistrationJson = body; l.PlayerName = name; })) return false;
        }
        profile.ThrowIfCancellationRequested();
        var id = await ChampionshipRegistration.CreateAsync(api, body);
        return id > 0 && controller.SetServerSeasonId(season.SeasonId, id);
    }

    private object RoundBody(SeasonState season, PendingChampionshipRound round) => new
    {
        round_number = round.RoundNumber, expected_revision = round.RoundNumber - 1, event_id = round.EventId, track = round.Track,
        results = round.Results.OrderBy(r => r.Position).Select(r => new
        {
            driver_ref = r.DriverRef, name = r.DriverRef == "player" ? season.Server.PlayerName : r.Name,
            finish_position = r.Position, dnf = r.Dnf, points_awarded = r.PointsAwarded,
        }).ToList(),
    };

    /// <summary>Null when the round is on the server; otherwise what stops the queue.</summary>
    private async Task<ChampionshipSyncStatus?> UploadAsync(SeasonState season, PendingChampionshipRound round)
    {
        ChampionshipSyncStatus Review(string reason)
        {
            controller.SetRoundSync(season.SeasonId, round.EventId, ChampionshipRoundSync.Review, reason);
            return new(reason == "incomplete" ? ChampionshipSyncState.ReviewIncomplete : ChampionshipSyncState.ReviewConflict, round.RoundNumber);
        }
        if (round.EventId.Length == 0 || !Complete(round, season.Drivers.Count + 1)) return Review("incomplete");
        var reply = await Post($"{Root}/{season.ServerSeasonId}/rounds", RoundBody(season, round));
        if (Answered(reply.Status)) { Mark(); return null; }
        if (reply.Status == 400 || (reply.Status == 409 && Code(reply) == "incomplete")) return Review("incomplete");
        if (reply.Status is 409 or 403)
        {
            // Our own answer may have been lost before another call saw the conflict: the server's record decides.
            var record = await RecordedEventAsync(season, round.RoundNumber);
            if (record == null) return Waiting();
            if (record == round.EventId) { Mark(); return null; }
            return Review("conflict");
        }
        return Waiting();
        void Mark()
        {
            controller.SetRoundSync(season.SeasonId, round.EventId, ChampionshipRoundSync.Uploaded);
            round.SyncState = ChampionshipRoundSync.Uploaded;
        }
    }

    /// <summary>The event on record for a round, "" when there is none, null when the server did not say.</summary>
    private async Task<string?> RecordedEventAsync(SeasonState season, int number)
    {
        profile.ThrowIfCancellationRequested();
        if (await api.GetJsonAsync($"{Root}/{season.ServerSeasonId}/status") is not { ValueKind: JsonValueKind.Object } state
            || !state.TryGetProperty("rounds", out var rounds) || rounds.ValueKind != JsonValueKind.Array) return null;
        foreach (var row in rounds.EnumerateArray())
            if (row.TryGetProperty("round_number", out var value) && value.TryGetInt32(out var found) && found == number
                && row.TryGetProperty("event_id", out var id)) return id.GetString() ?? "";
        return "";
    }

    private async Task<ChampionshipSyncStatus?> SettleAsync(SeasonState season, PendingChampionshipRound round)
    {
        var reply = await Post($"{Root}/{season.ServerSeasonId}/rounds/{round.RoundNumber}/settle", new { event_id = round.EventId });
        if (Answered(reply.Status)) { controller.FinishRound(season.SeasonId, round.EventId); return null; }
        if (reply.Status is 409 or 403 or 400)
        {
            controller.SetRoundSync(season.SeasonId, round.EventId, ChampionshipRoundSync.Review, "conflict");
            return new(ChampionshipSyncState.ReviewConflict, round.RoundNumber);
        }
        return Waiting();
    }

    private static object Entrants(SeasonState season) => season.Drivers.Select(d => new
    {
        driver_ref = d.Id.ToString(CultureInfo.InvariantCulture), skill = d.RaceSkill, volatility = d.Volatility, reliability = d.VehicleReliability,
    }).ToList();

    private async Task<ChampionshipSyncStatus> BooksAsync(SeasonState season)
    {
        if (season.Calendar.Count > 0 && season.Calendar.All(r => r.Completed))
        {
            if (season.Server.TitleSettled) return new(ChampionshipSyncState.UpToDate);
            var reply = await Post($"{Root}/{season.ServerSeasonId}/title-book/settle", new { });
            if (Answered(reply.Status))
            {
                controller.UpdateLedger(season.SeasonId, l => l.TitleSettled = true);
                return new(ChampionshipSyncState.UpToDate);
            }
            return reply.Status == 409 && Code(reply) == "title_tie" ? new(ChampionshipSyncState.TitleTie) : Waiting();
        }
        // A book opened during a race would take bets on something already happening.
        if (recording()) return new(ChampionshipSyncState.UpToDate);
        var number = season.CurrentRound;
        if (season.Server.BookRound != number)
        {
            var plan = season.Calendar.FirstOrDefault(r => r.RoundNumber == number);
            var track = plan != null && !string.IsNullOrWhiteSpace(plan.TrackKey) ? plan.TrackDisplay : null;
            var reply = await Post($"{Root}/{season.ServerSeasonId}/rounds/{number}/book", new { entrants = Entrants(season), track });
            if (Answered(reply.Status) || Code(reply) == "book_closed") controller.UpdateLedger(season.SeasonId, l => l.BookRound = number);
            else return Waiting();
        }
        if (season.Server.TitleRound != number)
        {
            var reply = await Post($"{Root}/{season.ServerSeasonId}/title-book", new { entrants = Entrants(season) });
            if (Answered(reply.Status) || Code(reply) == "book_closed") controller.UpdateLedger(season.SeasonId, l => l.TitleRound = number);
            else return Waiting();
        }
        return new(ChampionshipSyncState.UpToDate);
    }
}
