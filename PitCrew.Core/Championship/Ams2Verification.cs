namespace PitCrewSharp.Core.Championship
{
    /// <summary>Uitkomst van het vergelijken van één veld (klasse of baan) tussen planning en
    /// live AMS2-sessie.</summary>
    public enum PlanMatch { Unknown, Match, Mismatch }

    /// <summary>Resultaat van <see cref="Ams2Verification.Verify"/>.</summary>
    public sealed record VerificationResult(PlanMatch ClassMatch, PlanMatch TrackMatch, string Summary)
    {
        /// <summary>True tenzij er een DUIDELIJKE afwijking gevonden is — ontbrekende
        /// informatie (geen kalenderplanning, leeg AMS2-veld) is geen mismatch.</summary>
        public bool LooksOk => ClassMatch != PlanMatch.Mismatch && TrackMatch != PlanMatch.Mismatch;
    }

    /// <summary>
    /// Vergelijkt de klasse/baan van de lopende kampioenschapsronde met wat AMS2's shared
    /// memory live rapporteert (<c>mCarClassName</c> / <c>mTrackLocation</c>+<c>mTrackVariation</c>).
    /// Die velden zijn leesbare Engelse labels, geen exacte interne sleutels zoals
    /// <see cref="VehicleClass.FileName"/> of <see cref="TrackVariation.Key"/> — vandaar een
    /// tolerante vergelijking (alleen letters/cijfers, kleine letters, deelstring-match) in
    /// plaats van een exacte match.
    ///
    /// Bewust "best effort, waarschuwen i.p.v. blokkeren": dit draait nooit tegen een echte
    /// AMS2-sessie mee getest (geen headerdocumentatie geeft exacte voorbeeldwaarden), dus een
    /// gemiste mismatch is onschuldig — een fout-positieve mismatch zou een geldige uitslag
    /// blokkeren. Zie <see cref="Form1"/>: bij een gedetecteerde mismatch wordt om bevestiging
    /// gevraagd, de uitslag wordt nooit stilzwijgend geweigerd.
    /// </summary>
    public static class Ams2Verification
    {
        public static VerificationResult Verify(string vehicleClassFileName, SeasonRound? plan, string carClass, string trackLocation, string trackVariation)
        {
            var classMatch = MatchClass(vehicleClassFileName, carClass);
            var trackMatch = plan != null && !string.IsNullOrWhiteSpace(plan.TrackKey)
                ? MatchTrack(plan.TrackKey, trackLocation, trackVariation)
                : PlanMatch.Unknown;

            return new VerificationResult(classMatch, trackMatch,
                Summarize(vehicleClassFileName, plan, carClass, trackLocation, trackVariation, classMatch, trackMatch));
        }

        internal static PlanMatch MatchClass(string vehicleClassFileName, string? liveCarClass)
        {
            var live = Normalize(liveCarClass);
            if (live.Length == 0) return PlanMatch.Unknown;

            var cls = VehicleClasses.FindByFileName(vehicleClassFileName);
            var candidates = new[] { cls?.DisplayName, cls?.FileName, vehicleClassFileName }
                .Select(Normalize)
                .Where(c => c.Length > 0)
                .Distinct()
                .ToList();

            if (candidates.Count == 0) return PlanMatch.Unknown;

            // Eerst kijken of een ANDERE klasse exact op deze naam uitkomt. De
            // vergelijking hieronder is met opzet ruim (deelstring), en daar
            // lopen klassen op stuk waarvan de ene naam in de andere zit:
            // "Formula Vee" zit in "Formula Vee Gen2", dus Gen2 rijden terwijl
            // het veld voor Gen1 is weggeschreven zag er precies goed uit.
            // Juist dat paar is het makkelijkst te verwisselen - elk heeft zijn
            // eigen xml - dus een exacte treffer elders wint van een ruime hier.
            var exact = VehicleClasses.All.FirstOrDefault(
                c => Normalize(c.DisplayName) == live || Normalize(c.FileName) == live);
            if (exact != null)
            {
                return candidates.Contains(Normalize(exact.FileName))
                       || candidates.Contains(Normalize(exact.DisplayName))
                    ? PlanMatch.Match
                    : PlanMatch.Mismatch;
            }

            return candidates.Any(c => Similar(c, live)) ? PlanMatch.Match : PlanMatch.Mismatch;
        }

        internal static PlanMatch MatchTrack(string trackKey, string? liveLocation, string? liveVariation)
        {
            var key = Normalize(trackKey);
            if (key.Length == 0) return PlanMatch.Unknown;

            var combined = Normalize((liveLocation ?? string.Empty) + (liveVariation ?? string.Empty));
            var locationOnly = Normalize(liveLocation);
            if (combined.Length == 0 && locationOnly.Length == 0) return PlanMatch.Unknown;

            return Similar(key, combined) || Similar(key, locationOnly) ? PlanMatch.Match : PlanMatch.Mismatch;
        }

        // Genormaliseerd gelijk, of de één bevat de ander — met een ondergrens zodat korte
        // afkortingen (bijv. "gt") niet toevallig overal in matchen.
        private static bool Similar(string a, string b)
        {
            if (a.Length == 0 || b.Length == 0) return false;
            if (a == b) return true;
            return a.Length >= 3 && b.Length >= 3 && (a.Contains(b) || b.Contains(a));
        }

        private static string Normalize(string? s) =>
            s == null ? string.Empty : new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

        private static string Summarize(string vehicleClassFileName, SeasonRound? plan, string carClass, string trackLocation, string trackVariation,
            PlanMatch classMatch, PlanMatch trackMatch)
        {
            var plannedClass = VehicleClasses.FindByFileName(vehicleClassFileName)?.DisplayName ?? vehicleClassFileName;
            var plannedTrack = plan != null && !string.IsNullOrWhiteSpace(plan.TrackKey)
                ? TrackDatabase.Find(plan.TrackKey)?.Display ?? plan.TrackKey
                : null;
            var liveTrack = string.Join(" ", new[] { trackLocation, trackVariation }
                .Where(s => !string.IsNullOrWhiteSpace(s)));

            var issues = new List<string>();
            if (classMatch == PlanMatch.Mismatch)
                issues.Add($"klasse in AMS2 ('{carClass}') lijkt niet op de geplande klasse ('{plannedClass}')");
            if (trackMatch == PlanMatch.Mismatch)
                issues.Add($"baan in AMS2 ('{liveTrack}') lijkt niet op de geplande baan ('{plannedTrack}')");

            if (issues.Count > 0)
                return "Mogelijk verkeerde sessie actief: " + string.Join("; ", issues) + ".";

            if (classMatch == PlanMatch.Match && trackMatch == PlanMatch.Match)
                return $"Klasse en baan komen overeen met de planning ({plannedClass}, {plannedTrack}).";

            if (classMatch == PlanMatch.Match)
                return plannedTrack == null
                    ? $"Klasse komt overeen ({plannedClass}); geen baan gepland voor deze ronde."
                    : "Klasse komt overeen; baan kon niet worden geverifieerd.";

            return "Kon klasse/baan van de actieve AMS2-sessie niet verifiëren.";
        }
    }
}
