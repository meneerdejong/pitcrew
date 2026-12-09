using System;
using System.Collections.Generic;
using System.IO;

namespace PitCrewSharp.Core.Championship
{
    /// <summary>Eén AMS2-baanlayout. Key is de interne naam zoals AMS2 die gebruikt; Display
    /// is een leesbare vorm daarvan (géén aparte bron — zie Data\ams2_tracks.psv).</summary>
    public sealed record TrackVariation(string Key, string Display, int GridSize)
    {
        /// <summary>Zie VehicleClass: zonder dit toont een keuzelijst de hele record.</summary>
        public override string ToString() => Display;
    }

    /// <summary>
    /// Laadt de baancatalogus uit Data\ams2_tracks.psv (bron: enum-gg/ams2-server-docs
    /// tracks.json — dezelfde publieke, geverifieerde bron als de livery-catalogus in
    /// <see cref="LiveryDatabase"/>). Puur voor de seizoenskalender: de baannaam wordt niet
    /// naar het spel geëxporteerd, dus een eventuele afwijking breekt niets in AMS2 zelf.
    /// </summary>
    public static class TrackDatabase
    {
        private static readonly object Padlock = new();
        private static List<TrackVariation>? _all;
        private static Dictionary<string, TrackVariation>? _byKey;
        // Genormaliseerde sleutel -> banen. Een lijst, want twee sleutels kunnen na
        // normalisatie samenvallen; in dat geval is de match niet eenduidig en wordt
        // er niets gekozen.
        private static Dictionary<string, List<TrackVariation>>? _byNormalised;

        private static string DataFilePath =>
            Path.Combine(AppContext.BaseDirectory, "Data", "ams2_tracks.psv");

        public static IReadOnlyList<TrackVariation> All
        {
            get { EnsureLoaded(); return _all!; }
        }

        public static TrackVariation? Find(string? key)
        {
            if (string.IsNullOrWhiteSpace(key)) return null;
            EnsureLoaded();
            return _byKey!.TryGetValue(key, out var t) ? t : null;
        }

        /// <summary>
        /// Plaatsnamen zoals AMS2 ze in het gedeelde geheugen zet, naast de naam
        /// waaronder de catalogus de baan kent.
        ///
        /// De catalogus komt uit Reiza's eigen serverdata en gebruikt daar de
        /// formele naam; het gedeelde geheugen meldt de korte. Een baan die
        /// hier ontbreekt is dus niet per se afwezig - kijk eerst of hij onder
        /// een andere naam in Data\ams2_tracks.psv staat. Komt er een nieuwe
        /// bij, dan staat hij als ChampTrackUnmatched in het logboek.
        /// </summary>
        private static readonly Dictionary<string, string> LocationAliases =
            new(StringComparer.OrdinalIgnoreCase)
            {
                // Het gedeelde geheugen meldt "Barcelona"; de catalogus kent
                // het circuit als Circuit de Catalunya.
                ["Barcelona"] = "Circuit_de_Catalunya",
            };

        /// <summary>
        /// Zoekt de baan die AMS2 op dit moment draait, op basis van wat het
        /// gedeelde geheugen meldt.
        ///
        /// Die twee velden heten daar niet hetzelfde als hier. De variant is
        /// meestal letterlijk de sleutel uit de catalogus ("Monza_2020",
        /// "Spa_Francorchamps_1993"), de baannaam vaak een kortere vorm
        /// ("SpaFrancorchamps"). Soms is de variant alleen de layout ("GP"), en
        /// dan pas samen met de naam bruikbaar: Hockenheim + GP.
        ///
        /// Op de twintig AMS2-banen die in echte sessies voorkomen klopt dit
        /// allemaal. Er wordt nooit gegokt: is een variant te vaag om uit te
        /// kiezen - "Snetterton" zonder layout kan er drie zijn - dan komt er
        /// null terug en kiest de gebruiker zelf.
        ///
        /// Alleen voor AMS2 bedoeld. PitCrew leest meer spellen en die hebben
        /// hun eigen namen; Assetto Corsa's "mugello" en "ks_brands_hatch"
        /// horen niet tegen deze catalogus gelegd te worden. De aanroeper kijkt
        /// daarom eerst welk spel er draait.
        /// </summary>
        public static TrackVariation? Match(string? trackName, string? trackVariation)
        {
            EnsureLoaded();

            // AMS2 schrijft hier soms letterlijk "None" in plaats van niets.
            var variation = trackVariation;
            if (string.IsNullOrWhiteSpace(variation)
                || string.Equals(variation, "None", StringComparison.OrdinalIgnoreCase))
            {
                variation = null;
            }

            var alias = trackName != null && LocationAliases.TryGetValue(trackName, out var a)
                ? a : null;

            foreach (var candidate in new[]
                     {
                         variation,
                         variation != null && !string.IsNullOrWhiteSpace(trackName)
                             ? $"{trackName}_{variation}" : null,
                         alias != null && variation != null ? $"{alias}_{variation}" : null,
                         alias,
                         trackName,
                     })
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                if (_byNormalised!.TryGetValue(Normalise(candidate), out var hits)
                    && hits.Count == 1)
                {
                    return hits[0];
                }
            }

            return null;
        }

        /// <summary>Kleine letters, alleen letters en cijfers - zodat "Spa_Francorchamps"
        /// en "SpaFrancorchamps" hetzelfde zijn.</summary>
        private static string Normalise(string value)
        {
            var buffer = new char[value.Length];
            var length = 0;
            foreach (var c in value)
            {
                if (char.IsLetterOrDigit(c)) buffer[length++] = char.ToLowerInvariant(c);
            }
            return new string(buffer, 0, length);
        }

        // Dubbel-gecontroleerde lock: de catalogus wordt één keer gelezen, maar Form1/tests
        // kunnen 'm vanaf meerdere threads tegelijk aanroepen (o.a. parallelle xUnit-tests).
        private static void EnsureLoaded()
        {
            if (_all != null) return;

            lock (Padlock)
            {
                if (_all != null) return;

                var all = new List<TrackVariation>();
                var byKey = new Dictionary<string, TrackVariation>(StringComparer.OrdinalIgnoreCase);
                var byNormalised = new Dictionary<string, List<TrackVariation>>(StringComparer.Ordinal);

                if (File.Exists(DataFilePath))
                {
                    foreach (var line in File.ReadLines(DataFilePath))
                    {
                        if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#")) continue;

                        var parts = line.Split('|');
                        if (parts.Length < 3 || parts[0] == "key") continue; // header-regel

                        var key = parts[0].Trim();
                        if (key.Length == 0) continue;

                        var display = parts[1].Trim();
                        var gridSize = int.TryParse(parts[2].Trim(), out var g) ? g : 0;

                        var track = new TrackVariation(key, display.Length > 0 ? display : key, gridSize);
                        all.Add(track);
                        byKey[key] = track;

                        var n = Normalise(key);
                        if (!byNormalised.TryGetValue(n, out var bucket))
                        {
                            bucket = new List<TrackVariation>();
                            byNormalised[n] = bucket;
                        }
                        bucket.Add(track);
                    }
                }

                _byKey = byKey;
                _byNormalised = byNormalised;
                _all = all; // als laatste toewijzen: zodra dit zichtbaar is, zijn de indexen dat ook
            }
        }
    }
}
