using System.Globalization;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Maakt van een coachbericht (sleutels + waarden) een zin om uit te spreken.
///
/// De teksten komen uit de ResponseManager (en daarmee uit de vertalingen);
/// hier worden de waarden uitspreekbaar: 0,3 s wordt "three tenths", een
/// bocht wordt "turn 5, the slow right-hander after the long straight".
///
/// Een bericht krijgt één keer een tekst: de variant wordt onthouden, zodat de
/// aanwijzing die vooraf is ingesproken dezelfde is als die in beeld komt.
/// </summary>
public sealed class CornerCoachPhrases
{
    private readonly ResponseManager _responses;
    /// <summary>Per message the text of each phrase, made once: the variant picked when the message was queued (to know how
    /// long it takes) is the one said, also when CornerCoachVoice takes a phrase out before saying it.</summary>
    private readonly Dictionary<int, List<(CoachPhrase Phrase, string Text)>> _texts = new();
    private readonly Queue<int> _order = new();
    private string _cachedLang = "";

    public CornerCoachPhrases(ResponseManager responses)
    {
        _responses = responses;
    }

    public string Text(CoachMessage message)
    {
        lock (_texts)
        {
            if (_cachedLang != _responses.CurrentLanguage)
            {
                _texts.Clear();
                _order.Clear();
                _cachedLang = _responses.CurrentLanguage;
            }
            if (!_texts.TryGetValue(message.Id, out var parts))
            {
                _texts[message.Id] = parts = new List<(CoachPhrase, string)>();
                _order.Enqueue(message.Id);
                while (_order.Count > 200) _texts.Remove(_order.Dequeue());
            }
            // The phrases the message has now, each in the words it got the first time. Rendering the whole message again
            // after a phrase was taken out picked every variant anew, and the one said was always the other one: "Too much
            // throttle too early on the exit" each time (Donington race replay, 21 October).
            var texts = new List<string>();
            foreach (var phrase in message.Phrases)
            {
                int i = parts.FindIndex(p => ReferenceEquals(p.Phrase, phrase));
                if (i < 0)
                {
                    parts.Add((phrase, Format(phrase)));
                    i = parts.Count - 1;
                }
                if (parts[i].Text.Length > 0) texts.Add(parts[i].Text);
            }
            return string.Join(" ", texts);
        }
    }

    public string CueText(CueWord word) => Template("cc_cue_" + word switch
    {
        CueWord.Three => "three",
        CueWord.Two => "two",
        CueWord.One => "one",
        CueWord.Brake => "brake",
        CueWord.TurnIn => "turnin",
        CueWord.Power => "power",
        CueWord.Flat => "flat",
        CueWord.Lift => "lift",
        _ => "brake",
    });

    public string Format(CoachPhrase phrase)
    {
        var template = Template(phrase.Key);
        if (string.IsNullOrEmpty(template)) return "";
        // A track guide note that has no text in this language: the phrase is left out, not said half
        if (phrase.Args.Any(a => a is GuideNote) && phrase.Args.Select(Value).Any(v => v.Length == 0)) return "";
        var args = phrase.Args.Select(Value).Cast<object>().ToArray();
        try
        {
            return L.Agree(CapitalizeSentences(string.Format(L.Culture, template, args)));
        }
        catch (FormatException)
        {
            System.Diagnostics.Debug.WriteLine($"[CornerCoach] tekst past niet: {phrase.Key} \"{template}\"");
            return "";
        }
    }

    private string Template(string key) => _responses.GetRandomResponseOrEnglish("Jack", key);

    /// <summary>Een waarde zoals je hem uitspreekt.</summary>
    public static string Value(object value) => value switch
    {
        TurnRef t => t.Short ? ShortName(t.Turn) : Describe(t.Turn, t.Map),
        Meters m => MetersText(m.Value),
        Percent p => L.Count("speech.percent", MathF.Round(p.Value), MathF.Round(p.Value).ToString("0", L.Culture)),
        Kph k => L.Count("speech.kph", Math.Max(1, MathF.Round(k.Value)), Math.Max(1, MathF.Round(k.Value)).ToString("0", L.Culture)),
        Seconds s => SecondsText(s.Value),
        GearNo g => Ordinal(g.Value),
        LapTimeValue l => LapTimeText(l.Value),
        PitCrewSharp.Core.Strategy.RacePosition p => $"P{p.Value}",
        GuideNote g => TrackGuides.Note(g.Track, g.Variation, g.Corner, g.Field, LocalizationService.Instance.CurrentLanguage) ?? "",
        Times n => n.Value switch { 1 => L.Get("speech.once"), 2 => L.Get("speech.twice"), _ => L.Count("speech.times", n.Value, Words(n.Value, "speech.times")) },
        float f => f.ToString("0.#", L.Culture),
        _ => value.ToString() ?? "",
    };

    public static string ShortName(TrackTurn turn) =>
        !string.IsNullOrEmpty(turn.Name) ? turn.Name! : L.Get("speech.turn_short", turn.Label);

    /// <summary>
    /// Een bocht zo beschreven dat je hem terugvindt zonder te tellen: naam als
    /// die er is, anders het nummer met wat voor bocht het is en waar hij ligt.
    /// </summary>
    public static string Describe(TrackTurn turn, TrackCornerMap map)
    {
        string what;
        if (turn.GroupSize >= 2)
        {
            what = turn.GroupPart == 1 ? L.Get("speech.chicane_first")
                 : turn.GroupSize == 2 ? L.Get("speech.chicane_second")
                 : turn.GroupPart == turn.GroupSize ? L.Get("speech.chicane_exit")
                 : L.Get("speech.chicane_middle");
        }
        else
        {
            string side = turn.Left ? "left" : "right";
            what = turn.Kind switch
            {
                TurnKind.Hairpin => L.Get("speech.hairpin_" + side),
                TurnKind.Slow => L.Get("speech.slow_" + side),
                TurnKind.Medium => L.Get("speech.medium_" + side),
                _ when turn.Flat && turn.AngleDeg < 45 => L.Get("speech.kink_" + side),
                _ => L.Get("speech.fast_" + side),
            };
        }
        bool secondOfPair = turn.GroupPart > 1;

        // Waar ligt hij: na een lang recht stuk, of als eerste na de lijn.
        string where = "";
        var before = map.Previous(turn);
        float straight = map.Forward(before.End, turn.Start);
        if (turn.Label == 1) where = " " + L.Get("speech.after_line");
        else if (straight >= 600 && !secondOfPair) where = " " + L.Get("speech.after_straight");

        string number = L.Get("speech.turn_lower", turn.Label);
        if (!string.IsNullOrEmpty(turn.Name)) return $"{turn.Name}, {number}";
        return $"{number}, {what}{where}";
    }

    public static string MetersText(float m)
    {
        m = MathF.Abs(m);
        float said = m < 5 ? MathF.Round(m * 2) / 2 : m < 20 ? MathF.Round(m) : MathF.Round(m / 5) * 5;
        return L.Count("speech.meters", said, said.ToString("0.#", L.Culture));
    }

    public static string SecondsText(float s)
    {
        s = MathF.Abs(s);
        if (s < 0.075f) return L.Get("speech.half_tenth");
        if (s < 0.95f)
        {
            int tenths = (int)MathF.Round(s * 10);
            return tenths <= 1 ? L.Get("speech.one_tenth") : L.Count("speech.tenths", tenths, Words(tenths, "speech.tenths"));
        }
        // Said with a decimal ("1.0 seconds"): in Polish a number with a decimal takes the fraction form
        return L.Count("speech.seconds", s + 0.01, s.ToString("0.0", L.Culture));
    }

    public static string LapTimeText(float s)
    {
        if (s <= 0) return "";
        int min = (int)(s / 60);
        float sec = s - min * 60;
        return min > 0
            ? $"{min}:{sec.ToString("00.0", L.Culture)}"
            : sec.ToString("0.0", L.Culture);
    }

    private static string Words(int n, string? forKey = null) => n is >= 2 and <= 9
        ? L.Get(L.NumberKey(n, forKey))
        : n.ToString(L.Culture);

    /// <summary>A gear as spoken in the coach's language ("third").</summary>
    public static string GearWord(int gear) => Ordinal(gear);

    private static string Ordinal(int n) => n is >= 1 and <= 8
        ? L.Get("speech.ord." + n)
        : L.Get("speech.ord.n", n);

    /// <summary>Hoofdletter aan het begin van elke zin, ook als een bochtnaam de zin begint.</summary>
    internal static string CapitalizeSentences(string s)
    {
        var chars = s.ToCharArray();
        bool start = true;
        for (int i = 0; i < chars.Length; i++)
        {
            if (start && char.IsLetter(chars[i])) { chars[i] = char.ToUpperInvariant(chars[i]); start = false; }
            else if (chars[i] is '.' or '!' or '?') start = true;
            else if (!char.IsWhiteSpace(chars[i])) start = false;
        }
        return new string(chars);
    }

    /// <summary>Hoe lang uitspreken ongeveer duurt, voor als er nog geen geluid is.</summary>
    public static float EstimateSeconds(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        int words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        int pauses = text.Count(c => c is '.' or '!' or '?' or ',');
        return words * 0.34f + pauses * 0.18f + 0.2f;
    }
}
