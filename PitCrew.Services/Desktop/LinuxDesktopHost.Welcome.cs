using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.Services.Desktop;

public sealed partial class LinuxDesktopHost
{
    private const string DisplayNameSetting = "display_name";

    /// <summary>The name Jack welcomes with: the display name, the account name (never an email address), or the game's driver name of the last session.</summary>
    private string WelcomeName()
    {
        var display = (Store.GetCoachSetting(DisplayNameSetting) ?? "").Trim();
        if (display.Length > 0) return display;
        if (_api.IsLoggedIn && _api.Username is { Length: > 0 } user && !user.Contains('@')) return user;
        return (Store.GetCoachSetting(LocalTelemetryStore.GameDriverNameSetting) ?? "").Trim();
    }

    // Called with _state held, after the voices and the language are in place. The facts are read off the profile lock.
    private void QueueWelcome()
    {
        var store = Store; var engine = Engine; var name = WelcomeName(); var profile = ProfileToken;
        QueueWork(() =>
        {
            WelcomeFacts? facts = null;
            try { if (store.IsInitialized) facts = store.ReadWelcomeFacts(name); }
            catch (Exception error) when (error is not OperationCanceledException) { Log("Welcome: not read: " + error.Message); }
            lock (_state) if (!profile.IsCancellationRequested && !_disposed && ReferenceEquals(engine, Engine)) engine.SpeakWelcome(facts);
            return Task.CompletedTask;
        });
    }

    /// <summary>At a session start: the game's driver name, for the welcome of a player without an account.</summary>
    private void RememberGameDriverName(string? name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0 || !Store.IsInitialized) return;
        if ((Store.GetCoachSetting(LocalTelemetryStore.GameDriverNameSetting) ?? "") != name)
            Store.SaveCoachSetting(LocalTelemetryStore.GameDriverNameSetting, name);
    }
}
