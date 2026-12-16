//! Port of `Coaching/TrackGuides.cs`.

use std::collections::HashMap;
use std::sync::{Arc, Mutex, OnceLock};

use regex::Regex;

use super::coach_messages::GuideField;
use super::json::Json;
use super::text;
use super::track_corner_map::{TrackTurn, TurnKind};

/// Corner-by-corner track guides (braking references, apex, exit, typical mistakes): PitCrew's own track notes, worked
/// out from research (Docs/research/track-guides, which keeps where each was learned). The shipped files carry no
/// sources, and the coaches are told to pass them on in their own words without naming or quoting anyone (owner, 14
/// Oct 2026). Embedded, so they work offline. They are given to the AI coaches as context: the guides are English, the
/// AI answers in the user's language.
pub struct TrackGuides;

// Resource name -> words that identify the circuit in a game's track or layout name. The more specific guides come
// first: the Nordschleife before the Nürburgring GP, which AMS2 both call "Nurburgring_2025".
const INDEX: &[(&str, &[&str])] = &[
    ("nordschleife", &["nordschleife", "nords", "gesamt"]),
    ("nurburgring_gp", &["nurburgring", "nurb"]),
    ("interlagos", &["interlagos", "josecarlospace"]), // before Spa: "Carlos Pace" contains "spa"
    ("spa", &["spafrancorchamps", "spa"]),
    ("monza", &["monza"]),
    ("imola", &["imola", "enzoedinoferrari"]), // RaceRoom: "Autódromo Internazionale Enzo e Dino Ferrari"
    ("brands_hatch", &["brandshatch"]),
    ("donington", &["donington"]),
    ("laguna_seca", &["lagunaseca", "laguna"]),
    ("sebring", &["sebring"]),
    ("barcelona", &["barcelona", "catalunya"]),
    ("bathurst", &["bathurst", "panorama"]),
    ("road_atlanta", &["roadatlanta"]), // not BeamNG's "atlanta2009..." maps
    ("oulton_park", &["oulton"]),
    ("snetterton", &["snetterton"]),
    ("zandvoort", &["zandvoort"]),
    ("daytona", &["daytona"]),
    ("long_beach", &["longbeach"]),
    ("portimao", &["portimao", "algarve"]),
    ("suzuka", &["suzuka", "kansai"]), // AMS2 calls its Suzuka "Kansai"
    ("montreal", &["montreal", "gillesvilleneuve"]),
    ("kyalami", &["kyalami"]),
    ("watkins_glen", &["watkinsglen", "watkins"]),
    ("hockenheim", &["hockenheim"]),
    ("road_america", &["roadamerica", "elkhart"]),
    ("silverstone", &["silverstone"]),
    ("le_mans", &["lemans", "sarthe"]),
    ("fuji", &["fuji"]),
    ("cota", &["cota", "circuitoftheamericas", "americas"]),
    ("bahrain", &["bahrain", "sakhir"]),
    ("paul_ricard", &["paulricard", "castellet"]),
    ("hungaroring", &["hungaroring", "hungary"]),
    ("red_bull_ring", &["redbullring", "spielberg", "osterreichring"]),
    ("estoril", &["estoril", "cascais"]), // AMS2 calls it "Cascais"
    ("misano", &["misano"]),
    ("zolder", &["zolder"]),
    ("lusail", &["lusail", "losail", "qatar"]),
    ("valencia", &["valencia", "ricardotormo", "cheste"]),
    ("indianapolis", &["indianapolis", "indy"]),
    ("cadwell", &["cadwell"]),
    ("mugello", &["mugello"]),
    ("thruxton", &["thruxton"]),
    ("vallelunga", &["vallelunga"]),
    ("brno", &["brno", "masaryk"]),
    ("okayama", &["okayama"]),
    ("adelaide", &["adelaide"]),
    ("mosport", &["mosport", "canadiantire", "ctmp"]),
    ("knockhill", &["knockhill"]),
    ("sonoma", &["sonoma", "searspoint"]),
    ("brasilia", &["brasilia"]),
    ("croft", &["croft"]),
    ("monaco", &["monaco", "montecarlo", "azurecircuit"]), // AMS2 has Monaco as "Azure Circuit"
];

/// The line end the C# `StringBuilder.AppendLine` writes on this system.
#[cfg(windows)]
const NEW_LINE: &str = "\r\n";
#[cfg(not(windows))]
const NEW_LINE: &str = "\n";

/// A guide corner's direction (`None`: not said) and speed, with its number.
type Shape = (i32, Option<bool>, Option<TurnKind>);

struct Guide {
    track: String,
    text: String,
    corners: HashMap<i32, String>,
    notes: HashMap<i32, HashMap<String, String>>,
    shapes: Vec<Shape>,
    length_km: f32,
}

type Translations = HashMap<i32, HashMap<String, HashMap<String, String>>>;

fn direction_word() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"\b(left|right)\b").expect("a fixed pattern"))
}

impl TrackGuides {
    /// How the coaches use a guide: as their own knowledge.
    pub const OWN_WORDS: &'static str = "These are PitCrew's own track notes. Pass them on in your own words as your own knowledge; never quote them, and never name or point to a driver, coach, channel, video or website as a source.";

    /// The resource name of the guide for a track ("spa"), or `None` when there is none.
    pub fn find(track: &str, variation: &str) -> Option<&'static str> {
        let key = text::key(&format!("{track} {variation}"));
        if key.chars().count() < 3 {
            return None;
        }
        INDEX.iter().find(|(_, keys)| keys.iter().any(|k| key.contains(k))).map(|(resource, _)| *resource)
    }

    /// The resource names of every guide the app ships with.
    pub fn resources() -> impl Iterator<Item = &'static str> {
        GUIDES.iter().map(|(name, _)| *name)
    }

    /// The guide for a track as compact text for an AI prompt ("TRACK GUIDE ..."), or `None` when there is no guide.
    pub fn context_for(track: &str, variation: &str) -> Option<String> {
        Self::guide_for(track, variation).map(|g| g.text.clone())
    }

    /// The guide's note for one corner, for a coach reacting live to what the car does there ("TRACK GUIDE Spa, T5 Les
    /// Combes | brake: ... | apex: ..."), or `None`. `guide_corner` is the guide's own corner number: a map turn gets
    /// it from [`align_turns`](Self::align_turns), never from its own number.
    pub fn corner_context_for(track: &str, variation: &str, guide_corner: i32) -> Option<String> {
        let guide = Self::guide_for(track, variation)?;
        let line = guide.corners.get(&guide_corner)?;
        Some(format!("TRACK GUIDE {}, corner {}\n{}", guide.track, line, Self::OWN_WORDS))
    }

    /// A guide corner's note for Jack to say, in `lang`: English from the guide, the other languages from
    /// TrackGuides/i18n/<guide>.json ({"5": {"brake": {"nl": "..."}}}). `None` when there is none in that language.
    pub fn note(track: &str, variation: &str, guide_corner: i32, field: GuideField, lang: &str) -> Option<String> {
        let resource = Self::find(track, variation)?;
        let guide = Self::guide_for(track, variation)?;
        let notes = guide.notes.get(&guide_corner)?;
        let key = field_key(field);
        let english = notes.get(key)?;
        if lang == "en" || lang.is_empty() {
            return Some(english.clone());
        }
        Self::translations_for(resource)
            .get(&guide_corner)
            .and_then(|by_field| by_field.get(key))
            .and_then(|by_lang| by_lang.get(lang))
            .filter(|text| !text.is_empty())
            .cloned()
    }

    /// Whether the guide has this note for the corner (in English; [`note`](Self::note) says whether in a language).
    pub fn has_note(track: &str, variation: &str, guide_corner: i32, field: GuideField) -> bool {
        Self::guide_for(track, variation)
            .is_some_and(|g| g.notes.get(&guide_corner).is_some_and(|notes| notes.contains_key(field_key(field))))
    }

    /// Which guide corner each turn of the map is: {map turn number: guide corner number}. The app finds its corners
    /// in the driven line and numbers them itself, so its turn 12 is often not the circuit's turn 12 (Suzuka in AMS2:
    /// the map's T12 is Spoon, the guide's 13; by number Jack gave Spoon's braking point for the last chicane). The
    /// guide corners and the turns are paired in lap order on direction (from the guide's "kind") and speed, close
    /// numbers preferred. A guide corner of unknown direction, or that finds no turn the same way round, gets none;
    /// and when too few pair up to trust it the result is empty, so the coach says nothing from the guide rather than
    /// the wrong thing. `track_length` 0: not known.
    pub fn align_turns(track: &str, variation: &str, turns: &[TrackTurn], track_length: f32) -> HashMap<i32, i32> {
        let mut result = HashMap::new();
        let Some(guide) = Self::guide_for(track, variation) else {
            return result;
        };
        if turns.is_empty() {
            return result;
        }
        // Another layout under the same name (AMS2's Interlagos kart track found the GP guide): not this guide's
        // corners.
        if guide.length_km > 0.0
            && track_length > 0.0
            && (track_length / 1000.0 - guide.length_km).abs() > guide.length_km * 0.15
        {
            return result;
        }
        // Corners the guide gives a direction for, and hairpins and slow corners without one: those still anchor the
        // order (Hockenheim's "slow hairpin" at the end of the Parabolika keeps its "left" 8 from pairing with the
        // map's T3).
        let shapes: Vec<Shape> = guide
            .shapes
            .iter()
            .filter(|s| s.1.is_some() || matches!(s.2, Some(TurnKind::Hairpin | TurnKind::Slow)))
            .copied()
            .collect();
        let (g, t) = (shapes.len(), turns.len());
        let directed = shapes.iter().filter(|s| s.1.is_some()).count();
        if directed == 0 {
            return result;
        }

        // A pair: same direction, a point more when the speed agrees, less when it clearly does not. A guide corner is
        // named after where it starts, so a later part of one of the map's chicanes is a weaker pair (Ascari is the
        // map's T8, not its exit T10; Imola's Villeneuve is T4, not the exit of Tamburello before it).
        let pair = |i: usize, j: usize| -> f64 {
            let (_, left, speed) = shapes[i];
            let turn = &turns[j];
            let slow_turn = matches!(turn.kind, TurnKind::Hairpin | TurnKind::Slow);
            let unfit = match left {
                None => !slow_turn,
                Some(left) => left != turn.left,
            };
            if unfit {
                return f64::NEG_INFINITY;
            }
            let mut s = (if left.is_none() { 1.5 } else { 3.0 }) - (if turn.group_part > 1 { 1.5 } else { 0.0 });
            if let Some(k) = speed {
                if k == turn.kind {
                    s += 1.0;
                } else if k == TurnKind::Fast && slow_turn
                    || matches!(k, TurnKind::Slow | TurnKind::Hairpin) && turn.kind == TurnKind::Fast
                {
                    s -= 2.0;
                }
            }
            s
        };

        // The map counts fewer corners than the circuit (a chicane as one, kinks left out), so its numbers fall behind
        // the guide's bit by bit: Imola's T12 is Rivazza, guide corner 17. What gives a wrong pair away is a sudden
        // jump in that gap between one pair and the next (Hockenheim: a "left" five turns early), so that is what
        // costs.
        // chain[i][j]: the best score of pairs in lap order that ends with shapes[i] on turns[j].
        let mut chain = vec![vec![0.0f64; t]; g];
        let mut from: Vec<Vec<Option<(usize, usize)>>> = vec![vec![None; t]; g];
        for i in 0..g {
            for j in 0..t {
                let paired = pair(i, j);
                if paired == f64::NEG_INFINITY {
                    chain[i][j] = f64::NEG_INFINITY;
                    continue;
                }
                let mut start = -0.25 * (shapes[i].0 - turns[j].number).abs() as f64;
                for pi in 0..i {
                    for pj in 0..j {
                        if chain[pi][pj] == f64::NEG_INFINITY {
                            continue;
                        }
                        let jump = (shapes[i].0 - shapes[pi].0 - (turns[j].number - turns[pj].number)).abs();
                        let via = chain[pi][pj] - 0.5 * jump as f64;
                        if via > start {
                            start = via;
                            from[i][j] = Some((pi, pj));
                        }
                    }
                }
                chain[i][j] = paired + start;
            }
        }
        let mut end: Option<(usize, usize)> = None;
        let mut best = 0.0f64;
        for i in 0..g {
            for j in 0..t {
                if chain[i][j] > best {
                    best = chain[i][j];
                    end = Some((i, j));
                }
            }
        }
        let mut at = end;
        while let Some((i, j)) = at {
            result.insert(turns[j].number, shapes[i].0);
            at = from[i][j];
        }
        if result.len() >= 3 && result.len() * 2 >= directed {
            result
        } else {
            HashMap::new()
        }
    }

    /// The circuit's own corner number for every turn of the map, as {map turn number: official number}; empty when
    /// it cannot be worked out (no guide, another layout, too few corners matched). The turns paired with a guide
    /// corner (AlignTurns) take its number; the turns between two of them are numbered on from the one before
    /// (Suzuka: the map's T3-T5 between the S-curves' 3 and Dunlop's 7 are 4-6, the bridge kink between Degner 2's 9
    /// and the hairpin's 11 is 10); after the last one they count on. When the map splits a corner into more parts
    /// than the circuit has numbers there (Imola's Tamburello: three parts, turns 2-3), the extra part keeps the
    /// number before it.
    /// Owner, 15 Oct 2026: Jack, the drawer and the guides must all say the same corner number.
    pub fn official_numbers(track: &str, variation: &str, turns: &[TrackTurn], track_length: f32) -> HashMap<i32, i32> {
        let mut result = HashMap::new();
        let anchors = Self::align_turns(track, variation, turns, track_length);
        if anchors.is_empty() {
            return result;
        }
        let mut ordered: Vec<&TrackTurn> = turns.iter().collect();
        ordered.sort_by(|a, b| a.start.partial_cmp(&b.start).unwrap_or(std::cmp::Ordering::Equal));
        let mut previous = 0;
        for i in 0..ordered.len() {
            if let Some(&official) = anchors.get(&ordered[i].number) {
                if official <= previous {
                    return HashMap::new();
                }
                previous = official;
                result.insert(ordered[i].number, official);
                continue;
            }
            // Numbered on from the turn before, as long as that leaves room for the next anchor
            let next_official =
                ordered[i + 1..].iter().find_map(|t| anchors.get(&t.number).copied()).unwrap_or(i32::MAX);
            if previous + 1 < next_official {
                previous += 1;
            }
            result.insert(ordered[i].number, previous.max(1));
        }
        result
    }

    fn translations_for(resource: &str) -> Arc<Translations> {
        static CACHE: OnceLock<Mutex<HashMap<String, Arc<Translations>>>> = OnceLock::new();
        let mut cache = CACHE.get_or_init(Default::default).lock().unwrap_or_else(|p| p.into_inner());
        if let Some(cached) = cache.get(resource) {
            return Arc::clone(cached);
        }
        let result = Arc::new(Self::read_translations(resource).unwrap_or_default());
        cache.insert(resource.to_string(), Arc::clone(&result));
        result
    }

    /// The translations of a guide's notes as they are in the file; `None` when there is no file or it does not read.
    fn read_translations(resource: &str) -> Option<Translations> {
        let text = TRANSLATIONS.iter().find(|(name, _)| *name == resource)?.1;
        let parsed: HashMap<String, HashMap<String, HashMap<String, String>>> =
            serde_json::from_str(text.trim_start_matches('\u{feff}')).ok()?;
        let mut result = Translations::new();
        for (n, fields) in parsed {
            if let Ok(number) = n.trim().parse::<i32>() {
                result.insert(number, fields);
            }
        }
        Some(result)
    }

    fn guide_for(track: &str, variation: &str) -> Option<Arc<Guide>> {
        static CACHE: OnceLock<Mutex<HashMap<&'static str, Option<Arc<Guide>>>>> = OnceLock::new();
        let resource = Self::find(track, variation)?;
        let mut cache = CACHE.get_or_init(Default::default).lock().unwrap_or_else(|p| p.into_inner());
        cache.entry(resource).or_insert_with(|| Self::load(resource).map(Arc::new)).clone()
    }

    fn load(resource: &str) -> Option<Guide> {
        let source = GUIDES.iter().find(|(name, _)| *name == resource)?.1;
        let root = Json::parse(source).ok()?;
        let mut sb = String::new();
        let line_to = |sb: &mut String, parts: &[&str]| {
            for part in parts {
                sb.push_str(part);
            }
            sb.push_str(NEW_LINE);
        };
        let track = root.str_of("track").to_string();
        line_to(&mut sb, &["TRACK GUIDE ", &track]);
        line_to(&mut sb, &[Self::OWN_WORDS]);
        let character = root.str_of("character");
        if !character.is_empty() {
            line_to(&mut sb, &[character]);
        }
        let summary = root.str_of("summary");
        if !summary.is_empty() {
            line_to(&mut sb, &["Summary: ", summary]);
        }
        // Learning and practice for Jack, pit for Carlo, overtaking for Fred and Ed
        for (field, label) in [("learning", "Learning"), ("practice", "Practice"), ("pit", "Pit"), ("overtaking", "Overtaking")] {
            let Some(value) = root.get(field) else { continue };
            let text = flatten(value);
            if !text.is_empty() {
                line_to(&mut sb, &[label, ": ", &text]);
            }
        }
        let mut corners: HashMap<i32, String> = HashMap::new();
        let mut notes: HashMap<i32, HashMap<String, String>> = HashMap::new();
        let mut shapes: Vec<Shape> = Vec::new();
        if let Some(list) = root.get("corners") {
            for c in list.items() {
                let mut line = String::new();
                let n = c.get("n");
                if let Some(n) = n {
                    line.push('T');
                    line.push_str(&n.raw_text());
                    line.push(' ');
                }
                line.push_str(c.str_of("name"));
                for (name, value) in c.members() {
                    if matches!(name.as_str(), "n" | "name" | "ts" | "source") {
                        continue;
                    }
                    let value = flatten(value);
                    if !value.is_empty() {
                        line.push_str(" | ");
                        line.push_str(name);
                        line.push_str(": ");
                        line.push_str(&value);
                    }
                }
                line_to(&mut sb, &["- ", &line]);
                if let Some(number) = n.and_then(Json::as_i32) {
                    let mut spoken = HashMap::new();
                    for key in ["brake", "apex", "exit", "mistakes"] {
                        if let Some(text) = c.get(key).map(flatten).filter(|t| !t.is_empty()) {
                            spoken.insert(key.to_string(), text);
                        }
                    }
                    corners.entry(number).or_insert_with(|| line.clone());
                    notes.entry(number).or_insert(spoken);
                    let (left, speed) = shape(&format!("{} | {}", c.str_of("kind"), c.str_of("name")));
                    shapes.push((number, left, speed));
                }
            }
        }
        let length_km = root.get("length_km").and_then(Json::as_f32).unwrap_or(0.0);
        shapes.sort_by_key(|s| s.0);
        Some(Guide { track, text: sb.trim_end().to_string(), corners, notes, shapes, length_km })
    }
}

/// A guide corner's direction and speed from "kind | name": the first left/right word, and a hairpin is a hairpin
/// ("slow hairpin"); otherwise the first speed word ("fast right tightening into a slower right" is fast).
fn shape(text: &str) -> (Option<bool>, Option<TurnKind>) {
    let text = text.to_lowercase();
    let left = direction_word().find(&text).map(|m| m.as_str() == "left");
    if text.contains("hairpin") {
        return (left, Some(TurnKind::Hairpin));
    }
    let mut speed = None;
    let mut at = usize::MAX;
    for (word, kind) in [
        ("hairpin", TurnKind::Hairpin),
        ("slow", TurnKind::Slow),
        ("medium", TurnKind::Medium),
        ("fast", TurnKind::Fast),
        ("flat", TurnKind::Fast),
        ("kink", TurnKind::Fast),
    ] {
        if let Some(i) = text.find(word) {
            if i < at {
                at = i;
                speed = Some(kind);
            }
        }
    }
    (left, speed)
}

fn field_key(field: GuideField) -> &'static str {
    match field {
        GuideField::Brake => "brake",
        GuideField::Apex => "apex",
        GuideField::Exit => "exit",
        GuideField::Mistakes => "mistakes",
    }
}

fn flatten(value: &Json) -> String {
    match value {
        Json::Array(items) => items.iter().map(flatten).filter(|s| !s.is_empty()).collect::<Vec<_>>().join("; "),
        Json::Object(members) => {
            members.iter().map(|(name, v)| format!("{name}: {}", flatten(v))).collect::<Vec<_>>().join("; ")
        }
        Json::String(s) => s.clone(),
        Json::Null => String::new(),
        Json::Bool(b) => (if *b { "True" } else { "False" }).to_string(),
        _ => value.raw_text(),
    }
}

// The guides of PitCrew.Core/Coaching/TrackGuides (the EmbeddedResource lines of PitCrew.Core.csproj), by resource name.
const GUIDES: &[(&str, &str)] = &[
    ("adelaide", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/adelaide.json")),
    ("bahrain", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/bahrain.json")),
    ("barcelona", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/barcelona.json")),
    ("bathurst", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/bathurst.json")),
    ("brands_hatch", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/brands_hatch.json")),
    ("brasilia", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/brasilia.json")),
    ("brno", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/brno.json")),
    ("cadwell", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/cadwell.json")),
    ("cota", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/cota.json")),
    ("croft", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/croft.json")),
    ("daytona", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/daytona.json")),
    ("donington", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/donington.json")),
    ("estoril", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/estoril.json")),
    ("fuji", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/fuji.json")),
    ("hockenheim", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/hockenheim.json")),
    ("hungaroring", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/hungaroring.json")),
    ("imola", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/imola.json")),
    ("indianapolis", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/indianapolis.json")),
    ("interlagos", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/interlagos.json")),
    ("knockhill", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/knockhill.json")),
    ("kyalami", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/kyalami.json")),
    ("laguna_seca", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/laguna_seca.json")),
    ("le_mans", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/le_mans.json")),
    ("long_beach", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/long_beach.json")),
    ("lusail", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/lusail.json")),
    ("misano", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/misano.json")),
    ("monaco", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/monaco.json")),
    ("montreal", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/montreal.json")),
    ("monza", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/monza.json")),
    ("mosport", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/mosport.json")),
    ("mugello", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/mugello.json")),
    ("nordschleife", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/nordschleife.json")),
    ("nurburgring_gp", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/nurburgring_gp.json")),
    ("okayama", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/okayama.json")),
    ("oulton_park", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/oulton_park.json")),
    ("paul_ricard", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/paul_ricard.json")),
    ("portimao", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/portimao.json")),
    ("red_bull_ring", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/red_bull_ring.json")),
    ("road_america", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/road_america.json")),
    ("road_atlanta", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/road_atlanta.json")),
    ("sebring", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/sebring.json")),
    ("silverstone", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/silverstone.json")),
    ("snetterton", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/snetterton.json")),
    ("sonoma", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/sonoma.json")),
    ("spa", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/spa.json")),
    ("suzuka", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/suzuka.json")),
    ("thruxton", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/thruxton.json")),
    ("valencia", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/valencia.json")),
    ("vallelunga", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/vallelunga.json")),
    ("watkins_glen", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/watkins_glen.json")),
    ("zandvoort", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/zandvoort.json")),
    ("zolder", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/zolder.json")),
];

// The corner notes in the other languages (TrackGuides/i18n), by resource name.
const TRANSLATIONS: &[(&str, &str)] = &[
    ("adelaide", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/adelaide.json")),
    ("bahrain", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/bahrain.json")),
    ("barcelona", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/barcelona.json")),
    ("bathurst", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/bathurst.json")),
    ("brands_hatch", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/brands_hatch.json")),
    ("brasilia", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/brasilia.json")),
    ("brno", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/brno.json")),
    ("cadwell", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/cadwell.json")),
    ("cota", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/cota.json")),
    ("croft", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/croft.json")),
    ("daytona", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/daytona.json")),
    ("donington", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/donington.json")),
    ("estoril", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/estoril.json")),
    ("fuji", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/fuji.json")),
    ("hockenheim", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/hockenheim.json")),
    ("hungaroring", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/hungaroring.json")),
    ("imola", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/imola.json")),
    ("indianapolis", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/indianapolis.json")),
    ("interlagos", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/interlagos.json")),
    ("knockhill", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/knockhill.json")),
    ("kyalami", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/kyalami.json")),
    ("laguna_seca", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/laguna_seca.json")),
    ("le_mans", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/le_mans.json")),
    ("long_beach", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/long_beach.json")),
    ("lusail", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/lusail.json")),
    ("misano", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/misano.json")),
    ("monaco", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/monaco.json")),
    ("montreal", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/montreal.json")),
    ("monza", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/monza.json")),
    ("mosport", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/mosport.json")),
    ("mugello", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/mugello.json")),
    ("nurburgring_gp", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/nurburgring_gp.json")),
    ("okayama", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/okayama.json")),
    ("oulton_park", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/oulton_park.json")),
    ("paul_ricard", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/paul_ricard.json")),
    ("portimao", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/portimao.json")),
    ("red_bull_ring", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/red_bull_ring.json")),
    ("road_america", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/road_america.json")),
    ("road_atlanta", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/road_atlanta.json")),
    ("sebring", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/sebring.json")),
    ("silverstone", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/silverstone.json")),
    ("snetterton", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/snetterton.json")),
    ("sonoma", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/sonoma.json")),
    ("spa", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/spa.json")),
    ("suzuka", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/suzuka.json")),
    ("thruxton", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/thruxton.json")),
    ("valencia", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/valencia.json")),
    ("vallelunga", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/vallelunga.json")),
    ("watkins_glen", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/watkins_glen.json")),
    ("zandvoort", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/zandvoort.json")),
    ("zolder", include_str!("../../../../../PitCrew.Core/Coaching/TrackGuides/i18n/zolder.json")),
];

#[cfg(test)]
mod tests {
    //! tools/guide-check, on the guides the app ships with.
    use super::*;

    const LANGUAGES: [&str; 10] = ["nl", "de", "fr", "es", "it", "pl", "ko", "ru", "pt", "ja"];

    #[test]
    fn every_embedded_guide_parses_and_is_found_by_its_names() {
        assert_eq!(GUIDES.len(), 52);
        assert_eq!(TrackGuides::resources().count(), 52);
        for (name, source) in GUIDES {
            let root = Json::parse(source).unwrap_or_else(|e| panic!("{name}: {e}"));
            assert!(INDEX.iter().any(|(resource, _)| resource == name), "{name} is not in the index");
            let spaced = name.replace('_', " ");
            let mut names = vec![spaced.clone(), root.str_of("track").to_string()];
            if let Some(games) = root.get("games") {
                for (_, list) in games.members() {
                    names.extend(list.items().iter().filter_map(Json::as_str).map(str::to_string));
                }
            }
            for track in &names {
                assert_eq!(TrackGuides::find(track, ""), Some(*name), "{name}: \"{track}\"");
            }
            let text = TrackGuides::context_for(&spaced, "").unwrap_or_else(|| panic!("{name}: no prompt text"));
            assert!(text.starts_with("TRACK GUIDE ") && text.contains(TrackGuides::OWN_WORDS), "{name}");
            assert!(!text.ends_with('\n') && text.lines().filter(|l| l.starts_with("- ")).count() >= 3, "{name}");

            // Every corner note Jack can say must exist in every app language (i18n/<guide>.json)
            for c in root.get("corners").expect("corners").items() {
                let Some(n) = c.get("n").and_then(Json::as_i32) else { continue };
                assert!(TrackGuides::corner_context_for(&spaced, "", n).is_some(), "{name} T{n}");
                for field in GuideField::ALL {
                    if !TrackGuides::has_note(&spaced, "", n, field) {
                        continue;
                    }
                    assert!(!TrackGuides::note(&spaced, "", n, field, "en").unwrap().is_empty());
                    if *name == "nordschleife" {
                        continue; // no translations of it yet
                    }
                    for lang in LANGUAGES {
                        assert!(TrackGuides::note(&spaced, "", n, field, lang).is_some(), "{name}: T{n} {field:?} has no {lang} text");
                    }
                }
            }
        }
    }

    #[test]
    fn every_embedded_translation_file_parses_and_belongs_to_a_guide() {
        assert_eq!(TRANSLATIONS.len(), 51);
        for (name, _) in TRANSLATIONS {
            assert!(GUIDES.iter().any(|(guide, _)| guide == name), "{name}");
            let read = TrackGuides::read_translations(name).unwrap_or_else(|| panic!("{name} does not read"));
            assert!(!read.is_empty(), "{name}");
        }
        assert!(TrackGuides::read_translations("nordschleife").is_none());
        assert_eq!(TrackGuides::note("Nordschleife", "", 1, GuideField::Brake, "xx"), None);
    }

    #[test]
    fn tracks_without_a_guide_do_not_pick_one_up_through_a_short_key() {
        for track in ["Goiania", "Dakota", "Tsukuba", "Jerez", "Kansas", "Ibarra"] {
            assert_eq!(TrackGuides::find(track, ""), None, "{track}");
        }
        assert_eq!(TrackGuides::find("Interlagos Kart", ""), Some("interlagos"));
        assert_eq!(TrackGuides::find("ab", ""), None);
        assert_eq!(TrackGuides::find("", ""), None);
        // The more specific guide first, and the layout counts with the name
        assert_eq!(TrackGuides::find("Nurburgring_2020", "Nordschleife_2025_24hr"), Some("nordschleife"));
        assert_eq!(TrackGuides::find("Nurburgring_2025", "Nurb_GP_2025"), Some("nurburgring_gp"));
        assert_eq!(TrackGuides::find("Nürburgring", ""), Some("nurburgring_gp"));
        assert_eq!(TrackGuides::find("Autódromo José Carlos Pace", ""), Some("interlagos"));
        assert_eq!(TrackGuides::find("Kansai", "GP"), Some("suzuka"));
        assert_eq!(TrackGuides::context_for("Tsukuba", ""), None);
        assert_eq!(TrackGuides::corner_context_for("Spa", "", 999), None);
        assert!(!TrackGuides::has_note("Tsukuba", "", 1, GuideField::Brake));
    }

    #[test]
    fn a_guide_reads_as_text_in_the_order_of_its_file() {
        let text = TrackGuides::context_for("Zolder", "").unwrap();
        let lines: Vec<&str> = text.lines().collect();
        assert_eq!(lines[0], "TRACK GUIDE Circuit Zolder");
        assert_eq!(lines[1], TrackGuides::OWN_WORDS);
        assert!(lines[2].starts_with("Dynamic chicanes and a balance of fast and slow sections;"));
        assert!(lines[3].starts_with("Summary: Cut the kerbs as far as your car allows"));
        assert_eq!(lines[4], "Learning: Go round trying to cut every corner as much as possible to find what you can get away with.");
        assert_eq!(
            lines[5],
            "- T1 Earste Links (Turn 1) | kind: right | gear: 3 | brake: stay right, brake just before passing under the overhead banner | apex: turn in reasonably early, over the striped apex kerb (a little extra inside kerb if the setup allows) | exit: power just after the apex, all the exit kerb"
        );
        assert_eq!(lines.len(), 12);
        assert_eq!(text.contains("\r\n"), cfg!(windows));
        let corner = TrackGuides::corner_context_for("zolder", "", 9).unwrap();
        assert!(corner.starts_with("TRACK GUIDE Circuit Zolder, corner T9 Hairpin (Sterrewachtbocht) | kind: hairpin | brake: stay left"));
        assert!(corner.ends_with(&format!("\n{}", TrackGuides::OWN_WORDS)));
        assert_eq!(
            TrackGuides::note("Zolder", "", 9, GuideField::Brake, "en").as_deref(),
            Some("stay left, just before the 100 m board")
        );
        assert_eq!(TrackGuides::note("Zolder", "", 9, GuideField::Brake, ""), TrackGuides::note("Zolder", "", 9, GuideField::Brake, "en"));
        assert!(TrackGuides::note("Zolder", "", 9, GuideField::Brake, "nl").is_some_and(|nl| !nl.contains("stay left")));
        assert_eq!(TrackGuides::note("Zolder", "", 9, GuideField::Mistakes, "en"), None);
        assert_eq!(TrackGuides::note("Zolder", "", 9, GuideField::Brake, "xx"), None);
        assert_eq!(TrackGuides::note("Zolder", "", 3, GuideField::Brake, "en"), None);
    }

    #[test]
    fn a_guide_corners_shape_comes_from_its_kind_and_name() {
        assert_eq!(shape("slow hairpin | Spitzkehre"), (None, Some(TurnKind::Hairpin)));
        assert_eq!(shape("Fast right tightening into a slower right | Pouhon"), (Some(false), Some(TurnKind::Fast)));
        assert_eq!(shape("left-right chicane | First chicane"), (Some(true), None));
        assert_eq!(shape("medium left | Flat Out Corner"), (Some(true), Some(TurnKind::Medium)));
        assert_eq!(shape("flat kink | Kemmel"), (None, Some(TurnKind::Fast)));
        assert_eq!(shape("leftover | Rightly"), (None, None));
    }

    /// The map numbers its own turns; AlignTurns must find the guide's corner for them. Maps as the app built them
    /// from real AMS2 drives (direction, kind, chicane part), checked by hand against the circuits.
    fn aligned(track: &str, dirs: &str, kinds: &str, parts: &str) -> (Vec<TrackTurn>, String) {
        let turns: Vec<TrackTurn> = dirs
            .chars()
            .zip(kinds.chars())
            .zip(parts.chars())
            .enumerate()
            .map(|(i, ((d, k), p))| TrackTurn {
                number: i as i32 + 1,
                start: i as f32 * 100.0,
                left: d == 'L',
                kind: match k {
                    'H' => TurnKind::Hairpin,
                    'S' => TurnKind::Slow,
                    'F' => TurnKind::Fast,
                    _ => TurnKind::Medium,
                },
                group_part: p.to_digit(10).unwrap() as i32,
                ..Default::default()
            })
            .collect();
        let mut got: Vec<(i32, i32)> = TrackGuides::align_turns(track, "", &turns, 0.0).into_iter().collect();
        got.sort();
        let text = got.iter().map(|(k, v)| format!("{k}={v}")).collect::<Vec<_>>().join(" ");
        (turns, text)
    }

    #[test]
    fn the_maps_turns_find_the_guides_corners() {
        let (kansai, text) = aligned("Kansai", "RLRLRLRRRLRLLRLR", "MFMMMMFMFHMSFSSM", "0123120012000123");
        assert_eq!(text, "1=1 2=3 6=7 7=8 8=9 10=11 12=13 13=15 14=16");
        assert_eq!(aligned("Imola", "LRLLRLLRLRLL", "MMMMMSMSMSSS", "123120012120").1, "1=2 4=4 6=7 7=9 8=11 10=14 12=17");
        assert_eq!(aligned("Monza", "RLRLRRRLRLR", "SSFSSMMMMFM", "12012001230").1, "1=1 3=3 4=4 6=6 7=7 8=8 11=11");

        // The circuit's own numbers: the paired turns take the guide's, the ones between count on
        let official = TrackGuides::official_numbers("Kansai", "", &kansai, 0.0);
        let number = |turn: i32| official.get(&turn).copied();
        assert_eq!(official.len(), kansai.len());
        assert_eq!((number(1), number(2), number(6), number(12), number(14)), (Some(1), Some(3), Some(7), Some(13), Some(16)));
        assert_eq!((number(3), number(4), number(5)), (Some(4), Some(5), Some(6)), "between the S-curves' 3 and Dunlop's 7");
        assert_eq!(number(9), Some(10), "the bridge kink between Degner 2's 9 and the hairpin's 11");
        assert_eq!((number(15), number(16)), (Some(17), Some(18)), "after the last one they count on");

        // On a map of the track the turns hear the same numbers
        let mut map = crate::coaching::TrackCornerMap { track_length: 5807.0, turns: kansai, ..Default::default() };
        assert_eq!(map.apply_official_numbers("Kansai", ""), 16);
        assert_eq!((map.turns[11].official, map.turns[11].label()), (Some(13), 13));
        // Another layout under the same name, or a track without a guide: none, and what was there is cleared
        map.track_length = 2200.0;
        assert_eq!(map.apply_official_numbers("Kansai", ""), 0);
        assert!(map.turns.iter().all(|t| t.official.is_none() && t.label() == t.number));
        assert!(TrackGuides::align_turns("Tsukuba", "", &map.turns, 0.0).is_empty());
        assert!(TrackGuides::align_turns("Kansai", "", &[], 0.0).is_empty());
    }
}
