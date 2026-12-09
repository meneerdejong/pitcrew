namespace PitCrewSharp.Services.Desktop;

/// <summary>
/// On Linux, Environment.GetFolderPath gives an empty string for a folder that does not exist yet. A new account without
/// ~/.local/share would then keep its data, keys included, in a "PitCrew" folder under wherever the app was started.
/// </summary>
public static class LinuxFolders
{
    public static void EnsureAppData() => Directory.CreateDirectory(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify));
}
