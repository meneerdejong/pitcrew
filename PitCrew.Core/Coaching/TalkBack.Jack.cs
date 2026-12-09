using System.Text.RegularExpressions;

namespace PitCrewSharp.Core.Coaching;

/// <summary>Which corner the driver wants to practise.</summary>
public enum CornerAskKind
{
    /// <summary>"Another corner", "something else", "skip this one": Jack picks the next.</summary>
    Another,
    /// <summary>"Turn 5", "the fifth corner": <see cref="CornerAsk.Number"/> as Jack says it (the circuit's number).</summary>
    Turn,
    First,
    Last,
    /// <summary>"The hairpin": the track's only hairpin.</summary>
    Hairpin,
    /// <summary>A name ("Eau Rouge", "the Corkscrew"): looked for in <see cref="CornerAsk.Words"/> among the map's names.</summary>
    Named,
}

/// <param name="Words">What was said (normalised), for a corner by its name.</param>
public sealed record CornerAsk(CornerAskKind Kind, int? Number = null, string Words = "");

/// <summary>
/// Talking to Jack (the owner, 23 October 2026: "I want to be able to tell Jack that I want to practice a different corner. Or
/// that there was traffic blocking me"):
///
///  - a corner to practise: another one ("I want to practise a different corner", "skip this one"), or one named by its number
///    ("let's work on turn 5", "the fifth corner"), as the first or last corner, the hairpin, or by its name ("Eau Rouge");
///  - traffic: "there was traffic", "I got held up", "I had to let him by". The corners just driven do not count.
///
/// Both come before the note veto, as the setup facts do: "I want to..." is how a driver asks for a corner, and "there was
/// traffic" is said in the past. A sentence that talks about the coaches ("Jack said traffic but there was none") or says
/// there was none ("there was no car in the neighbourhood", a voice note of 23 October) stays a note.
/// </summary>
public static partial class TalkBack
{
    /// <summary>A corner request or a traffic report may be this long.</summary>
    public const int MaxJackWords = 14;
    /// <summary>A bare corner without a verb ("turn five") only when this short: longer, it starts a note.</summary>
    private const int MaxBareCornerWords = 3;

    private sealed class JackWords
    {
        /// <summary>Another corner, whatever it is.</summary>
        public required Regex Another { get; init; }
        /// <summary>A verb of practising or switching ("work on", "oefenen", "travailler"): with a corner, a request.</summary>
        public required Regex Practice { get; init; }
        /// <summary>One word for a corner ("turn", "bocht"), before its number.</summary>
        public required Regex CornerWord { get; init; }
        /// <summary>The numbers one to twenty as words, in order.</summary>
        public string[] Numbers { get; init; } = Array.Empty<string>();
        /// <summary>The ordinals first to twentieth before the corner word, in order (a pattern each, for the forms).</summary>
        public string[] Ordinals { get; init; } = Array.Empty<string>();
        public required Regex First { get; init; }
        public required Regex Last { get; init; }
        public required Regex Hairpin { get; init; }
        /// <summary>At the end of a bare corner: "turn five instead".</summary>
        public required Regex Instead { get; init; }
        public required Regex Traffic { get; init; }
        /// <summary>There was none, it did not get in the way: a remark, not a report.</summary>
        public required Regex NoTraffic { get; init; }
        /// <summary>About what a coach said or did: a note.</summary>
        public required Regex Veto { get; init; }
        /// <summary>
        /// About another car ("that slow car is in the pit", 23 October, about the spotter's "slow car ahead"): a note, also when
        /// a word in it sounds like a question for Carlo ("pit").
        /// </summary>
        public Regex? AboutOtherCar { get; init; }
    }

    /// <summary>The sentence is about another car on the track: no question for Carlo.</summary>
    private static bool AboutOtherCar(string rest, string lang) =>
        JackVocabulary.TryGetValue(Base(lang), out var v) && v.AboutOtherCar?.IsMatch(rest) == true;

    private static Regex Ordinals(string[] forms) => R(@"\b(" + string.Join("|", forms) + @")\b");

    private static readonly Dictionary<string, JackWords> JackVocabulary = new()
    {
        ["en"] = new JackWords
        {
            Another = R(@"\b(another|a different|different|other|new|next) (corner|turn|bend|one)\b|\bsomething (else|different)\b|\bskip (this|that|it)( corner| one| turn)?\b|\b(enough of|forget|leave|park) (this|that) (corner|one|turn)\b|^(lets )?move on$"),
            Practice = R(@"\b(practi[cs]e|practi[cs]ing|work on|working on|focus on|train|drill|switch to|move (on )?to|go (to|for)|try|do|look at|have a go at)\b"),
            CornerWord = R(@"^(turn|corner|bend|curve|t)$"),
            Numbers = new[] { "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen", "twenty" },
            Ordinals = new[] { "first", "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth", "ninth", "tenth", "eleventh", "twelfth", "thirteenth", "fourteenth", "fifteenth", "sixteenth", "seventeenth", "eighteenth", "nineteenth", "twentieth" },
            First = R(@"\b(first|opening) (corner|turn|bend)\b"),
            Last = R(@"\b(last|final) (corner|turn|bend)\b"),
            Hairpin = R(@"\bhairpins?\b"),
            Instead = R(@"\b(instead|next|now)$"),
            // Not "slow car" alone: "that slow car is in the pit" was about the spotter's call, not traffic (23 October)
            Traffic = R(@"\b(traffic|blocked|block|held (me )?up|holding me up|in (my|the) way|stuck behind|backmarkers?|lapped cars?|blue flags?|baulked|impeded)\b|\b(let|letting) (him|her|them|someone|somebody|a car|the car|it|that car) (by|past|through|go)\b|\b(car|guy) (in front|ahead)( of me)? (was|is) (slow|braking early)\b"),
            NoTraffic = R(@"\b(no|not|didnt|wasnt|never|without|nobody|none|hardly)\b"),
            Veto = R(@"\b(said|says|saying|told|tells|telling|wrong|incorrect|why|bug|should have|shouldnt|keeps? (saying|telling)|dont (say|tell)|stop (saying|telling)|every lap|each lap|always)\b"),
            AboutOtherCar = R(@"\bslow cars?\b|\b(car|he|she|it) (is|was|went) in the pits?\b"),
        },
        ["nl"] = new JackWords
        {
            Another = R(@"\b(een )?(andere|volgende|nieuwe) (bocht|corner|turn)\b|\biets anders\b|\b(sla|skip) (deze|die|dit|het)( bocht)? over\b|\bskip (deze|die) bocht\b|\b(genoeg|klaar) (van|met) (deze|die) bocht\b|\bdoor naar (de )?volgende\b|^volgende( bocht)?$"),
            Practice = R(@"\b(oefenen|oefen|trainen|werken|werk aan|focussen op|focus op|doen|proberen|aanpakken|pakken|overstappen naar|over naar)\b"),
            CornerWord = R(@"^(bocht|corner|turn|t)$"),
            Numbers = new[] { "een", "twee", "drie", "vier", "vijf", "zes", "zeven", "acht", "negen", "tien", "elf", "twaalf", "dertien", "veertien", "vijftien", "zestien", "zeventien", "achttien", "negentien", "twintig" },
            Ordinals = new[] { "eerste", "tweede", "derde", "vierde", "vijfde", "zesde", "zevende", "achtste", "negende", "tiende", "elfde", "twaalfde", "dertiende", "veertiende", "vijftiende", "zestiende", "zeventiende", "achttiende", "negentiende", "twintigste" },
            First = R(@"\beerste bocht\b"),
            Last = R(@"\blaatste bocht\b"),
            Hairpin = R(@"\bhaarspeld\w*"),
            Instead = R(@"\b(in plaats daarvan|nu|als volgende)$"),
            Traffic = R(@"\b(verkeer|geblokkeerd|blokkeerde|opgehouden|hield me op|in de weg|zat (vast )?achter|achterblijvers?|blauwe vlag|gedubbeld|dubbeld)\b|\b(liet|laten|moest) \w+( \w+)? (voorbij|erdoor|langs|passeren)\b"),
            NoTraffic = R(@"\b(geen|niet|niks|nooit|zonder|nauwelijks)\b"),
            Veto = R(@"\b(zei|zegt|zeggen|gezegd|vertelde|verkeerd|fout|klopt niet|waarom|bug|blijft (zeggen|roepen)|elke ronde|iedere ronde|steeds|altijd)\b"),
            AboutOtherCar = R(@"\blangzame auto\b|\b(auto|hij|ze) (staat|stond|zit|zat|reed|rijdt) in de pits?\b"),
        },
        ["de"] = new JackWords
        {
            Another = R(@"\b(eine |ne |die )?(andere|nachste|neue) (kurve|ecke|kehre)\b|\b(etwas|was) anderes\b|\buberspring\w*|\b(genug|schluss) (von|mit) (dieser|der) kurve\b|\bweiter zur nachsten\b|^nachste( kurve)?$"),
            Practice = R(@"\b(uben|ube|trainieren|arbeiten an|machen|probieren|versuchen|konzentrieren|fokussieren|nehmen|wechseln zu|vornehmen)\b"),
            CornerWord = R(@"^(kurve|ecke|kehre|turn|t)$"),
            Numbers = new[] { "eins", "zwei", "drei", "vier", "funf", "sechs", "sieben", "acht", "neun", "zehn", "elf", "zwolf", "dreizehn", "vierzehn", "funfzehn", "sechzehn", "siebzehn", "achtzehn", "neunzehn", "zwanzig" },
            Ordinals = new[] { "erste[nrms]?", "zweite[nrms]?", "dritte[nrms]?", "vierte[nrms]?", "funfte[nrms]?", "sechste[nrms]?", "siebte[nrms]?", "achte[nrms]?", "neunte[nrms]?", "zehnte[nrms]?", "elfte[nrms]?", "zwolfte[nrms]?", "dreizehnte[nrms]?", "vierzehnte[nrms]?", "funfzehnte[nrms]?", "sechzehnte[nrms]?", "siebzehnte[nrms]?", "achtzehnte[nrms]?", "neunzehnte[nrms]?", "zwanzigste[nrms]?" },
            First = R(@"\berste\w* kurve\b"),
            Last = R(@"\bletzte\w* kurve\b"),
            Hairpin = R(@"\b(haarnadel\w*|spitzkehre\w*)"),
            Instead = R(@"\b(stattdessen|jetzt|als nachstes)$"),
            Traffic = R(@"\b(verkehr|blockiert\w*|aufgehalten|im weg|hing hinter|nachzugler\w*|blaue flagge|vorbeilassen|vorbei lassen|vorbeigelassen|uberrundet\w*|behindert)\b"),
            NoTraffic = R(@"\b(kein\w*|nicht|nie|ohne|kaum|niemand)\b"),
            Veto = R(@"\b(gesagt|sagt|sagte|meinte|falsch|stimmt nicht|warum|wieso|bug|immer wieder|standig|jede runde)\b"),
            AboutOtherCar = R(@"\blangsame\w* (auto|wagen)\b|\b(auto|wagen|er) (ist|war|fahrt|fuhr) in der box\b"),
        },
        ["fr"] = new JackWords
        {
            Another = R(@"\b(un |l)?autre virage\b|\blautre virage\b|\bvirage suivant\b|\bprochain virage\b|\bautre chose\b|\bchang\w* de virage\b|\bpass\w* au suivant\b|\bsaut\w* ce virage\b|\bnouveau virage\b"),
            Practice = R(@"\b(travailler|travaille|travaillons|bosser|entrainer|mentrainer|pratiquer|faire|essayer|passer a|passons a|concentrer sur|concentrons|aller a)\b"),
            CornerWord = R(@"^(virage|courbe|turn|t)$"),
            Numbers = new[] { "un", "deux", "trois", "quatre", "cinq", "six", "sept", "huit", "neuf", "dix", "onze", "douze", "treize", "quatorze", "quinze", "seize", "dix sept", "dix huit", "dix neuf", "vingt" },
            Ordinals = new[] { "premier|premiere", "deuxieme|second", "troisieme", "quatrieme", "cinquieme", "sixieme", "septieme", "huitieme", "neuvieme", "dixieme", "onzieme", "douzieme", "treizieme", "quatorzieme", "quinzieme", "seizieme", "dix septieme", "dix huitieme", "dix neuvieme", "vingtieme" },
            First = R(@"\bpremier virage\b"),
            Last = R(@"\bdernier virage\b"),
            Hairpin = R(@"\bepingle\w*"),
            Instead = R(@"\b(a la place|maintenant|ensuite)$"),
            Traffic = R(@"\b(trafic|circulation|bloque|bloquee|gene|genee|ma gene|coince\w* derriere|retarde|drapeau bleu|retardataires?|laisser passer|laisse passer|double par|dans les pattes|ralenti par)\b"),
            NoTraffic = R(@"\b(pas de (trafic|voiture|circulation)|aucun\w*|jamais|sans|personne|pas gene|ne ma pas)\b"),
            Veto = R(@"\b(dit|disait|a dit|faux|fausse|pourquoi|bug|chaque tour|tous les tours|toujours|arrete de)\b"),
            AboutOtherCar = R(@"\bvoiture lente\b|\b(voiture|elle|il) (est|etait) (aux|dans les) stands\b"),
        },
        ["es"] = new JackWords
        {
            Another = R(@"\botra curva\b|\b(la )?(siguiente|proxima) curva\b|\botra cosa\b|\bcambi\w* de curva\b|\bsalt\w* (esta|esa) curva\b|\bnueva curva\b|\bpasemos a otra\b"),
            Practice = R(@"\b(practicar|practiquemos|trabajar|trabajemos|entrenar|entrenemos|hacer|hagamos|probar|probemos|centrarnos|centremonos|enfocarnos|vamos a|pasar a|pasemos a)\b"),
            CornerWord = R(@"^(curva|giro|turn|t)$"),
            Numbers = new[] { "uno", "dos", "tres", "cuatro", "cinco", "seis", "siete", "ocho", "nueve", "diez", "once", "doce", "trece", "catorce", "quince", "dieciseis", "diecisiete", "dieciocho", "diecinueve", "veinte" },
            Ordinals = new[] { "primera|primer|primero", "segunda|segundo", "tercera|tercer|tercero", "cuarta|cuarto", "quinta|quinto", "sexta|sexto", "septima|septimo", "octava|octavo", "novena|noveno", "decima|decimo" },
            First = R(@"\bprimera curva\b"),
            Last = R(@"\bultima curva\b"),
            Hairpin = R(@"\bhorquilla\w*"),
            Instead = R(@"\b(en su lugar|ahora|mejor)$"),
            Traffic = R(@"\b(trafico|bloquea\w*|bloque\w*|me (bloqueo|tapo|freno|estorbo|cerro)|estorb\w*|atascad\w* detras|bandera azul|doblad\w*|dejar pasar|deje pasar|me retraso)\b|\ben (el|mi) camino\b"),
            NoTraffic = R(@"\b(no habia|sin|nunca|ningun\w*|nadie|no me (estorbo|molesto|freno|bloqueo))\b"),
            Veto = R(@"\b(dijo|dice|dijiste|dicho|falso|incorrect\w*|equivocad\w*|por que|porque|bug|cada vuelta|siempre|deja de)\b"),
            AboutOtherCar = R(@"\bcoche lento\b|\b(coche|el|ella) (esta|estaba) en (los )?boxes\b"),
        },
        ["it"] = new JackWords
        {
            Another = R(@"\b(un )?altra curva\b|\bunaltra curva\b|\b(la )?(prossima|successiva) curva\b|\bqualcos ?altro\b|\bcambia\w* curva\b|\bsalt\w* (questa|quella) curva\b|\bnuova curva\b"),
            Practice = R(@"\b(allenare|alleniamo|allenarmi|provare|proviamo|lavorare|lavoriamo|esercitare|esercitarmi|fare|facciamo|concentrarci|concentriamoci|passare a|passiamo a|andiamo a)\b"),
            CornerWord = R(@"^(curva|turn|t)$"),
            Numbers = new[] { "uno", "due", "tre", "quattro", "cinque", "sei", "sette", "otto", "nove", "dieci", "undici", "dodici", "tredici", "quattordici", "quindici", "sedici", "diciassette", "diciotto", "diciannove", "venti" },
            Ordinals = new[] { "prima", "seconda", "terza", "quarta", "quinta", "sesta", "settima", "ottava", "nona", "decima", "undicesima", "dodicesima", "tredicesima", "quattordicesima", "quindicesima", "sedicesima", "diciassettesima", "diciottesima", "diciannovesima", "ventesima" },
            First = R(@"\bprima curva\b"),
            Last = R(@"\bultima curva\b"),
            Hairpin = R(@"\btornant\w*"),
            Instead = R(@"\b(invece|adesso|ora)$"),
            Traffic = R(@"\b(traffico|bloccat\w*|mi ha (bloccato|rallentato|ostacolato|chiuso)|ostacolat\w*|in mezzo|bandiera blu|doppiat\w*|far passare|lasciare passare|lasciato passare|rallentat\w*)\b"),
            NoTraffic = R(@"\b(nessun\w*|senza|mai|non cera|non ce stato|non mi ha)\b"),
            Veto = R(@"\b(detto|dice|diceva|disse|sbagliat\w*|errat\w*|perche|bug|ogni giro|sempre|smetti\w*)\b"),
            AboutOtherCar = R(@"\b(macchina|auto) lenta\b|\b(macchina|auto|lui|lei) (e|era) (ai|nei) box\b"),
        },
        ["pt"] = new JackWords
        {
            Another = R(@"\boutra curva\b|\b(a )?(proxima|seguinte) curva\b|\boutra coisa\b|\bmud\w* de curva\b|\bpul\w* (essa|esta) curva\b|\bnova curva\b|\bvamos para outra\b"),
            Practice = R(@"\b(treinar|treinamos|praticar|trabalhar|trabalhamos|fazer|tentar|focar|ir para|passar para|vamos para)\b"),
            CornerWord = R(@"^(curva|turn|t)$"),
            Numbers = new[] { "um|uma", "dois|duas", "tres", "quatro", "cinco", "seis", "sete", "oito", "nove", "dez", "onze", "doze", "treze", "catorze|quatorze", "quinze", "dezesseis|dezasseis", "dezessete|dezassete", "dezoito", "dezenove|dezanove", "vinte" },
            Ordinals = new[] { "primeira", "segunda", "terceira", "quarta", "quinta", "sexta", "setima", "oitava", "nona", "decima" },
            First = R(@"\bprimeira curva\b"),
            Last = R(@"\bultima curva\b"),
            Hairpin = R(@"\bgrampo\w*"),
            Instead = R(@"\b(em vez disso|agora)$"),
            Traffic = R(@"\b(transito|trafego|bloque\w*|atrapalh\w*|no (meu )?caminho|preso atras|bandeira azul|retardatari\w*|deixar passar|deixei passar|me segurou|segurou)\b"),
            NoTraffic = R(@"\b(nao tinha|sem|nunca|nenhum\w*|ninguem|nao me atrapalhou)\b"),
            Veto = R(@"\b(disse|diz|falou|errad\w*|por que|porque|bug|toda volta|sempre|para de)\b"),
            AboutOtherCar = R(@"\bcarro lento\b|\b(carro|ele|ela) (esta|estava) (no|nos) box(es)?\b"),
        },
        // Polish as Normalize leaves it: no accents ("zakręt" is "zakret", "piąty" is "piaty"), ł kept.
        ["pl"] = new JackWords
        {
            Another = R(@"\b(inny|innego|innym|nastepny|nastepnym|kolejny|kolejnym|nowy) zakret\w*|\bcos innego\b|\bzmien\w* zakret\w*|\bpomin\w* (ten|tamten)( zakret)?\b|\bdosc tego zakretu\b"),
            Practice = R(@"\b(cwiczyc|pocwiczyc|cwiczmy|pocwiczmy|trenowac|potrenowac|popracowac|pracowac|popracujmy|zajac sie|zajmijmy sie|zrobic|zrobmy|sprobowac|sprobujmy|przejdzmy do|przejsc do)\b"),
            CornerWord = R(@"^(zakret|zakretu|zakrecie|zakretem|wiraz|turn|t)$"),
            Numbers = new[] { "jeden", "dwa", "trzy", "cztery", "piec", "szesc", "siedem", "osiem", "dziewiec", "dziesiec", "jedenascie", "dwanascie", "trzynascie", "czternascie", "pietnascie", "szesnascie", "siedemnascie", "osiemnascie", "dziewietnascie", "dwadziescia" },
            Ordinals = new[] { "pierwsz(y|ym|ego)", "drug(i|im|iego)", "trzec(i|im|iego)", "czwart(y|ym|ego)", "piat(y|ym|ego)", "szost(y|ym|ego)", "siodm(y|ym|ego)", "osm(y|ym|ego)", "dziewiat(y|ym|ego)", "dziesiat(y|ym|ego)", "jedenast(y|ym|ego)", "dwunast(y|ym|ego)", "trzynast(y|ym|ego)", "czternast(y|ym|ego)", "pietnast(y|ym|ego)", "szesnast(y|ym|ego)", "siedemnast(y|ym|ego)", "osiemnast(y|ym|ego)", "dziewietnast(y|ym|ego)", "dwudziest(y|ym|ego)" },
            First = R(@"\bpierwsz\w* zakret\w*"),
            Last = R(@"\bostatni\w* zakret\w*"),
            Hairpin = R(@"\b(nawrot\w*|agrafk\w*|spink\w*)"),
            Instead = R(@"\b(zamiast tego|teraz)$"),
            Traffic = R(@"\b(ruch na torze|duzy ruch|korek|zablokow\w*|blokowa[łl]\w*|przeszkadza[łl]\w*|przeszkodzi[łl]\w*|utkn\w* za|niebieska flaga|niebieskiej flagi|zdublowan\w*|dublowan\w*|przepuscic|przepusci[łl]\w*|na drodze)\b"),
            NoTraffic = R(@"\b(nie by[łl]o|bez|nigdy|zaden|zadnego|nikt|nie przeszkadza[łl]\w*)\b"),
            Veto = R(@"\b(powiedzia[łl]\w*|mowi\w*|zle|b[łl]ad|dlaczego|czemu|bug|kazde okrazenie|zawsze)\b"),
            AboutOtherCar = R(@"\bwoln\w* (samochod|auto)\b|\b(samochod|auto|on|ona) (jest|by[łl]\w*) w (boksie|alei serwisowej)\b"),
        },
        ["ru"] = new JackWords
        {
            Another = R(@"\b(другой|другим|следующий|следующим|новый) поворот\w*|\bчто то другое\b|\bчто нибудь другое\b|\bсмени\w* поворот\w*|\bпропусти\w* (этот|его|данный)\b|\bхватит (этого|этим) поворот\w*|\bдавай дальше\b"),
            Practice = R(@"\b(тренировать|потренировать|потренируем|отработать|отрабатывать|отработаем|поработать|поработаем|работать|заняться|займемся|займёмся|попробовать|попробуем|перейти|перейдем|перейдём|сделать|сделаем)\b"),
            CornerWord = R(@"^(поворот|поворота|повороте|поворотом|вираж|виража|turn|т)$"),
            Numbers = new[] { "один", "два", "три", "четыре", "пять", "шесть", "семь", "восемь", "девять", "десять", "одиннадцать", "двенадцать", "тринадцать", "четырнадцать", "пятнадцать", "шестнадцать", "семнадцать", "восемнадцать", "девятнадцать", "двадцать" },
            Ordinals = new[] { "перв(ый|ым|ого)", "втор(ой|ым|ого)", "трет(ий|ьим|ьего)", "четв[её]рт(ый|ым|ого)", "пят(ый|ым|ого)", "шест(ой|ым|ого)", "седьм(ой|ым|ого)", "восьм(ой|ым|ого)", "девят(ый|ым|ого)", "десят(ый|ым|ого)", "одиннадцат(ый|ым|ого)", "двенадцат(ый|ым|ого)", "тринадцат(ый|ым|ого)", "четырнадцат(ый|ым|ого)", "пятнадцат(ый|ым|ого)", "шестнадцат(ый|ым|ого)", "семнадцат(ый|ым|ого)", "восемнадцат(ый|ым|ого)", "девятнадцат(ый|ым|ого)", "двадцат(ый|ым|ого)" },
            First = R(@"\bперв\w* поворот\w*"),
            Last = R(@"\bпоследн\w* поворот\w*"),
            Hairpin = R(@"\bшпильк\w*"),
            Instead = R(@"\b(вместо этого|теперь|лучше)$"),
            Traffic = R(@"\b(трафик\w*|траффик\w*|мешал\w*|помешал\w*|заблокировал\w*|блокировал\w*|на пути|застрял за|синий флаг|синие флаги|круговой|круговые|кругового|пропустить|пропускал\w*|пропустил\w*)\b"),
            NoTraffic = R(@"\b(не было|без|никто|ни одной|не мешал\w*|никогда)\b"),
            Veto = R(@"\b(сказал\w*|говорит|говорил\w*|неправильно|ошибк\w*|почему|зачем|баг|каждый круг|всегда)\b"),
            AboutOtherCar = R(@"\bмедленн\w* машин\w*|\b(машина|он|она) (в|на) пит\w*"),
        },
        ["ja"] = new JackWords
        {
            Another = R(@"(別の|違う|次の)(コーナー|カーブ|ターン)|コーナーを変え"),
            Practice = R(@"(練習|取り組|集中|走ってみ|やってみ)"),
            CornerWord = R(@"^(コーナー|カーブ|ターン)"),
            First = R(@"(最初|第一|1番目)の?(コーナー|カーブ|ターン)"),
            Last = R(@"(最後|最終)の?(コーナー|カーブ|ターン)"),
            Hairpin = R(@"ヘアピン"), Instead = R(@"(代わりに|次に)$"),
            Traffic = R(@"(トラフィック|渋滞|前の車に(邪魔|詰ま)|周回遅れ|青旗|ブルーフラッグ|譲った)"),
            NoTraffic = R(@"(なかった|いなかった|邪魔されなかった|邪魔はなかった)"),
            Veto = R(@"(と言った|って言った|言ってた|間違って|間違え|なぜ|毎周|毎回|バグ)"),
            AboutOtherCar = R(@"(遅い車|車がピットに)"),
        },
        // Korean words carry their particles, so the patterns are parts of words, as in the other Korean vocabularies.
        ["ko"] = new JackWords
        {
            Another = R(@"(다른 ?코너|다음 ?코너|딴 ?코너|다른 ?거|다른 ?걸|코너 ?(바꾸|바꿔|변경)|넘어가|건너뛰)"),
            Practice = R(@"(연습|훈련|해 ?보|하자|할래|집중|바꾸|바꿔|가자)"),
            CornerWord = R(@"^(코너|커브|턴)"),
            First = R(@"첫 ?(번째 ?)?(코너|커브|턴)"),
            Last = R(@"마지막 ?(코너|커브|턴)"),
            Hairpin = R(@"헤어핀"),
            Instead = R(@"(대신|이제)$"),
            Traffic = R(@"(트래픽|교통|막혔|막았|막아서|방해|길을 ?막|블루 ?플래그|파란 ?깃발|양보|뒤에 ?갇)"),
            NoTraffic = R(@"(없었|안 ?막|방해 ?안|아무도)"),
            Veto = R(@"(말했|라고|틀렸|왜|버그|매 ?랩|항상)"),
            AboutOtherCar = R(@"(느린 ?차|차가 ?피트에)"),
        },
    };

    /// <summary>
    /// Asking about the gear, per language: a gear word, and the start of a question (when the recogniser gave no question mark).
    /// Monza, 23 October 2026: "What about the gear?" after Jack's feedback on turn 6 was taken as a note and nobody answered.
    /// Not the gearing (Carlo's setup), not a remark about a coach ("you said the wrong gear").
    /// </summary>
    private static readonly Dictionary<string, (Regex Gear, Regex Ask)> GearQuestions = new()
    {
        ["en"] = (R(@"\bgears?\b(?! ?(ratio|box|ing))"), R(@"^(what|which|whats|was|am|is|should|do|did|could|right|wrong|correct|best|about)\b|\b(what|which) gear\b")),
        ["nl"] = (R(@"\bversnelling(en)?\b|\bgear\b"), R(@"^(wat|welke|zat|zit|was|moet|moest|kan|hoe|in welke|is)\b|\bwelke versnelling\b")),
        ["de"] = (R(@"\bgang\b|\bgange\b"), R(@"^(welche[nrms]?|was|war|bin|ist|soll|sollte|muss|im welchen|in welchem|wie)\b|\bwelche[nrms]? gang\b")),
        ["fr"] = (R(@"\brapports?\b|\ben (premiere|seconde|deuxieme|troisieme|quatrieme|cinquieme|sixieme)\b"), R(@"^(quel|quelle|est ce|estce|faut il|dois je|jetais|etait|cetait|et le|et la)\b|\bquel rapport\b")),
        ["es"] = (R(@"\bmarchas?\b|\ben (primera|segunda|tercera|cuarta|quinta|sexta)\b"), R(@"^(que|cual|en que|en cual|deberia|iba|estaba|y la|era)\b|\bque marcha\b")),
        ["it"] = (R(@"\bmarcia\b|\bmarce\b|\bin (prima|seconda|terza|quarta|quinta|sesta)\b"), R(@"^(che|quale|in che|in quale|dovrei|ero|era|e la)\b|\bche marcia\b")),
        ["pt"] = (R(@"\bmarchas?\b|\bem (primeira|segunda|terceira|quarta|quinta|sexta)\b"), R(@"^(que|qual|em que|em qual|deveria|eu estava|estava|era|e a)\b|\bque marcha\b")),
        ["pl"] = (R(@"\bbieg(u|iem|i|ow)?\b"), R(@"^(jaki|jakim|ktory|ktorym|na jakim|na ktorym|czy|powinienem|a)\b|\bjaki bieg\b")),
        ["ru"] = (R(@"\bпередач\w*"), R(@"^(какой|какая|какую|какой|на какой|какой|нужно|надо|а|я был|правильн\w*)\b|\bкак\w* передач")),
        ["ko"] = (R(@"(기어|단수)"), R(@"(몇|어떤|무슨|맞|뭐|어때)")),
        ["ja"] = (R(@"(ギア|何速)"), R(@"(何速|何のギア|どのギア|ギア.*(合って|正し|どう))")),
    };

    /// <summary>"What about the gear?", "Which gear here?", "Was I in the right gear?": a question about the gear for Jack.</summary>
    private static bool GearQuestionIn(string rest, int wordCount, string heard, string lang)
    {
        if (!GearQuestions.TryGetValue(Base(lang), out var g) || wordCount > MaxQuestionWords || !g.Gear.IsMatch(rest)) return false;
        if (JackVocabulary.TryGetValue(Base(lang), out var v) && v.Veto.IsMatch(rest) && !HasQuestionMark(heard)) return false;
        return HasQuestionMark(heard) || g.Ask.IsMatch(rest);
    }

    /// <summary>"Jack, I want to practise turn 5", "there was traffic": a request for Jack, or null.</summary>
    private static TalkBackRequest? JackRequestIn(string rest, List<string> words, string coach, bool everyone, string heard, string lang)
    {
        if (!JackVocabulary.TryGetValue(Base(lang), out var v) || words.Count > MaxJackWords || v.Veto.IsMatch(rest)) return null;
        if (HasQuestionMark(heard) && !v.Practice.IsMatch(rest)) return null;   // "was there traffic?" asks, it does not tell

        if (v.Another.IsMatch(rest))
            return new TalkBackRequest(TalkBackAsk.Corner, coach, everyone, heard.Trim(), Corner: new CornerAsk(CornerAskKind.Another));

        // "Traffic did not hinder me" after Jack threw a pass away as traffic: the driver knows better, it counts after all
        if (v.Traffic.IsMatch(rest))
            return new TalkBackRequest(v.NoTraffic.IsMatch(rest) ? TalkBackAsk.NoTraffic : TalkBackAsk.Traffic, coach, everyone, heard.Trim());

        bool practice = v.Practice.IsMatch(rest);
        CornerAsk? ask = CornerIn(rest, words, v, lang);
        if (ask != null && (practice || v.Instead.IsMatch(rest) || words.Count <= MaxBareCornerWords))
            return new TalkBackRequest(TalkBackAsk.Corner, coach, everyone, heard.Trim(), Corner: ask);
        // A verb without a corner Jack knows by number: maybe a name ("let's work on Eau Rouge"). The engine looks for it on the
        // map and leaves it a note when no corner has that name. Not when another coach was named, nor for a sentence that opens
        // with a question word: "Carlo, wat gaan we vandaag doen?" (what are we doing today) got Jack's "I don't know the
        // corners here yet" (24 October 2026); it is a question for Carlo (the AI, when there is one).
        if (practice && (coach is "" or "Jack") && !AsksSomething(rest, heard, lang))
            return new TalkBackRequest(TalkBackAsk.Corner, coach, everyone, heard.Trim(), Corner: new CornerAsk(CornerAskKind.Named, Words: rest));
        return null;
    }

    /// <summary>A question word first, or anywhere in a sentence Whisper ended with a question mark (a misheard name can come
    /// before it: "Hek al los wat gaan we vandaag doen?" was "Hé Carlo, ...").</summary>
    private static bool AsksSomething(string rest, string heard, string lang) =>
        QuestionWords.TryGetValue(Base(lang), out var q) && q.Match(rest) is { Success: true } m
        && (m.Index == 0 || heard.TrimEnd().EndsWith('?') || heard.TrimEnd().EndsWith('？'));

    /// <summary>Question words: a sentence that asks something is never a corner by its name.</summary>
    private static readonly Dictionary<string, Regex> QuestionWords = new()
    {
        ["en"] = R(@"\b(what|whats|who|whos|where|when|why|how|which)\b"),
        ["nl"] = R(@"\b(wat|wie|waar|wanneer|waarom|hoe|welke?)\b"),
        ["de"] = R(@"\b(was|wer|wo|wann|warum|wieso|wie|welche\w*)\b"),
        ["fr"] = R(@"\b(que|quoi|quest|qui|ou|quand|pourquoi|comment|quel\w*)\b"),
        ["es"] = R(@"\b(que|quien|donde|cuando|por que|porque|como|cual\w*)\b"),
        ["it"] = R(@"\b(che|cosa|chi|dove|quando|perche|come|qual\w*)\b"),
        ["pt"] = R(@"\b(o que|que|quem|onde|quando|por que|porque|como|qual\w*)\b"),
        ["pl"] = R(@"\b(co|kto|gdzie|kiedy|dlaczego|czemu|jak|ktor\w*)\b"),
        ["ru"] = R(@"\b(что|кто|где|когда|почему|зачем|как|какой|какая|какие)\b"),
        ["ko"] = R(@"(뭐|뭘|무엇|어디|언제|왜|어떻게|누가|누구)"),
        ["ja"] = R(@"(何|どこ|いつ|なぜ|どう|誰|だれ|どの|どれ)"),
    };

    /// <summary>A corner by its number (after the corner word, or as an ordinal before it), first, last or the hairpin.</summary>
    private static CornerAsk? CornerIn(string rest, List<string> words, JackWords v, string lang)
    {
        if (Base(lang) == "ko") return KoreanCorner(rest, v);
        if (Base(lang) == "ja")
        {
            var m = Regex.Match(rest, @"(?:第)?(\d{1,2})(?:番目の?|番)?(?:コーナー|カーブ|ターン)|(?:コーナー|カーブ|ターン)(\d{1,2})");
            if (m.Success)
            {
                int n = int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
                return n == 1 ? new CornerAsk(CornerAskKind.First) : new CornerAsk(CornerAskKind.Turn, n);
            }
            if (v.Last.IsMatch(rest)) return new CornerAsk(CornerAskKind.Last);
            if (v.First.IsMatch(rest)) return new CornerAsk(CornerAskKind.First);
            return v.Hairpin.IsMatch(rest) ? new CornerAsk(CornerAskKind.Hairpin) : null;
        }
        for (int i = 0; i < words.Count; i++)
        {
            if (!v.CornerWord.IsMatch(words[i]))
            {
                // "t5", "t10"
                var glued = Regex.Match(words[i], @"^t(\d{1,2})$");
                if (glued.Success) return new CornerAsk(CornerAskKind.Turn, int.Parse(glued.Groups[1].Value));
                continue;
            }
            int at = i + 1;
            if (at < words.Count && words[at] is "number" or "nummer" or "numero" or "numer" or "nr" or "no" or "номер") at++;
            if (NumberAt(words, at, v) is int n) return new CornerAsk(CornerAskKind.Turn, n);
            if (i > 0 && OrdinalAt(words, i, v) is int o)
                return o == 1 ? new CornerAsk(CornerAskKind.First) : new CornerAsk(CornerAskKind.Turn, o);
        }
        if (v.Last.IsMatch(rest)) return new CornerAsk(CornerAskKind.Last);
        if (v.First.IsMatch(rest)) return new CornerAsk(CornerAskKind.First);
        if (v.Hairpin.IsMatch(rest)) return new CornerAsk(CornerAskKind.Hairpin);
        return null;
    }

    /// <summary>The number at this word: digits ("5", "5th"), or a number word of one or two words ("dix sept").</summary>
    private static int? NumberAt(List<string> words, int at, JackWords v)
    {
        if (at >= words.Count) return null;
        var digits = Regex.Match(words[at], @"^(\d{1,2})(st|nd|rd|th|e|de|ste|er|eme|o|a)?$");
        if (digits.Success) return int.Parse(digits.Groups[1].Value);
        string two = at + 1 < words.Count ? words[at] + " " + words[at + 1] : "";
        for (int n = v.Numbers.Length; n >= 1; n--)
        {
            var forms = v.Numbers[n - 1].Split('|');
            if (forms.Contains(words[at]) || two.Length > 0 && forms.Contains(two)) return n;
        }
        return null;
    }

    /// <summary>The ordinal just before the corner word at <paramref name="cornerAt"/> ("the fifth corner", "dix septieme virage").</summary>
    private static int? OrdinalAt(List<string> words, int cornerAt, JackWords v)
    {
        var digits = Regex.Match(words[cornerAt - 1], @"^(\d{1,2})(st|nd|rd|th|e|de|ste|er|eme|o|a)$");
        if (digits.Success) return int.Parse(digits.Groups[1].Value);
        string one = words[cornerAt - 1], two = cornerAt >= 2 ? words[cornerAt - 2] + " " + one : "";
        for (int n = v.Ordinals.Length; n >= 1; n--)
        {
            var re = Ordinals(new[] { v.Ordinals[n - 1] });
            if (two.Length > 0 && re.Match(two) is { Success: true } m2 && m2.Value == two) return n;
            if (re.Match(one) is { Success: true } m && m.Value == one) return n;
        }
        return null;
    }

    /// <summary>Korean: "5번 코너", "코너 5", "5번째 코너", digits only (이번 is "this time", not "corner two").</summary>
    private static CornerAsk? KoreanCorner(string rest, JackWords v)
    {
        var m = Regex.Match(rest, @"(\d{1,2}) ?번(째)? ?(코너|커브|턴)?|(코너|커브|턴) ?(\d{1,2})");
        if (m.Success)
        {
            int n = int.Parse(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[5].Value);
            return n == 1 ? new CornerAsk(CornerAskKind.First) : new CornerAsk(CornerAskKind.Turn, n);
        }
        if (v.Last.IsMatch(rest)) return new CornerAsk(CornerAskKind.Last);
        if (v.First.IsMatch(rest)) return new CornerAsk(CornerAskKind.First);
        if (v.Hairpin.IsMatch(rest)) return new CornerAsk(CornerAskKind.Hairpin);
        return null;
    }

    /// <summary>
    /// The corner of <paramref name="map"/> the driver means, or null. A number is the one Jack says (<see cref="TrackTurn.Label"/>,
    /// the circuit's own); a name is looked for among the map's names, word by word, a letter off allowed in a long word
    /// ("O Rouge" for Eau Rouge is not found, "Raidilon" for Raidillon is).
    /// </summary>
    public static TrackTurn? TurnFor(CornerAsk ask, TrackCornerMap map)
    {
        if (map.Turns.Count == 0) return null;
        return ask.Kind switch
        {
            CornerAskKind.Turn when ask.Number is int n => map.Turns.FirstOrDefault(t => t.Label == n),
            CornerAskKind.First => map.Turns.FirstOrDefault(t => t.Label == 1) ?? map.Turns[0],
            CornerAskKind.Last => map.Turns[^1],
            CornerAskKind.Hairpin => map.Turns.Count(t => t.Kind == TurnKind.Hairpin) == 1 ? map.Turns.First(t => t.Kind == TurnKind.Hairpin) : null,
            CornerAskKind.Named => TurnByName(ask.Words, map),
            _ => null,
        };
    }

    private static readonly HashSet<string> NameFillers = new() { "the", "la", "le", "les", "de", "du", "des", "di", "del", "della", "der", "die", "das", "het", "el", "los", "las", "a", "o", "do", "da", "turn", "corner", "curva", "virage", "bocht", "kurve" };

    private static TrackTurn? TurnByName(string said, TrackCornerMap map)
    {
        var heard = Normalize(said).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !NameFillers.Contains(w)).ToList();
        TrackTurn? best = null;
        int bestLength = 0;
        foreach (var turn in map.Turns)
        {
            if (string.IsNullOrWhiteSpace(turn.Name)) continue;
            var name = Normalize(turn.Name).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !NameFillers.Contains(w) && w.Length > 1).ToList();
            if (name.Count == 0) continue;
            for (int i = 0; i + name.Count <= heard.Count; i++)
                if (name.Select((w, k) => Close(w, heard[i + k])).All(x => x))
                {
                    int length = name.Sum(w => w.Length);
                    if (length > bestLength) { best = turn; bestLength = length; }
                    break;
                }
        }
        return best;

        static bool Close(string a, string b) =>
            a == b || a.Length >= 5 && Distance(a, b) <= (a.Length >= 8 ? 2 : 1);
    }
}
