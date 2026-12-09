using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>
    /// Laadt de ECHTE, geverifieerde AMS2-livery-catalogus uit Data\ams2_liveries.psv.
    ///
    /// Herkomst van dit bestand: enum-gg/ams2-server-docs (een dump van Reiza's eigen
    /// dedicated server, AMS2 versie 1.6.x) — dus geen giswerk, maar de daadwerkelijke,
    /// hoofdlettergevoelige livery_name-waarden per voertuigklasse.
    ///
    /// Formaat per regel: class_name|xml_name|livery_name|livery_id|display
    /// Regels die met '#' beginnen zijn commentaar en worden overgeslagen.
    /// </summary>
    public static class LiveryDatabase
    {
        private static readonly object Padlock = new();
        private static Dictionary<string, List<string>>? _byClass;

        /// <summary>Pad wordt bepaald relatief aan de plek waar de .exe draait.</summary>
        private static string DataFilePath =>
            Path.Combine(AppContext.BaseDirectory, "Data", "ams2_liveries.psv");

        private static Dictionary<string, List<string>> ByClass
        {
            get
            {
                if (_byClass == null) Load();
                return _byClass!;
            }
        }

        // Dubbel-gecontroleerde lock: wordt één keer gelezen, maar kan vanaf meerdere threads
        // tegelijk aangeroepen worden (o.a. parallelle xUnit-tests) zonder deze bescherming
        // corrumpeert dat de Dictionary/List (niet thread-safe).
        private static void Load()
        {
            if (_byClass != null) return;

            lock (Padlock)
            {
                if (_byClass != null) return;

                var byClass = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

                if (File.Exists(DataFilePath))
                {
                    foreach (var line in File.ReadLines(DataFilePath))
                    {
                        if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#")) continue;

                        var parts = line.Split('|');
                        if (parts.Length < 3) continue;
                        if (parts[0] == "class_name") continue; // header-regel

                        var className = parts[0].Trim();
                        var liveryName = parts[2].Trim();
                        if (className.Length == 0 || liveryName.Length == 0) continue;

                        if (!byClass.TryGetValue(className, out var list))
                        {
                            list = new List<string>();
                            byClass[className] = list;
                        }

                        if (!list.Contains(liveryName))
                            list.Add(liveryName);
                    }
                }

                _byClass = byClass; // Blijft leeg als het bestand ontbreekt; zie HasLiveries.
            }
        }

        /// <summary>True als er geverifieerde liveries bekend zijn voor deze klasse.</summary>
        public static bool HasLiveries(string classFileName) =>
            ByClass.TryGetValue(classFileName, out var list) && list.Count > 0;

        /// <summary>
        /// Geeft de geverifieerde liveries voor deze klasse, of een lege lijst als de klasse
        /// niet in de catalogus voorkomt (bijv. omdat het databestand ontbreekt of de klasse
        /// nog niet is opgenomen in de bron).
        /// </summary>
        public static IReadOnlyList<string> GetLiveries(string classFileName) =>
            ByClass.TryGetValue(classFileName, out var list) ? list : Array.Empty<string>();

        /// <summary>
        /// Wijst voor elke coureur (in volgorde) een geverifieerde livery toe, cyclisch als er
        /// meer coureurs dan liveries zijn. Doet niets en geeft false terug als er geen
        /// geverifieerde liveries voor deze klasse bekend zijn.
        /// </summary>
        public static bool TryAssignLiveries(string classFileName, IReadOnlyList<Driver> drivers)
        {
            var liveries = GetLiveries(classFileName);
            if (liveries.Count == 0) return false;

            for (var i = 0; i < drivers.Count; i++)
                drivers[i].LiveryName = liveries[i % liveries.Count];

            return true;
        }
    }
}
