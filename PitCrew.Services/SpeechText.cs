using System.Text.RegularExpressions;

namespace PitCrewSharp.Services;

/// <summary>
/// Text as Supertonic should read it. Supertonic reads whole numbers well in every language, but a decimal number in
/// French, Spanish, Italian or Polish came out as anything ("4,5 litres": "4 suivent à 5", "35 litra"; a Supertonic →
/// Whisper round trip, 2026-10-01), and "0,3s" as "0,3 is". Piper voices read with espeak-ng, which knows its numbers, and
/// get the text as it is.
/// </summary>
public static class SpeechText
{
    /// <summary>The word between the whole and the decimals.</summary>
    private static readonly Dictionary<string, string> DecimalWord = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "point", ["nl"] = "komma", ["de"] = "Komma", ["fr"] = "virgule", ["es"] = "coma", ["it"] = "virgola",
        ["pl"] = "przecinek", ["pt"] = "vírgula", ["ko"] = "점", ["sv"] = "komma", ["da"] = "komma", ["ru"] = "запятая",
        ["ja"] = "点"
    };

    /// <summary>Seconds after a number: (one, more). Polish and Russian have a third form, see <see cref="Seconds"/>.</summary>
    private static readonly Dictionary<string, (string One, string More)> SecondWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = ("second", "seconds"), ["nl"] = ("seconde", "seconden"), ["de"] = ("Sekunde", "Sekunden"),
        ["fr"] = ("seconde", "secondes"), ["es"] = ("segundo", "segundos"), ["it"] = ("secondo", "secondi"),
        ["pl"] = ("sekunda", "sekundy"), ["pt"] = ("segundo", "segundos"), ["ko"] = ("초", "초"),
        ["ru"] = ("секунда", "секунды"), ["ja"] = ("秒", "秒")
    };

    private static readonly Dictionary<string, (string One, string More)> MinuteWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = ("minute", "minutes"), ["nl"] = ("minuut", "minuten"), ["de"] = ("Minute", "Minuten"),
        ["fr"] = ("minute", "minutes"), ["es"] = ("minuto", "minutos"), ["it"] = ("minuto", "minuti"),
        ["pl"] = ("minuta", "minuty"), ["pt"] = ("minuto", "minutos"), ["ko"] = ("분", "분"),
        ["ru"] = ("минута", "минуты"), ["ja"] = ("分", "分")
    };

    // 1:53.160 or 1:53,160 (a lap time). Digit look-arounds, not \b: in Korean a letter follows the number directly
    private static readonly Regex LapTime = new(@"(?<![\d:])(\d{1,2}):(\d{2})[.,](\d{1,3})(?!\d)", RegexOptions.Compiled);
    // 0,3s / 39.2 s / 12s: a number with "s" for seconds
    private static readonly Regex NumberSeconds = new(@"(\d+(?:[.,]\d+)?)\s?s\b", RegexOptions.Compiled);
    // 4,5 / 3.1 / 0.15: one or two decimals (three digits after the mark is a thousands separator: left alone)
    private static readonly Regex Decimal = new(@"(?<![\d.,])(\d+)[.,](\d{1,2})(?![\d])", RegexOptions.Compiled);

    /// <summary>Languages that write a decimal point ("1.5"); the others write a comma ("1,5").</summary>
    private static readonly HashSet<string> PointLanguages = new(StringComparer.OrdinalIgnoreCase) { "en", "ko", "ja" };

    // 1,5 / 0,35: a decimal comma (one or two digits after it; "1,000" is a thousands separator); 1:53,160 in a lap time
    private static readonly Regex CommaDecimal = new(@"(?<![\d.,])(\d+),(\d{1,2})(?![\d,])", RegexOptions.Compiled);
    private static readonly Regex CommaLapTime = new(@"(?<![\d:])(\d{1,2}:\d{2}),(\d{1,3})(?!\d)", RegexOptions.Compiled);
    // 1:37 (minutes and seconds, no decimals) and 2.88:1 (a gear or final-drive ratio)
    private static readonly Regex MinutesSeconds = new(@"(?<![\d:.,])(\d{1,2}):(\d{2})(?![\d:.,])", RegexOptions.Compiled);
    private static readonly Regex Ratio = new(@"(?<![\d.,])(\d+(?:[.,]\d+)?):1(?!\d)", RegexOptions.Compiled);

    /// <summary>"2.88 to 1": the word for a ratio.</summary>
    private static readonly Dictionary<string, string> RatioWord = new(StringComparer.OrdinalIgnoreCase)
    {
        ["en"] = "to", ["nl"] = "op", ["de"] = "zu", ["fr"] = "pour", ["es"] = "a", ["it"] = "a", ["pl"] = "do", ["pt"] = "para",
        ["ru"] = "к", ["ko"] = "대", ["ja"] = "対",
    };

    /// <summary>
    /// Every line before a voice speaks it (Piper and Supertonic): in a language with a decimal point, a decimal comma becomes a
    /// point. A number filled in with the PC's culture instead of the coach's ("3,5 metres" on a Dutch PC with English coaches)
    /// was read by the English Piper voices as "thirty-five", or with a pause (15 October: "I still hear the coaches say comma
    /// instead of point"). The coach lines are filled with the coach's language; this catches any that are not.
    ///
    /// A lap time and a ratio are written out too: the Piper voices read "1:37.8" and "2.88:1" with the colon spoken ("Jack
    /// still says colon instead of point", 23 October 2026, in three voice notes). Only Supertonic's lines were written out
    /// before (<see cref="ForSupertonic"/>).
    /// </summary>
    public static string ForSpeech(string text, string language)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string lang = language.Length >= 2 ? language[..2] : language;
        if (PointLanguages.Contains(lang))
        {
            text = CommaLapTime.Replace(text, "$1.$2");
            text = CommaDecimal.Replace(text, "$1.$2");
        }
        if (lang == "ja")
        {
            // Japanese says a lap time with its counters and no spaces: "1:53.160" is "1分53秒16", "1:37" is "1分37秒"
            text = LapTime.Replace(text, m =>
                $"{int.Parse(m.Groups[1].Value)}分{int.Parse(m.Groups[2].Value)}秒{m.Groups[3].Value[..Math.Min(2, m.Groups[3].Length)]}");
            text = MinutesSeconds.Replace(text, m => $"{int.Parse(m.Groups[1].Value)}分{int.Parse(m.Groups[2].Value)}秒");
        }
        else if (MinuteWords.ContainsKey(lang))
        {
            // "1:37.8": "1 minute 37.8"; "1:53.160": "1 minute 53.16", hundredths as a commentator says them; "1:37": "1 minute 37"
            text = LapTime.Replace(text, m =>
                $"{Minutes(m.Groups[1].Value, lang)} {m.Groups[2].Value}{(PointLanguages.Contains(lang) ? "." : ",")}{m.Groups[3].Value[..Math.Min(2, m.Groups[3].Length)]}");
            text = MinutesSeconds.Replace(text, m => $"{Minutes(m.Groups[1].Value, lang)} {m.Groups[2].Value}");
        }
        if (RatioWord.TryGetValue(lang, out var to))
            text = Ratio.Replace(text, m => $"{m.Groups[1].Value} {to} 1");
        if (lang == "nl")
            foreach (var (word, said) in DutchLoanwords) text = word.Replace(text, said);
        return text;
    }

    /// <summary>
    /// English racing words in Dutch lines, spelled the way a Dutch voice says them right (28 October 2026, the owner: "a word like
    /// race is used in Dutch but the voices don't know how to pronounce it"). The Dutch Piper voices read them as Dutch: "race"
    /// came out as "rase", "racen" as "raken", "setup" as "C-tub". Each spelling was checked by having ronnie and pim say it and
    /// Whisper (Dutch) write down what it heard (tools/voice-probe piper): "Voor de race" was heard as "Voor de wijs", "Voor de
    /// reejs" as "Voor de race". Words the voices already say well stay as they are (racing, racer, races, limiter, track limits,
    /// slipstream). The text on screen keeps the real spelling; only what is spoken changes. The first letter keeps its case.
    /// </summary>
    private static readonly (Regex Word, string Said)[] DutchLoanwords =
    {
        (new(@"\b([Rr])ace[Rr]oom\b", RegexOptions.Compiled), "$1eejs Roem"),
        (new(@"\b([Rr])acen\b", RegexOptions.Compiled), "$1eejsen"),
        (new(@"\b([Rr])acet\b", RegexOptions.Compiled), "$1eejst"),
        (new(@"\b([Rr])ace\b", RegexOptions.Compiled), "$1eejs"),
        // racedag, racebrandstof, racelijn: the English part on its own ("reejs-brandstof" is heard as "race brandstof")
        (new(@"\b([Rr])ace(?!rs?\b|s\b)(?=\p{Ll})", RegexOptions.Compiled), "$1eejs-"),
        (new(@"\b([Ss])etup(s?)\b", RegexOptions.Compiled), "$1et-up$2"),
        (new(@"\b([Ss])etup(?=\p{Ll})", RegexOptions.Compiled), "$1et-up-"),
        (new(@"\b([Dd])rive-through\b", RegexOptions.Compiled), "$1raaif-troe"),
        (new(@"\b([Ss])top-and-go\b", RegexOptions.Compiled), "$1top-en-gouw"),
        (new(@"\b([Ff])orce feedback\b", RegexOptions.Compiled), "$1ors fiedbek"),
        (new(@"\b([Ff])eedback\b", RegexOptions.Compiled), "$1iedbek"),
        (new(@"\b([Pp])ush(en|t)?\b", RegexOptions.Compiled), "$1oesj$2"),
        (new(@"\b([Ff])inish\b", RegexOptions.Compiled), "$1innisj"),
        (new(@"\b([Pp])ole[ -]?position\b", RegexOptions.Compiled), "$1ool pozisjun"),
        (new(@"\b([Pp])ole\b", RegexOptions.Compiled), "$1ool"),
        (new(@"\b([Kk])erb(s?)\b", RegexOptions.Compiled), "$1eurb$2"),
        (new(@"\b([Dd])ownforce\b", RegexOptions.Compiled), "$1aun-fors"),
        (new(@"\b([Ff])ull course yellow\b", RegexOptions.Compiled), "$1oel koors jello"),
    };

    /// <summary>"1 minute", "2 minutes"; Polish and Russian with their third form from five on.</summary>
    private static string Minutes(string number, string lang)
    {
        int n = int.Parse(number);
        var (one, more) = MinuteWords[lang];
        string word = n == 1 ? one : n >= 5 && lang == "ru" ? "минут" : n >= 5 && lang == "pl" ? "minut" : more;
        return $"{n} {word}";
    }

    public static string ForSupertonic(string text, string language)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string lang = language.Length >= 2 ? language[..2] : language;

        // A lap time reaches this as "1 minute 53.160" (ForSpeech, before this)
        if (SecondWords.ContainsKey(lang))
            text = NumberSeconds.Replace(text, m => $"{m.Groups[1].Value} {Seconds(m.Groups[1].Value, lang)}");

        if (DecimalWord.TryGetValue(lang, out var point))
            text = Decimal.Replace(text, m => $"{m.Groups[1].Value} {point} {m.Groups[2].Value}");

        return text;
    }

    private static string Seconds(string number, string lang)
    {
        var (one, more) = SecondWords[lang];
        bool whole = !number.Contains('.') && !number.Contains(',');
        if (!whole) return lang == "pl" ? "sekundy" : more;   // Polish: a fraction takes "sekundy" (Russian: "секунды")
        if (!long.TryParse(number, out var n)) return more;
        long last = n % 10, lastTwo = n % 100;
        if (lang == "ru")
            return last == 1 && lastTwo != 11 ? one : last is >= 2 and <= 4 && lastTwo is < 12 or > 14 ? more : "секунд";
        if (n == 1) return one;
        if (lang == "pl")
            return last is >= 2 and <= 4 && lastTwo is < 12 or > 14 ? "sekundy" : "sekund";
        return more;
    }
}
