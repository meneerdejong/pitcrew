using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using PitCrewSharp.Core.Install;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>
    /// Vindt de lokale AMS2-installatiemap (Steam), zodat custom-AI-XML's rechtstreeks naar
    /// de juiste <c>UserData\CustomAIDrivers</c>-map geschreven kunnen worden — zonder dat de
    /// gebruiker zelf hoeft te bladeren naar een map die niet in Documenten\Verkenner staat.
    /// Kan het spel ook openen via Steam's eigen, officiële <c>steam://run/</c>-protocol.
    ///
    /// Bewust GEEN "start direct een race"-knop: dat bestaat bij geen enkele AMS2-tool zonder
    /// een DLL in het spelproces te injecteren en de binary te hooken (reverse engineering,
    /// vrijwel zeker in strijd met Reiza's EULA/Steam-voorwaarden, en het breekt bij elke
    /// spelupdate). Deze klasse doet alleen wat een bureaubladsnelkoppeling ook doet.
    /// </summary>
    public static class Ams2Install
    {
        private const string ExeName = "AMS2.exe";
        private const string RelativeGameDir = @"steamapps\common\Automobilista 2";

        private static string? _cachedInstallDir;
        private static bool _searched;

        /// <summary>Zoekresultaat wordt gecachet voor de rest van de sessie; roep <see cref="ResetCache"/>
        /// aan om opnieuw te zoeken (bijv. na het alsnog installeren van het spel).</summary>
        public static string? FindInstallDir()
        {
            if (!_searched)
            {
                _cachedInstallDir = Candidates().Distinct(StringComparer.OrdinalIgnoreCase).FirstOrDefault(IsGameInstallDir);
                _searched = true;
            }
            return _cachedInstallDir;
        }

        public static void ResetCache()
        {
            _searched = false;
            _cachedInstallDir = null;
        }

        /// <summary>De map waar AMS2 custom_ai_drivers-bestanden verwacht, of null als de
        /// installatie niet gevonden kon worden.</summary>
        public static string? CustomAiDriversDir() =>
            FindInstallDir() is { } dir ? Path.Combine(dir, "UserData", "CustomAIDrivers") : null;

        internal static bool IsGameInstallDir(string dir) =>
            Directory.Exists(dir) && File.Exists(Path.Combine(dir, ExeName));

        // Steam kan meerdere bibliotheken hebben; dat zoekwerk staat in SteamLibrary,
        // omdat de koppeling voor Assetto Corsa het ook nodig heeft.
        private static IEnumerable<string> Candidates() => SteamLibrary.GameFolders(RelativeGameDir);
    }
}
