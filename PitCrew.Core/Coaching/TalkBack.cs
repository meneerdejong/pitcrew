using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PitCrewSharp.Core.Strategy;

namespace PitCrewSharp.Core.Coaching;

/// <summary>What the driver asked for on the voice-note button.</summary>
public enum TalkBackAsk
{
    Fuel,
    LapsLeft,
    NextStop,
    Gap,
    GapAhead,
    GapBehind,
    Position,
    Repeat,
    Quiet,
    TalkAgain,
    /// <summary>What the car's setup can do, told to Carlo (<see cref="TalkBackRequest.Setup"/>).</summary>
    SetupFact,
    /// <summary>A corner to practise, told to Jack (<see cref="TalkBackRequest.Corner"/>).</summary>
    Corner,
    /// <summary>Traffic got in the way: Jack does not count the corners just driven.</summary>
    Traffic,
    /// <summary>Traffic did not get in the way: the passes Jack just threw away as traffic count after all.</summary>
    NoTraffic,
    /// <summary>What the race will be like, told to Carlo (<see cref="TalkBackRequest.Race"/>).</summary>
    RaceInfo,
    /// <summary>Which gear in the corner Jack works on, asked to Jack ("What about the gear?").</summary>
    Gear,
    // ── The coaches as people to talk to (TalkBack.Chat.cs) ──
    /// <summary>Carlo: tyre temperatures (and wear when the game gives it).</summary>
    Tyres,
    TyrePressures,
    /// <summary>Carlo: what this car can do (its measured grip, downforce and braking; CarLimits), "what can this car do?".</summary>
    CarLimits,
    /// <summary>Carlo: at what engine speed to shift up in this car (its measured engine; CarPower), "when do I shift?".</summary>
    ShiftPoints,
    /// <summary>Carlo: brake temperatures against the car's window.</summary>
    Brakes,
    /// <summary>Carlo: rain now, which way it goes, track and air temperature, the forecast he was told.</summary>
    Weather,
    /// <summary>Carlo: damage, the worst parts.</summary>
    Damage,
    LastLap,
    BestLap,
    /// <summary>Carlo: the last laps against the car ahead (in a race) or against the best.</summary>
    Pace,
    /// <summary>Carlo: who leads (Fred, when he is asked).</summary>
    Leader,
    /// <summary>Carlo: his setup advice now.</summary>
    SetupAdvice,
    /// <summary>Carlo: push or save, from the fuel, the tyre heat, damage, the gaps and the laps to go.</summary>
    PushOrSave,
    /// <summary>Carlo: who has the fastest lap, against the driver's best (Fred, when he is asked).</summary>
    FastestLap,
    /// <summary>Carlo: wets or slicks, with the rain limits of his own box calls (RaceEngineer.RainHeavy...).</summary>
    TyreChoice,
    /// <summary>Jack: the session so far.</summary>
    HowAmIDoing,
    /// <summary>Jack: the corner that costs the most.</summary>
    WhereLosing,
    /// <summary>Jack: where to brake, for the corner said (<see cref="TalkBackRequest.Corner"/>) or the one he works on.</summary>
    BrakePoint,
    /// <summary>Jack: the last lap, and where it went.</summary>
    HowWasLap,
    /// <summary>Jack: what to work on (he starts on a corner when there is none).</summary>
    WhatToWorkOn,
    /// <summary>Jack: where this game takes the lap on this track (TrackVerdicts), "where are the track limits strict?".</summary>
    TrackLimits,
    /// <summary>Fred: how the race goes.</summary>
    RaceStatus,
    /// <summary>"Stop telling me that", "I know": the line just said is not said again this session (safety calls stay).</summary>
    MuteThat,
    // Said to whoever spoke (TalkBack.IsReaction)
    Thanks,
    RadioCheck,
    Frustrated,
    Tired,
    Happy,
    Sorry,
}

/// <param name="Coach">The coach named ("Carlo, how much fuel?"), or "" when no name was said.</param>
/// <param name="Everyone">"Everyone quiet": all coaches.</param>
/// <param name="Heard">What the recogniser heard, for the log.</param>
/// <param name="Setup">For <see cref="TalkBackAsk.SetupFact"/>: what was said about the setup.</param>
/// <param name="Corner">For <see cref="TalkBackAsk.Corner"/>: which corner.</param>
/// <param name="Race">For <see cref="TalkBackAsk.RaceInfo"/>: what was said about the race.</param>
public sealed record TalkBackRequest(TalkBackAsk Ask, string Coach, bool Everyone, string Heard, SetupFact? Setup = null,
    CornerAsk? Corner = null, RaceFacts? Race = null)
{
    /// <summary>Carlo answers the questions about fuel, laps, stops, gaps and position, whoever was named.</summary>
    public bool ForCarlo => Ask is TalkBackAsk.Fuel or TalkBackAsk.LapsLeft or TalkBackAsk.NextStop or TalkBackAsk.Gap
        or TalkBackAsk.GapAhead or TalkBackAsk.GapBehind or TalkBackAsk.Position
        or TalkBackAsk.Tyres or TalkBackAsk.TyrePressures or TalkBackAsk.CarLimits or TalkBackAsk.ShiftPoints or TalkBackAsk.Brakes or TalkBackAsk.Weather or TalkBackAsk.Damage
        or TalkBackAsk.LastLap or TalkBackAsk.BestLap or TalkBackAsk.Pace or TalkBackAsk.SetupAdvice
        or TalkBackAsk.PushOrSave or TalkBackAsk.TyreChoice
        || Ask is (TalkBackAsk.Leader or TalkBackAsk.FastestLap) && Coach != "Fred";
}

/// <summary>
/// Talking back to the coaches (22 October 2026): the voice-note button also takes a question or a short command. The note is
/// recorded as always; when what was said is a question Carlo can answer ("how much fuel?", "when do I box?", "gap
/// ahead?") or a command ("repeat that", "quiet", "you can talk again"), the coach answers as well. Everything else stays a
/// note, so a note about a coach line ("Carlo said box this lap, but I had fuel for two") must not be taken for a question:
///
/// - a command is the whole sentence (after the name and the words that carry nothing, like "please"), never a part of it;
/// - a sentence that talks about what a coach said ("said", "wrong", "too late", "why") is a note;
/// - a question is short (<see cref="MaxQuestionWords"/> words at most) and names its subject (fuel, laps, box, gap, position).
///
/// The words come from Whisper (SpeechRecognizer) in the app's language, so they can be a little off: the names in the forms
/// Whisper writes them ("Carlos"), punctuation, capitals and accents ignored. Pure logic: tools/talkback-sim tests it on text,
/// on Supertonic speech through Whisper, and on the driver's own voice notes (none of them may become a question).
/// </summary>
public static partial class TalkBack
{
    public const int MaxQuestionWords = 10;

    /// <summary>The languages the commands are written for. In any other language the button only records notes.</summary>
    public static IReadOnlyCollection<string> Languages => Words.Keys;

    public static bool Understands(string lang) => Words.ContainsKey(Base(lang));

    private static string Base(string lang) => (lang ?? "").Split('-', '_')[0].ToLowerInvariant();
    private static bool HasQuestionMark(string text) => text.TrimEnd().EndsWith('?') || text.TrimEnd().EndsWith('？');

    /// <summary>The coaches by the forms Whisper writes their names in.</summary>
    private static readonly (string Coach, string[] Forms)[] Names =
    {
        ("Jack", new[] { "jack", "jak", "jac", "jeck", "jek", "jackie", "jacques", "chuck", "gia", "dzek", "джек", "джэк", "잭", "젝", "제크", "잭아", "제게", "ジャック" }),
        // "color", "colour", "carlow": Whisper base for "Carlo" in the voice notes of 23 October ("Color fuel", "color the garing
        // is already set to the shortest ratio set", "Carlow")
        ("Carlo", new[] { "carlo", "carlos", "karlo", "karlos", "carlito", "kalo", "carlow", "color", "colour", "colors", "карло", "карла", "карлос", "카를로", "까를로", "칼로", "카로", "카를로스", "카를로야", "carlotte", "カルロ" }),
        ("Fred", new[] { "fred", "freddy", "freddie", "fret", "vret", "vred", "fredzie", "фред", "фрэд", "프레드", "프래드", "프레드야", "フレッド" }),
    };

    private sealed class LangWords
    {
        /// <summary>Words in front of a name ("hey Carlo", "ok Jack").</summary>
        public required string[] Greetings { get; init; }
        /// <summary>
        /// Words that carry nothing for the meaning, taken out anywhere ("please"); a phrase ("por favor") as a whole. A
        /// sentence of nothing else is kept as it is: "proszę?" alone asks to repeat.
        /// </summary>
        public required string[] Fillers { get; init; }
        /// <summary>Forms of a name that are an everyday word here (Polish "jak", how): a name only when nothing else fits.</summary>
        public string[] NotNames { get; init; } = Array.Empty<string>();
        /// <summary>A name as Whisper writes it in two words at the start ("Ja, ik" for Jack): only when nothing else fits.</summary>
        public (string Words, string Coach)[] NamesInTwo { get; init; } = Array.Empty<(string, string)>();
        /// <summary>All coaches at once ("everyone quiet"), as the first or the last words.</summary>
        public required string[] Everyone { get; init; }
        /// <summary>The whole sentence is one of these.</summary>
        public required (TalkBackAsk Ask, Regex Re)[] Commands { get; init; }
        /// <summary>A sentence about what a coach said or did: a note, not a question.</summary>
        public required Regex Note { get; init; }
        /// <summary>
        /// A command with a word or three more, as Whisper adds them ("répète si de play"): only when the sentence is no
        /// note ("repite siempre lo mismo" is about a coach line).
        /// </summary>
        public (TalkBackAsk Ask, Regex Re)[] LooseCommands { get; init; } = Array.Empty<(TalkBackAsk, Regex)>();
        /// <summary>In order: the first that matches. Fuel before laps ("how many laps of fuel").</summary>
        public required (TalkBackAsk Ask, Regex Re)[] Questions { get; init; }
        public required Regex Ahead { get; init; }
        public required Regex Behind { get; init; }
    }

    private static Regex R(string pattern) =>
        new(pattern, RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Dictionary<string, LangWords> Words = new()
    {
        ["en"] = new LangWords
        {
            Greetings = new[] { "hey", "hi", "ok", "okay", "oi", "yo", "so", "right" },
            Fillers = new[] { "please", "pls", "mate", "buddy", "pal", "uh", "um", "er", "erm", "ah", "just", "quickly" },
            Everyone = new[] { "everyone", "everybody", "all of you", "you all", "guys", "team", "boys", "all" },
            Commands = new[]
            {
                (TalkBackAsk.Repeat, R(@"^(can you |could you )?(repeat|say again|say that again|say it again|come again|once more|one more time|again|pardon|sorry|what|sorry what|what was that|what did you say|what did he say|(i )?(didnt|did not) (catch|get|hear) that)( that| it)?$|^repeat( \w+){1,2}$")),
                (TalkBackAsk.Quiet, R(@"^(be quiet|quiet|keep quiet|quiet down|silence|be silent|shut up|hush|sh+|stop talking|not now|enough|give me a (lap|break|minute)|leave me alone|zip it|radio silence)( (now|for (a|one) lap|for now|for a bit|for a while))?$")),
                (TalkBackAsk.TalkAgain, R(@"^((you can|you may|ok you can) )?(talk|speak|chat) (to me )?(again|now)$|^(you can|go ahead and) (talk|speak)$|^(im|i am) (back|listening)( again)?$|^talk to me$|^back on( the radio)?$|^radio (back )?on$")),
            },
            Note = R(@"\b(said|says|saying|told|tells|telling|wrong|incorrect|should have|shouldnt|wasnt|werent|was|were|why|bug|bad|too (early|late|long|much|many|often|soon|quiet|loud)|keeps? (saying|telling)|i want|i would like|would be nice|it would be|every lap|each lap|stop (saying|telling|it|that|this)|dont (say|tell))\b"),
            Questions = new[]
            {
                (TalkBackAsk.Fuel, R(@"\b(fuel|petrol|gas)\b|\bhow much (field|feel|fool)\b|\b(enough|make it) (to|till|until) the (end|flag|finish)\b")),
                (TalkBackAsk.LapsLeft, R(@"\b(laps?|lapse) (left|to go|remaining)\b|\bhow (many|much) (more )?(laps|time)\b|\btime (left|remaining)\b|\bhow long (to go|left)\b|\bwhen does (it|the race|the session) end\b")),
                (TalkBackAsk.NextStop, R(@"\b(box|boxing|pit|pitting|pits|pitstop)\b|(?<=.)\bstops?\b|\bwhen do (i|we) (boss|bucks|books)\b")),
                (TalkBackAsk.Gap, R(@"\b(gap|gaps|interval|split|how far|distance)\b|\bwhos (ahead|in front|behind)\b|\bwho is (ahead|in front|behind)\b")),
                (TalkBackAsk.Position, R(@"\bposition\b|\b(what|which) (place|pos)\b|\bwhat p\b")),
            },
            Ahead = R(@"\b(ahead|in front|front|leader|lead|first)\b"),
            Behind = R(@"\b(behind|back|following|chasing)\b"),
        },
        ["nl"] = new LangWords
        {
            Greetings = new[] { "hey", "he", "hoi", "ok", "oke", "okay", "zeg", "nou", "ja", "nee" },
            NamesInTwo = new[] { ("ja ik", "Jack") },
            Fillers = new[] { "alsjeblieft", "alstublieft", "aub", "even", "eventjes", "effe", "eens", "maar", "nou", "dan", "eh", "ehm", "uh", "gewoon", "toch", "dus", "graag" },
            Everyone = new[] { "iedereen", "allemaal", "jullie allemaal", "jongens", "mannen", "heren", "jullie" },
            Commands = new[]
            {
                (TalkBackAsk.Repeat, R(@"^(herh\w+( dat| het)?|zeg (dat|het) (nog eens|nog een keer|opnieuw)|nog een keer|nog eens|opnieuw|wat zei je|wat zeg je|wat zei (je|jij) daar|sorry|pardon|wat|watte|wablief|ik (verstond|hoorde) je niet|niet verstaan|kom again)$")),
                (TalkBackAsk.Quiet, R(@"^(stil|still|stilte|wees stil|stil nu|s+t+|kop dicht|mond dicht|ho(u|ud|e) je (mond|kop)|niet nu|rustig|rust|genoeg|laat me met rust|stop met praten|radiostilte)( (nu|een ronde|voor een ronde))?$")),
                (TalkBackAsk.TalkAgain, R(@"^((je|jullie) (mag|mogen) (weer )?(praten|spreken)( weer)?|praat weer|(je|jullie) (mag|mogen) weer|ik luister( weer)?|ga je gang|praat)$")),
            },
            Note = R(@"\b(zei|zegt|zeggen|gezegd|riep|roept|vertelde|vertelt|ik wil|het zou|zou fijn|elke ronde|iedere ronde|verkeerd|fout|onzin|klopt niet|klopte niet|had moeten|was|waren|waarom|te (vroeg|laat|lang|vaak|veel|stil|hard)|slecht|bug|blijft (zeggen|roepen)|hou op|houd op|stop met)\b"),
            Questions = new[]
            {
                (TalkBackAsk.Fuel, R(@"\bbran\w{0,2}sto\w{0,2}\b|\b(benzine|fuel|tank)\b|\b(halen|redden) (we|ik) (het|de finish|de vlag|het einde)\b|\bgenoeg tot (het einde|de finish|de vlag)\b")),
                (TalkBackAsk.LapsLeft, R(@"\b(rondes?|ronden) (nog|te gaan|over)\b|\bhoeveel (rondes?|ronden|tijd)\b|\bnog (te gaan|over)\b|\bhoe lang nog\b|\bwanneer (is het|is de race|zijn we) (klaar|afgelopen|voorbij)\b")),
                (TalkBackAsk.NextStop, R(@"\b(box|boxen|pit|pitten|pits|pitstop|stoppen|binnenkomen|binnen)\b|(?<=.)\bstop\b")),
                (TalkBackAsk.Gap, R(@"\b(gat|gap|verschil|afstand|achterstand|voorsprong|interval)\b|\bwie (zit|rijdt|ligt) er (voor|achter)\b")),
                (TalkBackAsk.Position, R(@"\b(positie|plek|plaats)\w*|\bhoeveelste\b|\bhoeveel ?is ?de\b")),
            },
            Ahead = R(@"\bvoor (me|mij|ons)\b|\b(voorligger|leider|koploper|vooruit|achterstand)\b|\bwie (zit|rijdt|ligt) er voor\b"),
            Behind = R(@"\bachter\b|\b(achterligger|voorsprong)\b"),
        },
        // The other languages as Normalize leaves them: no accents ("hör" is "hor", "écart" is "ecart", "ż" is "z"), but
        // Polish ł, German ß, Cyrillic й and ё and Korean as written. French elisions are glued ("d'essence" is "dessence").
        ["de"] = new LangWords
        {
            Greetings = new[] { "hey", "hallo", "hi", "ok", "okay", "also", "na", "so", "ja", "gut", "du" },
            Fillers = new[] { "bitte", "bitter", "mal", "doch", "denn", "kurz", "schnell", "eben", "einfach", "ah", "ahm", "eh", "ehm", "hm", "kumpel" },
            Everyone = new[] { "alle", "ihr alle", "alle zusammen", "leute", "jungs", "manner", "team" },
            Commands = new[]
            {
                (TalkBackAsk.Repeat, R(@"^(wiederh(ol|or)\w*( (das|es|mal|nochmal))*|sag(s|t)?( das| es)? (noch ?mal|noch einmal|nochmals|wieder)|noch ?mal|noch einmal|nochmals|wie|was|wie war das|was (hast du|hat er|sagst du|war das|meinst du)( gesagt)?|ich hab\w? (das|dich|es) nicht (verstanden|gehort|mitbekommen)|nicht verstanden|sorry|entschuldigung|ha)$")),
                (TalkBackAsk.Quiet, R(@"^((jetzt|eine runde) )?(ruhe|ruhig|still|stille|leise|sei (eine runde |jetzt )?(still|ruhig|leise)|seid (still|ruhig|leise)|halt (die klappe|den mund|die schnauze)|haltet (die klappe|den mund)|klappe|schnauze|schweig|schweigt|ps+t|sch+|nicht jetzt|jetzt nicht|genug|es reicht|lass mich( in ruhe)?|lasst mich in ruhe|hor auf zu (reden|quatschen|sprechen|labern)|funkstille)( (jetzt|eine runde|fur eine runde))?$")),
                (TalkBackAsk.TalkAgain, R(@"^((du |ihr )?(kannst|konnt|darfst|durft)( du| ihr)? (jetzt )?(wieder|weiter) (reden|sprechen|quatschen)|(du |ihr )?(kannst|konnt|darfst|durft) wieder|(rede|red|sprich|redet) (wieder|weiter)|ich hore( wieder)?( zu)?|ich bin wieder da|funk (wieder )?an|leg los)$")),
            },
            Note = R(@"\b(gesagt|sagt|sagte|sagten|meinte|gemeint|gerufen|rief|ruft|erzahlt\w*|falsch|stimmt nicht|stimmte nicht|hatte|sollte|war|waren|warum|wieso|weshalb|zu (fruh|spat|lang|lange|oft|viel|viele|leise|laut)|immer wieder|standig|ich will|ich mochte|ich hatte gern|ware (schon|gut|nett)|jede runde|jeder runde|hor auf|hort auf|sag nicht|sag mir nicht|nicht mehr sagen|schlecht|bug|ansage\w*|meldung\w*|funkspruch\w*)\b"),
            Questions = new[]
            {
                (TalkBackAsk.Fuel, R(@"\b(sprit|benzin|kraftstoff|treibstoff|fuel)\w*|\btank(inhalt|fullung)?\b|\b(reicht|reichts|langt)( es| das| der sprit)?( bis)? (zum|ins) (ende|ziel)\b|\b(schaffen|komme|kommen) (wir|ich) (es )?(bis )?(zum|ins) (ende|ziel)\b")),
                (TalkBackAsk.LapsLeft, R(@"\brunden (noch|ubrig|verbleibend|zu fahren|zu gehen)\b|\bwie ?viele? (runden|zeit)\b|\b(zeit|runden) (ubrig|verbleibend)\b|\bwie lange?( er)? noch\b|^wie lange?$|\bwann ist (das rennen|es|die session) (vorbei|zu ende|aus)\b|\brest(zeit|runden)\b")),
                (TalkBackAsk.NextStop, R(@"\b(box\w*|pit|pits|pitstop|tankstop\w*|reinkommen|einkommen|rein|reinfahren)\b|(?<=.)\bstopp?\b")),
                (TalkBackAsk.Gap, R(@"\b(abstand\w*|lucke|gap|vorsprung|ruckstand|intervall|differenz|wie weit)\b|\bwer (ist|fahrt|liegt) (vor|hinter)\b")),
                (TalkBackAsk.Position, R(@"\b(position|platz|platzierung|rang)\b|\bwie ?vielte\w*")),
            },
            Ahead = R(@"\bvor (mir|uns)\b|\b(vorne|vordermann|fuhrend\w*|spitze|fuhrung|ruckstand|leader)\b|\bwer (ist|fahrt|liegt) vor\b"),
            Behind = R(@"\bhinter (mir|uns)\b|\b(hinten|hintermann|verfolger|vorsprung)\b|\bwer (ist|fahrt|liegt) hinter\b"),
        },
        ["fr"] = new LangWords
        {
            // "et": Whisper small writes "Hé Carlo" as "Et Carlo".
            Greetings = new[] { "hey", "he", "eh", "et", "salut", "ok", "okay", "dis", "bon", "alors", "allo", "oui", "ouais" },
            Fillers = new[] { "sil te plait", "sil vous plait", "stp", "svp", "euh", "heu", "bah", "ben", "donc", "juste", "vite", "rapidement", "mon pote" },
            Everyone = new[] { "tout le monde", "tous", "vous tous", "les gars", "lequipe", "equipe" },
            Commands = new[]
            {
                (TalkBackAsk.Repeat, R(@"^(repet\w*( (ca|le|encore))?|(tu peux|peux tu|vous pouvez) (repeter|redire)( ca)?|(redis|rod+i)\w*( (le|ca|moi))?|encore une fois|une autre fois|pardon|quoi|comment|hein|quest ce que tu( as( dit)?| dis)?|tu as dit quoi|quas tu dit|jai pas (compris|entendu)|je nai pas (compris|entendu)|pas compris|desole)$")),
                (TalkBackAsk.Quiet, R(@"^(silence|silense|silace|silance|se lance|selance|celance|chut|ch+|tais toi|tes toi|taisez vous|tu peux te taire|vous pouvez vous taire|ferme la|fermez la|la ferme|ta gueule|pas maintenant|ca suffit|assez|laisse moi tranquille|laissez moi tranquille|arrete de parler|arretez de parler|du calme|silence radio)( (maintenant|un tour|pendant un tour|pour un tour))?$")),
                (TalkBackAsk.TalkAgain, R(@"^((tu |vous )?(peux|pouvez|as le droit de) (de nouveau |a nouveau )?(reparl\w*|parler|me parler|nous parler)( (de nouveau|a nouveau|encore|maintenant))?|reparle\w*( moi)?|parle moi|vas y parle|je tecoute( a nouveau)?|je suis de retour|radio on)$")),
            },
            Note = R(@"\b(dit|disait|a dit|crie|raconte|faux|fausse|mauvais|mauvaise|trop|aurait du|aurais du|devrait|[cjnst]?etai(s|t|ent)|nest pas|pas (bon|juste|vrai|correct)|pourquoi|bug|je veux|je voudrais|jaimerais|ce serait|chaque tour|a chaque tour|tous les tours|arrete|arretez|dis pas|ne dis plus|ne me dis plus|messages?|annonces?|appels?)\b"),
            LooseCommands = new[] { (TalkBackAsk.Repeat, R(@"^repet\w*( \w+){1,4}$")) },
            Questions = new[]
            {
                (TalkBackAsk.Fuel, R(@"\b[dl]?(essence|carburant)s?\b|\bcomb?ien (de |des )?(sens|sources?|sauces?|descen[st]e?s?|descend)\b|\b(fuel|jauge|reservoir|conso\w*)\b|\b(tenir|tiens|tient|tenons|tire|arriver|arrive|finir) jusqua (la fin|larrivee|au drapeau)\b")),
                (TalkBackAsk.LapsLeft, R(@"\bcombien de (tours|temps|tout)\b|\brestants?\b|\b(tours?|temps) (restants?|a faire)\b|\b(reste|restent) combien\b|\bquand (est ce que )?(ca|la course) (finit|se termine)\b")),
                (TalkBackAsk.NextStop, R(@"\b(box|stand|stands|pit|pits|arret|ravitaillement|rentrer|rentre|rentrons|marret\w*)\b|\bprochain reve\b")),
                (TalkBackAsk.Gap, R(@"\b[dl]?(ecar[td]e?|intervalle|avance)s?\b|\b(gap|distance|retard|loin)\b|\bqui est (devant|derriere)\b|\b(le|les) cars? avec\b|\bles cas avec\b|\bquel(le)? est (le|les) car(te)?s?\b|\bquarts? (devant|derriere)\b")),
                (TalkBackAsk.Position, R(@"\b(position|place|classement|rang)\b|\bcombien\w*ieme\b")),
            },
            Ahead = R(@"\bdevant\b|\b(leader|lidee|tete|premier|retard)\b"),
            Behind = R(@"\bderriere\b|\b(poursuivant|me suit|[dl]?avance)\b"),
        },
        ["es"] = new LangWords
        {
            Greetings = new[] { "hey", "oye", "ey", "eh", "hola", "vale", "ok", "okay", "bueno", "venga", "mira", "si" },
            Fillers = new[] { "por favor", "porfa", "porfavor", "em", "este", "pues", "solo", "rapido", "tio", "colega", "amigo" },
            Everyone = new[] { "todos", "todo", "a todos", "todo el mundo", "chicos", "equipo", "todos ustedes", "chavales" },
            Commands = new[]
            {
                (TalkBackAsk.Repeat, R(@"^(repite\w*( (eso|lo))?|repitelo|repitemelo|puedes repetir\w*( (eso|lo))?|otra vez|de nuevo|una vez mas|dilo (otra vez|de nuevo)|vuelve a decir\w*( eso)?|que|como|perdon|que (dijiste|has dicho|dices)|no (te |lo )?(entendi|escuche|oi)( eso| bien)?|lo siento)$")),
                (TalkBackAsk.Quiet, R(@"^(silenci\w*|(calla|calle)\w*|calate|caliate|cierra (la boca|el pico)|a callar|chis+t?|sh+|ahora no|basta|ya basta|suficiente|dejame (en paz|tranquilo)|deja de hablar|no hables|silencio de radio|silencio radio)( (ahora|una vuelta|por una vuelta|durante una vuelta))?$")),
                (TalkBackAsk.TalkAgain, R(@"^((ya )?(puedes|puede|podeis|pueden) (volver a )?(hablar|hablarme)( (otra vez|de nuevo|ya))?|habla( (otra vez|de nuevo))?|hablame|vuelve a hablar|te escucho|ya estoy|adelante( habla)?)$")),
            },
            Note = R(@"\b(dijo|dice|dijiste|dicho|decia|grito|falso|mala|incorrect\w*|equivocad\w*|demasiad[oa]s?|tendria que|deberia|debio|habia|era|eran|fue|estaba|esta mal|por que|porque|bug|quiero|me gustaria|seria|cada vuelta|todas las vueltas|deja de|para de|no digas|no me digas|siempre|mensajes?|avisos?|llamadas?)\b"),
            LooseCommands = new[] { (TalkBackAsk.Repeat, R(@"^repite\w*( \w+){1,3}$")) },
            Questions = new[]
            {
                (TalkBackAsk.Fuel, R(@"\b(combustible|gasolina|nafta|fuel|deposito)\b|\b(llego|llegamos|aguanto|aguanta|alcanza|alcanzo) (hasta )?(al|el|la) (final|meta|bandera)\b")),
                (TalkBackAsk.LapsLeft, R(@"\bvueltas? (quedan|restantes|faltan)\b|\bcuantas vueltas\b|\bcuanto tiempo\b|\bcuanto (falta|queda)( para (el final|terminar|acabar))?$|\b(quedan|faltan) (cuantas )?vueltas\b|\btiempo (restante|que queda)\b|\bcuando (termina|acaba)\b")),
                (TalkBackAsk.NextStop, R(@"\b(box|boxes|pit|pits|parada|paro|parar|entro|entrar|entramos|pitstop|repostar|reposto)\b|\bcuando (entra|entre)\b|\bvox(es|as)\b")),
                (TalkBackAsk.Gap, R(@"\b(diferencia|distancia|gap|intervalo|ventaja|hueco|lejos)\b|\bquien (va|esta|viene) (delante|detras|adelante|atras)\b")),
                (TalkBackAsk.Position, R(@"\b(posicion|puesto|lugar|clasificacion)\b")),
            },
            Ahead = R(@"\b(delante|adelante|lider|primero|cabeza)\b"),
            Behind = R(@"\b(detras|atras|me sigue|perseguidor|ventaja)\b"),
        },
        ["it"] = new LangWords
        {
            Greetings = new[] { "ehi", "hey", "ei", "ciao", "ok", "okay", "allora", "senti", "dai", "beh", "ecco", "si" },
            Fillers = new[] { "per favore", "perfavore", "per piacere", "eh", "ehm", "uhm", "mh", "un attimo", "solo", "veloce", "subito", "grazie" },
            NotNames = new[] { "ed", "gia" },
            Everyone = new[] { "tutti", "tutti quanti", "ragazzi", "squadra", "voi tutti", "tutti voi" },
            Commands = new[]
            {
                (TalkBackAsk.Repeat, R(@"^(ripet\w*( (questo|quello))?|ripenti|cos ?hai detto|puoi ripetere|di nuovo|ancora|ancora una volta|unaltra volta|come|cosa|che cosa|cosa hai detto|che hai detto|scusa|scusami|pardon|non (ho )?(capito|sentito)|dillo di nuovo|ridillo|ridimmelo|ridici)$")),
                (TalkBackAsk.Quiet, R(@"^(silenz\w*|zitto|zitti|sta(i)? zitto|state zitti|taci|tacete|basta|non ora|non adesso|lasciami (in pace|stare)|smetti di parlare|chiudi (il becco|la bocca)|sh+|silenzio radio)( (ora|adesso|un giro|per un giro))?$")),
                (TalkBackAsk.TalkAgain, R(@"^((ora |adesso )?(puoi|potete) (di nuovo |ancora |ricominciare a |tornare a )?(parlare|parlarmi)( (di nuovo|ancora|adesso|ora))?|parla( (di nuovo|ancora))?|parlami|ti ascolto|sono qui|vai pure|riprendi( a parlare)?|radio accesa)$")),
            },
            Note = R(@"\b(detto|dice|diceva|disse|gridato|urlato|sbagliat\w*|errat\w*|tropp[oiae]|avrebbe dovuto|avrei dovuto|doveva|era|erano|perche|bug|voglio|vorrei|sarebbe|ogni giro|tutti i giri|continua a|smetti\w*|non dire|non dirmi|non e giusto|sempre|messaggi?|chiamat[ae]|avvis[oi])\b|sbagliat|tardi\b"),
            Questions = new[]
            {
                (TalkBackAsk.Fuel, R(@"\b(carb[ou]rante|benzina|fuel|serbatoio)\b|\barriv(o|iamo) (alla fine|al traguardo|in fondo)\b|\bbast(a|era) (fino alla fine|per finire)\b")),
                (TalkBackAsk.LapsLeft, R(@"\bgiri (mancano|restano|rimasti|rimanenti|da fare)\b|\bquanti giri\b|\bquanto tempo\b|\bquanto manca( (alla fine|al traguardo|al termine))?$|\b(mancano|restano|rimangono) (quanti )?giri\b|\bquanti (ci |ne )?(ri)?(mancano|restano|rimangono)\b|\btempo (rimasto|rimanente)\b|\bquando finisce\b")),
                (TalkBackAsk.NextStop, R(@"\b(box|pit|pits|sosta|soste|pitstop|rientro|rientrare|rientriamo|fermo|fermarmi|fermata)\b")),
                (TalkBackAsk.Gap, R(@"\b(di ?stacco|gap|distanza|vantaggio|ritardo|intervallo|divario)\b|\bchi (ce|e) (davanti|dietro)\b")),
                (TalkBackAsk.Position, R(@"\b(posizione|posto|classifica)\b")),
            },
            Ahead = R(@"\b(davanti|avanti|leader|primo|testa|ritardo)\b"),
            Behind = R(@"\b(dietro|inseguitore|vantaggio|mi segue)\b"),
        },
        ["pt"] = new LangWords
        {
            Greetings = new[] { "ei", "hey", "oi", "ok", "okay", "olha", "entao", "beleza", "bom" },
            NamesInTwo = new[] { ("ja que", "Jack") },
            Fillers = new[] { "por favor", "porfavor", "pfv", "ai", "ne", "tipo", "cara", "mano", "parceiro", "rapidinho", "rapido", "hum", "eh" },
            Everyone = new[] { "todos", "todo mundo", "galera", "pessoal", "voces", "equipe", "rapaziada", "geral" },
            Commands = new[]
            {
                (TalkBackAsk.Repeat, R(@"^(repete\w*( isso)?|repita\w*( isso)?|pode repetir( isso)?|de novo|outra vez|mais uma vez|fala de novo|diz de novo|o que|que|como|o que (voce|tu) (disse|falou|diz)|que (voce )?(disse|falou)|nao (entendi|ouvi)( isso)?|desculpa|perdao|hein|ahn)$")),
                (TalkBackAsk.Quiet, R(@"^((o )?silencio|quieto|queto|fica quieto|fique quieto|calado|fica calado|cala a boca|cala boca|calabouca|cala se|calem se|chega|basta|agora nao|me deixa em paz|par[ae] de falar|sh+|psiu|silencio no radio)( (agora|uma volta|por uma volta|durante uma volta))?$")),
                (TalkBackAsk.TalkAgain, R(@"^((voce |voces |tu )?(pode|podem|ja pode) (voltar a )?(falar|me falar)( (de novo|novamente|agora))?|fala comigo|estou ouvindo|to ouvindo|voltei|volta a falar|radio ligado)$")),
            },
            Note = R(@"\b(disse|falou|dizendo|falando|gritou|errad\w*|incorret\w*|muito (cedo|tarde|longo)|cedo demais|tarde demais|demais|deveria|devia|era|eram|foi|estava|por que|porque|bug|quero|queria|gostaria|seria|toda volta|cada volta|todas as voltas|par[ae] de|nao diga|sempre|mensage(m|ns)|avisos?|chamadas?)\b"),
            LooseCommands = new[] { (TalkBackAsk.Repeat, R(@"^repete\w*( \w+){1,3}$")) },
            Questions = new[]
            {
                (TalkBackAsk.Fuel, R(@"\b(combustivel|comestivel|gasolina|fuel|tanque)\b|\b(chego|chegamos|da (pra|para) chegar) (ate )?(o |ao )?(fim|final)\b|\bda pra terminar\b")),
                (TalkBackAsk.LapsLeft, R(@"\bvoltas? (faltam|falta|falto|restam|restantes)\b|\bquantas voltas\b|\bquanto tempo\b|\bquanto( \w+){0,2} fal(ta|to)( para (o fim|o final|terminar|acabar))?$|\b(faltam|restam) (quantas )?voltas\b|\btempo (restante|que falta)\b|\bquando (termina|acaba)\b")),
                (TalkBackAsk.NextStop, R(@"\b(box|boxe|boxes|pit|pits|parada|paro|parar|entro|entrar|pitstop|reabastec\w*)\b")),
                (TalkBackAsk.Gap, R(@"\b(diferen\w*|distancia|gap|intervalo|vantagem|atraso)\b|\bquem (esta|ta|vem) (na frente|atras|a frente)\b")),
                (TalkBackAsk.Position, R(@"\b(posicao|lugar|colocacao|classificacao)\b")),
            },
            Ahead = R(@"\b(frente|lider|primeiro|atraso|adiante)\b"),
            Behind = R(@"\b(atras|tras|vantagem|perseguidor)\b"),
        },
        ["pl"] = new LangWords
        {
            Greetings = new[] { "hej", "hey", "ej", "halo", "ok", "okej", "dobra", "no", "słuchaj", "to", "a" },
            Fillers = new[] { "prosze cie", "prosze", "e", "eee", "yyy", "eh", "hm", "szybko", "tylko", "stary", "kolego" },
            NotNames = new[] { "jak" },
            Everyone = new[] { "wszyscy", "wszyscy razem", "wy wszyscy", "chłopaki", "panowie", "ekipa" },
            Commands = new[]
            {
                (TalkBackAsk.Repeat, R(@"^(powtorz\w*( to)?|mozesz powtorzyc( to)?|jeszcze raz|raz jeszcze|powiedz (to )?jeszcze raz|co|co mowisz|co (powiedzia[łl]es|powiedzia[łl]as|powiedzia[łl])|co takiego|s[łl]ucham|prosze|nie (dos[łl]ysza[łl]em|us[łl]ysza[łl]em|zrozumia[łl]em|s[łl]ysza[łl]em)( tego)?|nie rozumiem|sorry|przepraszam)$")),
                (TalkBackAsk.Quiet, R(@"^(cisza|cicho|badz cicho|badzcie cicho|zamknij sie( ze| w)?|zamknijcie sie|zamknij (dziob|jape|buzie)|morda|milcz|milczcie|nie teraz|dosc|wystarczy|daj mi spokoj|zostaw mnie( w spokoju)?|przestan (gadac|mowic)|sza|ci+|sz+|cisza w radiu)( (teraz|na okrazenie|przez okrazenie|na jedno okrazenie|przez jedno okrazenie))?$")),
                (TalkBackAsk.TalkAgain, R(@"^((juz |teraz )?(mozesz|mozecie|moze) (juz |znowu |znow |dalej |z powrotem )?(mowic|gadac|rozmawiac)( (znowu|znow|dalej|juz))?|mow( (znowu|dalej))?|gadaj( dalej)?|s[łl]ucham cie|jestem z powrotem|wroci[łl]em)$")),
            },
            Note = R(@"\b(powiedzia[łl]\w*|mowi[łl]\w*|mowi|krzycza[łl]\w*|zle|z[łl]y|z[łl]a|b[łl]ad\w*|b[łl]edn\w*|za ?(wczesnie|pozno|pusno|d[łl]ugo|czesto|duzo)|przysz[łl]\w*|poda[łlw]\w*|powinien\w*|powinno|by[łl]\w*|dlaczego|czemu|bug|chce|chcia[łl]\w*|co okrazenie|kazde okrazenie|na kazdym okrazeniu|przestan|nie mow|ciagle|zawsze|komunikat\w*|wezwani\w*)\b"),
            Questions = new[]
            {
                (TalkBackAsk.Fuel, R(@"\b(paliw|paniw)\w*|\b(benzyn\w*|fuel|bak|baku|zbiornik\w*)\b|\b(dojade|dojedziemy|dojdziemy|starczy|wystarczy) (do|na) (konca|mety|flagi)\b")),
                (TalkBackAsk.LapsLeft, R(@"\bokrazen\w* (zosta[łl]o|zostaje|do konca|pozosta[łl]o)\b|\b(ile|i le) (okrazen|czas\w*|jeszcze|do konca|zosta[łl]o)\b|\b(okraz\w*|czas\w*) zosta[łl]o\b|\b(zosta[łl]o|pozosta[łl]o) (ile )?(okrazen|czasu)\b|\bkiedy (koniec|meta|sie konczy)\b")),
                (TalkBackAsk.NextStop, R(@"\b(pit\w*|boks\w*|zjazd\w*|zjezdzam|zjechac|zjade|postoj\w*|tankowani\w*)\b|(?<=.)\bstop\b")),
                (TalkBackAsk.Gap, R(@"\b(odstep\w*|przewag\w*|strat\w*|roznic\w*|dystans\w*|gap|interwa[łl]\w*)\b|\bjak daleko\b|\bkto (jest|jedzie) (przede|przed|za|ze)\b")),
                (TalkBackAsk.Position, R(@"\b(pozycj\w*|miejsc\w*)\b|\bktor\w* jestem\b")),
            },
            Ahead = R(@"\b(przod\w*|sprzadu|przede mna|przed (mna|nami)|lider\w*|prowadz\w*|pierwsz\w*|strat\w*)\b"),
            Behind = R(@"\b((za|ze) (mna|nami)|z ty[łl]u|ty[łl]\w*|goni\w*|przewag\w*)\b"),
        },
        ["ru"] = new LangWords
        {
            Greetings = new[] { "эй", "слушай", "так", "ну", "ок", "окей", "алло", "ладно", "хорошо", "привет", "да" },
            Fillers = new[] { "пожалуйста", "плиз", "э", "эм", "ээ", "мм", "просто", "быстро", "давай", "ка", "же", "брат", "дружище" },
            Everyone = new[] { "все", "всем", "вы все", "ребята", "парни", "мужики", "команда", "народ" },
            Commands = new[]
            {
                (TalkBackAsk.Repeat, R(@"^(повтори(те)?( (это|ещ[её] раз))?|можешь повторить|ещ[её] раз|ещ[её] разок|скажи ещ[её] раз|что|чего|что что|как|что (ты )?с ?казал\w*|не (расслышал|понял|услышал)\w*|извини|прости|сорри)$")),
                (TalkBackAsk.Quiet, R(@"^(тихо|тиха|тише|тишина|замолчи|замолчите|помолчи|помолчите|молчи|молчать|за[тб]?к?нись|не сейчас|хватит|довольно|отстань|оставь меня в покое|(перестань|хватит) (говорить|болтать)|ш+|тс+|радиомолчание)( (сейчас|круг|один круг|на круг|на один круг))?$")),
                (TalkBackAsk.TalkAgain, R(@"^((ты |вы )?(теперь |уже )?(можешь|можете) (снова |опять |теперь |дальше )?(говорить|разговаривать)( (снова|опять|дальше))?|говори( (снова|дальше))?|продолжай|я (снова )?слушаю|я вернулся|радио включено)$")),
            },
            Note = R(@"\b(сказал\w*|говорил\w*|говорит|кричал\w*|неправильн\w*|ошиб\w*|неверн\w*|слишком|должен был|надо было|нужно было|был|была|было|были|почему|зачем|баг|хочу|хотел\w*|каждый круг|на каждом круге|перестань|не говори|вс[её] время|постоянно|сообщени\w*|вызов\w*|повтор(ил|ял)\w*)\b"),
            LooseCommands = new[] { (TalkBackAsk.Repeat, R(@"^повтори\w*( \w+){1,3}$")) },
            Questions = new[]
            {
                (TalkBackAsk.Fuel, R(@"\b(топлив\w*|бензин\w*|горюч\w*|бак|баке)\b|^хватит ?до|\bхватит (до (конца|финиша)|топлива)\b|\bдоед(у|ем) до (конца|финиша)\b")),
                (TalkBackAsk.LapsLeft, R(@"\bкруг\w* (осталось|остается|до конца|до финиша)\b|\bсколько (кругов|времени|ещ[её]|осталось)\b|\b(осталось|остается) (сколько )?(кругов|времени)\b|\bкогда (конец|финиш|закончится)\b|\bсколько до (конца|финиша)\b")),
                (TalkBackAsk.NextStop, R(@"\b(с?бокс\w*|пит|пи[тд] ?стоп|заезд\w*|заезжа\w*|заехать|остановк\w*|дозаправк\w*)\b|(?<=.)\bстоп\b")),
                (TalkBackAsk.Gap, R(@"\b(отрыв\w*|отставани\w*|разрыв\w*|дистанци\w*|интервал\w*|гэп|преимуществ\w*|далеко)\b|\bкто (впереди|сзади|позади|за мной|передо мной)\b")),
                (TalkBackAsk.Position, R(@"\b(позици\w*|полици\w*|мест\w*)\b")),
            },
            Ahead = R(@"\b(впереди|передо мной|спереди|лидер\w*|первы\w*|отставани\w*|вперед|вперёд)\b"),
            Behind = R(@"\b(сзади|позади|за мной|преследовател\w*|преимуществ\w*)\b"),
        },
        ["ja"] = new LangWords
        {
            Greetings = new[] { "ねえ", "ヘイ" },
            Fillers = new[] { "お願い", "お願いします" },
            Everyone = new[] { "みんな", "全員" },
            Commands = new[]
            {
                (TalkBackAsk.Repeat, R(@"^(もう一度|もう一回|繰り返して|もう一度言って|もう一回言って)(ください|くれる)?$")),
                (TalkBackAsk.Quiet, R(@"^(静かに|静かにして|黙って|話さないで|無線を切って)(ください)?$")),
                (TalkBackAsk.TalkAgain, R(@"^(また話して|また話していいよ|話していいよ|無線を戻して)(ください)?$")),
            },
            Note = R(@"(と言った|って言った|言ってた|間違って|間違え|遅すぎ|早すぎ|毎周|毎回|バグ|(?<!燃)料はあと(どれくらい|どのくらい))"),
            Questions = new[]
            {
                (TalkBackAsk.Fuel, R(@"(燃料|ガソリン).*(残|どれ|いくつ|足り|持つ|ある|何周)")),
                // Whisper small can write the lap counter 周 as its homophone 週; keep the fallback to this exact question.
                (TalkBackAsk.LapsLeft, R(@"(残り|あと).*(何周|何分|どれくらい|どのくらい)|(何周|何分).*(残|ある)|^あと何週$")),
                (TalkBackAsk.NextStop, R(@"(ピット|ピットストップ).*(いつ|何周|入る|入れば)|いつ.*ピット|^ビットにはいつ入る$")),
                (TalkBackAsk.Gap, R(@"(前|後ろ|ギャップ|差).*(差|間隔|ギャップ|何秒|どれくらい|どのくらい)")),
                (TalkBackAsk.Position, R(@"(順位|ポジション|何位)|^今の位は何$")),
            },
            Ahead = R(@"(前|先頭)"), Behind = R(@"(後ろ|後方)"),
        },
        // Korean glues its particles to the word ("연료는", "간격은"), and Whisper's spacing varies ("말해 줘", "말해줘"): the
        // patterns match stems, without word boundaries, and an optional space between the parts.
        ["ko"] = new LangWords
        {
            Greetings = new[] { "야", "저기", "자", "오케이", "헤이", "이봐", "어이", "좋아", "그래" },
            Fillers = new[] { "좀", "제발", "빨리", "그냥", "잠깐", "어", "음", "아", "씨", "님" },
            // 제게 ("to me") is how Whisper small writes 잭 before 다시.
            NotNames = new[] { "제게" },
            Everyone = new[] { "모두", "다들", "여러분", "전부", "모두들", "얘들아", "너희들", "팀" },
            Commands = new[]
            {
                (TalkBackAsk.Repeat, R(@"^(다시( ?한 ?번)?( ?(말해|얘기해|해)( ?(줘|줄래|주세요|줘요|봐))?)?|한 ?번 ?더( ?(말해|얘기해)( ?(줘|주세요))?)?|뭐(라고)?( ?(했어|했어요|그랬어|하셨어요))?요?|뭐고|자신 ?말해( ?(줘|주세요))?|반복( ?해)?( ?(줘|주세요))?|(잘 ?)?못 ?들었어요?|안 ?들려요?)$")),
                (TalkBackAsk.Quiet, R(@"^((한 ?랩|한 ?바퀴|한 ?동안|한 도 한|지금)( ?(동안|만))? ?)?(조용(히|하게)( ?(해|하세요|해요))?( ?(줘|줄래|주세요|줘요))?|조용|쉿|쉬잇|닥쳐|그만( ?(해|하세요|해요|말해))?|말 ?(하지 ?마|걸지 ?마)요?|입 ?다물어|지금은 ?(안 ?돼|아니야|말고)|시끄러워|무전 ?(금지|꺼))( ?(한 ?랩|한 ?바퀴)( ?(동안|만))?)?$")),
                (TalkBackAsk.TalkAgain, R(@"^((이제|다시|이젠) ?)?(말 ?해도|얘기 ?해도) ?(돼|되|됩|괜찮|좋)\w*$|^((이제|다시|이젠) ?)?말해터( ?해)?$|^(이제 ?)?(말해|얘기해)( ?(줘|주세요))?$|^(다시 ?)?(듣고 ?있어|들을게)요?$|^무전 ?(다시 ?)?켜$")),
            },
            Note = R(@"(말했|말한|말하잖|했잖|그랬|라고|틀렸|틀린|틀려|잘못|안 ?맞|맞지 ?않|너무|늦었|일렀|했어야|해야 ?했|왜|버그|원해|원하|싶어|좋겠|매 ?랩|랩마다|바퀴마다|매번|계속|자꾸|그만|하지 ?마|으면 ?좋|콜|메시지|메세지|(^| )[았었]어)"),
            Questions = new[]
            {
                (TalkBackAsk.Fuel, R(@"(연료|(^| )(열|연)는|(^| )열 ?얼마|기름|휘발유|퓨얼|끝까지 ?(갈|가|버틸|버텨)|완주 ?(가능|할 ?수|돼))")),
                (TalkBackAsk.LapsLeft, R(@"(몇 ?(랩|바퀴|분)|몇 ?남았|남은 ?(랩|바퀴|시간)|(랩|바퀴|시간)(이|은|는)? ?(얼마나 ?)?남|얼마나 ?남았|^남았어요?$|언제 ?끝나)")),
                (TalkBackAsk.NextStop, R(@"(피트|피팅|피티|핏 ?인|핏 ?스톱|박스|정비|주유|스톱|스탑|언제 ?들어(가|와|갈|올))")),
                (TalkBackAsk.Gap, R(@"(간격|차이|갭|격차|거리|얼마나 ?떨어|누가 ?(앞|뒤)|(앞|뒤)에 ?누가|앞 ?차|뒤 ?차)")),
                (TalkBackAsk.Position, R(@"(순위|몇 ?(위|등|번째)|포지션|위치)")),
            },
            Ahead = R(@"(앞|선두|리더|1등|일등|1위)"),
            Behind = R(@"(뒤|후방|따라오|쫓아오)"),
        },
    };

    /// <summary>
    /// The coach a sentence is said to: a name first (after a greeting: "hey Carlo, ...") or last. Null when none is named, as
    /// for "how much fuel?" after a wake word (MainWindow.TalkBack then puts the wake word's coach in front).
    /// </summary>
    public static string? CoachSpokenTo(string heard, string lang)
    {
        if (string.IsNullOrWhiteSpace(heard) || !Words.TryGetValue(Base(lang), out var w)) return null;
        var words = Normalize(WithoutRepeats(heard)).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 0 && w.Greetings.Contains(words[0])) words.RemoveAt(0);
        return words.Count == 0 ? null : TakeName(words, 0, false, w) ?? TakeName(words, words.Count - 1, false, w);
    }

    /// <summary>
    /// A note a wake word started, without the wake phrase as Whisper wrote it ("Hekarlo", "Hek alho", "Ej Jack", "Hef Red",
    /// "Hey Fred", 24 October 2026): the first one to three words when, run together, they sound like "hey", "he" or "a" and
    /// the coach's name, or the name alone. What is left is the question (MainWindow.TalkBack puts the name in front again,
    /// so "Carlo, raceplan lengte 20 ronden" reaches Carlo's rules without "Hekarlo" in it).
    /// </summary>
    /// <summary>
    /// What is left after a wake phrase of the driver's own ("radio Carlo", 10 November 2026): its words at the start, as
    /// Whisper wrote them, matched loosely (one to two more or fewer words run together, a third of the letters off).
    /// </summary>
    public static string WithoutPhrase(string heard, string phrase)
    {
        var raw = heard.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string target = Normalize(phrase).Replace(" ", "");
        if (raw.Length == 0 || target.Length < 3) return heard;
        int words = phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        int bestTake = 0;
        double bestScore = double.MaxValue;
        for (int take = 1; take <= Math.Min(words + 2, raw.Length); take++)
        {
            string run = string.Concat(raw.Take(take).Select(w => Normalize(w).Replace(" ", "")));
            int distance = Distance(run, target);
            if (distance > Math.Max(1, target.Length / 3)) continue;
            double score = distance / (double)target.Length;
            if (score < bestScore) (bestScore, bestTake) = (score, take);
        }
        return bestTake == 0 ? heard : string.Join(' ', raw.Skip(bestTake)).TrimStart(',', '.', '!', '?', ' ');
    }

    public static string WithoutWakePhrase(string heard, string coach, string lang)
    {
        var raw = heard.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var forms = Names.FirstOrDefault(n => n.Coach == coach).Forms;
        if (raw.Length == 0 || forms == null) return heard;
        var leads = new[] { "hey", "he", "hi", "hej", "ej", "e", "a", "" };
        // The closest of one, two or three words run together, not the longest that is close enough ("Ej Jack, hoe ..." is two)
        int bestTake = 0;
        double bestScore = double.MaxValue;
        for (int take = 1; take <= Math.Min(3, raw.Length); take++)
        {
            string run = string.Concat(raw.Take(take).Select(w => Normalize(w).Replace(" ", "")));
            if (run.Length < 3) continue;
            foreach (var form in forms.Where(f => f.Length >= 3 && !IsHangul(f)))
                foreach (var lead in leads)
                {
                    string target = lead + form;
                    int distance = Distance(run, target);
                    if (distance > Math.Max(1, target.Length / 3)) continue;
                    double score = distance / (double)target.Length;
                    if (score < bestScore) (bestScore, bestTake) = (score, take);
                }
        }
        return bestTake == 0 ? heard : string.Join(' ', raw.Skip(bestTake)).TrimStart(',', '.', '!', ' ');
    }

    /// <summary>
    /// What <paramref name="heard"/> asks for, in <paramref name="lang"/>; null when it is a note (or nothing the coaches
    /// answer).
    /// </summary>
    public static TalkBackRequest? Understand(string heard, string lang)
    {
        if (string.IsNullOrWhiteSpace(heard) || !Words.TryGetValue(Base(lang), out var w)) return null;
        heard = WithoutRepeats(heard);
        // The names as written first; only when that gives nothing, the names as Whisper also writes them ("Kallo", "Red").
        return Parse(heard, w, lang, fuzzy: false) ?? Parse(heard, w, lang, fuzzy: true);
    }

    /// <summary>
    /// A sentence said once, as Whisper sometimes writes it over and over: "Traffic did not hinder me. Traffic did not hinder
    /// me. Traffic did not hinder me. Traffic" (a voice note of 23 October, 2.8 s of sound) was too long to be understood.
    /// </summary>
    public static string WithoutRepeats(string heard)
    {
        var sentences = Regex.Split(heard.Trim(), @"(?<=[.!?。])\s+").Where(x => x.Length > 0).ToList();
        if (sentences.Count < 2) return heard;
        var kept = new List<string> { sentences[0] };
        for (int i = 1; i < sentences.Count; i++)
        {
            string a = Normalize(kept[^1]), b = Normalize(sentences[i]);
            if (b == a || b.Length > 0 && a.StartsWith(b, StringComparison.Ordinal) && i == sentences.Count - 1) continue;
            kept.Add(sentences[i]);
        }
        return string.Join(' ', kept);
    }

    private static TalkBackRequest? Parse(string heard, LangWords w, string lang, bool fuzzy)
    {
        var words = Normalize(heard).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        // A thank-you whose word is also a filler ("grazie, Jack": Italian says grazie after a request too)
        string? thanked = ThankedCoach(words, w, lang, fuzzy);
        if (thanked != null) return new TalkBackRequest(TalkBackAsk.Thanks, thanked, false, heard.Trim());
        // The fillers first, so a name before "please" is still the last word ("silencio, Jack, por favor").
        if (WithoutFillers(words, w) is { Count: > 0 } kept) words = kept;

        // The name: first (after a greeting) or last. "Everyone" the same way.
        string coach = "";
        bool everyone = false;
        // Whisper in Dutch hears "Jack" as "Ja, ik", in Portuguese as "Já que" (ja is also a greeting, so before those go).
        if (fuzzy)
            foreach (var (said, name) in w.NamesInTwo)
            {
                var parts = said.Split(' ');
                if (words.Count <= parts.Length || !words.Take(parts.Length).SequenceEqual(parts)) continue;
                words.RemoveRange(0, parts.Length);
                coach = name;
                break;
            }
        while (words.Count > 0 && w.Greetings.Contains(words[0])) words.RemoveAt(0);
        // Japanese Whisper often writes a coach and the following request without a separator. Only split
        // known request openings: e.g. ジャックポット must not be mistaken for Jack's name.
        if (coach.Length == 0 && Base(lang) == "ja" && words.Count > 0)
        {
            foreach (var (form, name) in new[] { ("ジャック", "Jack"), ("じゃく", "Jack"), ("カルロ", "Carlo"), ("フレッド", "Fred") })
            {
                if (!words[0].StartsWith(form, StringComparison.Ordinal)) continue;
                string tail = words[0][form.Length..];
                if (!Regex.IsMatch(tail, @"^(調子|走り|燃料|ガソリン|レース|静か|黙って|もう|また|タイヤ|ブレーキ|ピット|何|どこ|いつ|あと|残り|前|後ろ|今|ありがとう|聞こえ|無線|プッシュ|疲れ|ごめん|セットアップ)")) continue;
                words[0] = tail;
                coach = name;
                break;
            }
        }
        if (coach.Length > 0) { }
        else if (TakeName(words, 0, fuzzy, w) is { } first) coach = first;
        else if (TakeEveryone(words, w, atStart: true)) everyone = true;
        while (words.Count > 0 && w.Greetings.Contains(words[0])) words.RemoveAt(0);
        if (coach.Length == 0 && !everyone)
        {
            if (TakeName(words, words.Count - 1, fuzzy, w) is { } last) coach = last;
            else if (TakeEveryone(words, w, atStart: false)) everyone = true;
        }
        if (words.Count == 0) return null;
        string rest = string.Join(' ', words);

        foreach (var (ask, re) in w.Commands)
            if (re.IsMatch(rest)) return new TalkBackRequest(ask, coach, everyone, heard.Trim());

        // A setup fact before the note veto: "the camber was already at the max" is exactly what a driver says about the
        // setup screen (TalkBack.Setup.cs). Carlo takes it, whoever was named.
        // A setup fact that names no setting gives way to what was said about the race: "there is no pit stop in this race"
        // reads like "there is no ..." of the setup screen, and Carlo asked "which setting do you mean?" (ACC, 11 November 2026).
        var raceFacts = RaceFactsIn(heard, words.Count, lang);
        if (SetupFactIn(rest, words.Count, heard, lang) is { } fact && (fact.Params.Count > 0 || raceFacts == null))
            return new TalkBackRequest(TalkBackAsk.SetupFact, coach, everyone, heard.Trim(), fact);

        // What the race will be like (TalkBack.Race.cs), before Carlo's questions: "one mandatory stop" names a stop, and
        // "the race is 20 laps" names laps, but neither asks
        if (raceFacts is { } race)
            return new TalkBackRequest(TalkBackAsk.RaceInfo, coach, everyone, heard.Trim(), Race: race);

        // A question or remark for a coach (TalkBack.Chat.cs): the car, the weather, the laps, the driving, thanks, "I'm tired".
        // Before Jack's corner requests ("where do I brake for turn 5?" is no request to practise it) and the note veto ("how
        // was that lap?" says "was").
        if (ChatIn(rest, words, coach, everyone, heard, lang, w) is { } chat) return chat;

        // Jack (TalkBack.Jack.cs): traffic and "another corner" before the note veto, as "there was traffic" is said in the past.
        // A corner by number or name before the veto too ("I want to practise turn 5"), but after Carlo's questions: "how much
        // fuel do I lose in turn 5" asks about fuel, and a verb as plain as "do" must not take "do we have enough fuel?".
        var jack = JackRequestIn(rest, words, coach, everyone, heard, lang);
        if (jack is { Ask: TalkBackAsk.Traffic } or { Corner.Kind: CornerAskKind.Another }) return jack;
        // A gear question before the note veto too: "was I in the right gear?" is said in the past (TalkBack.Jack.cs)
        if (GearQuestionIn(rest, words.Count, heard, lang)) return new TalkBackRequest(TalkBackAsk.Gear, coach, everyone, heard.Trim());

        if (w.Note.IsMatch(rest) || words.Count > MaxQuestionWords || AboutOtherCar(rest, lang)) return jack;
        foreach (var (ask, re) in w.LooseCommands)
            if (re.IsMatch(rest)) return new TalkBackRequest(ask, coach, everyone, heard.Trim());
        foreach (var (ask, re) in w.Questions)
        {
            if (!re.IsMatch(rest)) continue;
            var found = ask;
            if (ask == TalkBackAsk.Gap)
            {
                bool ahead = w.Ahead.IsMatch(rest), behind = w.Behind.IsMatch(rest);
                if (ahead != behind) found = ahead ? TalkBackAsk.GapAhead : TalkBackAsk.GapBehind;
            }
            return new TalkBackRequest(found, coach, everyone, heard.Trim());
        }
        return jack;
    }

    private static List<string> WithoutFillers(List<string> words, LangWords w)
    {
        string text = " " + string.Join(' ', words) + " ";
        foreach (var phrase in w.Fillers.Where(f => f.Contains(' ')).OrderByDescending(f => f.Length))
            while (text.Contains(" " + phrase + " ")) text = text.Replace(" " + phrase + " ", " ");
        return text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(x => !w.Fillers.Contains(x)).ToList();
    }

    private static string? TakeName(List<string> words, int at, bool fuzzy, LangWords w)
    {
        if (at < 0 || at >= words.Count) return null;
        string word = words[at];
        if (!fuzzy && w.NotNames.Contains(word)) return null;
        foreach (var (coach, forms) in Names)
            if (forms.Contains(word))
            {
                words.RemoveAt(at);
                return coach;
            }
        if (!fuzzy) return null;

        // A name glued to the next word ("Jakstill"): only at the start, and only the forms of three letters or more.
        if (at == 0)
            foreach (var (coach, forms) in Names)
                if (forms.FirstOrDefault(f => f.Length >= 3 && word.Length >= f.Length + 3 && word.StartsWith(f)) is { } form)
                {
                    words[0] = word[form.Length..];
                    return coach;
                }

        // A name that sounds the same: one sound off ("kallo", "karla", "red", "vred"; Korean "책" for 잭, one letter of the
        // syllable off).
        string sound = Sound(word);
        if ((IsHangul(word) ? sound.Length : word.Length) < 3) return null;
        string? best = null;
        foreach (var (coach, spoken) in SoundsLike)
            if (spoken.Any(s => Distance(sound, Sound(s)) <= 1))
            {
                if (best != null) return null;   // close to two names: neither
                best = coach;
            }
        if (best != null) words.RemoveAt(at);
        return best;
    }

    /// <summary>The names as they are said, in each script, for the names that sound the same.</summary>
    private static readonly (string Coach, string[] Spoken)[] SoundsLike =
    {
        ("Jack", new[] { "jack", "джек", "잭" }),
        ("Carlo", new[] { "carlo", "карло", "카를로" }),
        ("Fred", new[] { "fred", "фред", "프레드" }),
    };

    private static bool IsHangul(string word) => word.Any(c => c is >= '가' and <= '힣');

    /// <summary>
    /// A word as it sounds, roughly: c/ck/k alike, v and f alike, ph is f, no double letters. Korean in its letters (책 is
    /// ㅊ ㅐ ㄱ), so one letter off is one sound off as in the other scripts.
    /// </summary>
    private static string Sound(string word)
    {
        if (IsHangul(word)) return word.Normalize(NormalizationForm.FormD);
        var s = word.Replace("ck", "k").Replace("ph", "f").Replace("x", "ks");
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            char c = ch switch { 'c' => 'k', 'v' => 'f', 'y' => 'i', _ => ch };
            if (sb.Length == 0 || sb[^1] != c) sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Edits (insert, delete, change) from one to the other.</summary>
    private static int Distance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (int i = 1; i <= a.Length; i++)
        {
            int diag = row[0];
            row[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int up = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), diag + (a[i - 1] == b[j - 1] ? 0 : 1));
                diag = up;
            }
        }
        return row[b.Length];
    }

    private static bool TakeEveryone(List<string> words, LangWords w, bool atStart)
    {
        foreach (var phrase in w.Everyone.OrderByDescending(p => p.Length))
        {
            var parts = phrase.Split(' ');
            if (parts.Length > words.Count) continue;
            int from = atStart ? 0 : words.Count - parts.Length;
            if (parts.Where((p, i) => words[from + i] != p).Any()) continue;
            words.RemoveRange(from, parts.Length);
            return true;
        }
        return false;
    }

    /// <summary>Lower case, no accents (Latin script), no punctuation, no apostrophes ("what's" is "whats").</summary>
    public static string Normalize(string text)
    {
        var lower = text.ToLowerInvariant().Replace('’', '\'').Replace('‘', '\'').Replace("'", "");
        var sb = new StringBuilder(lower.Length);
        char letter = ' ';
        foreach (var c in lower.Normalize(NormalizationForm.FormD))
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat != UnicodeCategory.NonSpacingMark) letter = c;
            else if (letter < 0x0250) continue;   // the accent of a Latin letter; Cyrillic й keeps its mark
            sb.Append(char.IsLetterOrDigit(c) || cat == UnicodeCategory.NonSpacingMark ? c : ' ');
        }
        return Regex.Replace(sb.ToString().Normalize(NormalizationForm.FormC), @"\s+", " ").Trim();
    }

    // ── Carlo's answers ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Carlo's answer to a question, as phrase keys and values (CarloPhrases makes the sentence in the coach's language).
    /// Every answer says something, also when Carlo does not know yet: silence after a question sounds like the button failed.
    /// </summary>
    public static CoachMessage CarloAnswer(TalkBackAsk ask, TalkBackFacts f)
    {
        var m = new CoachMessage { Priority = 3, Topic = "talkback", MaxDelay = 10 };
        if (!f.InCar) return m.Add("talk_not_on_track");
        switch (ask)
        {
            case TalkBackAsk.Fuel: return Fuel(m, f);
            case TalkBackAsk.LapsLeft: return LapsLeft(m, f);
            case TalkBackAsk.NextStop: return NextStop(m, f);
            case TalkBackAsk.Gap:
            case TalkBackAsk.GapAhead:
            case TalkBackAsk.GapBehind: return Gaps(m, f, ask);
            case TalkBackAsk.Position:
                return f.Position > 0 && f.Cars > 1 ? m.Add("talk_position", new RacePosition(f.Position), f.Cars)
                     : f.Position > 0 ? m.Add("talk_position_alone", new RacePosition(f.Position))
                     : m.Add("talk_no_data");
            default: return CarloChat(ask, f, m);
        }
    }

    private static CoachMessage Fuel(CoachMessage m, TalkBackFacts f)
    {
        if (f.FuelLitres < 0) return m.Add("talk_no_data");
        if (f.LitresPerLap <= 0) return m.Add("talk_fuel_unmeasured", new Litres(f.FuelLitres));
        float laps = f.FuelLitres / f.LitresPerLap;
        m.Add("talk_fuel", new Litres(f.FuelLitres), new LapCount(laps));
        if (!f.Race || f.LapsToGo < 0) return m;
        // Carlo's plan first: when fuel goes in at the next stop he says so, never "enough" before calling that stop.
        if (f.NextStop is { FuelToAdd: > 0 } stop) return m.Add("talk_fuel_at_stop", new LapNumber(stop.Lap));
        if (laps >= f.LapsToGo + 0.2f) return m.Add("talk_fuel_enough", new Litres((laps - f.LapsToGo) * f.LitresPerLap));
        return m.Add("talk_fuel_short", new Litres((f.LapsToGo + 0.2f - laps) * f.LitresPerLap));
    }

    /// <summary>The clock is said in whole minutes from a minute and a half up (two at least: "1 minutes" has no right form).</summary>
    private const float MinutesFrom = 90f;

    private static CoachMessage LapsLeft(CoachMessage m, TalkBackFacts f)
    {
        if (f.Race && f.LapsToGo >= 0)
            return f.TimeLeft >= MinutesFrom ? m.Add("talk_time_and_laps", new Minutes(MathF.Round(f.TimeLeft / 60f)), new LapCount(f.LapsToGo))
                                             : m.Add("talk_laps_left", new LapCount(f.LapsToGo));
        if (f.TimeLeft >= MinutesFrom) return m.Add("talk_time_left", new Minutes(MathF.Round(f.TimeLeft / 60f)));
        if (f.TimeLeft > 0) return m.Add("talk_time_last_minute");
        return m.Add("talk_laps_unknown");
    }

    private static CoachMessage NextStop(CoachMessage m, TalkBackFacts f)
    {
        if (!f.Race) return m.Add("talk_stop_not_race");
        if (!f.PlanKnown) return m.Add("talk_stop_unknown");
        if (f.NextStop is not { } stop) return m.Add("talk_no_stop");
        return stop.Lap <= f.LapInProgress ? m.Add("talk_box_this_lap", f.NextStopWork)
                                           : m.Add("talk_next_stop", new LapNumber(stop.Lap), f.NextStopWork);
    }

    private static CoachMessage Gaps(CoachMessage m, TalkBackFacts f, TalkBackAsk ask)
    {
        if (!f.Race) return m.Add("talk_gap_not_race");
        bool ahead = ask is TalkBackAsk.Gap or TalkBackAsk.GapAhead, behind = ask is TalkBackAsk.Gap or TalkBackAsk.GapBehind;
        if (ahead)
        {
            if (f.Position == 1) m.Add("talk_leading");
            else if (float.IsNaN(f.GapAhead)) m.Add("talk_gap_ahead_unknown");
            else if (f.NameAhead.Length > 0) m.Add("talk_gap_ahead", new Seconds(f.GapAhead), new DriverName(f.NameAhead));
            else m.Add("talk_gap_ahead_car", new Seconds(f.GapAhead));
        }
        if (behind)
        {
            // A gap the game gives means somebody is there, whatever the count of the field says.
            if (!float.IsNaN(f.GapBehind))
                m.Add(f.NameBehind.Length > 0 ? "talk_gap_behind" : "talk_gap_behind_car", f.NameBehind.Length > 0
                    ? new object[] { new Seconds(f.GapBehind), new DriverName(f.NameBehind) } : new object[] { new Seconds(f.GapBehind) });
            else if (f.Cars > 0 && f.Position >= f.Cars) m.Add("talk_nobody_behind");
            else if (ask == TalkBackAsk.GapBehind) m.Add("talk_gap_behind_unknown");
        }
        return m.Phrases.Count > 0 ? m : m.Add("talk_no_data");
    }
}

/// <summary>What Carlo knows at the moment of a question (filled from the telemetry and his race engineer).</summary>
public sealed class TalkBackFacts
{
    /// <summary>In the car, with telemetry: otherwise "ask me again on track".</summary>
    public bool InCar { get; set; }
    /// <summary>A race session: only then do stops and gaps mean something.</summary>
    public bool Race { get; set; }
    /// <summary>Litres in the tank; below zero when the game does not give it.</summary>
    public float FuelLitres { get; set; } = -1f;
    /// <summary>Carlo's usage per lap; 0 when he has not measured it yet.</summary>
    public float LitresPerLap { get; set; }
    /// <summary>Laps to the flag, the running one counted for what is left of it; below zero when unknown.</summary>
    public float LapsToGo { get; set; } = -1f;
    /// <summary>Seconds on the session clock; zero or less when there is no clock.</summary>
    public float TimeLeft { get; set; }
    public int LapInProgress { get; set; }
    /// <summary>Carlo has a race plan (he knows the length and the usage).</summary>
    public bool PlanKnown { get; set; }
    public PlannedStop? NextStop { get; set; }
    public StopWork NextStopWork { get; set; }
    public int Position { get; set; }
    public int Cars { get; set; }
    /// <summary>Seconds to the car ahead and behind; NaN when unknown.</summary>
    public float GapAhead { get; set; } = float.NaN;
    public float GapBehind { get; set; } = float.NaN;
    public string NameAhead { get; set; } = "";
    public string NameBehind { get; set; } = "";

    // ── For the questions of TalkBack.Chat (NaN or 0 when the game does not give it) ──
    /// <summary>Tyre temperatures in the middle of the tread, front and rear average, degrees Celsius.</summary>
    public float TyreFront { get; set; } = float.NaN;
    public float TyreRear { get; set; } = float.NaN;
    /// <summary>
    /// Where Carlo calls the tyres cold and hot in his answers (degrees): his general numbers, or this car's own when the
    /// game gives its tyre window or the car was measured (CoachingEngine.CarLimit): a road tyre at 50 degrees is not cold.
    /// </summary>
    public float TyresCold { get; set; } = 60f;
    public float TyresHot { get; set; } = 110f;
    /// <summary>The temperatures between which this car's tyres do their work (measured over all drivers); NaN when unknown.</summary>
    public float TyreWorkLow { get; set; } = float.NaN;
    public float TyreWorkHigh { get; set; } = float.NaN;
    /// <summary>The pressures the car runs on the laps its tyres work best, front and rear, in the game's own unit; NaN when unknown.</summary>
    public float PressureWorkFrontLow { get; set; } = float.NaN;
    public float PressureWorkFrontHigh { get; set; } = float.NaN;
    public float PressureWorkRearLow { get; set; } = float.NaN;
    public float PressureWorkRearHigh { get; set; } = float.NaN;
    /// <summary>
    /// What this car holds, measured over every PitCrew driver who drove it (CarLimits), in g: cornering at 100 and at 200 km/h
    /// and braking at 100 and at 200 km/h. NaN where it was not measured (a car that does not reach 200 has no fast numbers).
    /// </summary>
    public float CarGripSlow { get; set; } = float.NaN;
    public float CarGripFast { get; set; } = float.NaN;
    public float CarBrakeSlow { get; set; } = float.NaN;
    public float CarBrakeFast { get; set; } = float.NaN;
    /// <summary>The car gains real grip from the air (true), does not (false), or was not measured fast enough (null).</summary>
    public bool? CarDownforce { get; set; }
    /// <summary>
    /// The lap this car's limits allow on this track and the quick laps it is laid beside (IdealLap), in seconds; NaN when
    /// the night has no lap it trusts for this car here.
    /// </summary>
    public float CarTrackLap { get; set; } = float.NaN;
    public float CarTrackQuick { get; set; } = float.NaN;
    /// <summary>Where to shift up in this car (its measured engine and the ratios driven); Unknown when the engine was not measured.</summary>
    public ShiftPlan Shift { get; set; }
    /// <summary>The most worn tyre, 0..1 worn (Carlo's own reading of the game's value).</summary>
    public float TyreWear { get; set; } = float.NaN;
    /// <summary>Tyre pressures as the game gives them (kPa in AMS2 and LMU, psi in Assetto Corsa), front and rear average.</summary>
    public float PressureFront { get; set; } = float.NaN;
    public float PressureRear { get; set; } = float.NaN;
    /// <summary>Brake temperatures, front and rear (hottest of the pair), and the car's window.</summary>
    public float BrakeFront { get; set; } = float.NaN;
    public float BrakeRear { get; set; } = float.NaN;
    public float BrakeCold { get; set; } = 300f;
    public float BrakeHot { get; set; } = 850f;
    /// <summary>Rain 0..1 now; which way it went over the last minute or so (+1 heavier, -1 easing, 0 the same).</summary>
    public float Rain { get; set; } = float.NaN;
    public int RainTrend { get; set; }
    /// <summary>Carlo's rain limits for this game (RaceEngineer.RainLimitsFor), for "wets or slicks?".</summary>
    public RaceEngineer.RainLimits RainLimits { get; set; } = RaceEngineer.DefaultRain;
    public float TrackTemp { get; set; } = float.NaN;
    public float AirTemp { get; set; } = float.NaN;
    /// <summary>The lap the driver said rain is expected (Carlo's race plan); 0 when he was not told.</summary>
    public int ForecastRainLap { get; set; }
    /// <summary>Damage 0..1 per part.</summary>
    public float DamageAero { get; set; } = float.NaN;
    public float DamageEngine { get; set; } = float.NaN;
    public float DamageSuspension { get; set; } = float.NaN;
    public float DamageBrakes { get; set; } = float.NaN;
    /// <summary>Lap times in seconds; 0 when there is none yet.</summary>
    public float LastLap { get; set; }
    public float BestLap { get; set; }
    /// <summary>The average of the last (up to three) clean laps, and the car ahead's last lap.</summary>
    public float RecentAverage { get; set; }
    public float AheadLastLap { get; set; }
    /// <summary>The leader's surname ("" when not known, or when it is the driver).</summary>
    public string Leader { get; set; } = "";
    /// <summary>Carlo's setup advice: the first change, and whether he has seen enough to give one.</summary>
    public PitCrewSharp.Core.Setup.SetupChange? SetupChange { get; set; }
    public bool SetupAdviceReady { get; set; }
    /// <summary>The tyres on the car (from the game's compound name; Unknown counts as dry, as in Carlo's own calls).</summary>
    public CompoundKind Compound { get; set; } = CompoundKind.Unknown;
    /// <summary>The fastest lap of the session: the time (0 when nobody has one), the surname and full name, and whether it is the driver's.</summary>
    public float FastestTime { get; set; }
    public string FastestName { get; set; } = "";
    public string FastestFullName { get; set; } = "";
    public bool FastestIsYou { get; set; }
}
