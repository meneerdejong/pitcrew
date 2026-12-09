using System.Globalization;
using System.Text.RegularExpressions;
using PitCrewSharp.Core.Coaching;
using PitCrewSharp.Core.Setup;
using PitCrewSharp.Core.Strategy;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Maakt van Carlo's berichten (sleutels + waarden) een zin om uit te spreken.
///
/// De teksten komen uit de ResponseManager; hier worden de waarden
/// uitspreekbaar: een stop wordt "62 litres of fuel and a fresh pair of
/// softs", een kleine hoeveelheid "a splash of fuel", een setupwijziging
/// "soften the front anti-roll bar a click, it is on P2 now".
/// </summary>
public sealed class CarloPhrases
{
    private readonly ResponseManager _responses;

    public CarloPhrases(ResponseManager responses)
    {
        _responses = responses;
    }

    public string Text(CoachMessage message) =>
        Tidy(string.Join(" ", message.Phrases.Select(Format).Where(t => t.Length > 0)));

    public string Format(CoachPhrase phrase)
    {
        var template = Template(phrase.Key);
        if (string.IsNullOrEmpty(template)) return "";
        var args = phrase.Args.Select(Value).Cast<object>().ToArray();
        try
        {
            return L.Agree(Capitalize(string.Format(L.Culture, template, args)));
        }
        catch (FormatException)
        {
            System.Diagnostics.Debug.WriteLine($"[Carlo] tekst past niet: {phrase.Key} \"{template}\"");
            return "";
        }
    }

    private string Template(string key) => _responses.GetRandomResponseOrEnglish("Carlo", key);

    /// <summary>Een waarde zoals je hem uitspreekt.</summary>
    public string Value(object value) => value switch
    {
        Litres l => LitresText(l.Value),
        LitresPerLap l => PerLapText(l.Value),
        LapNumber n => L.Get("speech.lap_n", n.Value),
        LapCount c => LapsText(c.Value),
        StopWork w => WorkText(w),
        TyreSet t => TyreText(t.Kind),
        DriverName d => d.Value,
        Minutes m => L.Count("speech.minutes", MathF.Round(m.Value), MathF.Round(m.Value).ToString("0", L.Culture)),
        ChangeCount c => c.Value == 1 ? L.Get("speech.change_one") : L.Count("speech.changes", c.Value, Words(c.Value, "speech.changes")),
        StopCount c => c.Value == 1 ? L.Get("speech.stop_one") : L.Count("speech.stops", c.Value, Words(c.Value, "speech.stops")),
        RacePosition p => $"P{p.Value}",
        ChangeRef c => ChangeText(c.Change),
        TrafficRef t => t.Slower >= 2 ? L.Count("speech.traffic_many", t.Slower, Words(t.Slower, "speech.traffic_many"), t.SlowerClass)
                      : t.Slower == 1 ? L.Get("speech.traffic_one", t.SlowerClass)
                      : DriverNames.Surname(t.Rival ?? ""),
        SymptomRef s => SymptomText(s.Change),
        Percent p => L.Count("speech.percent", MathF.Round(p.Value), MathF.Round(p.Value).ToString("0", L.Culture)),
        Seconds s => CornerCoachPhrases.SecondsText(s.Value),
        LapTimeValue l => CornerCoachPhrases.LapTimeText(l.Value),
        float f => f.ToString("0.#", L.Culture),
        int i => Words(i),
        _ => value.ToString() ?? "",
    };

    public static string LitresText(float litres)
    {
        litres = MathF.Max(0f, litres);
        if (litres < 1f) return Litres(litres, "0.0");
        if (litres < 10f)
        {
            float half = MathF.Round(litres * 2) / 2;
            return half == 1f ? L.Get("speech.litre_one") : Litres(half, "0.#");
        }
        return Litres(litres, "0");
    }

    /// <summary>Verbruik per ronde: een decimaal, want daar gaat het om ("2.4 litres").</summary>
    public static string PerLapText(float litres)
    {
        litres = MathF.Max(0f, litres);
        return Litres(litres, litres < 1f ? "0.0#" : litres < 10f ? "0.0" : "0");
    }

    /// <summary>"62 litres", in the form the number as it is said asks for (Polish: 2 litry, 5 litrów, 1,5 litra).</summary>
    private static string Litres(float litres, string format)
    {
        var shown = litres.ToString(format, L.Culture);
        return L.Count("speech.litres", double.Parse(shown, L.Culture), shown);
    }

    public static string LapsText(float laps)
    {
        if (laps < 0.9f) return L.Get("speech.laps_less");
        int n = (int)MathF.Round(laps);
        return n == 1 ? L.Get("speech.lap_one") : L.Count("speech.laps", n, Words(n, "speech.laps"));
    }

    public static string TyreText(CompoundKind kind) => kind switch
    {
        CompoundKind.Soft => L.Get("speech.tyre_soft"),
        CompoundKind.Medium => L.Get("speech.tyre_medium"),
        CompoundKind.Hard => L.Get("speech.tyre_hard"),
        CompoundKind.Inter => L.Get("speech.tyre_inter"),
        CompoundKind.Wet => L.Get("speech.tyre_wet"),
        _ => L.Get("speech.tyre_fresh"),
    };

    /// <summary>
    /// Wat er bij de stop gebeurt. Weinig brandstof heet "a splash of fuel";
    /// bij een regenstop komen de banden eerst ("wets and a splash of fuel").
    /// </summary>
    public static string WorkText(StopWork w)
    {
        bool splash = w.Fuel > 0 && w.Fuel <= MathF.Max(6f, 2.5f * w.LitresPerLap);
        string fuel = w.Fuel <= 0 ? "" : splash ? L.Get("speech.fuel_splash") : L.Get("speech.fuel_of", LitresText(w.Fuel));
        string tyres = w.Tyres ? TyreText(w.Compound) : "";

        if (fuel.Length > 0 && tyres.Length > 0)
            return TyreCompounds.IsWet(w.Compound) || splash ? L.Get("speech.work_and", tyres, fuel) : L.Get("speech.work_and", fuel, tyres);
        if (fuel.Length > 0) return L.Get("speech.work_fuel_only", fuel);
        if (tyres.Length > 0) return L.Get("speech.work_tyres_only", tyres);
        return L.Get("speech.work_mandatory");
    }

    public string ChangeText(SetupChange c)
    {
        var key = $"ce_do_{c.Param.ToString().ToLowerInvariant()}_{(c.Direction == Adjust.Up ? "up" : "down")}";
        var action = SafeFormat(Template(key), AxleWord(c.Axle));
        if (!string.IsNullOrEmpty(c.Current))
        {
            var now = SafeFormat(Template("ce_now_at"), c.Current);
            if (now.Length > 0) action += ", " + now;
        }
        return Tidy(action);
    }

    public string SymptomText(SetupChange c)
    {
        var key = $"ce_why_{c.Why.ToString().ToLowerInvariant()}";
        var evidence = MathF.Round(c.Evidence).ToString("0", CultureInfo.InvariantCulture);

        // Waar het gebeurt, met de bochten zoals Jack ze noemt: "the rear touches the ground at Turn 3 and Turn 16".
        if (Places(c.Spots) is { } places && Template(key + "_at") is { Length: > 0 } at)
            return Tidy(SafeFormat(at, AxleWord(c.Axle), evidence, places));
        return Tidy(SafeFormat(Template(key), AxleWord(c.Axle), evidence));
    }

    /// <summary>
    /// De naam van de plek op deze afstand van de lijn (meters), of null. De app geeft hier Jacks bochten door, zodat Carlo
    /// dezelfde nummers en namen gebruikt.
    /// </summary>
    public Func<float, string?>? PlaceName { get; set; }

    private string? Places(IReadOnlyList<float> spots)
    {
        if (spots.Count == 0 || PlaceName == null) return null;
        // In de volgorde van de ronde, zoals de coureur ze tegenkomt.
        var names = spots.OrderBy(d => d).Select(PlaceName).Where(n => !string.IsNullOrEmpty(n)).Distinct().Take(3).ToList();
        if (names.Count == 0) return null;
        string text = names[^1]!;
        if (names.Count >= 2)
            text = L.Get("speech.work_and", string.Join(", ", names.Take(names.Count - 1)), names[^1]!);
        return text;
    }

    /// <summary>Voor het scherm: wat Carlo nakeek en goed vond.</summary>
    public string CheckText(SetupCheck c) => Capitalize(Tidy(c.Area switch
    {
        CheckArea.Tyres => SafeFormat(Template("ce_ok_tyres"), Words((int)MathF.Round(c.A)), Words((int)MathF.Round(c.B)), Words((int)MathF.Round(c.C))),
        CheckArea.Brakes => SafeFormat(Template("ce_ok_brakes"), Words((int)(MathF.Round(c.A / 10) * 10)), Words((int)(MathF.Round(c.B / 10) * 10))),
        _ => Template("ce_ok_balance"),
    }));

    /// <summary>Voor het scherm: de wijziging als één regel.</summary>
    public string Describe(SetupChange c) => Capitalize(ChangeText(c));

    /// <summary>Voor het scherm: de reden als één regel.</summary>
    public string Reason(SetupChange c) => Capitalize(SymptomText(c));

    private static string AxleWord(Axle a) => a switch
    {
        Axle.Front => L.Get("speech.axle_front"),
        Axle.Rear => L.Get("speech.axle_rear"),
        _ => "",
    };

    private static string SafeFormat(string template, params object[] args)
    {
        if (string.IsNullOrEmpty(template)) return "";
        try { return L.Agree(string.Format(L.Culture, template, args)); }
        catch (FormatException) { return ""; }
    }

    /// <summary>Dubbele spaties (een lege as) en een punt achter een punt weghalen.</summary>
    private static string Tidy(string text)
    {
        text = Regex.Replace(text, @"\s{2,}", " ");
        text = Regex.Replace(text, @"\s+([.,:!?])", "$1");
        text = Regex.Replace(text, @"([.!?])\.", "$1");
        return text.Trim();
    }

    private static string Capitalize(string text)
    {
        var chars = text.ToCharArray();
        bool start = true;
        for (int i = 0; i < chars.Length; i++)
        {
            if (start && char.IsLetter(chars[i])) { chars[i] = char.ToUpperInvariant(chars[i]); start = false; }
            else if (chars[i] is '.' or '!' or '?') start = true;
            else if (!char.IsWhiteSpace(chars[i])) start = false;
        }
        return new string(chars);
    }

    /// <param name="forKey">The counted text the word goes into, for a language whose number words follow the noun's gender.</param>
    public static string Words(int n, string? forKey = null) => n is >= 0 and <= 10
        ? L.Get(L.NumberKey(n, forKey))
        : n.ToString(L.Culture);
}
