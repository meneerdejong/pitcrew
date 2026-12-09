namespace PitCrewSharp.Services;

/// <summary>
/// The last team room the driver used, for the one-click switch: its name, and its password encrypted for this Windows user
/// (<see cref="ApiKeyProtector"/>: DPAPI; outside Windows an AES key of the user's own). Never plain text on disk. Kept in
/// the local settings under ui_ keys, which are never synced to the server.
/// </summary>
public sealed class TeamRoomMemory
{
    public const string NameKey = "ui_voice_team_room_name";
    public const string SecretKey = "ui_voice_team_room_secret";

    private readonly Func<string, string?> _get;
    private readonly Action<string, string> _set;

    public TeamRoomMemory(Func<string, string?> get, Action<string, string> set)
    {
        _get = get;
        _set = set;
    }

    /// <summary>The remembered room, or null when there is none or its password cannot be read back (another user, PC).</summary>
    public (string Name, string Password)? Load()
    {
        var name = _get(NameKey)?.Trim();
        var secret = _get(SecretKey);
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(secret)) return null;
        var password = ApiKeyProtector.Unprotect(secret);
        // Unprotect hands back what it was given when that is not its own cipher text (made for plain keys of old settings).
        if (string.IsNullOrEmpty(password) || password == secret) return null;
        return (name, password);
    }

    /// <summary>The room's name, also when its password is not readable (the dialog fills it in).</summary>
    public string? LastName => string.IsNullOrWhiteSpace(_get(NameKey)) ? null : _get(NameKey)!.Trim();

    public void Save(string name, string password)
    {
        _set(NameKey, name.Trim());
        _set(SecretKey, ApiKeyProtector.Protect(password));
    }

    public void Forget()
    {
        _set(NameKey, "");
        _set(SecretKey, "");
    }
}
