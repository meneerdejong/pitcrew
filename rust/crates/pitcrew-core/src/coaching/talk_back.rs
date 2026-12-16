//! Port of `Coaching/TalkBack.cs` (with `talk_back/chat.rs`, `jack.rs`, `race.rs` and `setup.rs` for the C# partials
//! `TalkBack.Chat.cs`, `.Jack.cs`, `.Race.cs` and `.Setup.cs`).
//!
//! Talking back to the coaches (22 October 2026): the voice-note button also takes a question or a short command. The
//! note is recorded as always; when what was said is a question Carlo can answer ("how much fuel?", "when do I
//! box?", "gap ahead?") or a command ("repeat that", "quiet", "you can talk again"), the coach answers as well.
//! Everything else stays a note, so a note about a coach line ("Carlo said box this lap, but I had fuel for two")
//! must not be taken for a question:
//!
//! - a command is the whole sentence (after the name and the words that carry nothing, like "please"), never a part
//!   of it;
//! - a sentence that talks about what a coach said ("said", "wrong", "too late", "why") is a note;
//! - a question is short ([`TalkBack::MAX_QUESTION_WORDS`] words at most) and names its subject (fuel, laps, box,
//!   gap, position).
//!
//! The words come from Whisper (SpeechRecognizer) in the app's language, so they can be a little off: the names in
//! the forms Whisper writes them ("Carlos"), punctuation, capitals and accents ignored. Pure logic:
//! tools/talkback-sim tests the C# on text, on Supertonic speech through Whisper, and on the driver's own voice notes
//! (none of them may become a question); the tests here replay what the C# gave for some twenty thousand sentences
//! (testdata/talkback_golden.txt).
//!
//! What is the Rust's own:
//!
//! - the phrase tables are the C# text, pattern for pattern; `re.rs` says how the three look-arounds in them are
//!   read by the `regex` crate, and `unicode.rs` gives `Normalize` the Unicode data .NET uses;
//! - Carlo's answers are a [`TalkMessage`] (`answer.rs`), as `CoachArg` has no place for the engineer's values;
//! - where the C# would throw (a corner number or a multiplier written in digits that are not 0-9, which `\d` takes
//!   and `int.Parse` does not), [`TalkBack::understand`] gives `None`: a note.

mod answer;
mod bridge;
mod chat;
mod jack;
mod race;
mod re;
mod setup;
#[cfg(test)]
mod tests;
mod unicode;
mod unicode_tables;

pub use answer::{RainLimits, StopWork, TalkMessage, TalkPhrase, TalkValue};
pub use jack::{CornerAsk, CornerAskKind};
pub use race::RaceFacts;
pub use setup::{SetupFact, SetupFactKind};

use self::re::{r, sentences, static_regex, Re};
use super::car_power::ShiftPlan;
use crate::setup::setup_model::SetupChange;
use crate::strategy::{CompoundKind, PlannedStop};
use std::collections::HashMap;
use std::sync::OnceLock;

/// What the driver asked for on the voice-note button.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum TalkBackAsk {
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
    /// What the car's setup can do, told to Carlo ([`TalkBackRequest::setup`]).
    SetupFact,
    /// A corner to practise, told to Jack ([`TalkBackRequest::corner`]).
    Corner,
    /// Traffic got in the way: Jack does not count the corners just driven.
    Traffic,
    /// Traffic did not get in the way: the passes Jack just threw away as traffic count after all.
    NoTraffic,
    /// What the race will be like, told to Carlo ([`TalkBackRequest::race`]).
    RaceInfo,
    /// Which gear in the corner Jack works on, asked to Jack ("What about the gear?").
    Gear,
    // ── The coaches as people to talk to (talk_back/chat.rs) ──
    /// Carlo: tyre temperatures (and wear when the game gives it).
    Tyres,
    TyrePressures,
    /// Carlo: what this car can do (its measured grip, downforce and braking; CarLimits), "what can this car do?".
    CarLimits,
    /// Carlo: at what engine speed to shift up in this car (its measured engine; CarPower), "when do I shift?".
    ShiftPoints,
    /// Carlo: brake temperatures against the car's window.
    Brakes,
    /// Carlo: rain now, which way it goes, track and air temperature, the forecast he was told.
    Weather,
    /// Carlo: damage, the worst parts.
    Damage,
    LastLap,
    BestLap,
    /// Carlo: the last laps against the car ahead (in a race) or against the best.
    Pace,
    /// Carlo: who leads (Fred, when he is asked).
    Leader,
    /// Carlo: his setup advice now.
    SetupAdvice,
    /// Carlo: push or save, from the fuel, the tyre heat, damage, the gaps and the laps to go.
    PushOrSave,
    /// Carlo: who has the fastest lap, against the driver's best (Fred, when he is asked).
    FastestLap,
    /// Carlo: wets or slicks, with the rain limits of his own box calls (RaceEngineer.RainHeavy...).
    TyreChoice,
    /// Jack: the session so far.
    HowAmIDoing,
    /// Jack: the corner that costs the most.
    WhereLosing,
    /// Jack: where to brake, for the corner said ([`TalkBackRequest::corner`]) or the one he works on.
    BrakePoint,
    /// Jack: the last lap, and where it went.
    HowWasLap,
    /// Jack: what to work on (he starts on a corner when there is none).
    WhatToWorkOn,
    /// Jack: where this game takes the lap on this track (TrackVerdicts), "where are the track limits strict?".
    TrackLimits,
    /// Fred: how the race goes.
    RaceStatus,
    /// "Stop telling me that", "I know": the line just said is not said again this session (safety calls stay).
    MuteThat,
    // Said to whoever spoke (TalkBack::is_reaction)
    Thanks,
    RadioCheck,
    Frustrated,
    Tired,
    Happy,
    Sorry,
}

impl TalkBackAsk {
    /// The name as the C# `ToString()` gives it.
    pub fn name(self) -> &'static str {
        match self {
            TalkBackAsk::Fuel => "Fuel",
            TalkBackAsk::LapsLeft => "LapsLeft",
            TalkBackAsk::NextStop => "NextStop",
            TalkBackAsk::Gap => "Gap",
            TalkBackAsk::GapAhead => "GapAhead",
            TalkBackAsk::GapBehind => "GapBehind",
            TalkBackAsk::Position => "Position",
            TalkBackAsk::Repeat => "Repeat",
            TalkBackAsk::Quiet => "Quiet",
            TalkBackAsk::TalkAgain => "TalkAgain",
            TalkBackAsk::SetupFact => "SetupFact",
            TalkBackAsk::Corner => "Corner",
            TalkBackAsk::Traffic => "Traffic",
            TalkBackAsk::NoTraffic => "NoTraffic",
            TalkBackAsk::RaceInfo => "RaceInfo",
            TalkBackAsk::Gear => "Gear",
            TalkBackAsk::Tyres => "Tyres",
            TalkBackAsk::TyrePressures => "TyrePressures",
            TalkBackAsk::CarLimits => "CarLimits",
            TalkBackAsk::ShiftPoints => "ShiftPoints",
            TalkBackAsk::Brakes => "Brakes",
            TalkBackAsk::Weather => "Weather",
            TalkBackAsk::Damage => "Damage",
            TalkBackAsk::LastLap => "LastLap",
            TalkBackAsk::BestLap => "BestLap",
            TalkBackAsk::Pace => "Pace",
            TalkBackAsk::Leader => "Leader",
            TalkBackAsk::SetupAdvice => "SetupAdvice",
            TalkBackAsk::PushOrSave => "PushOrSave",
            TalkBackAsk::FastestLap => "FastestLap",
            TalkBackAsk::TyreChoice => "TyreChoice",
            TalkBackAsk::HowAmIDoing => "HowAmIDoing",
            TalkBackAsk::WhereLosing => "WhereLosing",
            TalkBackAsk::BrakePoint => "BrakePoint",
            TalkBackAsk::HowWasLap => "HowWasLap",
            TalkBackAsk::WhatToWorkOn => "WhatToWorkOn",
            TalkBackAsk::TrackLimits => "TrackLimits",
            TalkBackAsk::RaceStatus => "RaceStatus",
            TalkBackAsk::MuteThat => "MuteThat",
            TalkBackAsk::Thanks => "Thanks",
            TalkBackAsk::RadioCheck => "RadioCheck",
            TalkBackAsk::Frustrated => "Frustrated",
            TalkBackAsk::Tired => "Tired",
            TalkBackAsk::Happy => "Happy",
            TalkBackAsk::Sorry => "Sorry",
        }
    }
}

impl std::fmt::Display for TalkBackAsk {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(self.name())
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct TalkBackRequest {
    pub ask: TalkBackAsk,
    /// The coach named ("Carlo, how much fuel?"), or "" when no name was said.
    pub coach: String,
    /// "Everyone quiet": all coaches.
    pub everyone: bool,
    /// What the recogniser heard, for the log.
    pub heard: String,
    /// For [`TalkBackAsk::SetupFact`]: what was said about the setup.
    pub setup: Option<SetupFact>,
    /// For [`TalkBackAsk::Corner`]: which corner.
    pub corner: Option<CornerAsk>,
    /// For [`TalkBackAsk::RaceInfo`]: what was said about the race.
    pub race: Option<RaceFacts>,
}

impl TalkBackRequest {
    pub(crate) fn new(ask: TalkBackAsk, coach: &str, everyone: bool, heard: &str) -> Self {
        Self { ask, coach: coach.to_string(), everyone, heard: heard.to_string(), setup: None, corner: None, race: None }
    }

    /// Carlo answers the questions about fuel, laps, stops, gaps and position, whoever was named.
    pub fn for_carlo(&self) -> bool {
        matches!(
            self.ask,
            TalkBackAsk::Fuel
                | TalkBackAsk::LapsLeft
                | TalkBackAsk::NextStop
                | TalkBackAsk::Gap
                | TalkBackAsk::GapAhead
                | TalkBackAsk::GapBehind
                | TalkBackAsk::Position
                | TalkBackAsk::Tyres
                | TalkBackAsk::TyrePressures
                | TalkBackAsk::CarLimits
                | TalkBackAsk::ShiftPoints
                | TalkBackAsk::Brakes
                | TalkBackAsk::Weather
                | TalkBackAsk::Damage
                | TalkBackAsk::LastLap
                | TalkBackAsk::BestLap
                | TalkBackAsk::Pace
                | TalkBackAsk::SetupAdvice
                | TalkBackAsk::PushOrSave
                | TalkBackAsk::TyreChoice
        ) || matches!(self.ask, TalkBackAsk::Leader | TalkBackAsk::FastestLap) && self.coach != "Fred"
    }
}

/// Where the C# throws a `FormatException`: `int.Parse` on digits `\d` takes and it does not ("５", "٥").
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct Thrown;

/// `int.Parse` of what `\d+` matched.
fn parse_digits(text: &str) -> Result<i32, Thrown> {
    if text.is_empty() || !text.bytes().all(|b| b.is_ascii_digit()) {
        return Err(Thrown);
    }
    text.parse::<i32>().map_err(|_| Thrown)
}

/// Talking back to the coaches: the C# static class `TalkBack`.
pub struct TalkBack;

/// The languages the commands are written for, in the order of the C# table.
const LANGUAGES: [&str; 11] = ["en", "nl", "de", "fr", "es", "it", "pt", "pl", "ru", "ja", "ko"];

/// A vocabulary per language, made the first time one is asked for.
fn by_lang<T>(
    cell: &'static OnceLock<HashMap<&'static str, T>>,
    build: fn(&str) -> Option<T>,
    lang: &str,
) -> Option<&'static T> {
    cell.get_or_init(|| LANGUAGES.iter().filter_map(|l| build(l).map(|v| (*l, v))).collect()).get(lang)
}

/// `(lang ?? "").Split('-', '_')[0].ToLowerInvariant()`.
fn base(lang: &str) -> String {
    lang.split(['-', '_']).next().unwrap_or("").chars().map(unicode::to_lower_invariant).collect()
}

fn has_question_mark(text: &str) -> bool {
    let text = text.trim_end();
    text.ends_with('?') || text.ends_with('？')
}

/// The coaches by the forms Whisper writes their names in.
const NAMES: [(&str, &[&str]); 3] = [
    ("Jack", &["jack", "jak", "jac", "jeck", "jek", "jackie", "jacques", "chuck", "gia", "dzek", "джек", "джэк", "잭", "젝", "제크", "잭아", "제게", "ジャック"]),
    // "color", "colour", "carlow": Whisper base for "Carlo" in the voice notes of 23 October ("Color fuel", "color the garing
    // is already set to the shortest ratio set", "Carlow")
    ("Carlo", &["carlo", "carlos", "karlo", "karlos", "carlito", "kalo", "carlow", "color", "colour", "colors", "карло", "карла", "карлос", "카를로", "까를로", "칼로", "카로", "카를로스", "카를로야", "carlotte", "カルロ"]),
    ("Fred", &["fred", "freddy", "freddie", "fret", "vret", "vred", "fredzie", "фред", "фрэд", "프레드", "프래드", "프레드야", "フレッド"]),
];

#[derive(Default)]
struct LangWords {
    /// Words in front of a name ("hey Carlo", "ok Jack").
    pub greetings: Vec<&'static str>,
    /// Words that carry nothing for the meaning, taken out anywhere ("please"); a phrase ("por favor") as a whole. A
    /// sentence of nothing else is kept as it is: "proszę?" alone asks to repeat.
    pub fillers: Vec<&'static str>,
    /// Forms of a name that are an everyday word here (Polish "jak", how): a name only when nothing else fits.
    pub not_names: Vec<&'static str>,
    /// A name as Whisper writes it in two words at the start ("Ja, ik" for Jack): only when nothing else fits.
    pub names_in_two: Vec<(&'static str, &'static str)>,
    /// All coaches at once ("everyone quiet"), as the first or the last words.
    pub everyone: Vec<&'static str>,
    /// The whole sentence is one of these.
    pub commands: Vec<(TalkBackAsk, Re)>,
    /// A sentence about what a coach said or did: a note, not a question.
    pub note: Re,
    /// A command with a word or three more, as Whisper adds them ("répète si de play"): only when the sentence is no
    /// note ("repite siempre lo mismo" is about a coach line).
    pub loose_commands: Vec<(TalkBackAsk, Re)>,
    /// In order: the first that matches. Fuel before laps ("how many laps of fuel").
    pub questions: Vec<(TalkBackAsk, Re)>,
    pub ahead: Re,
    pub behind: Re,
}

fn words(lang: &str) -> Option<&'static LangWords> {
    static ALL: OnceLock<HashMap<&'static str, LangWords>> = OnceLock::new();
    by_lang(&ALL, lang_words, lang)
}

fn lang_words(lang: &str) -> Option<LangWords> {
    Some(match lang {
        "en" => LangWords {
            greetings: vec![ "hey", "hi", "ok", "okay", "oi", "yo", "so", "right" ],
            fillers: vec![ "please", "pls", "mate", "buddy", "pal", "uh", "um", "er", "erm", "ah", "just", "quickly" ],
            everyone: vec![ "everyone", "everybody", "all of you", "you all", "guys", "team", "boys", "all" ],
            commands: vec![
                (TalkBackAsk::Repeat, r(r"^(can you |could you )?(repeat|say again|say that again|say it again|come again|once more|one more time|again|pardon|sorry|what|sorry what|what was that|what did you say|what did he say|(i )?(didnt|did not) (catch|get|hear) that)( that| it)?$|^repeat( \w+){1,2}$")),
                (TalkBackAsk::Quiet, r(r"^(be quiet|quiet|keep quiet|quiet down|silence|be silent|shut up|hush|sh+|stop talking|not now|enough|give me a (lap|break|minute)|leave me alone|zip it|radio silence)( (now|for (a|one) lap|for now|for a bit|for a while))?$")),
                (TalkBackAsk::TalkAgain, r(r"^((you can|you may|ok you can) )?(talk|speak|chat) (to me )?(again|now)$|^(you can|go ahead and) (talk|speak)$|^(im|i am) (back|listening)( again)?$|^talk to me$|^back on( the radio)?$|^radio (back )?on$")),
            ],
            note: r(r"\b(said|says|saying|told|tells|telling|wrong|incorrect|should have|shouldnt|wasnt|werent|was|were|why|bug|bad|too (early|late|long|much|many|often|soon|quiet|loud)|keeps? (saying|telling)|i want|i would like|would be nice|it would be|every lap|each lap|stop (saying|telling|it|that|this)|dont (say|tell))\b"),
            questions: vec![
                (TalkBackAsk::Fuel, r(r"\b(fuel|petrol|gas)\b|\bhow much (field|feel|fool)\b|\b(enough|make it) (to|till|until) the (end|flag|finish)\b")),
                (TalkBackAsk::LapsLeft, r(r"\b(laps?|lapse) (left|to go|remaining)\b|\bhow (many|much) (more )?(laps|time)\b|\btime (left|remaining)\b|\bhow long (to go|left)\b|\bwhen does (it|the race|the session) end\b")),
                (TalkBackAsk::NextStop, r(r"\b(box|boxing|pit|pitting|pits|pitstop)\b|(?<=.)\bstops?\b|\bwhen do (i|we) (boss|bucks|books)\b")),
                (TalkBackAsk::Gap, r(r"\b(gap|gaps|interval|split|how far|distance)\b|\bwhos (ahead|in front|behind)\b|\bwho is (ahead|in front|behind)\b")),
                (TalkBackAsk::Position, r(r"\bposition\b|\b(what|which) (place|pos)\b|\bwhat p\b")),
            ],
            ahead: r(r"\b(ahead|in front|front|leader|lead|first)\b"),
            behind: r(r"\b(behind|back|following|chasing)\b"),
        ..Default::default() },
        "nl" => LangWords {
            greetings: vec![ "hey", "he", "hoi", "ok", "oke", "okay", "zeg", "nou", "ja", "nee" ],
            names_in_two: vec![ ("ja ik", "Jack") ],
            fillers: vec![ "alsjeblieft", "alstublieft", "aub", "even", "eventjes", "effe", "eens", "maar", "nou", "dan", "eh", "ehm", "uh", "gewoon", "toch", "dus", "graag" ],
            everyone: vec![ "iedereen", "allemaal", "jullie allemaal", "jongens", "mannen", "heren", "jullie" ],
            commands: vec![
                (TalkBackAsk::Repeat, r(r"^(herh\w+( dat| het)?|zeg (dat|het) (nog eens|nog een keer|opnieuw)|nog een keer|nog eens|opnieuw|wat zei je|wat zeg je|wat zei (je|jij) daar|sorry|pardon|wat|watte|wablief|ik (verstond|hoorde) je niet|niet verstaan|kom again)$")),
                (TalkBackAsk::Quiet, r(r"^(stil|still|stilte|wees stil|stil nu|s+t+|kop dicht|mond dicht|ho(u|ud|e) je (mond|kop)|niet nu|rustig|rust|genoeg|laat me met rust|stop met praten|radiostilte)( (nu|een ronde|voor een ronde))?$")),
                (TalkBackAsk::TalkAgain, r(r"^((je|jullie) (mag|mogen) (weer )?(praten|spreken)( weer)?|praat weer|(je|jullie) (mag|mogen) weer|ik luister( weer)?|ga je gang|praat)$")),
            ],
            note: r(r"\b(zei|zegt|zeggen|gezegd|riep|roept|vertelde|vertelt|ik wil|het zou|zou fijn|elke ronde|iedere ronde|verkeerd|fout|onzin|klopt niet|klopte niet|had moeten|was|waren|waarom|te (vroeg|laat|lang|vaak|veel|stil|hard)|slecht|bug|blijft (zeggen|roepen)|hou op|houd op|stop met)\b"),
            questions: vec![
                (TalkBackAsk::Fuel, r(r"\bbran\w{0,2}sto\w{0,2}\b|\b(benzine|fuel|tank)\b|\b(halen|redden) (we|ik) (het|de finish|de vlag|het einde)\b|\bgenoeg tot (het einde|de finish|de vlag)\b")),
                (TalkBackAsk::LapsLeft, r(r"\b(rondes?|ronden) (nog|te gaan|over)\b|\bhoeveel (rondes?|ronden|tijd)\b|\bnog (te gaan|over)\b|\bhoe lang nog\b|\bwanneer (is het|is de race|zijn we) (klaar|afgelopen|voorbij)\b")),
                (TalkBackAsk::NextStop, r(r"\b(box|boxen|pit|pitten|pits|pitstop|stoppen|binnenkomen|binnen)\b|(?<=.)\bstop\b")),
                (TalkBackAsk::Gap, r(r"\b(gat|gap|verschil|afstand|achterstand|voorsprong|interval)\b|\bwie (zit|rijdt|ligt) er (voor|achter)\b")),
                (TalkBackAsk::Position, r(r"\b(positie|plek|plaats)\w*|\bhoeveelste\b|\bhoeveel ?is ?de\b")),
            ],
            ahead: r(r"\bvoor (me|mij|ons)\b|\b(voorligger|leider|koploper|vooruit|achterstand)\b|\bwie (zit|rijdt|ligt) er voor\b"),
            behind: r(r"\bachter\b|\b(achterligger|voorsprong)\b"),
        ..Default::default() },
        // The other languages as Normalize leaves them: no accents ("hör" is "hor", "écart" is "ecart", "ż" is "z"), but
        // Polish ł, German ß, Cyrillic й and ё and Korean as written. French elisions are glued ("d'essence" is "dessence").
        "de" => LangWords {
            greetings: vec![ "hey", "hallo", "hi", "ok", "okay", "also", "na", "so", "ja", "gut", "du" ],
            fillers: vec![ "bitte", "bitter", "mal", "doch", "denn", "kurz", "schnell", "eben", "einfach", "ah", "ahm", "eh", "ehm", "hm", "kumpel" ],
            everyone: vec![ "alle", "ihr alle", "alle zusammen", "leute", "jungs", "manner", "team" ],
            commands: vec![
                (TalkBackAsk::Repeat, r(r"^(wiederh(ol|or)\w*( (das|es|mal|nochmal))*|sag(s|t)?( das| es)? (noch ?mal|noch einmal|nochmals|wieder)|noch ?mal|noch einmal|nochmals|wie|was|wie war das|was (hast du|hat er|sagst du|war das|meinst du)( gesagt)?|ich hab\w? (das|dich|es) nicht (verstanden|gehort|mitbekommen)|nicht verstanden|sorry|entschuldigung|ha)$")),
                (TalkBackAsk::Quiet, r(r"^((jetzt|eine runde) )?(ruhe|ruhig|still|stille|leise|sei (eine runde |jetzt )?(still|ruhig|leise)|seid (still|ruhig|leise)|halt (die klappe|den mund|die schnauze)|haltet (die klappe|den mund)|klappe|schnauze|schweig|schweigt|ps+t|sch+|nicht jetzt|jetzt nicht|genug|es reicht|lass mich( in ruhe)?|lasst mich in ruhe|hor auf zu (reden|quatschen|sprechen|labern)|funkstille)( (jetzt|eine runde|fur eine runde))?$")),
                (TalkBackAsk::TalkAgain, r(r"^((du |ihr )?(kannst|konnt|darfst|durft)( du| ihr)? (jetzt )?(wieder|weiter) (reden|sprechen|quatschen)|(du |ihr )?(kannst|konnt|darfst|durft) wieder|(rede|red|sprich|redet) (wieder|weiter)|ich hore( wieder)?( zu)?|ich bin wieder da|funk (wieder )?an|leg los)$")),
            ],
            note: r(r"\b(gesagt|sagt|sagte|sagten|meinte|gemeint|gerufen|rief|ruft|erzahlt\w*|falsch|stimmt nicht|stimmte nicht|hatte|sollte|war|waren|warum|wieso|weshalb|zu (fruh|spat|lang|lange|oft|viel|viele|leise|laut)|immer wieder|standig|ich will|ich mochte|ich hatte gern|ware (schon|gut|nett)|jede runde|jeder runde|hor auf|hort auf|sag nicht|sag mir nicht|nicht mehr sagen|schlecht|bug|ansage\w*|meldung\w*|funkspruch\w*)\b"),
            questions: vec![
                (TalkBackAsk::Fuel, r(r"\b(sprit|benzin|kraftstoff|treibstoff|fuel)\w*|\btank(inhalt|fullung)?\b|\b(reicht|reichts|langt)( es| das| der sprit)?( bis)? (zum|ins) (ende|ziel)\b|\b(schaffen|komme|kommen) (wir|ich) (es )?(bis )?(zum|ins) (ende|ziel)\b")),
                (TalkBackAsk::LapsLeft, r(r"\brunden (noch|ubrig|verbleibend|zu fahren|zu gehen)\b|\bwie ?viele? (runden|zeit)\b|\b(zeit|runden) (ubrig|verbleibend)\b|\bwie lange?( er)? noch\b|^wie lange?$|\bwann ist (das rennen|es|die session) (vorbei|zu ende|aus)\b|\brest(zeit|runden)\b")),
                (TalkBackAsk::NextStop, r(r"\b(box\w*|pit|pits|pitstop|tankstop\w*|reinkommen|einkommen|rein|reinfahren)\b|(?<=.)\bstopp?\b")),
                (TalkBackAsk::Gap, r(r"\b(abstand\w*|lucke|gap|vorsprung|ruckstand|intervall|differenz|wie weit)\b|\bwer (ist|fahrt|liegt) (vor|hinter)\b")),
                (TalkBackAsk::Position, r(r"\b(position|platz|platzierung|rang)\b|\bwie ?vielte\w*")),
            ],
            ahead: r(r"\bvor (mir|uns)\b|\b(vorne|vordermann|fuhrend\w*|spitze|fuhrung|ruckstand|leader)\b|\bwer (ist|fahrt|liegt) vor\b"),
            behind: r(r"\bhinter (mir|uns)\b|\b(hinten|hintermann|verfolger|vorsprung)\b|\bwer (ist|fahrt|liegt) hinter\b"),
        ..Default::default() },
        "fr" => LangWords {
            // "et": Whisper small writes "Hé Carlo" as "Et Carlo".
            greetings: vec![ "hey", "he", "eh", "et", "salut", "ok", "okay", "dis", "bon", "alors", "allo", "oui", "ouais" ],
            fillers: vec![ "sil te plait", "sil vous plait", "stp", "svp", "euh", "heu", "bah", "ben", "donc", "juste", "vite", "rapidement", "mon pote" ],
            everyone: vec![ "tout le monde", "tous", "vous tous", "les gars", "lequipe", "equipe" ],
            commands: vec![
                (TalkBackAsk::Repeat, r(r"^(repet\w*( (ca|le|encore))?|(tu peux|peux tu|vous pouvez) (repeter|redire)( ca)?|(redis|rod+i)\w*( (le|ca|moi))?|encore une fois|une autre fois|pardon|quoi|comment|hein|quest ce que tu( as( dit)?| dis)?|tu as dit quoi|quas tu dit|jai pas (compris|entendu)|je nai pas (compris|entendu)|pas compris|desole)$")),
                (TalkBackAsk::Quiet, r(r"^(silence|silense|silace|silance|se lance|selance|celance|chut|ch+|tais toi|tes toi|taisez vous|tu peux te taire|vous pouvez vous taire|ferme la|fermez la|la ferme|ta gueule|pas maintenant|ca suffit|assez|laisse moi tranquille|laissez moi tranquille|arrete de parler|arretez de parler|du calme|silence radio)( (maintenant|un tour|pendant un tour|pour un tour))?$")),
                (TalkBackAsk::TalkAgain, r(r"^((tu |vous )?(peux|pouvez|as le droit de) (de nouveau |a nouveau )?(reparl\w*|parler|me parler|nous parler)( (de nouveau|a nouveau|encore|maintenant))?|reparle\w*( moi)?|parle moi|vas y parle|je tecoute( a nouveau)?|je suis de retour|radio on)$")),
            ],
            note: r(r"\b(dit|disait|a dit|crie|raconte|faux|fausse|mauvais|mauvaise|trop|aurait du|aurais du|devrait|[cjnst]?etai(s|t|ent)|nest pas|pas (bon|juste|vrai|correct)|pourquoi|bug|je veux|je voudrais|jaimerais|ce serait|chaque tour|a chaque tour|tous les tours|arrete|arretez|dis pas|ne dis plus|ne me dis plus|messages?|annonces?|appels?)\b"),
            loose_commands: vec![ (TalkBackAsk::Repeat, r(r"^repet\w*( \w+){1,4}$")) ],
            questions: vec![
                (TalkBackAsk::Fuel, r(r"\b[dl]?(essence|carburant)s?\b|\bcomb?ien (de |des )?(sens|sources?|sauces?|descen[st]e?s?|descend)\b|\b(fuel|jauge|reservoir|conso\w*)\b|\b(tenir|tiens|tient|tenons|tire|arriver|arrive|finir) jusqua (la fin|larrivee|au drapeau)\b")),
                (TalkBackAsk::LapsLeft, r(r"\bcombien de (tours|temps|tout)\b|\brestants?\b|\b(tours?|temps) (restants?|a faire)\b|\b(reste|restent) combien\b|\bquand (est ce que )?(ca|la course) (finit|se termine)\b")),
                (TalkBackAsk::NextStop, r(r"\b(box|stand|stands|pit|pits|arret|ravitaillement|rentrer|rentre|rentrons|marret\w*)\b|\bprochain reve\b")),
                (TalkBackAsk::Gap, r(r"\b[dl]?(ecar[td]e?|intervalle|avance)s?\b|\b(gap|distance|retard|loin)\b|\bqui est (devant|derriere)\b|\b(le|les) cars? avec\b|\bles cas avec\b|\bquel(le)? est (le|les) car(te)?s?\b|\bquarts? (devant|derriere)\b")),
                (TalkBackAsk::Position, r(r"\b(position|place|classement|rang)\b|\bcombien\w*ieme\b")),
            ],
            ahead: r(r"\bdevant\b|\b(leader|lidee|tete|premier|retard)\b"),
            behind: r(r"\bderriere\b|\b(poursuivant|me suit|[dl]?avance)\b"),
        ..Default::default() },
        "es" => LangWords {
            greetings: vec![ "hey", "oye", "ey", "eh", "hola", "vale", "ok", "okay", "bueno", "venga", "mira", "si" ],
            fillers: vec![ "por favor", "porfa", "porfavor", "em", "este", "pues", "solo", "rapido", "tio", "colega", "amigo" ],
            everyone: vec![ "todos", "todo", "a todos", "todo el mundo", "chicos", "equipo", "todos ustedes", "chavales" ],
            commands: vec![
                (TalkBackAsk::Repeat, r(r"^(repite\w*( (eso|lo))?|repitelo|repitemelo|puedes repetir\w*( (eso|lo))?|otra vez|de nuevo|una vez mas|dilo (otra vez|de nuevo)|vuelve a decir\w*( eso)?|que|como|perdon|que (dijiste|has dicho|dices)|no (te |lo )?(entendi|escuche|oi)( eso| bien)?|lo siento)$")),
                (TalkBackAsk::Quiet, r(r"^(silenci\w*|(calla|calle)\w*|calate|caliate|cierra (la boca|el pico)|a callar|chis+t?|sh+|ahora no|basta|ya basta|suficiente|dejame (en paz|tranquilo)|deja de hablar|no hables|silencio de radio|silencio radio)( (ahora|una vuelta|por una vuelta|durante una vuelta))?$")),
                (TalkBackAsk::TalkAgain, r(r"^((ya )?(puedes|puede|podeis|pueden) (volver a )?(hablar|hablarme)( (otra vez|de nuevo|ya))?|habla( (otra vez|de nuevo))?|hablame|vuelve a hablar|te escucho|ya estoy|adelante( habla)?)$")),
            ],
            note: r(r"\b(dijo|dice|dijiste|dicho|decia|grito|falso|mala|incorrect\w*|equivocad\w*|demasiad[oa]s?|tendria que|deberia|debio|habia|era|eran|fue|estaba|esta mal|por que|porque|bug|quiero|me gustaria|seria|cada vuelta|todas las vueltas|deja de|para de|no digas|no me digas|siempre|mensajes?|avisos?|llamadas?)\b"),
            loose_commands: vec![ (TalkBackAsk::Repeat, r(r"^repite\w*( \w+){1,3}$")) ],
            questions: vec![
                (TalkBackAsk::Fuel, r(r"\b(combustible|gasolina|nafta|fuel|deposito)\b|\b(llego|llegamos|aguanto|aguanta|alcanza|alcanzo) (hasta )?(al|el|la) (final|meta|bandera)\b")),
                (TalkBackAsk::LapsLeft, r(r"\bvueltas? (quedan|restantes|faltan)\b|\bcuantas vueltas\b|\bcuanto tiempo\b|\bcuanto (falta|queda)( para (el final|terminar|acabar))?$|\b(quedan|faltan) (cuantas )?vueltas\b|\btiempo (restante|que queda)\b|\bcuando (termina|acaba)\b")),
                (TalkBackAsk::NextStop, r(r"\b(box|boxes|pit|pits|parada|paro|parar|entro|entrar|entramos|pitstop|repostar|reposto)\b|\bcuando (entra|entre)\b|\bvox(es|as)\b")),
                (TalkBackAsk::Gap, r(r"\b(diferencia|distancia|gap|intervalo|ventaja|hueco|lejos)\b|\bquien (va|esta|viene) (delante|detras|adelante|atras)\b")),
                (TalkBackAsk::Position, r(r"\b(posicion|puesto|lugar|clasificacion)\b")),
            ],
            ahead: r(r"\b(delante|adelante|lider|primero|cabeza)\b"),
            behind: r(r"\b(detras|atras|me sigue|perseguidor|ventaja)\b"),
        ..Default::default() },
        "it" => LangWords {
            greetings: vec![ "ehi", "hey", "ei", "ciao", "ok", "okay", "allora", "senti", "dai", "beh", "ecco", "si" ],
            fillers: vec![ "per favore", "perfavore", "per piacere", "eh", "ehm", "uhm", "mh", "un attimo", "solo", "veloce", "subito", "grazie" ],
            not_names: vec![ "ed", "gia" ],
            everyone: vec![ "tutti", "tutti quanti", "ragazzi", "squadra", "voi tutti", "tutti voi" ],
            commands: vec![
                (TalkBackAsk::Repeat, r(r"^(ripet\w*( (questo|quello))?|ripenti|cos ?hai detto|puoi ripetere|di nuovo|ancora|ancora una volta|unaltra volta|come|cosa|che cosa|cosa hai detto|che hai detto|scusa|scusami|pardon|non (ho )?(capito|sentito)|dillo di nuovo|ridillo|ridimmelo|ridici)$")),
                (TalkBackAsk::Quiet, r(r"^(silenz\w*|zitto|zitti|sta(i)? zitto|state zitti|taci|tacete|basta|non ora|non adesso|lasciami (in pace|stare)|smetti di parlare|chiudi (il becco|la bocca)|sh+|silenzio radio)( (ora|adesso|un giro|per un giro))?$")),
                (TalkBackAsk::TalkAgain, r(r"^((ora |adesso )?(puoi|potete) (di nuovo |ancora |ricominciare a |tornare a )?(parlare|parlarmi)( (di nuovo|ancora|adesso|ora))?|parla( (di nuovo|ancora))?|parlami|ti ascolto|sono qui|vai pure|riprendi( a parlare)?|radio accesa)$")),
            ],
            note: r(r"\b(detto|dice|diceva|disse|gridato|urlato|sbagliat\w*|errat\w*|tropp[oiae]|avrebbe dovuto|avrei dovuto|doveva|era|erano|perche|bug|voglio|vorrei|sarebbe|ogni giro|tutti i giri|continua a|smetti\w*|non dire|non dirmi|non e giusto|sempre|messaggi?|chiamat[ae]|avvis[oi])\b|sbagliat|tardi\b"),
            questions: vec![
                (TalkBackAsk::Fuel, r(r"\b(carb[ou]rante|benzina|fuel|serbatoio)\b|\barriv(o|iamo) (alla fine|al traguardo|in fondo)\b|\bbast(a|era) (fino alla fine|per finire)\b")),
                (TalkBackAsk::LapsLeft, r(r"\bgiri (mancano|restano|rimasti|rimanenti|da fare)\b|\bquanti giri\b|\bquanto tempo\b|\bquanto manca( (alla fine|al traguardo|al termine))?$|\b(mancano|restano|rimangono) (quanti )?giri\b|\bquanti (ci |ne )?(ri)?(mancano|restano|rimangono)\b|\btempo (rimasto|rimanente)\b|\bquando finisce\b")),
                (TalkBackAsk::NextStop, r(r"\b(box|pit|pits|sosta|soste|pitstop|rientro|rientrare|rientriamo|fermo|fermarmi|fermata)\b")),
                (TalkBackAsk::Gap, r(r"\b(di ?stacco|gap|distanza|vantaggio|ritardo|intervallo|divario)\b|\bchi (ce|e) (davanti|dietro)\b")),
                (TalkBackAsk::Position, r(r"\b(posizione|posto|classifica)\b")),
            ],
            ahead: r(r"\b(davanti|avanti|leader|primo|testa|ritardo)\b"),
            behind: r(r"\b(dietro|inseguitore|vantaggio|mi segue)\b"),
        ..Default::default() },
        "pt" => LangWords {
            greetings: vec![ "ei", "hey", "oi", "ok", "okay", "olha", "entao", "beleza", "bom" ],
            names_in_two: vec![ ("ja que", "Jack") ],
            fillers: vec![ "por favor", "porfavor", "pfv", "ai", "ne", "tipo", "cara", "mano", "parceiro", "rapidinho", "rapido", "hum", "eh" ],
            everyone: vec![ "todos", "todo mundo", "galera", "pessoal", "voces", "equipe", "rapaziada", "geral" ],
            commands: vec![
                (TalkBackAsk::Repeat, r(r"^(repete\w*( isso)?|repita\w*( isso)?|pode repetir( isso)?|de novo|outra vez|mais uma vez|fala de novo|diz de novo|o que|que|como|o que (voce|tu) (disse|falou|diz)|que (voce )?(disse|falou)|nao (entendi|ouvi)( isso)?|desculpa|perdao|hein|ahn)$")),
                (TalkBackAsk::Quiet, r(r"^((o )?silencio|quieto|queto|fica quieto|fique quieto|calado|fica calado|cala a boca|cala boca|calabouca|cala se|calem se|chega|basta|agora nao|me deixa em paz|par[ae] de falar|sh+|psiu|silencio no radio)( (agora|uma volta|por uma volta|durante uma volta))?$")),
                (TalkBackAsk::TalkAgain, r(r"^((voce |voces |tu )?(pode|podem|ja pode) (voltar a )?(falar|me falar)( (de novo|novamente|agora))?|fala comigo|estou ouvindo|to ouvindo|voltei|volta a falar|radio ligado)$")),
            ],
            note: r(r"\b(disse|falou|dizendo|falando|gritou|errad\w*|incorret\w*|muito (cedo|tarde|longo)|cedo demais|tarde demais|demais|deveria|devia|era|eram|foi|estava|por que|porque|bug|quero|queria|gostaria|seria|toda volta|cada volta|todas as voltas|par[ae] de|nao diga|sempre|mensage(m|ns)|avisos?|chamadas?)\b"),
            loose_commands: vec![ (TalkBackAsk::Repeat, r(r"^repete\w*( \w+){1,3}$")) ],
            questions: vec![
                (TalkBackAsk::Fuel, r(r"\b(combustivel|comestivel|gasolina|fuel|tanque)\b|\b(chego|chegamos|da (pra|para) chegar) (ate )?(o |ao )?(fim|final)\b|\bda pra terminar\b")),
                (TalkBackAsk::LapsLeft, r(r"\bvoltas? (faltam|falta|falto|restam|restantes)\b|\bquantas voltas\b|\bquanto tempo\b|\bquanto( \w+){0,2} fal(ta|to)( para (o fim|o final|terminar|acabar))?$|\b(faltam|restam) (quantas )?voltas\b|\btempo (restante|que falta)\b|\bquando (termina|acaba)\b")),
                (TalkBackAsk::NextStop, r(r"\b(box|boxe|boxes|pit|pits|parada|paro|parar|entro|entrar|pitstop|reabastec\w*)\b")),
                (TalkBackAsk::Gap, r(r"\b(diferen\w*|distancia|gap|intervalo|vantagem|atraso)\b|\bquem (esta|ta|vem) (na frente|atras|a frente)\b")),
                (TalkBackAsk::Position, r(r"\b(posicao|lugar|colocacao|classificacao)\b")),
            ],
            ahead: r(r"\b(frente|lider|primeiro|atraso|adiante)\b"),
            behind: r(r"\b(atras|tras|vantagem|perseguidor)\b"),
        ..Default::default() },
        "pl" => LangWords {
            greetings: vec![ "hej", "hey", "ej", "halo", "ok", "okej", "dobra", "no", "słuchaj", "to", "a" ],
            fillers: vec![ "prosze cie", "prosze", "e", "eee", "yyy", "eh", "hm", "szybko", "tylko", "stary", "kolego" ],
            not_names: vec![ "jak" ],
            everyone: vec![ "wszyscy", "wszyscy razem", "wy wszyscy", "chłopaki", "panowie", "ekipa" ],
            commands: vec![
                (TalkBackAsk::Repeat, r(r"^(powtorz\w*( to)?|mozesz powtorzyc( to)?|jeszcze raz|raz jeszcze|powiedz (to )?jeszcze raz|co|co mowisz|co (powiedzia[łl]es|powiedzia[łl]as|powiedzia[łl])|co takiego|s[łl]ucham|prosze|nie (dos[łl]ysza[łl]em|us[łl]ysza[łl]em|zrozumia[łl]em|s[łl]ysza[łl]em)( tego)?|nie rozumiem|sorry|przepraszam)$")),
                (TalkBackAsk::Quiet, r(r"^(cisza|cicho|badz cicho|badzcie cicho|zamknij sie( ze| w)?|zamknijcie sie|zamknij (dziob|jape|buzie)|morda|milcz|milczcie|nie teraz|dosc|wystarczy|daj mi spokoj|zostaw mnie( w spokoju)?|przestan (gadac|mowic)|sza|ci+|sz+|cisza w radiu)( (teraz|na okrazenie|przez okrazenie|na jedno okrazenie|przez jedno okrazenie))?$")),
                (TalkBackAsk::TalkAgain, r(r"^((juz |teraz )?(mozesz|mozecie|moze) (juz |znowu |znow |dalej |z powrotem )?(mowic|gadac|rozmawiac)( (znowu|znow|dalej|juz))?|mow( (znowu|dalej))?|gadaj( dalej)?|s[łl]ucham cie|jestem z powrotem|wroci[łl]em)$")),
            ],
            note: r(r"\b(powiedzia[łl]\w*|mowi[łl]\w*|mowi|krzycza[łl]\w*|zle|z[łl]y|z[łl]a|b[łl]ad\w*|b[łl]edn\w*|za ?(wczesnie|pozno|pusno|d[łl]ugo|czesto|duzo)|przysz[łl]\w*|poda[łlw]\w*|powinien\w*|powinno|by[łl]\w*|dlaczego|czemu|bug|chce|chcia[łl]\w*|co okrazenie|kazde okrazenie|na kazdym okrazeniu|przestan|nie mow|ciagle|zawsze|komunikat\w*|wezwani\w*)\b"),
            questions: vec![
                (TalkBackAsk::Fuel, r(r"\b(paliw|paniw)\w*|\b(benzyn\w*|fuel|bak|baku|zbiornik\w*)\b|\b(dojade|dojedziemy|dojdziemy|starczy|wystarczy) (do|na) (konca|mety|flagi)\b")),
                (TalkBackAsk::LapsLeft, r(r"\bokrazen\w* (zosta[łl]o|zostaje|do konca|pozosta[łl]o)\b|\b(ile|i le) (okrazen|czas\w*|jeszcze|do konca|zosta[łl]o)\b|\b(okraz\w*|czas\w*) zosta[łl]o\b|\b(zosta[łl]o|pozosta[łl]o) (ile )?(okrazen|czasu)\b|\bkiedy (koniec|meta|sie konczy)\b")),
                (TalkBackAsk::NextStop, r(r"\b(pit\w*|boks\w*|zjazd\w*|zjezdzam|zjechac|zjade|postoj\w*|tankowani\w*)\b|(?<=.)\bstop\b")),
                (TalkBackAsk::Gap, r(r"\b(odstep\w*|przewag\w*|strat\w*|roznic\w*|dystans\w*|gap|interwa[łl]\w*)\b|\bjak daleko\b|\bkto (jest|jedzie) (przede|przed|za|ze)\b")),
                (TalkBackAsk::Position, r(r"\b(pozycj\w*|miejsc\w*)\b|\bktor\w* jestem\b")),
            ],
            ahead: r(r"\b(przod\w*|sprzadu|przede mna|przed (mna|nami)|lider\w*|prowadz\w*|pierwsz\w*|strat\w*)\b"),
            behind: r(r"\b((za|ze) (mna|nami)|z ty[łl]u|ty[łl]\w*|goni\w*|przewag\w*)\b"),
        ..Default::default() },
        "ru" => LangWords {
            greetings: vec![ "эй", "слушай", "так", "ну", "ок", "окей", "алло", "ладно", "хорошо", "привет", "да" ],
            fillers: vec![ "пожалуйста", "плиз", "э", "эм", "ээ", "мм", "просто", "быстро", "давай", "ка", "же", "брат", "дружище" ],
            everyone: vec![ "все", "всем", "вы все", "ребята", "парни", "мужики", "команда", "народ" ],
            commands: vec![
                (TalkBackAsk::Repeat, r(r"^(повтори(те)?( (это|ещ[её] раз))?|можешь повторить|ещ[её] раз|ещ[её] разок|скажи ещ[её] раз|что|чего|что что|как|что (ты )?с ?казал\w*|не (расслышал|понял|услышал)\w*|извини|прости|сорри)$")),
                (TalkBackAsk::Quiet, r(r"^(тихо|тиха|тише|тишина|замолчи|замолчите|помолчи|помолчите|молчи|молчать|за[тб]?к?нись|не сейчас|хватит|довольно|отстань|оставь меня в покое|(перестань|хватит) (говорить|болтать)|ш+|тс+|радиомолчание)( (сейчас|круг|один круг|на круг|на один круг))?$")),
                (TalkBackAsk::TalkAgain, r(r"^((ты |вы )?(теперь |уже )?(можешь|можете) (снова |опять |теперь |дальше )?(говорить|разговаривать)( (снова|опять|дальше))?|говори( (снова|дальше))?|продолжай|я (снова )?слушаю|я вернулся|радио включено)$")),
            ],
            note: r(r"\b(сказал\w*|говорил\w*|говорит|кричал\w*|неправильн\w*|ошиб\w*|неверн\w*|слишком|должен был|надо было|нужно было|был|была|было|были|почему|зачем|баг|хочу|хотел\w*|каждый круг|на каждом круге|перестань|не говори|вс[её] время|постоянно|сообщени\w*|вызов\w*|повтор(ил|ял)\w*)\b"),
            loose_commands: vec![ (TalkBackAsk::Repeat, r(r"^повтори\w*( \w+){1,3}$")) ],
            questions: vec![
                (TalkBackAsk::Fuel, r(r"\b(топлив\w*|бензин\w*|горюч\w*|бак|баке)\b|^хватит ?до|\bхватит (до (конца|финиша)|топлива)\b|\bдоед(у|ем) до (конца|финиша)\b")),
                (TalkBackAsk::LapsLeft, r(r"\bкруг\w* (осталось|остается|до конца|до финиша)\b|\bсколько (кругов|времени|ещ[её]|осталось)\b|\b(осталось|остается) (сколько )?(кругов|времени)\b|\bкогда (конец|финиш|закончится)\b|\bсколько до (конца|финиша)\b")),
                (TalkBackAsk::NextStop, r(r"\b(с?бокс\w*|пит|пи[тд] ?стоп|заезд\w*|заезжа\w*|заехать|остановк\w*|дозаправк\w*)\b|(?<=.)\bстоп\b")),
                (TalkBackAsk::Gap, r(r"\b(отрыв\w*|отставани\w*|разрыв\w*|дистанци\w*|интервал\w*|гэп|преимуществ\w*|далеко)\b|\bкто (впереди|сзади|позади|за мной|передо мной)\b")),
                (TalkBackAsk::Position, r(r"\b(позици\w*|полици\w*|мест\w*)\b")),
            ],
            ahead: r(r"\b(впереди|передо мной|спереди|лидер\w*|первы\w*|отставани\w*|вперед|вперёд)\b"),
            behind: r(r"\b(сзади|позади|за мной|преследовател\w*|преимуществ\w*)\b"),
        ..Default::default() },
        "ja" => LangWords {
            greetings: vec![ "ねえ", "ヘイ" ],
            fillers: vec![ "お願い", "お願いします" ],
            everyone: vec![ "みんな", "全員" ],
            commands: vec![
                (TalkBackAsk::Repeat, r(r"^(もう一度|もう一回|繰り返して|もう一度言って|もう一回言って)(ください|くれる)?$")),
                (TalkBackAsk::Quiet, r(r"^(静かに|静かにして|黙って|話さないで|無線を切って)(ください)?$")),
                (TalkBackAsk::TalkAgain, r(r"^(また話して|また話していいよ|話していいよ|無線を戻して)(ください)?$")),
            ],
            note: r(r"(と言った|って言った|言ってた|間違って|間違え|遅すぎ|早すぎ|毎周|毎回|バグ|(?<!燃)料はあと(どれくらい|どのくらい))"),
            questions: vec![
                (TalkBackAsk::Fuel, r(r"(燃料|ガソリン).*(残|どれ|いくつ|足り|持つ|ある|何周)")),
                // Whisper small can write the lap counter 周 as its homophone 週; keep the fallback to this exact question.
                (TalkBackAsk::LapsLeft, r(r"(残り|あと).*(何周|何分|どれくらい|どのくらい)|(何周|何分).*(残|ある)|^あと何週$")),
                (TalkBackAsk::NextStop, r(r"(ピット|ピットストップ).*(いつ|何周|入る|入れば)|いつ.*ピット|^ビットにはいつ入る$")),
                (TalkBackAsk::Gap, r(r"(前|後ろ|ギャップ|差).*(差|間隔|ギャップ|何秒|どれくらい|どのくらい)")),
                (TalkBackAsk::Position, r(r"(順位|ポジション|何位)|^今の位は何$")),
            ],
            ahead: r(r"(前|先頭)"), behind: r(r"(後ろ|後方)"),
        ..Default::default() },
        // Korean glues its particles to the word ("연료는", "간격은"), and Whisper's spacing varies ("말해 줘", "말해줘"): the
        // patterns match stems, without word boundaries, and an optional space between the parts.
        "ko" => LangWords {
            greetings: vec![ "야", "저기", "자", "오케이", "헤이", "이봐", "어이", "좋아", "그래" ],
            fillers: vec![ "좀", "제발", "빨리", "그냥", "잠깐", "어", "음", "아", "씨", "님" ],
            // 제게 ("to me") is how Whisper small writes 잭 before 다시.
            not_names: vec![ "제게" ],
            everyone: vec![ "모두", "다들", "여러분", "전부", "모두들", "얘들아", "너희들", "팀" ],
            commands: vec![
                (TalkBackAsk::Repeat, r(r"^(다시( ?한 ?번)?( ?(말해|얘기해|해)( ?(줘|줄래|주세요|줘요|봐))?)?|한 ?번 ?더( ?(말해|얘기해)( ?(줘|주세요))?)?|뭐(라고)?( ?(했어|했어요|그랬어|하셨어요))?요?|뭐고|자신 ?말해( ?(줘|주세요))?|반복( ?해)?( ?(줘|주세요))?|(잘 ?)?못 ?들었어요?|안 ?들려요?)$")),
                (TalkBackAsk::Quiet, r(r"^((한 ?랩|한 ?바퀴|한 ?동안|한 도 한|지금)( ?(동안|만))? ?)?(조용(히|하게)( ?(해|하세요|해요))?( ?(줘|줄래|주세요|줘요))?|조용|쉿|쉬잇|닥쳐|그만( ?(해|하세요|해요|말해))?|말 ?(하지 ?마|걸지 ?마)요?|입 ?다물어|지금은 ?(안 ?돼|아니야|말고)|시끄러워|무전 ?(금지|꺼))( ?(한 ?랩|한 ?바퀴)( ?(동안|만))?)?$")),
                (TalkBackAsk::TalkAgain, r(r"^((이제|다시|이젠) ?)?(말 ?해도|얘기 ?해도) ?(돼|되|됩|괜찮|좋)\w*$|^((이제|다시|이젠) ?)?말해터( ?해)?$|^(이제 ?)?(말해|얘기해)( ?(줘|주세요))?$|^(다시 ?)?(듣고 ?있어|들을게)요?$|^무전 ?(다시 ?)?켜$")),
            ],
            note: r(r"(말했|말한|말하잖|했잖|그랬|라고|틀렸|틀린|틀려|잘못|안 ?맞|맞지 ?않|너무|늦었|일렀|했어야|해야 ?했|왜|버그|원해|원하|싶어|좋겠|매 ?랩|랩마다|바퀴마다|매번|계속|자꾸|그만|하지 ?마|으면 ?좋|콜|메시지|메세지|(^| )[았었]어)"),
            questions: vec![
                (TalkBackAsk::Fuel, r(r"(연료|(^| )(열|연)는|(^| )열 ?얼마|기름|휘발유|퓨얼|끝까지 ?(갈|가|버틸|버텨)|완주 ?(가능|할 ?수|돼))")),
                (TalkBackAsk::LapsLeft, r(r"(몇 ?(랩|바퀴|분)|몇 ?남았|남은 ?(랩|바퀴|시간)|(랩|바퀴|시간)(이|은|는)? ?(얼마나 ?)?남|얼마나 ?남았|^남았어요?$|언제 ?끝나)")),
                (TalkBackAsk::NextStop, r(r"(피트|피팅|피티|핏 ?인|핏 ?스톱|박스|정비|주유|스톱|스탑|언제 ?들어(가|와|갈|올))")),
                (TalkBackAsk::Gap, r(r"(간격|차이|갭|격차|거리|얼마나 ?떨어|누가 ?(앞|뒤)|(앞|뒤)에 ?누가|앞 ?차|뒤 ?차)")),
                (TalkBackAsk::Position, r(r"(순위|몇 ?(위|등|번째)|포지션|위치)")),
            ],
            ahead: r(r"(앞|선두|리더|1등|일등|1위)"),
            behind: r(r"(뒤|후방|따라오|쫓아오)"),
        ..Default::default() },
        _ => return None,
    })
}

/// The names as they are said, in each script, for the names that sound the same.
const SOUNDS_LIKE: [(&str, &[&str]); 3] =
    [("Jack", &["jack", "джек", "잭"]), ("Carlo", &["carlo", "карло", "카를로"]), ("Fred", &["fred", "фред", "프레드"])];

fn is_hangul(word: &str) -> bool {
    word.chars().any(|c| ('가'..='힣').contains(&c))
}

/// A word as it sounds, roughly: c/ck/k alike, v and f alike, ph is f, no double letters. Korean in its letters (책
/// is ㅊ ㅐ ㄱ), so one letter off is one sound off as in the other scripts.
fn sound(word: &str) -> Vec<char> {
    if is_hangul(word) {
        return unicode::nfd(word);
    }
    let s = word.replace("ck", "k").replace("ph", "f").replace('x', "ks");
    let mut out: Vec<char> = Vec::with_capacity(s.len());
    for ch in s.chars() {
        let c = match ch {
            'c' => 'k',
            'v' => 'f',
            'y' => 'i',
            _ => ch,
        };
        if out.last() != Some(&c) {
            out.push(c);
        }
    }
    out
}

/// Edits (insert, delete, change) from one to the other.
fn distance(a: &[char], b: &[char]) -> usize {
    let mut row: Vec<usize> = (0..=b.len()).collect();
    for i in 1..=a.len() {
        let mut diag = row[0];
        row[0] = i;
        for j in 1..=b.len() {
            let up = row[j];
            row[j] = (row[j] + 1).min(row[j - 1] + 1).min(diag + usize::from(a[i - 1] != b[j - 1]));
            diag = up;
        }
    }
    row[b.len()]
}

fn chars(text: &str) -> Vec<char> {
    text.chars().collect()
}

/// `text.Split(' ', StringSplitOptions.RemoveEmptyEntries)`.
fn split_words(text: &str) -> Vec<String> {
    text.split(' ').filter(|w| !w.is_empty()).map(str::to_string).collect()
}

fn strip_greetings(words: &mut Vec<String>, w: &LangWords) {
    while !words.is_empty() && w.greetings.contains(&words[0].as_str()) {
        words.remove(0);
    }
}

/// The length of a string as the C# counts it (UTF-16 units).
fn length(text: &str) -> usize {
    text.chars().map(char::len_utf16).sum()
}

impl TalkBack {
    pub const MAX_QUESTION_WORDS: usize = 10;

    /// The languages the commands are written for. In any other language the button only records notes.
    pub fn languages() -> &'static [&'static str] {
        &LANGUAGES
    }

    pub fn understands(lang: &str) -> bool {
        words(&base(lang)).is_some()
    }

    /// The coach a sentence is said to: a name first (after a greeting: "hey Carlo, ...") or last. `None` when none is
    /// named, as for "how much fuel?" after a wake word (MainWindow.TalkBack then puts the wake word's coach in
    /// front).
    pub fn coach_spoken_to(heard: &str, lang: &str) -> Option<&'static str> {
        if heard.trim().is_empty() {
            return None;
        }
        let w = words(&base(lang))?;
        let mut words = split_words(&Self::normalize(&Self::without_repeats(heard)));
        strip_greetings(&mut words, w);
        if words.is_empty() {
            return None;
        }
        if let Some(coach) = take_name(&mut words, 0, false, w) {
            return Some(coach);
        }
        let last = words.len() as isize - 1;
        take_name(&mut words, last, false, w)
    }

    /// What is left after a wake phrase of the driver's own ("radio Carlo", 10 November 2026): its words at the start,
    /// as Whisper wrote them, matched loosely (one to two more or fewer words run together, a third of the letters
    /// off).
    pub fn without_phrase(heard: &str, phrase: &str) -> String {
        let raw: Vec<&str> = heard.trim().split(' ').filter(|w| !w.is_empty()).collect();
        let target = chars(&Self::normalize(phrase).replace(' ', ""));
        if raw.is_empty() || target.len() < 3 {
            return heard.to_string();
        }
        let words = phrase.split(' ').filter(|w| !w.is_empty()).count();
        let mut best_take = 0;
        let mut best_score = f64::MAX;
        for take in 1..=(words + 2).min(raw.len()) {
            let run: Vec<char> = raw[..take].iter().flat_map(|w| chars(&Self::normalize(w).replace(' ', ""))).collect();
            let distance = distance(&run, &target);
            if distance > (target.len() / 3).max(1) {
                continue;
            }
            let score = distance as f64 / target.len() as f64;
            if score < best_score {
                best_score = score;
                best_take = take;
            }
        }
        if best_take == 0 {
            heard.to_string()
        } else {
            raw[best_take..].join(" ").trim_start_matches([',', '.', '!', '?', ' ']).to_string()
        }
    }

    /// A note a wake word started, without the wake phrase as Whisper wrote it ("Hekarlo", "Hek alho", "Ej Jack", "Hef
    /// Red", "Hey Fred", 24 October 2026): the first one to three words when, run together, they sound like "hey",
    /// "he" or "a" and the coach's name, or the name alone. What is left is the question (MainWindow.TalkBack puts the
    /// name in front again, so "Carlo, raceplan lengte 20 ronden" reaches Carlo's rules without "Hekarlo" in it).
    pub fn without_wake_phrase(heard: &str, coach: &str, _lang: &str) -> String {
        let raw: Vec<&str> = heard.trim().split(' ').filter(|w| !w.is_empty()).collect();
        let Some(forms) = NAMES.iter().find(|n| n.0 == coach).map(|n| n.1) else {
            return heard.to_string();
        };
        if raw.is_empty() {
            return heard.to_string();
        }
        let leads = ["hey", "he", "hi", "hej", "ej", "e", "a", ""];
        // The closest of one, two or three words run together, not the longest that is close enough ("Ej Jack, hoe ..." is two)
        let mut best_take = 0;
        let mut best_score = f64::MAX;
        for take in 1..=raw.len().min(3) {
            let run: Vec<char> = raw[..take].iter().flat_map(|w| chars(&Self::normalize(w).replace(' ', ""))).collect();
            if run.len() < 3 {
                continue;
            }
            for form in forms.iter().filter(|f| length(f) >= 3 && !is_hangul(f)) {
                for lead in leads {
                    let target: Vec<char> = lead.chars().chain(form.chars()).collect();
                    let distance = distance(&run, &target);
                    if distance > (target.len() / 3).max(1) {
                        continue;
                    }
                    let score = distance as f64 / target.len() as f64;
                    if score < best_score {
                        best_score = score;
                        best_take = take;
                    }
                }
            }
        }
        if best_take == 0 {
            heard.to_string()
        } else {
            raw[best_take..].join(" ").trim_start_matches([',', '.', '!', ' ']).to_string()
        }
    }

    /// What `heard` asks for, in `lang`; `None` when it is a note (or nothing the coaches answer).
    pub fn understand(heard: &str, lang: &str) -> Option<TalkBackRequest> {
        Self::understand_checked(heard, lang).unwrap_or(None)
    }

    /// [`understand`](Self::understand), with `Err` where the C# throws.
    pub(crate) fn understand_checked(heard: &str, lang: &str) -> Result<Option<TalkBackRequest>, Thrown> {
        if heard.trim().is_empty() {
            return Ok(None);
        }
        let Some(w) = words(&base(lang)) else {
            return Ok(None);
        };
        let heard = Self::without_repeats(heard);
        // The names as written first; only when that gives nothing, the names as Whisper also writes them ("Kallo", "Red").
        match parse(&heard, w, lang, false)? {
            Some(request) => Ok(Some(request)),
            None => parse(&heard, w, lang, true),
        }
    }

    /// A sentence said once, as Whisper sometimes writes it over and over: "Traffic did not hinder me. Traffic did not
    /// hinder me. Traffic did not hinder me. Traffic" (a voice note of 23 October, 2.8 s of sound) was too long to be
    /// understood.
    pub fn without_repeats(heard: &str) -> String {
        let sentences = sentences(heard.trim());
        if sentences.len() < 2 {
            return heard.to_string();
        }
        let mut kept = vec![sentences[0]];
        for i in 1..sentences.len() {
            let a = Self::normalize(kept[kept.len() - 1]);
            let b = Self::normalize(sentences[i]);
            if b == a || !b.is_empty() && a.starts_with(&b) && i == sentences.len() - 1 {
                continue;
            }
            kept.push(sentences[i]);
        }
        kept.join(" ")
    }

    /// Lower case, no accents (Latin script), no punctuation, no apostrophes ("what's" is "whats").
    pub fn normalize(text: &str) -> String {
        let lower: String = text
            .chars()
            .map(unicode::to_lower_invariant)
            .map(|c| if c == '’' || c == '‘' { '\'' } else { c })
            .filter(|&c| c != '\'')
            .collect();
        let mut kept: Vec<char> = Vec::with_capacity(lower.len());
        let mut letter: u32 = ' ' as u32;
        for c in unicode::nfd(&lower) {
            if c as u32 > 0xFFFF {
                // Two surrogates in the C#: neither a mark nor a letter or digit
                letter = 0xD800;
                kept.push(' ');
                continue;
            }
            let mark = unicode::is_nonspacing_mark(c);
            if !mark {
                letter = c as u32;
            } else if letter < 0x0250 {
                continue; // the accent of a Latin letter; Cyrillic й keeps its mark
            }
            kept.push(if unicode::is_letter_or_digit(c) || mark { c } else { ' ' });
        }
        let joined = unicode::nfc(&kept);
        joined.split(' ').filter(|w| !w.is_empty()).collect::<Vec<_>>().join(" ")
    }
}

fn parse(heard: &str, w: &'static LangWords, lang: &str, fuzzy: bool) -> Result<Option<TalkBackRequest>, Thrown> {
    let mut words = split_words(&TalkBack::normalize(heard));
    // A thank-you whose word is also a filler ("grazie, Jack": Italian says grazie after a request too)
    if let Some(thanked) = chat::thanked_coach(&words, w, lang, fuzzy) {
        return Ok(Some(TalkBackRequest::new(TalkBackAsk::Thanks, thanked, false, heard.trim())));
    }
    // The fillers first, so a name before "please" is still the last word ("silencio, Jack, por favor").
    let kept = without_fillers(&words, w);
    if !kept.is_empty() {
        words = kept;
    }

    // The name: first (after a greeting) or last. "Everyone" the same way.
    let mut coach: &'static str = "";
    let mut everyone = false;
    // Whisper in Dutch hears "Jack" as "Ja, ik", in Portuguese as "Já que" (ja is also a greeting, so before those go).
    if fuzzy {
        for (said, name) in &w.names_in_two {
            let parts: Vec<&str> = said.split(' ').collect();
            if words.len() <= parts.len() || !words.iter().take(parts.len()).map(String::as_str).eq(parts.iter().copied()) {
                continue;
            }
            words.drain(0..parts.len());
            coach = name;
            break;
        }
    }
    strip_greetings(&mut words, w);
    // Japanese Whisper often writes a coach and the following request without a separator. Only split
    // known request openings: e.g. ジャックポット must not be mistaken for Jack's name.
    if coach.is_empty() && base(lang) == "ja" && !words.is_empty() {
        for (form, name) in [("ジャック", "Jack"), ("じゃく", "Jack"), ("カルロ", "Carlo"), ("フレッド", "Fred")] {
            let Some(tail) = words[0].strip_prefix(form) else {
                continue;
            };
            if !static_regex!(r"^(調子|走り|燃料|ガソリン|レース|静か|黙って|もう|また|タイヤ|ブレーキ|ピット|何|どこ|いつ|あと|残り|前|後ろ|今|ありがとう|聞こえ|無線|プッシュ|疲れ|ごめん|セットアップ)").is_match(tail) {
                continue;
            }
            words[0] = tail.to_string();
            coach = name;
            break;
        }
    }
    if !coach.is_empty() {
    } else if let Some(first) = take_name(&mut words, 0, fuzzy, w) {
        coach = first;
    } else if take_everyone(&mut words, w, true) {
        everyone = true;
    }
    strip_greetings(&mut words, w);
    if coach.is_empty() && !everyone {
        let at = words.len() as isize - 1;
        if let Some(last) = take_name(&mut words, at, fuzzy, w) {
            coach = last;
        } else if take_everyone(&mut words, w, false) {
            everyone = true;
        }
    }
    if words.is_empty() {
        return Ok(None);
    }
    let rest = words.join(" ");
    let said = heard.trim();

    for (ask, re) in &w.commands {
        if re.is_match(&rest) {
            return Ok(Some(TalkBackRequest::new(*ask, coach, everyone, said)));
        }
    }

    // A setup fact before the note veto: "the camber was already at the max" is exactly what a driver says about the
    // setup screen (talk_back/setup.rs). Carlo takes it, whoever was named.
    // A setup fact that names no setting gives way to what was said about the race: "there is no pit stop in this race"
    // reads like "there is no ..." of the setup screen, and Carlo asked "which setting do you mean?" (ACC, 11 November 2026).
    let race_facts = race::race_facts_in(heard, words.len(), lang)?;
    if let Some(fact) = setup::setup_fact_in(&rest, words.len(), heard, lang) {
        if !fact.params.is_empty() || race_facts.is_none() {
            return Ok(Some(TalkBackRequest { setup: Some(fact), ..TalkBackRequest::new(TalkBackAsk::SetupFact, coach, everyone, said) }));
        }
    }

    // What the race will be like (talk_back/race.rs), before Carlo's questions: "one mandatory stop" names a stop, and
    // "the race is 20 laps" names laps, but neither asks
    if let Some(race) = race_facts {
        return Ok(Some(TalkBackRequest { race: Some(race), ..TalkBackRequest::new(TalkBackAsk::RaceInfo, coach, everyone, said) }));
    }

    // A question or remark for a coach (talk_back/chat.rs): the car, the weather, the laps, the driving, thanks, "I'm tired".
    // Before Jack's corner requests ("where do I brake for turn 5?" is no request to practise it) and the note veto ("how
    // was that lap?" says "was").
    if let Some(chat) = chat::chat_in(&rest, &words, coach, everyone, heard, lang, w)? {
        return Ok(Some(chat));
    }

    // Jack (talk_back/jack.rs): traffic and "another corner" before the note veto, as "there was traffic" is said in the past.
    // A corner by number or name before the veto too ("I want to practise turn 5"), but after Carlo's questions: "how much
    // fuel do I lose in turn 5" asks about fuel, and a verb as plain as "do" must not take "do we have enough fuel?".
    let jack = jack::jack_request_in(&rest, &words, coach, everyone, heard, lang)?;
    if let Some(request) = &jack {
        if request.ask == TalkBackAsk::Traffic || request.corner.as_ref().is_some_and(|c| c.kind == CornerAskKind::Another) {
            return Ok(jack);
        }
    }
    // A gear question before the note veto too: "was I in the right gear?" is said in the past (talk_back/jack.rs)
    if jack::gear_question_in(&rest, words.len(), heard, lang) {
        return Ok(Some(TalkBackRequest::new(TalkBackAsk::Gear, coach, everyone, said)));
    }

    if w.note.is_match(&rest) || words.len() > TalkBack::MAX_QUESTION_WORDS || jack::about_other_car(&rest, lang) {
        return Ok(jack);
    }
    for (ask, re) in &w.loose_commands {
        if re.is_match(&rest) {
            return Ok(Some(TalkBackRequest::new(*ask, coach, everyone, said)));
        }
    }
    for (ask, re) in &w.questions {
        if !re.is_match(&rest) {
            continue;
        }
        let mut found = *ask;
        if *ask == TalkBackAsk::Gap {
            let ahead = w.ahead.is_match(&rest);
            let behind = w.behind.is_match(&rest);
            if ahead != behind {
                found = if ahead { TalkBackAsk::GapAhead } else { TalkBackAsk::GapBehind };
            }
        }
        return Ok(Some(TalkBackRequest::new(found, coach, everyone, said)));
    }
    Ok(jack)
}

fn without_fillers(words: &[String], w: &LangWords) -> Vec<String> {
    let mut text = format!(" {} ", words.join(" "));
    let mut phrases: Vec<&str> = w.fillers.iter().copied().filter(|f| f.contains(' ')).collect();
    phrases.sort_by_key(|f| std::cmp::Reverse(length(f)));
    for phrase in phrases {
        let spaced = format!(" {phrase} ");
        while text.contains(&spaced) {
            text = text.replace(&spaced, " ");
        }
    }
    text.split(' ').filter(|x| !x.is_empty() && !w.fillers.contains(x)).map(str::to_string).collect()
}

/// The coach whose name is the word at `at` (taken out of the words), or `None`.
fn take_name(words: &mut Vec<String>, at: isize, fuzzy: bool, w: &LangWords) -> Option<&'static str> {
    if at < 0 || at as usize >= words.len() {
        return None;
    }
    let at = at as usize;
    let word = words[at].clone();
    if !fuzzy && w.not_names.contains(&word.as_str()) {
        return None;
    }
    for (coach, forms) in NAMES {
        if forms.contains(&word.as_str()) {
            words.remove(at);
            return Some(coach);
        }
    }
    if !fuzzy {
        return None;
    }

    // A name glued to the next word ("Jakstill"): only at the start, and only the forms of three letters or more.
    if at == 0 {
        for (coach, forms) in NAMES {
            if let Some(form) = forms.iter().find(|f| length(f) >= 3 && length(&word) >= length(f) + 3 && word.starts_with(**f)) {
                words[0] = word[form.len()..].to_string();
                return Some(coach);
            }
        }
    }

    // A name that sounds the same: one sound off ("kallo", "karla", "red", "vred"; Korean "책" for 잭, one letter of the
    // syllable off).
    let sounds = sound(&word);
    if (if is_hangul(&word) { sounds.len() } else { length(&word) }) < 3 {
        return None;
    }
    let mut best: Option<&'static str> = None;
    for (coach, spoken) in SOUNDS_LIKE {
        if spoken.iter().any(|s| distance(&sounds, &sound(s)) <= 1) {
            if best.is_some() {
                return None; // close to two names: neither
            }
            best = Some(coach);
        }
    }
    if best.is_some() {
        words.remove(at);
    }
    best
}

fn take_everyone(words: &mut Vec<String>, w: &LangWords, at_start: bool) -> bool {
    let mut phrases: Vec<&str> = w.everyone.clone();
    phrases.sort_by_key(|p| std::cmp::Reverse(length(p)));
    for phrase in phrases {
        let parts: Vec<&str> = phrase.split(' ').collect();
        if parts.len() > words.len() {
            continue;
        }
        let from = if at_start { 0 } else { words.len() - parts.len() };
        if parts.iter().enumerate().any(|(i, p)| words[from + i] != *p) {
            continue;
        }
        words.drain(from..from + parts.len());
        return true;
    }
    false
}

// ── Carlo's answers ─────────────────────────────────────────────────────────────────

/// `MathF.Max`: not a number when either is.
fn max(a: f32, b: f32) -> f32 {
    if a.is_nan() || b.is_nan() {
        f32::NAN
    } else {
        a.max(b)
    }
}

/// `MathF.Round(value)`: a half goes to the even number.
fn round(value: f32) -> f32 {
    value.round_ties_even()
}

/// `MathF.Round(value, 1)`.
fn round1(value: f32) -> f32 {
    if value.abs() < 1e8 {
        (value * 10.0).round_ties_even() / 10.0
    } else {
        value
    }
}

/// The clock is said in whole minutes from a minute and a half up (two at least: "1 minutes" has no right form).
const MINUTES_FROM: f32 = 90.0;

impl TalkBack {
    /// Carlo's answer to a question, as phrase keys and values (CarloPhrases makes the sentence in the coach's
    /// language). Every answer says something, also when Carlo does not know yet: silence after a question sounds
    /// like the button failed.
    pub fn carlo_answer(ask: TalkBackAsk, f: &TalkBackFacts) -> TalkMessage {
        let m = TalkMessage::talkback();
        if !f.in_car {
            return m.add("talk_not_on_track", vec![]);
        }
        match ask {
            TalkBackAsk::Fuel => fuel(m, f),
            TalkBackAsk::LapsLeft => laps_left(m, f),
            TalkBackAsk::NextStop => next_stop(m, f),
            TalkBackAsk::Gap | TalkBackAsk::GapAhead | TalkBackAsk::GapBehind => gaps(m, f, ask),
            TalkBackAsk::Position => {
                if f.position > 0 && f.cars > 1 {
                    m.add("talk_position", vec![TalkValue::RacePosition(f.position), f.cars.into()])
                } else if f.position > 0 {
                    m.add("talk_position_alone", vec![TalkValue::RacePosition(f.position)])
                } else {
                    m.add("talk_no_data", vec![])
                }
            }
            _ => chat::carlo_chat(ask, f, m),
        }
    }
}

fn fuel(mut m: TalkMessage, f: &TalkBackFacts) -> TalkMessage {
    if f.fuel_litres < 0.0 {
        return m.add("talk_no_data", vec![]);
    }
    if f.litres_per_lap <= 0.0 {
        return m.add("talk_fuel_unmeasured", vec![TalkValue::Litres(f.fuel_litres)]);
    }
    let laps = f.fuel_litres / f.litres_per_lap;
    m.push("talk_fuel", vec![TalkValue::Litres(f.fuel_litres), TalkValue::LapCount(laps)]);
    if !f.race || f.laps_to_go < 0.0 {
        return m;
    }
    // Carlo's plan first: when fuel goes in at the next stop he says so, never "enough" before calling that stop.
    if let Some(stop) = f.next_stop.as_ref().filter(|s| s.fuel_to_add > 0.0) {
        return m.add("talk_fuel_at_stop", vec![TalkValue::LapNumber(stop.lap)]);
    }
    if laps >= f.laps_to_go + 0.2 {
        return m.add("talk_fuel_enough", vec![TalkValue::Litres((laps - f.laps_to_go) * f.litres_per_lap)]);
    }
    m.add("talk_fuel_short", vec![TalkValue::Litres((f.laps_to_go + 0.2 - laps) * f.litres_per_lap)])
}

fn laps_left(m: TalkMessage, f: &TalkBackFacts) -> TalkMessage {
    if f.race && f.laps_to_go >= 0.0 {
        return if f.time_left >= MINUTES_FROM {
            m.add("talk_time_and_laps", vec![TalkValue::Minutes(round(f.time_left / 60.0)), TalkValue::LapCount(f.laps_to_go)])
        } else {
            m.add("talk_laps_left", vec![TalkValue::LapCount(f.laps_to_go)])
        };
    }
    if f.time_left >= MINUTES_FROM {
        return m.add("talk_time_left", vec![TalkValue::Minutes(round(f.time_left / 60.0))]);
    }
    if f.time_left > 0.0 {
        return m.add("talk_time_last_minute", vec![]);
    }
    m.add("talk_laps_unknown", vec![])
}

fn next_stop(m: TalkMessage, f: &TalkBackFacts) -> TalkMessage {
    if !f.race {
        return m.add("talk_stop_not_race", vec![]);
    }
    if !f.plan_known {
        return m.add("talk_stop_unknown", vec![]);
    }
    let Some(stop) = &f.next_stop else {
        return m.add("talk_no_stop", vec![]);
    };
    if stop.lap <= f.lap_in_progress {
        m.add("talk_box_this_lap", vec![TalkValue::StopWork(f.next_stop_work)])
    } else {
        m.add("talk_next_stop", vec![TalkValue::LapNumber(stop.lap), TalkValue::StopWork(f.next_stop_work)])
    }
}

fn gaps(mut m: TalkMessage, f: &TalkBackFacts, ask: TalkBackAsk) -> TalkMessage {
    if !f.race {
        return m.add("talk_gap_not_race", vec![]);
    }
    let ahead = matches!(ask, TalkBackAsk::Gap | TalkBackAsk::GapAhead);
    let behind = matches!(ask, TalkBackAsk::Gap | TalkBackAsk::GapBehind);
    if ahead {
        if f.position == 1 {
            m.push("talk_leading", vec![]);
        } else if f.gap_ahead.is_nan() {
            m.push("talk_gap_ahead_unknown", vec![]);
        } else if !f.name_ahead.is_empty() {
            m.push("talk_gap_ahead", vec![TalkValue::Seconds(f.gap_ahead), TalkValue::DriverName(f.name_ahead.clone())]);
        } else {
            m.push("talk_gap_ahead_car", vec![TalkValue::Seconds(f.gap_ahead)]);
        }
    }
    if behind {
        // A gap the game gives means somebody is there, whatever the count of the field says.
        if !f.gap_behind.is_nan() {
            if !f.name_behind.is_empty() {
                m.push("talk_gap_behind", vec![TalkValue::Seconds(f.gap_behind), TalkValue::DriverName(f.name_behind.clone())]);
            } else {
                m.push("talk_gap_behind_car", vec![TalkValue::Seconds(f.gap_behind)]);
            }
        } else if f.cars > 0 && f.position >= f.cars {
            m.push("talk_nobody_behind", vec![]);
        } else if ask == TalkBackAsk::GapBehind {
            m.push("talk_gap_behind_unknown", vec![]);
        }
    }
    if m.phrases.is_empty() {
        m.add("talk_no_data", vec![])
    } else {
        m
    }
}

/// What Carlo knows at the moment of a question (filled from the telemetry and his race engineer).
#[derive(Debug, Clone, PartialEq)]
pub struct TalkBackFacts {
    /// In the car, with telemetry: otherwise "ask me again on track".
    pub in_car: bool,
    /// A race session: only then do stops and gaps mean something.
    pub race: bool,
    /// Litres in the tank; below zero when the game does not give it.
    pub fuel_litres: f32,
    /// Carlo's usage per lap; 0 when he has not measured it yet.
    pub litres_per_lap: f32,
    /// Laps to the flag, the running one counted for what is left of it; below zero when unknown.
    pub laps_to_go: f32,
    /// Seconds on the session clock; zero or less when there is no clock.
    pub time_left: f32,
    pub lap_in_progress: i32,
    /// Carlo has a race plan (he knows the length and the usage).
    pub plan_known: bool,
    pub next_stop: Option<PlannedStop>,
    pub next_stop_work: StopWork,
    pub position: i32,
    pub cars: i32,
    /// Seconds to the car ahead and behind; NaN when unknown.
    pub gap_ahead: f32,
    pub gap_behind: f32,
    pub name_ahead: String,
    pub name_behind: String,

    // ── For the questions of talk_back/chat.rs (NaN or 0 when the game does not give it) ──
    /// Tyre temperatures in the middle of the tread, front and rear average, degrees Celsius.
    pub tyre_front: f32,
    pub tyre_rear: f32,
    /// Where Carlo calls the tyres cold and hot in his answers (degrees): his general numbers, or this car's own when
    /// the game gives its tyre window or the car was measured (CoachingEngine.CarLimit): a road tyre at 50 degrees is
    /// not cold.
    pub tyres_cold: f32,
    pub tyres_hot: f32,
    /// The temperatures between which this car's tyres do their work (measured over all drivers); NaN when unknown.
    pub tyre_work_low: f32,
    pub tyre_work_high: f32,
    /// The pressures the car runs on the laps its tyres work best, front and rear, in the game's own unit; NaN when
    /// unknown.
    pub pressure_work_front_low: f32,
    pub pressure_work_front_high: f32,
    pub pressure_work_rear_low: f32,
    pub pressure_work_rear_high: f32,
    /// What this car holds, measured over every PitCrew driver who drove it (CarLimits), in g: cornering at 100 and at
    /// 200 km/h and braking at 100 and at 200 km/h. NaN where it was not measured (a car that does not reach 200 has
    /// no fast numbers).
    pub car_grip_slow: f32,
    pub car_grip_fast: f32,
    pub car_brake_slow: f32,
    pub car_brake_fast: f32,
    /// The car gains real grip from the air (true), does not (false), or was not measured fast enough (`None`).
    pub car_downforce: Option<bool>,
    /// The lap this car's limits allow on this track and the quick laps it is laid beside (IdealLap), in seconds; NaN
    /// when the night has no lap it trusts for this car here.
    pub car_track_lap: f32,
    pub car_track_quick: f32,
    /// Where to shift up in this car (its measured engine and the ratios driven); Unknown when the engine was not
    /// measured.
    pub shift: ShiftPlan,
    /// The most worn tyre, 0..1 worn (Carlo's own reading of the game's value).
    pub tyre_wear: f32,
    /// Tyre pressures as the game gives them (kPa in AMS2 and LMU, psi in Assetto Corsa), front and rear average.
    pub pressure_front: f32,
    pub pressure_rear: f32,
    /// Brake temperatures, front and rear (hottest of the pair), and the car's window.
    pub brake_front: f32,
    pub brake_rear: f32,
    pub brake_cold: f32,
    pub brake_hot: f32,
    /// Rain 0..1 now; which way it went over the last minute or so (+1 heavier, -1 easing, 0 the same).
    pub rain: f32,
    pub rain_trend: i32,
    /// Carlo's rain limits for this game (RaceEngineer.RainLimitsFor), for "wets or slicks?".
    pub rain_limits: RainLimits,
    pub track_temp: f32,
    pub air_temp: f32,
    /// The lap the driver said rain is expected (Carlo's race plan); 0 when he was not told.
    pub forecast_rain_lap: i32,
    /// Damage 0..1 per part.
    pub damage_aero: f32,
    pub damage_engine: f32,
    pub damage_suspension: f32,
    pub damage_brakes: f32,
    /// Lap times in seconds; 0 when there is none yet.
    pub last_lap: f32,
    pub best_lap: f32,
    /// The average of the last (up to three) clean laps, and the car ahead's last lap.
    pub recent_average: f32,
    pub ahead_last_lap: f32,
    /// The leader's surname ("" when not known, or when it is the driver).
    pub leader: String,
    /// Carlo's setup advice: the first change, and whether he has seen enough to give one.
    pub setup_change: Option<SetupChange>,
    pub setup_advice_ready: bool,
    /// The tyres on the car (from the game's compound name; Unknown counts as dry, as in Carlo's own calls).
    pub compound: CompoundKind,
    /// The fastest lap of the session: the time (0 when nobody has one), the surname and full name, and whether it is
    /// the driver's.
    pub fastest_time: f32,
    pub fastest_name: String,
    pub fastest_full_name: String,
    pub fastest_is_you: bool,
}

impl Default for TalkBackFacts {
    fn default() -> Self {
        Self {
            in_car: false,
            race: false,
            fuel_litres: -1.0,
            litres_per_lap: 0.0,
            laps_to_go: -1.0,
            time_left: 0.0,
            lap_in_progress: 0,
            plan_known: false,
            next_stop: None,
            next_stop_work: StopWork::default(),
            position: 0,
            cars: 0,
            gap_ahead: f32::NAN,
            gap_behind: f32::NAN,
            name_ahead: String::new(),
            name_behind: String::new(),
            tyre_front: f32::NAN,
            tyre_rear: f32::NAN,
            tyres_cold: 60.0,
            tyres_hot: 110.0,
            tyre_work_low: f32::NAN,
            tyre_work_high: f32::NAN,
            pressure_work_front_low: f32::NAN,
            pressure_work_front_high: f32::NAN,
            pressure_work_rear_low: f32::NAN,
            pressure_work_rear_high: f32::NAN,
            car_grip_slow: f32::NAN,
            car_grip_fast: f32::NAN,
            car_brake_slow: f32::NAN,
            car_brake_fast: f32::NAN,
            car_downforce: None,
            car_track_lap: f32::NAN,
            car_track_quick: f32::NAN,
            shift: ShiftPlan::default(),
            tyre_wear: f32::NAN,
            pressure_front: f32::NAN,
            pressure_rear: f32::NAN,
            brake_front: f32::NAN,
            brake_rear: f32::NAN,
            brake_cold: 300.0,
            brake_hot: 850.0,
            rain: f32::NAN,
            rain_trend: 0,
            rain_limits: RainLimits::DEFAULT,
            track_temp: f32::NAN,
            air_temp: f32::NAN,
            forecast_rain_lap: 0,
            damage_aero: f32::NAN,
            damage_engine: f32::NAN,
            damage_suspension: f32::NAN,
            damage_brakes: f32::NAN,
            last_lap: 0.0,
            best_lap: 0.0,
            recent_average: 0.0,
            ahead_last_lap: 0.0,
            leader: String::new(),
            setup_change: None,
            setup_advice_ready: false,
            compound: CompoundKind::Unknown,
            fastest_time: 0.0,
            fastest_name: String::new(),
            fastest_full_name: String::new(),
            fastest_is_you: false,
        }
    }
}
