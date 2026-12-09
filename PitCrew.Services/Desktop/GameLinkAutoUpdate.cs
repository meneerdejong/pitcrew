namespace PitCrewSharp.Services.Desktop;

/// <summary>
/// An installed but outdated game link is brought up to date by itself while the game is closed, once per start, as on Windows.
/// Waiting for the player to press "Update" left damage to other cars at 0 for days. Installing the first time stays the player's
/// choice: this only replaces our own zip or app that is already there. A running game holds the file, so that waits for a later check.
/// </summary>
public sealed class GameLinkAutoUpdate(string name, Func<bool> outdated, Func<bool> gameRunning, Func<(bool Success, string Detail)> install, string doneKey, Action<string> log)
{
    private bool _tried;

    /// <summary>The key of what to tell the driver when it updated.</summary>
    public string? Check()
    {
        if (_tried || !outdated() || gameRunning()) return null;
        _tried = true;
        var (success, detail) = install();
        log($"{name}AutoUpdate{(success ? "" : "Error")}: {detail}");
        return success ? doneKey : null;
    }
}
