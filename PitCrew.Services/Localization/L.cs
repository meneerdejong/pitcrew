namespace PitCrewSharp.Services.Localization;

/// <summary>
/// Static shorthand for localized strings. Usage: L.Get("ui.status.loading")
/// </summary>
public static class L
{
    public static string Get(string key) => LocalizationService.Instance.Get(key);
    public static string Get(string key, params object?[] args) => LocalizationService.Instance.Get(key, args);
    public static string Lang => LocalizationService.Instance.CurrentLanguage;
    public static System.Globalization.CultureInfo Culture => LocalizationService.Instance.Culture;

    /// <summary>
    /// A counted text in the form its number asks for. Most of the app's languages have one form for "more than one"
    /// (the key itself; "one" has keys of its own in the code). Polish has three: 2-4, 22-24, ... take key_few
    /// ("2 litry"), the other whole numbers the key itself ("5 litrów"), a fraction key_frac ("1,5 litra"). Russian has
    /// the same three, and one more: 21, 31, 101, ... take key_one ("21 литр", where Polish says "21 litrów"). A language
    /// file without those forms gets the key.
    /// </summary>
    public static string Count(string key, double n, params object?[] args)
    {
        var form = PluralForm(Lang, n);
        if (form != null && LocalizationService.Instance.HasOwn(key + form)) key += form;
        return Get(key, args);
    }

    private static string? PluralForm(string lang, double n)
    {
        if (lang is not ("pl" or "ru")) return null;
        if (Math.Abs(n - Math.Round(n)) > 1e-6) return "_frac";
        long i = (long)Math.Abs(Math.Round(n));
        if (lang == "ru" && i % 10 == 1 && i % 100 != 11) return "_one";
        return i % 10 is >= 2 and <= 4 && i % 100 is < 12 or > 14 ? "_few" : null;
    }

    /// <summary>
    /// The key of the number word for a counted text: "speech.num.2", or "speech.num.2_f" when the language marks the
    /// text's noun as feminine (key_fem in its file) and has a feminine word for the number (Polish "dwie zmiany",
    /// against "dwa okrążenia").
    /// </summary>
    public static string NumberKey(int n, string? forKey)
    {
        var plain = "speech.num." + n;
        if (forKey == null) return plain;
        var service = LocalizationService.Instance;
        return service.HasOwn(forKey + "_fem") && service.HasOwn(plain + "_f") ? plain + "_f" : plain;
    }

    /// <summary>
    /// A filled-in coach line with its counted nouns in the form the number in front of them asks for. Polish and
    /// Russian coach lines are written with the form for five and up ("{0} okrążeń", "{0} кругов"); this makes
    /// "1 okrążenie", "3 okrążenia", "5 okrążeń" and "2,5 okrążenia" of them (Russian also "21 круг"), so a template
    /// does not need a variant per number. A noun that is already right stays as it is, so filling a text twice does no
    /// harm. Other languages get the text unchanged.
    /// </summary>
    public static string Agree(string text)
    {
        var lang = Lang;
        if (lang is not ("pl" or "ru") || string.IsNullOrEmpty(text)) return text;
        var nouns = lang == "ru" ? RussianNouns : PolishNouns;
        return PolishCounted.Replace(text, m =>
        {
            var noun = m.Groups[3].Value;
            if (!nouns.TryGetValue(noun.ToLowerInvariant(), out var forms)) return m.Value;
            var number = m.Groups[1].Value;
            string form;
            if (number.Contains(',') || number.Contains('.')) form = forms.Frac;
            else if (!long.TryParse(number, out var n)) return m.Value;
            else form = PluralForm(lang, n) switch
            {
                "_one" => forms.One,
                "_few" => forms.Few,
                _ => n == 1 ? forms.One : noun,
            };
            if (char.IsUpper(noun[0])) form = char.ToUpperInvariant(form[0]) + form[1..];
            return number + m.Groups[2].Value + form;
        });
    }

    private static readonly System.Text.RegularExpressions.Regex PolishCounted =
        new(@"(?<![\d.,])(\d+(?:[.,]\d+)?)(\s+)(\p{L}+)", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Form for five and up → (one, two to four, fraction).</summary>
    private static readonly Dictionary<string, (string One, string Few, string Frac)> PolishNouns = new()
    {
        ["okrążeń"] = ("okrążenie", "okrążenia", "okrążenia"),
        ["litrów"] = ("litr", "litry", "litra"),
        ["stopni"] = ("stopień", "stopnie", "stopnia"),
        ["sekund"] = ("sekunda", "sekundy", "sekundy"),
        ["minut"] = ("minuta", "minuty", "minuty"),
        ["godzin"] = ("godzina", "godziny", "godziny"),
        ["metrów"] = ("metr", "metry", "metra"),
        ["kilometrów"] = ("kilometr", "kilometry", "kilometra"),
        ["milimetrów"] = ("milimetr", "milimetry", "milimetra"),
        ["kilogramów"] = ("kilogram", "kilogramy", "kilograma"),
        ["barów"] = ("bar", "bary", "bara"),
        ["aut"] = ("auto", "auta", "auta"),
        ["kół"] = ("koło", "koła", "koła"),
        ["opon"] = ("opona", "opony", "opony"),
        ["pozycji"] = ("pozycja", "pozycje", "pozycji"),
        ["miejsc"] = ("miejsce", "miejsca", "miejsca"),
        ["zakrętów"] = ("zakręt", "zakręty", "zakrętu"),
        ["punktów"] = ("punkt", "punkty", "punktu"),
        ["postojów"] = ("postój", "postoje", "postoju"),
        ["zmian"] = ("zmiana", "zmiany", "zmiany"),
        ["kliknięć"] = ("kliknięcie", "kliknięcia", "kliknięcia"),
        ["klas"] = ("klasa", "klasy", "klasy"),
        ["kierowców"] = ("kierowca", "kierowcy", "kierowcy"),
        ["dziesiątych"] = ("dziesiąta", "dziesiąte", "dziesiątej"),
        ["setnych"] = ("setna", "setne", "setnej"),
        ["razy"] = ("raz", "razy", "razy"),
    };

    /// <summary>Russian: form for five and up → (one, also 21, 31, ...; two to four; fraction).</summary>
    private static readonly Dictionary<string, (string One, string Few, string Frac)> RussianNouns = new()
    {
        ["кругов"] = ("круг", "круга", "круга"),
        ["литров"] = ("литр", "литра", "литра"),
        ["градусов"] = ("градус", "градуса", "градуса"),
        ["секунд"] = ("секунда", "секунды", "секунды"),
        ["минут"] = ("минута", "минуты", "минуты"),
        ["часов"] = ("час", "часа", "часа"),
        ["метров"] = ("метр", "метра", "метра"),
        ["километров"] = ("километр", "километра", "километра"),
        ["миллиметров"] = ("миллиметр", "миллиметра", "миллиметра"),
        ["килограммов"] = ("килограмм", "килограмма", "килограмма"),
        ["бар"] = ("бар", "бара", "бара"),
        ["машин"] = ("машина", "машины", "машины"),
        ["автомобилей"] = ("автомобиль", "автомобиля", "автомобиля"),
        ["колёс"] = ("колесо", "колеса", "колеса"),
        ["шин"] = ("шина", "шины", "шины"),
        ["позиций"] = ("позиция", "позиции", "позиции"),
        ["мест"] = ("место", "места", "места"),
        ["поворотов"] = ("поворот", "поворота", "поворота"),
        ["очков"] = ("очко", "очка", "очка"),
        ["пит-стопов"] = ("пит-стоп", "пит-стопа", "пит-стопа"),
        ["остановок"] = ("остановка", "остановки", "остановки"),
        ["смен"] = ("смена", "смены", "смены"),
        ["щелчков"] = ("щелчок", "щелчка", "щелчка"),
        ["кликов"] = ("клик", "клика", "клика"),
        ["классов"] = ("класс", "класса", "класса"),
        ["пилотов"] = ("пилот", "пилота", "пилота"),
        ["гонщиков"] = ("гонщик", "гонщика", "гонщика"),
        ["десятых"] = ("десятая", "десятых", "десятых"),
        ["сотых"] = ("сотая", "сотых", "сотых"),
        ["раз"] = ("раз", "раза", "раза"),
        ["процентов"] = ("процент", "процента", "процента"),
        ["обгонов"] = ("обгон", "обгона", "обгона"),
        ["трюков"] = ("трюк", "трюка", "трюка"),
    };
}
