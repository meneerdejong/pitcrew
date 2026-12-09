using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services.Desktop;

public sealed partial class LinuxDesktopHost
{
    /// <summary>During a session or sync data would go straight back to an account that no longer exists, and the local database is open.</summary>
    public bool AccountBusy { get { lock (_state) return IsRecording || SyncProgress.IsRunning; } }

    /// <summary>An account named after an email address: other players can see that name.</summary>
    public bool AccountNameIsEmail { get { lock (_state) return _api.IsLoggedIn && (_api.Username ?? "").Contains('@'); } }

    /// <summary>Why a name may not be registered, in the user's language; null when it may.</summary>
    public static string? AccountNameProblem(string name) => name.Contains('@') ? L.Get("ui.account.err.username_email") : null;

    private static string AccountNameError(string? code, string? serverText) => code switch
    {
        "username_email" or "username_taken" or "username_invalid" => L.Get("ui.account.err." + code),
        _ => serverText ?? L.Get("ui.account.rename_offline"),
    };

    /// <summary>Gives the account a new name; the same data folder stays its own under that name. Null when done, else the reason to show.</summary>
    public async Task<string?> RenameAccountAsync(string name)
    {
        if (AccountNameProblem(name) is { } problem) return problem;
        PitCrewApiClient api; string oldName; var profile = ProfileToken;
        lock (_state) { ObjectDisposedException.ThrowIf(_disposed, this); api = _api; oldName = api.Username ?? ""; }
        var (ok, code, error) = await api.ChangeUsernameAsync(name);
        if (!ok) return AccountNameError(code, error);
        lock (_state)
        {
            if (_disposed || profile.IsCancellationRequested || !ReferenceEquals(api, _api)) return null;
            var users = Path.Combine(DataRoot, "Users");
            UserFolders.AddAlias(users, name, UserFolders.FolderName(oldName, users));
            _profile = name;
            WriteJson(Path.Combine(DataRoot, "active-profile.json"), name);
            AddMessage("PitCrew", L.Get("ui.account.rename_done", name));
        }
        await _saveCredentials(api, Path.Combine(_profileDirectory, "credentials.json"));
        Notify();
        return null;
    }

    /// <summary>Marks all local data as unsent, so the next sync uploads it again. Not while a sync runs.</summary>
    public bool ResetSync(CancellationToken expectedProfile)
    {
        lock (_state)
        {
            if (_disposed || expectedProfile.IsCancellationRequested || expectedProfile != ProfileToken || SyncProgress.IsRunning) return false;
            Store.ResetSyncStatus();
            var stats = Store.GetSyncStats();
            Log($"ResetSync: sessions={stats.UnsyncedSessions}, telemetry={stats.UnsyncedTelemetry}, laptimes={stats.UnsyncedLapTimes}");
        }
        Notify();
        return true;
    }

    /// <summary>
    /// After the server deleted the account: logs out and removes what this PC holds of it, the user folder (login, AI settings,
    /// session database) and the screenshots of that database. Null when everything went, otherwise what stayed behind.
    /// </summary>
    public async Task<string?> RemoveLocalAccountDataAsync(string username)
    {
        var users = Path.GetFullPath(Path.Combine(DataRoot, "Users"));
        var folderName = UserFolders.FolderName(username, users);
        var folder = Path.GetFullPath(Path.Combine(users, folderName));
        List<string> screenshots;
        PitCrewApiClient closing;
        lock (_state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Read the ids while this user's database is still open. A session that ended on the server has already left it.
            screenshots = _profileDirectory == folder ? Store.GetScreenshotIds() : [];
            closing = _api;
            InvalidateIdentity();
        }
        await _accounts.WaitAsync();
        try { lock (_state)
        {
            if (!_disposed && ReferenceEquals(closing, _api))
            {
                _api.Logout();
                DeleteCredentials();
                Adopt(NewApi(), "");
            }
            _retentionDone.Remove(Path.Combine(folder, "telemetry.db"));
        } }
        finally { _accounts.Release(); }
        LocalTelemetryStore.ReleaseFileHandles();

        var problems = new List<string>();
        // The username comes from the server: never let it point outside the Users folder.
        if (Path.GetDirectoryName(folder) != users.TrimEnd(Path.DirectorySeparatorChar)) problems.Add(folder);
        else if (Directory.Exists(folder))
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                UserFolders.RemoveAliasesForFolder(users, folderName);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Log("DeleteAccountLocalError: " + error.Message);
                problems.Add(folder);
            }
        }
        var failed = 0;
        foreach (var id in screenshots)
        {
            if (!Guid.TryParse(id, out _)) continue;   // ids are GUIDs: anything else is no file name of ours
            try
            {
                var path = _screenshots.GetScreenshotPath(id);
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { failed++; }
        }
        if (failed > 0) problems.Add($"{failed} screenshots");
        Log($"DeleteAccountLocal: screenshots={screenshots.Count} problems={problems.Count}");
        Notify();
        return problems.Count == 0 ? null : string.Join(", ", problems);
    }
}
