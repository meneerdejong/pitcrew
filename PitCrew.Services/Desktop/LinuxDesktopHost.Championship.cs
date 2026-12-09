using System.Text.Json;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

public sealed partial class LinuxDesktopHost
{
    private readonly SemaphoreSlim _championshipSync = new(1, 1);
    private volatile ChampionshipSyncStatus _championshipSyncStatus = new(ChampionshipSyncState.Idle);
    public ChampionshipSyncStatus ChampionshipSync => _championshipSyncStatus;

    /// <summary>The line the championship page shows; empty while nothing needs saying.</summary>
    public string ChampionshipSyncText => _championshipSyncStatus switch
    {
        { State: ChampionshipSyncState.UpToDate } => L.Get("ui.champ.sync.up_to_date"),
        { State: ChampionshipSyncState.Local } => L.Get("ui.champ.sync.local"),
        { State: ChampionshipSyncState.Waiting } => L.Get("ui.champ.sync.waiting"),
        { State: ChampionshipSyncState.ReviewIncomplete } status => L.Get("ui.champ.sync.review_incomplete", status.Round),
        { State: ChampionshipSyncState.ReviewConflict } status => L.Get("ui.champ.sync.review_conflict", status.Round),
        { State: ChampionshipSyncState.Held } status => L.Get("ui.champ.sync.held", status.Round),
        { State: ChampionshipSyncState.TitleTie } => L.Get("ui.champ.sync.title_tie"),
        _ => "",
    };

    /// <summary>
    /// Register the active season, bound to the caller's profile. Local starting and offline play remain independent.
    /// Only the create-only protected endpoint is used; retries send the same bytes and never overwrite standings.
    /// </summary>
    public async Task<ChampionshipRegistrationResult> RegisterChampionshipAsync(CancellationToken expectedProfile)
    {
        DesktopChampionshipController controller;
        PitCrewApiClient api;
        string seasonId, body;
        Task<int> request;
        lock (_state)
        {
            if (_disposed || expectedProfile.IsCancellationRequested || expectedProfile != ProfileToken)
                return new(ChampionshipRegistrationStatus.Stale);
            if (OfflineMode || !_api.IsLoggedIn) return new(ChampionshipRegistrationStatus.Offline);
            controller = Championship;
            var snapshot = controller.Snapshot;
            if (!snapshot.Active || snapshot.Season is not { } season) return new(ChampionshipRegistrationStatus.NoSeason);
            if (season.ServerSeasonId > 0) return new(ChampionshipRegistrationStatus.AlreadyRegistered, season.ServerSeasonId);
            seasonId = season.SeasonId;
            api = _api;
            body = season.Server.RegistrationJson;
            if (body.Length == 0)
            {
                var name = ChampionshipRegistration.PlayerName(season, api.Username);
                body = ChampionshipRegistration.Build(season, L.Lang, name);
                if (body.Length == 0) return new(ChampionshipRegistrationStatus.NotEligible);
                var stored = body;
                controller.UpdateLedger(seasonId, l => { l.RegistrationJson = stored; l.PlayerName = name; });
            }
            // Start the request while the profile and API instance still belong together.
            request = ChampionshipRegistration.CreateAsync(api, body);
        }
        int id = await request;
        lock (_state)
        {
            if (_disposed || expectedProfile.IsCancellationRequested || expectedProfile != ProfileToken
                || !ReferenceEquals(api, _api) || !ReferenceEquals(controller, Championship))
                return new(ChampionshipRegistrationStatus.Stale);
            if (id <= 0) return new(ChampionshipRegistrationStatus.Failed);
            if (!controller.SetServerSeasonId(seasonId, id)) return new(ChampionshipRegistrationStatus.Stale);
        }
        Notify();
        return new(ChampionshipRegistrationStatus.Registered, id);
    }

    /// <summary>Sends what is waiting. Runs go one after the other, and each reads the saved state again, so none repeats a step.</summary>
    public async Task<ChampionshipSyncStatus> SyncChampionshipAsync(CancellationToken expectedProfile)
    {
        DesktopChampionshipController controller;
        PitCrewApiClient api;
        lock (_state)
        {
            if (_disposed || expectedProfile.IsCancellationRequested || expectedProfile != ProfileToken || OfflineMode || !_api.IsLoggedIn)
                return _championshipSyncStatus;
            controller = Championship; api = _api;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(expectedProfile, _lifetime.Token);
        try { await _championshipSync.WaitAsync(linked.Token); }
        catch (OperationCanceledException) { return _championshipSyncStatus; }
        try
        {
            var status = await new ChampionshipSync(api, controller, linked.Token, () => { lock (_state) return IsRecording; }, L.Lang).RunAsync();
            lock (_state) if (!_disposed && expectedProfile == ProfileToken) _championshipSyncStatus = status;
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            Log("ChampionshipSync: " + error.Message);
            lock (_state) if (!_disposed && expectedProfile == ProfileToken) _championshipSyncStatus = new(ChampionshipSyncState.Waiting);
        }
        finally { _championshipSync.Release(); }
        Notify();
        return _championshipSyncStatus;
    }

    private void QueueChampionshipSync()
    {
        if (OfflineMode || !_api.IsLoggedIn || !_autoChampionshipSync) return;
        var profile = ProfileToken;
        QueueWork(async () => await SyncChampionshipAsync(profile));
    }

    /// <summary>Best effort: the result's upload shuts the book anyway, this only shuts it sooner.</summary>
    private void CloseBookOnRaceStart(string seasonId, int round)
    {
        if (OfflineMode || !_api.IsLoggedIn) return;
        var api = _api; var profile = ProfileToken; var controller = Championship;
        QueueWork(async () =>
        {
            if (profile.IsCancellationRequested || controller.SyncSeason() is not { ServerSeasonId: > 0 } season || season.SeasonId != seasonId) return;
            await api.PostJsonWithStatusAsync($"/api/championship/secure/seasons/{season.ServerSeasonId}/rounds/{round}/close", new { });
        });
    }
}
