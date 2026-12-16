//! Port of `Coaching/TalkBack.Jack.cs`.
//!
//! Talking to Jack (the owner, 23 October 2026: "I want to be able to tell Jack that I want to practice a different
//! corner. Or that there was traffic blocking me"):
//!
//!  - a corner to practise: another one ("I want to practise a different corner", "skip this one"), or one named by its
//!    number ("let's work on turn 5", "the fifth corner"), as the first or last corner, the hairpin, or by its name
//!    ("Eau Rouge");
//!  - traffic: "there was traffic", "I got held up", "I had to let him by". The corners just driven do not count.
//!
//! Both come before the note veto, as the setup facts do: "I want to..." is how a driver asks for a corner, and "there
//! was traffic" is said in the past. A sentence that talks about the coaches ("Jack said traffic but there was none")
//! or says there was none ("there was no car in the neighbourhood", a voice note of 23 October) stays a note.

use super::re::{r, static_regex, Re};
use super::{base, by_lang, distance, has_question_mark, length, parse_digits, split_words, TalkBack, TalkBackAsk, TalkBackRequest, Thrown};
use crate::coaching::track_corner_map::{TrackCornerMap, TrackTurn, TurnKind};
use std::collections::HashMap;
use std::sync::OnceLock;

/// Which corner the driver wants to practise.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum CornerAskKind {
    /// "Another corner", "something else", "skip this one": Jack picks the next.
    Another,
    /// "Turn 5", "the fifth corner": [`CornerAsk::number`] as Jack says it (the circuit's number).
    Turn,
    First,
    Last,
    /// "The hairpin": the track's only hairpin.
    Hairpin,
    /// A name ("Eau Rouge", "the Corkscrew"): looked for in [`CornerAsk::words`] among the map's names.
    Named,
}

impl CornerAskKind {
    /// The name as the C# `ToString()` gives it.
    pub fn name(self) -> &'static str {
        match self {
            CornerAskKind::Another => "Another",
            CornerAskKind::Turn => "Turn",
            CornerAskKind::First => "First",
            CornerAskKind::Last => "Last",
            CornerAskKind::Hairpin => "Hairpin",
            CornerAskKind::Named => "Named",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Hash)]
pub struct CornerAsk {
    pub kind: CornerAskKind,
    pub number: Option<i32>,
    /// What was said (normalised), for a corner by its name.
    pub words: String,
}

impl CornerAsk {
    pub fn new(kind: CornerAskKind) -> Self {
        Self { kind, number: None, words: String::new() }
    }

    pub fn turn(number: i32) -> Self {
        Self { kind: CornerAskKind::Turn, number: Some(number), words: String::new() }
    }

    pub fn named(words: &str) -> Self {
        Self { kind: CornerAskKind::Named, number: None, words: words.to_string() }
    }
}

/// A bare corner without a verb ("turn five") only when this short: longer, it starts a note.
const MAX_BARE_CORNER_WORDS: usize = 3;

#[derive(Default)]
pub(super) struct JackWords {
    /// Another corner, whatever it is.
    pub another: Re,
    /// A verb of practising or switching ("work on", "oefenen", "travailler"): with a corner, a request.
    pub practice: Re,
    /// One word for a corner ("turn", "bocht"), before its number.
    pub corner_word: Re,
    /// The numbers one to twenty as words, in order.
    pub numbers: Vec<&'static str>,
    /// The ordinals first to twentieth before the corner word, in order (a pattern each, for the forms).
    pub ordinals: Vec<&'static str>,
    pub first: Re,
    pub last: Re,
    pub hairpin: Re,
    /// At the end of a bare corner: "turn five instead".
    pub instead: Re,
    pub traffic: Re,
    /// There was none, it did not get in the way: a remark, not a report.
    pub no_traffic: Re,
    /// About what a coach said or did: a note.
    pub veto: Re,
    /// About another car ("that slow car is in the pit", 23 October, about the spotter's "slow car ahead"): a note,
    /// also when a word in it sounds like a question for Carlo ("pit").
    pub about_other_car: Re,
    /// The C# `Ordinals(new[] { form })` for each of the ordinals: the form as a whole word.
    pub ordinal_patterns: Vec<Re>,
}

/// The sentence is about another car on the track: no question for Carlo.
pub(super) fn about_other_car(rest: &str, lang: &str) -> bool {
    jack_words(&base(lang)).is_some_and(|v| v.about_other_car.is_match(rest))
}

pub(super) fn jack_words(lang: &str) -> Option<&'static JackWords> {
    static ALL: OnceLock<HashMap<&'static str, JackWords>> = OnceLock::new();
    by_lang(
        &ALL,
        |lang| {
            let mut v = lang_jack(lang)?;
            v.ordinal_patterns = v.ordinals.iter().map(|forms| r(format!(r"\b({forms})\b"))).collect();
            Some(v)
        },
        lang,
    )
}

fn lang_jack(lang: &str) -> Option<JackWords> {
    Some(match lang {
        "en" => JackWords {
            another: r(r"\b(another|a different|different|other|new|next) (corner|turn|bend|one)\b|\bsomething (else|different)\b|\bskip (this|that|it)( corner| one| turn)?\b|\b(enough of|forget|leave|park) (this|that) (corner|one|turn)\b|^(lets )?move on$"),
            practice: r(r"\b(practi[cs]e|practi[cs]ing|work on|working on|focus on|train|drill|switch to|move (on )?to|go (to|for)|try|do|look at|have a go at)\b"),
            corner_word: r(r"^(turn|corner|bend|curve|t)$"),
            numbers: vec![ "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen", "twenty" ],
            ordinals: vec![ "first", "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth", "ninth", "tenth", "eleventh", "twelfth", "thirteenth", "fourteenth", "fifteenth", "sixteenth", "seventeenth", "eighteenth", "nineteenth", "twentieth" ],
            first: r(r"\b(first|opening) (corner|turn|bend)\b"),
            last: r(r"\b(last|final) (corner|turn|bend)\b"),
            hairpin: r(r"\bhairpins?\b"),
            instead: r(r"\b(instead|next|now)$"),
            // Not "slow car" alone: "that slow car is in the pit" was about the spotter's call, not traffic (23 October)
            traffic: r(r"\b(traffic|blocked|block|held (me )?up|holding me up|in (my|the) way|stuck behind|backmarkers?|lapped cars?|blue flags?|baulked|impeded)\b|\b(let|letting) (him|her|them|someone|somebody|a car|the car|it|that car) (by|past|through|go)\b|\b(car|guy) (in front|ahead)( of me)? (was|is) (slow|braking early)\b"),
            no_traffic: r(r"\b(no|not|didnt|wasnt|never|without|nobody|none|hardly)\b"),
            veto: r(r"\b(said|says|saying|told|tells|telling|wrong|incorrect|why|bug|should have|shouldnt|keeps? (saying|telling)|dont (say|tell)|stop (saying|telling)|every lap|each lap|always)\b"),
            about_other_car: r(r"\bslow cars?\b|\b(car|he|she|it) (is|was|went) in the pits?\b"),
        ..Default::default() },
        "nl" => JackWords {
            another: r(r"\b(een )?(andere|volgende|nieuwe) (bocht|corner|turn)\b|\biets anders\b|\b(sla|skip) (deze|die|dit|het)( bocht)? over\b|\bskip (deze|die) bocht\b|\b(genoeg|klaar) (van|met) (deze|die) bocht\b|\bdoor naar (de )?volgende\b|^volgende( bocht)?$"),
            practice: r(r"\b(oefenen|oefen|trainen|werken|werk aan|focussen op|focus op|doen|proberen|aanpakken|pakken|overstappen naar|over naar)\b"),
            corner_word: r(r"^(bocht|corner|turn|t)$"),
            numbers: vec![ "een", "twee", "drie", "vier", "vijf", "zes", "zeven", "acht", "negen", "tien", "elf", "twaalf", "dertien", "veertien", "vijftien", "zestien", "zeventien", "achttien", "negentien", "twintig" ],
            ordinals: vec![ "eerste", "tweede", "derde", "vierde", "vijfde", "zesde", "zevende", "achtste", "negende", "tiende", "elfde", "twaalfde", "dertiende", "veertiende", "vijftiende", "zestiende", "zeventiende", "achttiende", "negentiende", "twintigste" ],
            first: r(r"\beerste bocht\b"),
            last: r(r"\blaatste bocht\b"),
            hairpin: r(r"\bhaarspeld\w*"),
            instead: r(r"\b(in plaats daarvan|nu|als volgende)$"),
            traffic: r(r"\b(verkeer|geblokkeerd|blokkeerde|opgehouden|hield me op|in de weg|zat (vast )?achter|achterblijvers?|blauwe vlag|gedubbeld|dubbeld)\b|\b(liet|laten|moest) \w+( \w+)? (voorbij|erdoor|langs|passeren)\b"),
            no_traffic: r(r"\b(geen|niet|niks|nooit|zonder|nauwelijks)\b"),
            veto: r(r"\b(zei|zegt|zeggen|gezegd|vertelde|verkeerd|fout|klopt niet|waarom|bug|blijft (zeggen|roepen)|elke ronde|iedere ronde|steeds|altijd)\b"),
            about_other_car: r(r"\blangzame auto\b|\b(auto|hij|ze) (staat|stond|zit|zat|reed|rijdt) in de pits?\b"),
        ..Default::default() },
        "de" => JackWords {
            another: r(r"\b(eine |ne |die )?(andere|nachste|neue) (kurve|ecke|kehre)\b|\b(etwas|was) anderes\b|\buberspring\w*|\b(genug|schluss) (von|mit) (dieser|der) kurve\b|\bweiter zur nachsten\b|^nachste( kurve)?$"),
            practice: r(r"\b(uben|ube|trainieren|arbeiten an|machen|probieren|versuchen|konzentrieren|fokussieren|nehmen|wechseln zu|vornehmen)\b"),
            corner_word: r(r"^(kurve|ecke|kehre|turn|t)$"),
            numbers: vec![ "eins", "zwei", "drei", "vier", "funf", "sechs", "sieben", "acht", "neun", "zehn", "elf", "zwolf", "dreizehn", "vierzehn", "funfzehn", "sechzehn", "siebzehn", "achtzehn", "neunzehn", "zwanzig" ],
            ordinals: vec![ "erste[nrms]?", "zweite[nrms]?", "dritte[nrms]?", "vierte[nrms]?", "funfte[nrms]?", "sechste[nrms]?", "siebte[nrms]?", "achte[nrms]?", "neunte[nrms]?", "zehnte[nrms]?", "elfte[nrms]?", "zwolfte[nrms]?", "dreizehnte[nrms]?", "vierzehnte[nrms]?", "funfzehnte[nrms]?", "sechzehnte[nrms]?", "siebzehnte[nrms]?", "achtzehnte[nrms]?", "neunzehnte[nrms]?", "zwanzigste[nrms]?" ],
            first: r(r"\berste\w* kurve\b"),
            last: r(r"\bletzte\w* kurve\b"),
            hairpin: r(r"\b(haarnadel\w*|spitzkehre\w*)"),
            instead: r(r"\b(stattdessen|jetzt|als nachstes)$"),
            traffic: r(r"\b(verkehr|blockiert\w*|aufgehalten|im weg|hing hinter|nachzugler\w*|blaue flagge|vorbeilassen|vorbei lassen|vorbeigelassen|uberrundet\w*|behindert)\b"),
            no_traffic: r(r"\b(kein\w*|nicht|nie|ohne|kaum|niemand)\b"),
            veto: r(r"\b(gesagt|sagt|sagte|meinte|falsch|stimmt nicht|warum|wieso|bug|immer wieder|standig|jede runde)\b"),
            about_other_car: r(r"\blangsame\w* (auto|wagen)\b|\b(auto|wagen|er) (ist|war|fahrt|fuhr) in der box\b"),
        ..Default::default() },
        "fr" => JackWords {
            another: r(r"\b(un |l)?autre virage\b|\blautre virage\b|\bvirage suivant\b|\bprochain virage\b|\bautre chose\b|\bchang\w* de virage\b|\bpass\w* au suivant\b|\bsaut\w* ce virage\b|\bnouveau virage\b"),
            practice: r(r"\b(travailler|travaille|travaillons|bosser|entrainer|mentrainer|pratiquer|faire|essayer|passer a|passons a|concentrer sur|concentrons|aller a)\b"),
            corner_word: r(r"^(virage|courbe|turn|t)$"),
            numbers: vec![ "un", "deux", "trois", "quatre", "cinq", "six", "sept", "huit", "neuf", "dix", "onze", "douze", "treize", "quatorze", "quinze", "seize", "dix sept", "dix huit", "dix neuf", "vingt" ],
            ordinals: vec![ "premier|premiere", "deuxieme|second", "troisieme", "quatrieme", "cinquieme", "sixieme", "septieme", "huitieme", "neuvieme", "dixieme", "onzieme", "douzieme", "treizieme", "quatorzieme", "quinzieme", "seizieme", "dix septieme", "dix huitieme", "dix neuvieme", "vingtieme" ],
            first: r(r"\bpremier virage\b"),
            last: r(r"\bdernier virage\b"),
            hairpin: r(r"\bepingle\w*"),
            instead: r(r"\b(a la place|maintenant|ensuite)$"),
            traffic: r(r"\b(trafic|circulation|bloque|bloquee|gene|genee|ma gene|coince\w* derriere|retarde|drapeau bleu|retardataires?|laisser passer|laisse passer|double par|dans les pattes|ralenti par)\b"),
            no_traffic: r(r"\b(pas de (trafic|voiture|circulation)|aucun\w*|jamais|sans|personne|pas gene|ne ma pas)\b"),
            veto: r(r"\b(dit|disait|a dit|faux|fausse|pourquoi|bug|chaque tour|tous les tours|toujours|arrete de)\b"),
            about_other_car: r(r"\bvoiture lente\b|\b(voiture|elle|il) (est|etait) (aux|dans les) stands\b"),
        ..Default::default() },
        "es" => JackWords {
            another: r(r"\botra curva\b|\b(la )?(siguiente|proxima) curva\b|\botra cosa\b|\bcambi\w* de curva\b|\bsalt\w* (esta|esa) curva\b|\bnueva curva\b|\bpasemos a otra\b"),
            practice: r(r"\b(practicar|practiquemos|trabajar|trabajemos|entrenar|entrenemos|hacer|hagamos|probar|probemos|centrarnos|centremonos|enfocarnos|vamos a|pasar a|pasemos a)\b"),
            corner_word: r(r"^(curva|giro|turn|t)$"),
            numbers: vec![ "uno", "dos", "tres", "cuatro", "cinco", "seis", "siete", "ocho", "nueve", "diez", "once", "doce", "trece", "catorce", "quince", "dieciseis", "diecisiete", "dieciocho", "diecinueve", "veinte" ],
            ordinals: vec![ "primera|primer|primero", "segunda|segundo", "tercera|tercer|tercero", "cuarta|cuarto", "quinta|quinto", "sexta|sexto", "septima|septimo", "octava|octavo", "novena|noveno", "decima|decimo" ],
            first: r(r"\bprimera curva\b"),
            last: r(r"\bultima curva\b"),
            hairpin: r(r"\bhorquilla\w*"),
            instead: r(r"\b(en su lugar|ahora|mejor)$"),
            traffic: r(r"\b(trafico|bloquea\w*|bloque\w*|me (bloqueo|tapo|freno|estorbo|cerro)|estorb\w*|atascad\w* detras|bandera azul|doblad\w*|dejar pasar|deje pasar|me retraso)\b|\ben (el|mi) camino\b"),
            no_traffic: r(r"\b(no habia|sin|nunca|ningun\w*|nadie|no me (estorbo|molesto|freno|bloqueo))\b"),
            veto: r(r"\b(dijo|dice|dijiste|dicho|falso|incorrect\w*|equivocad\w*|por que|porque|bug|cada vuelta|siempre|deja de)\b"),
            about_other_car: r(r"\bcoche lento\b|\b(coche|el|ella) (esta|estaba) en (los )?boxes\b"),
        ..Default::default() },
        "it" => JackWords {
            another: r(r"\b(un )?altra curva\b|\bunaltra curva\b|\b(la )?(prossima|successiva) curva\b|\bqualcos ?altro\b|\bcambia\w* curva\b|\bsalt\w* (questa|quella) curva\b|\bnuova curva\b"),
            practice: r(r"\b(allenare|alleniamo|allenarmi|provare|proviamo|lavorare|lavoriamo|esercitare|esercitarmi|fare|facciamo|concentrarci|concentriamoci|passare a|passiamo a|andiamo a)\b"),
            corner_word: r(r"^(curva|turn|t)$"),
            numbers: vec![ "uno", "due", "tre", "quattro", "cinque", "sei", "sette", "otto", "nove", "dieci", "undici", "dodici", "tredici", "quattordici", "quindici", "sedici", "diciassette", "diciotto", "diciannove", "venti" ],
            ordinals: vec![ "prima", "seconda", "terza", "quarta", "quinta", "sesta", "settima", "ottava", "nona", "decima", "undicesima", "dodicesima", "tredicesima", "quattordicesima", "quindicesima", "sedicesima", "diciassettesima", "diciottesima", "diciannovesima", "ventesima" ],
            first: r(r"\bprima curva\b"),
            last: r(r"\bultima curva\b"),
            hairpin: r(r"\btornant\w*"),
            instead: r(r"\b(invece|adesso|ora)$"),
            traffic: r(r"\b(traffico|bloccat\w*|mi ha (bloccato|rallentato|ostacolato|chiuso)|ostacolat\w*|in mezzo|bandiera blu|doppiat\w*|far passare|lasciare passare|lasciato passare|rallentat\w*)\b"),
            no_traffic: r(r"\b(nessun\w*|senza|mai|non cera|non ce stato|non mi ha)\b"),
            veto: r(r"\b(detto|dice|diceva|disse|sbagliat\w*|errat\w*|perche|bug|ogni giro|sempre|smetti\w*)\b"),
            about_other_car: r(r"\b(macchina|auto) lenta\b|\b(macchina|auto|lui|lei) (e|era) (ai|nei) box\b"),
        ..Default::default() },
        "pt" => JackWords {
            another: r(r"\boutra curva\b|\b(a )?(proxima|seguinte) curva\b|\boutra coisa\b|\bmud\w* de curva\b|\bpul\w* (essa|esta) curva\b|\bnova curva\b|\bvamos para outra\b"),
            practice: r(r"\b(treinar|treinamos|praticar|trabalhar|trabalhamos|fazer|tentar|focar|ir para|passar para|vamos para)\b"),
            corner_word: r(r"^(curva|turn|t)$"),
            numbers: vec![ "um|uma", "dois|duas", "tres", "quatro", "cinco", "seis", "sete", "oito", "nove", "dez", "onze", "doze", "treze", "catorze|quatorze", "quinze", "dezesseis|dezasseis", "dezessete|dezassete", "dezoito", "dezenove|dezanove", "vinte" ],
            ordinals: vec![ "primeira", "segunda", "terceira", "quarta", "quinta", "sexta", "setima", "oitava", "nona", "decima" ],
            first: r(r"\bprimeira curva\b"),
            last: r(r"\bultima curva\b"),
            hairpin: r(r"\bgrampo\w*"),
            instead: r(r"\b(em vez disso|agora)$"),
            traffic: r(r"\b(transito|trafego|bloque\w*|atrapalh\w*|no (meu )?caminho|preso atras|bandeira azul|retardatari\w*|deixar passar|deixei passar|me segurou|segurou)\b"),
            no_traffic: r(r"\b(nao tinha|sem|nunca|nenhum\w*|ninguem|nao me atrapalhou)\b"),
            veto: r(r"\b(disse|diz|falou|errad\w*|por que|porque|bug|toda volta|sempre|para de)\b"),
            about_other_car: r(r"\bcarro lento\b|\b(carro|ele|ela) (esta|estava) (no|nos) box(es)?\b"),
        ..Default::default() },
        // Polish as Normalize leaves it: no accents ("zakręt" is "zakret", "piąty" is "piaty"), ł kept.
        "pl" => JackWords {
            another: r(r"\b(inny|innego|innym|nastepny|nastepnym|kolejny|kolejnym|nowy) zakret\w*|\bcos innego\b|\bzmien\w* zakret\w*|\bpomin\w* (ten|tamten)( zakret)?\b|\bdosc tego zakretu\b"),
            practice: r(r"\b(cwiczyc|pocwiczyc|cwiczmy|pocwiczmy|trenowac|potrenowac|popracowac|pracowac|popracujmy|zajac sie|zajmijmy sie|zrobic|zrobmy|sprobowac|sprobujmy|przejdzmy do|przejsc do)\b"),
            corner_word: r(r"^(zakret|zakretu|zakrecie|zakretem|wiraz|turn|t)$"),
            numbers: vec![ "jeden", "dwa", "trzy", "cztery", "piec", "szesc", "siedem", "osiem", "dziewiec", "dziesiec", "jedenascie", "dwanascie", "trzynascie", "czternascie", "pietnascie", "szesnascie", "siedemnascie", "osiemnascie", "dziewietnascie", "dwadziescia" ],
            ordinals: vec![ "pierwsz(y|ym|ego)", "drug(i|im|iego)", "trzec(i|im|iego)", "czwart(y|ym|ego)", "piat(y|ym|ego)", "szost(y|ym|ego)", "siodm(y|ym|ego)", "osm(y|ym|ego)", "dziewiat(y|ym|ego)", "dziesiat(y|ym|ego)", "jedenast(y|ym|ego)", "dwunast(y|ym|ego)", "trzynast(y|ym|ego)", "czternast(y|ym|ego)", "pietnast(y|ym|ego)", "szesnast(y|ym|ego)", "siedemnast(y|ym|ego)", "osiemnast(y|ym|ego)", "dziewietnast(y|ym|ego)", "dwudziest(y|ym|ego)" ],
            first: r(r"\bpierwsz\w* zakret\w*"),
            last: r(r"\bostatni\w* zakret\w*"),
            hairpin: r(r"\b(nawrot\w*|agrafk\w*|spink\w*)"),
            instead: r(r"\b(zamiast tego|teraz)$"),
            traffic: r(r"\b(ruch na torze|duzy ruch|korek|zablokow\w*|blokowa[łl]\w*|przeszkadza[łl]\w*|przeszkodzi[łl]\w*|utkn\w* za|niebieska flaga|niebieskiej flagi|zdublowan\w*|dublowan\w*|przepuscic|przepusci[łl]\w*|na drodze)\b"),
            no_traffic: r(r"\b(nie by[łl]o|bez|nigdy|zaden|zadnego|nikt|nie przeszkadza[łl]\w*)\b"),
            veto: r(r"\b(powiedzia[łl]\w*|mowi\w*|zle|b[łl]ad|dlaczego|czemu|bug|kazde okrazenie|zawsze)\b"),
            about_other_car: r(r"\bwoln\w* (samochod|auto)\b|\b(samochod|auto|on|ona) (jest|by[łl]\w*) w (boksie|alei serwisowej)\b"),
        ..Default::default() },
        "ru" => JackWords {
            another: r(r"\b(другой|другим|следующий|следующим|новый) поворот\w*|\bчто то другое\b|\bчто нибудь другое\b|\bсмени\w* поворот\w*|\bпропусти\w* (этот|его|данный)\b|\bхватит (этого|этим) поворот\w*|\bдавай дальше\b"),
            practice: r(r"\b(тренировать|потренировать|потренируем|отработать|отрабатывать|отработаем|поработать|поработаем|работать|заняться|займемся|займёмся|попробовать|попробуем|перейти|перейдем|перейдём|сделать|сделаем)\b"),
            corner_word: r(r"^(поворот|поворота|повороте|поворотом|вираж|виража|turn|т)$"),
            numbers: vec![ "один", "два", "три", "четыре", "пять", "шесть", "семь", "восемь", "девять", "десять", "одиннадцать", "двенадцать", "тринадцать", "четырнадцать", "пятнадцать", "шестнадцать", "семнадцать", "восемнадцать", "девятнадцать", "двадцать" ],
            ordinals: vec![ "перв(ый|ым|ого)", "втор(ой|ым|ого)", "трет(ий|ьим|ьего)", "четв[её]рт(ый|ым|ого)", "пят(ый|ым|ого)", "шест(ой|ым|ого)", "седьм(ой|ым|ого)", "восьм(ой|ым|ого)", "девят(ый|ым|ого)", "десят(ый|ым|ого)", "одиннадцат(ый|ым|ого)", "двенадцат(ый|ым|ого)", "тринадцат(ый|ым|ого)", "четырнадцат(ый|ым|ого)", "пятнадцат(ый|ым|ого)", "шестнадцат(ый|ым|ого)", "семнадцат(ый|ым|ого)", "восемнадцат(ый|ым|ого)", "девятнадцат(ый|ым|ого)", "двадцат(ый|ым|ого)" ],
            first: r(r"\bперв\w* поворот\w*"),
            last: r(r"\bпоследн\w* поворот\w*"),
            hairpin: r(r"\bшпильк\w*"),
            instead: r(r"\b(вместо этого|теперь|лучше)$"),
            traffic: r(r"\b(трафик\w*|траффик\w*|мешал\w*|помешал\w*|заблокировал\w*|блокировал\w*|на пути|застрял за|синий флаг|синие флаги|круговой|круговые|кругового|пропустить|пропускал\w*|пропустил\w*)\b"),
            no_traffic: r(r"\b(не было|без|никто|ни одной|не мешал\w*|никогда)\b"),
            veto: r(r"\b(сказал\w*|говорит|говорил\w*|неправильно|ошибк\w*|почему|зачем|баг|каждый круг|всегда)\b"),
            about_other_car: r(r"\bмедленн\w* машин\w*|\b(машина|он|она) (в|на) пит\w*"),
        ..Default::default() },
        "ja" => JackWords {
            another: r(r"(別の|違う|次の)(コーナー|カーブ|ターン)|コーナーを変え"),
            practice: r(r"(練習|取り組|集中|走ってみ|やってみ)"),
            corner_word: r(r"^(コーナー|カーブ|ターン)"),
            first: r(r"(最初|第一|1番目)の?(コーナー|カーブ|ターン)"),
            last: r(r"(最後|最終)の?(コーナー|カーブ|ターン)"),
            hairpin: r(r"ヘアピン"), instead: r(r"(代わりに|次に)$"),
            traffic: r(r"(トラフィック|渋滞|前の車に(邪魔|詰ま)|周回遅れ|青旗|ブルーフラッグ|譲った)"),
            no_traffic: r(r"(なかった|いなかった|邪魔されなかった|邪魔はなかった)"),
            veto: r(r"(と言った|って言った|言ってた|間違って|間違え|なぜ|毎周|毎回|バグ)"),
            about_other_car: r(r"(遅い車|車がピットに)"),
        ..Default::default() },
        // Korean words carry their particles, so the patterns are parts of words, as in the other Korean vocabularies.
        "ko" => JackWords {
            another: r(r"(다른 ?코너|다음 ?코너|딴 ?코너|다른 ?거|다른 ?걸|코너 ?(바꾸|바꿔|변경)|넘어가|건너뛰)"),
            practice: r(r"(연습|훈련|해 ?보|하자|할래|집중|바꾸|바꿔|가자)"),
            corner_word: r(r"^(코너|커브|턴)"),
            first: r(r"첫 ?(번째 ?)?(코너|커브|턴)"),
            last: r(r"마지막 ?(코너|커브|턴)"),
            hairpin: r(r"헤어핀"),
            instead: r(r"(대신|이제)$"),
            traffic: r(r"(트래픽|교통|막혔|막았|막아서|방해|길을 ?막|블루 ?플래그|파란 ?깃발|양보|뒤에 ?갇)"),
            no_traffic: r(r"(없었|안 ?막|방해 ?안|아무도)"),
            veto: r(r"(말했|라고|틀렸|왜|버그|매 ?랩|항상)"),
            about_other_car: r(r"(느린 ?차|차가 ?피트에)"),
        ..Default::default() },
        _ => return None,
    })
}

/// Asking about the gear, per language: a gear word, and the start of a question (when the recogniser gave no question
/// mark). Monza, 23 October 2026: "What about the gear?" after Jack's feedback on turn 6 was taken as a note and
/// nobody answered. Not the gearing (Carlo's setup), not a remark about a coach ("you said the wrong gear").
fn gear_questions(lang: &str) -> Option<&'static (Re, Re)> {
    static ALL: OnceLock<HashMap<&'static str, (Re, Re)>> = OnceLock::new();
    by_lang(&ALL, lang_gear, lang)
}

fn lang_gear(lang: &str) -> Option<(Re, Re)> {
    Some(match lang {
        "en" => (Re::not_followed(r"\bgears?\b", r" ?(ratio|box|ing)"), r(r"^(what|which|whats|was|am|is|should|do|did|could|right|wrong|correct|best|about)\b|\b(what|which) gear\b")),
        "nl" => (r(r"\bversnelling(en)?\b|\bgear\b"), r(r"^(wat|welke|zat|zit|was|moet|moest|kan|hoe|in welke|is)\b|\bwelke versnelling\b")),
        "de" => (r(r"\bgang\b|\bgange\b"), r(r"^(welche[nrms]?|was|war|bin|ist|soll|sollte|muss|im welchen|in welchem|wie)\b|\bwelche[nrms]? gang\b")),
        "fr" => (r(r"\brapports?\b|\ben (premiere|seconde|deuxieme|troisieme|quatrieme|cinquieme|sixieme)\b"), r(r"^(quel|quelle|est ce|estce|faut il|dois je|jetais|etait|cetait|et le|et la)\b|\bquel rapport\b")),
        "es" => (r(r"\bmarchas?\b|\ben (primera|segunda|tercera|cuarta|quinta|sexta)\b"), r(r"^(que|cual|en que|en cual|deberia|iba|estaba|y la|era)\b|\bque marcha\b")),
        "it" => (r(r"\bmarcia\b|\bmarce\b|\bin (prima|seconda|terza|quarta|quinta|sesta)\b"), r(r"^(che|quale|in che|in quale|dovrei|ero|era|e la)\b|\bche marcia\b")),
        "pt" => (r(r"\bmarchas?\b|\bem (primeira|segunda|terceira|quarta|quinta|sexta)\b"), r(r"^(que|qual|em que|em qual|deveria|eu estava|estava|era|e a)\b|\bque marcha\b")),
        "pl" => (r(r"\bbieg(u|iem|i|ow)?\b"), r(r"^(jaki|jakim|ktory|ktorym|na jakim|na ktorym|czy|powinienem|a)\b|\bjaki bieg\b")),
        "ru" => (r(r"\bпередач\w*"), r(r"^(какой|какая|какую|какой|на какой|какой|нужно|надо|а|я был|правильн\w*)\b|\bкак\w* передач")),
        "ko" => (r(r"(기어|단수)"), r(r"(몇|어떤|무슨|맞|뭐|어때)")),
        "ja" => (r(r"(ギア|何速)"), r(r"(何速|何のギア|どのギア|ギア.*(合って|正し|どう))")),
        _ => return None,
    })
}

/// "What about the gear?", "Which gear here?", "Was I in the right gear?": a question about the gear for Jack.
pub(super) fn gear_question_in(rest: &str, word_count: usize, heard: &str, lang: &str) -> bool {
    let Some((gear, ask)) = gear_questions(&base(lang)) else {
        return false;
    };
    if word_count > TalkBack::MAX_QUESTION_WORDS || !gear.is_match(rest) {
        return false;
    }
    if jack_words(&base(lang)).is_some_and(|v| v.veto.is_match(rest)) && !has_question_mark(heard) {
        return false;
    }
    has_question_mark(heard) || ask.is_match(rest)
}

/// "Jack, I want to practise turn 5", "there was traffic": a request for Jack, or `None`.
pub(super) fn jack_request_in(
    rest: &str,
    words: &[String],
    coach: &str,
    everyone: bool,
    heard: &str,
    lang: &str,
) -> Result<Option<TalkBackRequest>, Thrown> {
    let Some(v) = jack_words(&base(lang)) else {
        return Ok(None);
    };
    if words.len() > TalkBack::MAX_JACK_WORDS || v.veto.is_match(rest) {
        return Ok(None);
    }
    if has_question_mark(heard) && !v.practice.is_match(rest) {
        return Ok(None); // "was there traffic?" asks, it does not tell
    }
    let said = heard.trim();

    if v.another.is_match(rest) {
        return Ok(Some(TalkBackRequest {
            corner: Some(CornerAsk::new(CornerAskKind::Another)),
            ..TalkBackRequest::new(TalkBackAsk::Corner, coach, everyone, said)
        }));
    }

    // "Traffic did not hinder me" after Jack threw a pass away as traffic: the driver knows better, it counts after all
    if v.traffic.is_match(rest) {
        let ask = if v.no_traffic.is_match(rest) { TalkBackAsk::NoTraffic } else { TalkBackAsk::Traffic };
        return Ok(Some(TalkBackRequest::new(ask, coach, everyone, said)));
    }

    let practice = v.practice.is_match(rest);
    let ask = corner_in(rest, words, v, lang)?;
    if let Some(ask) = ask {
        if practice || v.instead.is_match(rest) || words.len() <= MAX_BARE_CORNER_WORDS {
            return Ok(Some(TalkBackRequest { corner: Some(ask), ..TalkBackRequest::new(TalkBackAsk::Corner, coach, everyone, said) }));
        }
    }
    // A verb without a corner Jack knows by number: maybe a name ("let's work on Eau Rouge"). The engine looks for it on the
    // map and leaves it a note when no corner has that name. Not when another coach was named, nor for a sentence that opens
    // with a question word: "Carlo, wat gaan we vandaag doen?" (what are we doing today) got Jack's "I don't know the
    // corners here yet" (24 October 2026); it is a question for Carlo (the AI, when there is one).
    if practice && (coach.is_empty() || coach == "Jack") && !asks_something(rest, heard, lang) {
        return Ok(Some(TalkBackRequest {
            corner: Some(CornerAsk::named(rest)),
            ..TalkBackRequest::new(TalkBackAsk::Corner, coach, everyone, said)
        }));
    }
    Ok(None)
}

/// A question word first, or anywhere in a sentence Whisper ended with a question mark (a misheard name can come
/// before it: "Hek al los wat gaan we vandaag doen?" was "Hé Carlo, ...").
fn asks_something(rest: &str, heard: &str, lang: &str) -> bool {
    let Some(q) = question_words(&base(lang)) else {
        return false;
    };
    let Some(m) = q.find(rest) else {
        return false;
    };
    m.start() == 0 || has_question_mark(heard)
}

/// Question words: a sentence that asks something is never a corner by its name.
fn question_words(lang: &str) -> Option<&'static Re> {
    static ALL: OnceLock<HashMap<&'static str, Re>> = OnceLock::new();
    by_lang(&ALL, lang_question_words, lang)
}

fn lang_question_words(lang: &str) -> Option<Re> {
    Some(match lang {
        "en" => r(r"\b(what|whats|who|whos|where|when|why|how|which)\b"),
        "nl" => r(r"\b(wat|wie|waar|wanneer|waarom|hoe|welke?)\b"),
        "de" => r(r"\b(was|wer|wo|wann|warum|wieso|wie|welche\w*)\b"),
        "fr" => r(r"\b(que|quoi|quest|qui|ou|quand|pourquoi|comment|quel\w*)\b"),
        "es" => r(r"\b(que|quien|donde|cuando|por que|porque|como|cual\w*)\b"),
        "it" => r(r"\b(che|cosa|chi|dove|quando|perche|come|qual\w*)\b"),
        "pt" => r(r"\b(o que|que|quem|onde|quando|por que|porque|como|qual\w*)\b"),
        "pl" => r(r"\b(co|kto|gdzie|kiedy|dlaczego|czemu|jak|ktor\w*)\b"),
        "ru" => r(r"\b(что|кто|где|когда|почему|зачем|как|какой|какая|какие)\b"),
        "ko" => r(r"(뭐|뭘|무엇|어디|언제|왜|어떻게|누가|누구)"),
        "ja" => r(r"(何|どこ|いつ|なぜ|どう|誰|だれ|どの|どれ)"),
        _ => return None,
    })
}

fn first_or_turn(n: i32) -> CornerAsk {
    if n == 1 {
        CornerAsk::new(CornerAskKind::First)
    } else {
        CornerAsk::turn(n)
    }
}

/// A corner by its number (after the corner word, or as an ordinal before it), first, last or the hairpin.
pub(super) fn corner_in(rest: &str, words: &[String], v: &JackWords, lang: &str) -> Result<Option<CornerAsk>, Thrown> {
    if base(lang) == "ko" {
        return korean_corner(rest, v);
    }
    if base(lang) == "ja" {
        if let Some(m) = static_regex!(r"(?:第)?(\d{1,2})(?:番目の?|番)?(?:コーナー|カーブ|ターン)|(?:コーナー|カーブ|ターン)(\d{1,2})").captures(rest) {
            let n = parse_digits(m.get(1).or(m.get(2)).map_or("", |g| g.as_str()))?;
            return Ok(Some(first_or_turn(n)));
        }
        if v.last.is_match(rest) {
            return Ok(Some(CornerAsk::new(CornerAskKind::Last)));
        }
        if v.first.is_match(rest) {
            return Ok(Some(CornerAsk::new(CornerAskKind::First)));
        }
        return Ok(if v.hairpin.is_match(rest) { Some(CornerAsk::new(CornerAskKind::Hairpin)) } else { None });
    }
    for i in 0..words.len() {
        if !v.corner_word.is_match(&words[i]) {
            // "t5", "t10"
            if let Some(glued) = static_regex!(r"^t(\d{1,2})$").captures(&words[i]) {
                return Ok(Some(CornerAsk::turn(parse_digits(&glued[1])?)));
            }
            continue;
        }
        let mut at = i + 1;
        if at < words.len() && matches!(words[at].as_str(), "number" | "nummer" | "numero" | "numer" | "nr" | "no" | "номер") {
            at += 1;
        }
        if let Some(n) = number_at(words, at, v)? {
            return Ok(Some(CornerAsk::turn(n)));
        }
        if i > 0 {
            if let Some(o) = ordinal_at(words, i, v)? {
                return Ok(Some(first_or_turn(o)));
            }
        }
    }
    if v.last.is_match(rest) {
        return Ok(Some(CornerAsk::new(CornerAskKind::Last)));
    }
    if v.first.is_match(rest) {
        return Ok(Some(CornerAsk::new(CornerAskKind::First)));
    }
    if v.hairpin.is_match(rest) {
        return Ok(Some(CornerAsk::new(CornerAskKind::Hairpin)));
    }
    Ok(None)
}

/// The number at this word: digits ("5", "5th"), or a number word of one or two words ("dix sept").
fn number_at(words: &[String], at: usize, v: &JackWords) -> Result<Option<i32>, Thrown> {
    if at >= words.len() {
        return Ok(None);
    }
    if let Some(digits) = static_regex!(r"^(\d{1,2})(st|nd|rd|th|e|de|ste|er|eme|o|a)?$").captures(&words[at]) {
        return Ok(Some(parse_digits(&digits[1])?));
    }
    let two = if at + 1 < words.len() { format!("{} {}", words[at], words[at + 1]) } else { String::new() };
    for n in (1..=v.numbers.len()).rev() {
        let mut forms = v.numbers[n - 1].split('|');
        if forms.any(|f| f == words[at] || !two.is_empty() && f == two) {
            return Ok(Some(n as i32));
        }
    }
    Ok(None)
}

/// The ordinal just before the corner word at `corner_at` ("the fifth corner", "dix septieme virage").
fn ordinal_at(words: &[String], corner_at: usize, v: &JackWords) -> Result<Option<i32>, Thrown> {
    if let Some(digits) = static_regex!(r"^(\d{1,2})(st|nd|rd|th|e|de|ste|er|eme|o|a)$").captures(&words[corner_at - 1]) {
        return Ok(Some(parse_digits(&digits[1])?));
    }
    let one = words[corner_at - 1].as_str();
    let two = if corner_at >= 2 { format!("{} {}", words[corner_at - 2], one) } else { String::new() };
    for n in (1..=v.ordinals.len()).rev() {
        let re = &v.ordinal_patterns[n - 1];
        if !two.is_empty() && re.find(&two).is_some_and(|m| m.as_str() == two) {
            return Ok(Some(n as i32));
        }
        if re.find(one).is_some_and(|m| m.as_str() == one) {
            return Ok(Some(n as i32));
        }
    }
    Ok(None)
}

/// Korean: "5번 코너", "코너 5", "5번째 코너", digits only (이번 is "this time", not "corner two").
fn korean_corner(rest: &str, v: &JackWords) -> Result<Option<CornerAsk>, Thrown> {
    if let Some(m) = static_regex!(r"(\d{1,2}) ?번(째)? ?(코너|커브|턴)?|(코너|커브|턴) ?(\d{1,2})").captures(rest) {
        let n = parse_digits(m.get(1).or(m.get(5)).map_or("", |g| g.as_str()))?;
        return Ok(Some(first_or_turn(n)));
    }
    if v.last.is_match(rest) {
        return Ok(Some(CornerAsk::new(CornerAskKind::Last)));
    }
    if v.first.is_match(rest) {
        return Ok(Some(CornerAsk::new(CornerAskKind::First)));
    }
    if v.hairpin.is_match(rest) {
        return Ok(Some(CornerAsk::new(CornerAskKind::Hairpin)));
    }
    Ok(None)
}

/// Words that are no part of a corner's name.
const NAME_FILLERS: &[&str] = &[
    "the", "la", "le", "les", "de", "du", "des", "di", "del", "della", "der", "die", "das", "het", "el", "los", "las", "a", "o", "do", "da",
    "turn", "corner", "curva", "virage", "bocht", "kurve",
];

fn is_name_filler(word: &str) -> bool {
    NAME_FILLERS.contains(&word)
}

impl TalkBack {
    /// A corner request or a traffic report may be this long.
    pub const MAX_JACK_WORDS: usize = 14;

    /// The corner of `map` the driver means, or `None`. A number is the one Jack says (`TrackTurn::label`, the
    /// circuit's own); a name is looked for among the map's names, word by word, a letter off allowed in a long word
    /// ("O Rouge" for Eau Rouge is not found, "Raidilon" for Raidillon is).
    pub fn turn_for<'m>(ask: &CornerAsk, map: &'m TrackCornerMap) -> Option<&'m TrackTurn> {
        if map.turns.is_empty() {
            return None;
        }
        match ask.kind {
            CornerAskKind::Turn => {
                let n = ask.number?;
                map.turns.iter().find(|t| t.label() == n)
            }
            CornerAskKind::First => map.turns.iter().find(|t| t.label() == 1).or(map.turns.first()),
            CornerAskKind::Last => map.turns.last(),
            CornerAskKind::Hairpin => {
                if map.turns.iter().filter(|t| t.kind == TurnKind::Hairpin).count() == 1 {
                    map.turns.iter().find(|t| t.kind == TurnKind::Hairpin)
                } else {
                    None
                }
            }
            CornerAskKind::Named => turn_by_name(&ask.words, map),
            CornerAskKind::Another => None,
        }
    }
}

fn turn_by_name<'m>(said: &str, map: &'m TrackCornerMap) -> Option<&'m TrackTurn> {
    let heard: Vec<Vec<char>> =
        split_words(&TalkBack::normalize(said)).iter().filter(|w| !is_name_filler(w)).map(|w| w.chars().collect()).collect();
    let mut best: Option<&TrackTurn> = None;
    let mut best_length = 0;
    for turn in &map.turns {
        let Some(turn_name) = turn.name.as_deref().filter(|n| !n.trim().is_empty()) else {
            continue;
        };
        let name: Vec<Vec<char>> = split_words(&TalkBack::normalize(turn_name))
            .iter()
            .filter(|w| !is_name_filler(w) && length(w) > 1)
            .map(|w| w.chars().collect())
            .collect();
        if name.is_empty() {
            continue;
        }
        let mut i = 0;
        while i + name.len() <= heard.len() {
            if name.iter().enumerate().all(|(k, w)| close(w, &heard[i + k])) {
                let length: usize = name.iter().map(Vec::len).sum();
                if length > best_length {
                    best = Some(turn);
                    best_length = length;
                }
                break;
            }
            i += 1;
        }
    }
    best
}

fn close(a: &[char], b: &[char]) -> bool {
    a == b || a.len() >= 5 && distance(a, b) <= if a.len() >= 8 { 2 } else { 1 }
}
