//! Where the tests find the data of the C# app (read straight from its place in the repository), and the replay of
//! the golden file the real C# wrote (`testdata/PhrasesGoldenGenerator.cs`).

use super::carlo_phrases::CarloPhrases;
use super::coach_advice_builder;
use super::coach_trigger_groups;
use super::corner_coach_phrases::{capitalize_sentences, CornerCoachPhrases};
use super::corner_coach_voice::CornerCoachVoice;
use super::dotnet::{self, FmtArg, NEW_LINE};
use super::json::Json;
use super::knowledge_base::KnowledgeBase;
use super::l::L;
use super::localization_service::{test_guard, LocalizationService};
use super::response_manager::{CoachResponseMeta, CoachTextRow, PackEntry, ResponseManager};
use super::speech_text;
use pitcrew_core::championship::DotNetRandom;
use pitcrew_core::coaching::talk_back::{self, TalkPhrase, TalkValue};
use pitcrew_core::coaching::{
    CoachArg, CoachMessage, CoachPhrase, GuideField, GuideNote, TrackCornerMap, TrackTurn, TurnKind, TurnRef, WheelRef,
};
use pitcrew_core::setup::{Adjust, Axle, CheckArea, SetupChange, SetupCheck, SetupParam, Symptom};
use pitcrew_core::strategy::{CompoundKind, EngineerMessage, EngineerPhrase, EngineerValue, StopWork, TrafficRef};
use std::path::{Path, PathBuf};
use std::sync::Arc;

fn services_dir() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("..").join("..").join("..").join("PitCrew.Services")
}

pub(crate) fn strings_dir() -> PathBuf {
    services_dir().join("Localization").join("Strings")
}

pub(crate) fn responses_file() -> PathBuf {
    services_dir().join("Resources").join("coaching_responses.json")
}

pub(crate) fn knowledge_dir() -> PathBuf {
    services_dir().join("Resources").join("knowledge")
}

#[test]
fn the_data_of_the_app_is_where_the_tests_look() {
    assert!(strings_dir().join("en.json").is_file());
    assert!(responses_file().is_file());
    assert!(knowledge_dir().join("jack_knowledge.json").is_file());
}

// ---- the golden file ----

fn unescape(field: &str) -> String {
    let mut out = String::with_capacity(field.len());
    let mut chars = field.chars();
    while let Some(c) = chars.next() {
        if c != '\\' {
            out.push(c);
            continue;
        }
        match chars.next() {
            Some('t') => out.push('\t'),
            Some('r') => out.push('\r'),
            Some('n') => out.push('\n'),
            Some(other) => out.push(other),
            None => {}
        }
    }
    out
}

/// FNV-1a over the UTF-8 bytes, as the generator's `Hash`.
fn hash(text: &str) -> String {
    let mut h: u32 = 2_166_136_261;
    for b in text.bytes() {
        h ^= u32::from(b);
        h = h.wrapping_mul(16_777_619);
    }
    format!("{h:08x}")
}

/// A text with line ends as the C# wrote them on Windows (`Environment.NewLine`).
fn windows_lines(text: String) -> String {
    if NEW_LINE == "\r\n" {
        text
    } else {
        text.replace('\n', "\r\n")
    }
}

fn float(text: &str) -> f32 {
    text.parse().unwrap_or_else(|_| panic!("not a float: {text:?}"))
}

fn int(text: &str) -> i32 {
    text.parse().unwrap_or_else(|_| panic!("not a whole number: {text:?}"))
}

fn index(text: &str) -> usize {
    text.parse().unwrap_or_else(|_| panic!("not an index: {text:?}"))
}

fn joined(list: Option<Vec<String>>) -> String {
    list.map_or_else(|| "<null>".to_owned(), |l| l.join("|"))
}

fn compound(name: &str) -> CompoundKind {
    match name {
        "Soft" => CompoundKind::Soft,
        "Medium" => CompoundKind::Medium,
        "Hard" => CompoundKind::Hard,
        "Inter" => CompoundKind::Inter,
        "Wet" => CompoundKind::Wet,
        _ => CompoundKind::Unknown,
    }
}

fn parse_map(spec: &str) -> TrackCornerMap {
    let (length, turns) = spec.split_once('@').unwrap();
    let mut map = TrackCornerMap { track_length: float(length), ..TrackCornerMap::default() };
    for turn in turns.split('/') {
        let f: Vec<&str> = turn.split(';').collect();
        let flags = f[5].as_bytes();
        map.turns.push(TrackTurn {
            number: int(f[0]),
            official: (f[1] != "-").then(|| int(f[1])),
            left: f[2] == "L",
            angle_deg: float(f[3]),
            kind: match f[4] {
                "Hairpin" => TurnKind::Hairpin,
                "Slow" => TurnKind::Slow,
                "Medium" => TurnKind::Medium,
                _ => TurnKind::Fast,
            },
            braked: flags[0] == b'1',
            lifted: flags[1] == b'1',
            linked: flags[2] == b'1',
            name: (f[6] != "-").then(|| f[6].to_owned()),
            group_part: int(f[7]),
            group_size: int(f[8]),
            start: float(f[9]),
            end: float(f[10]),
            ..TrackTurn::default()
        });
    }
    map
}

fn parse_change(spec: &str) -> SetupChange {
    let f: Vec<&str> = spec.split(';').collect();
    SetupChange {
        param: SetupParam::parse(f[0], false).unwrap(),
        axle: Axle::parse(f[1], false).unwrap(),
        direction: Adjust::parse(f[2], false).unwrap(),
        why: Symptom::parse(f[3], false).unwrap(),
        evidence: float(f[4]),
        severity: int(f[5]),
        current: (f[6] != "-").then(|| f[6].to_owned()),
        verified: false,
        spots: if f[7].is_empty() { Vec::new() } else { f[7].split(',').map(float).collect() },
    }
}

fn place(d: f32) -> Option<String> {
    if d < 0.0 {
        None
    } else if d % 1000.0 < 500.0 {
        Some(format!("Turn {}", (d / 1000.0) as i32 + 1))
    } else {
        Some(String::new())
    }
}

fn fmt_arg(token: &str) -> FmtArg {
    let (kind, value) = token.split_at(2);
    match kind {
        "s:" => FmtArg::from(value),
        "i:" => FmtArg::from(int(value)),
        "f:" => FmtArg::from(float(value)),
        "d:" => FmtArg::from(value.parse::<f64>().unwrap()),
        _ => FmtArg::Null,
    }
}

fn prefix(key: &str) -> &str {
    key.split_once('.').map_or(key, |(p, _)| p)
}

/// A value token: its kind (the first character) and the rest.
fn token(token: &str) -> (char, &str) {
    let mut chars = token.chars();
    let kind = chars.next().unwrap_or_else(|| panic!("an empty value"));
    (kind, chars.as_str())
}

/// The triggers the response manager's script works on.
struct ApiNames {
    a: String,
    b: String,
    spot: String,
    jack0: String,
    fred: Vec<String>,
    generated: i64,
}

struct Replay {
    map: Arc<TrackCornerMap>,
    changes: Vec<SetupChange>,
    responses: Arc<ResponseManager>,
    jack: CornerCoachPhrases,
    carlo: CarloPhrases,
    kb: KnowledgeBase,
    lang: String,
    en_keys: Vec<String>,
    last_text: String,
    api: Option<ApiNames>,
}

impl Replay {
    fn new() -> Self {
        let responses = Arc::new(ResponseManager::new(DotNetRandom::new(1)));
        let en = Json::parse(&std::fs::read_to_string(strings_dir().join("en.json")).unwrap()).unwrap();
        let mut en_keys: Vec<String> = en.properties().iter().map(|(k, _)| k.clone()).collect();
        en_keys.sort();
        let mut kb = KnowledgeBase::new();
        kb.initialize(Path::new("no-such-folder"));
        kb.set_built_in_dir(&knowledge_dir());
        Self {
            map: Arc::new(TrackCornerMap::default()),
            changes: Vec::new(),
            jack: CornerCoachPhrases::new(Arc::clone(&responses)),
            carlo: CarloPhrases::new(Arc::clone(&responses)),
            responses,
            kb,
            lang: "en".to_owned(),
            en_keys,
            last_text: String::new(),
            api: None,
        }
    }

    fn jack_arg(&self, text: &str) -> CoachArg {
        let (kind, rest) = token(text);
        match kind {
            'T' => CoachArg::Turn(TurnRef::new(&self.map.turns[index(rest)], &self.map)),
            't' => CoachArg::Turn(TurnRef::short(&self.map.turns[index(rest)], &self.map)),
            'm' => CoachArg::Meters(float(rest)),
            'p' => CoachArg::Percent(float(rest)),
            'k' => CoachArg::Kph(float(rest)),
            's' => CoachArg::Seconds(float(rest)),
            'g' => CoachArg::GearNo(int(rest)),
            'l' => CoachArg::LapTimeValue(float(rest)),
            'x' => CoachArg::Times(int(rest)),
            'n' => {
                let f: Vec<&str> = rest.split('|').collect();
                CoachArg::GuideNote(GuideNote {
                    track: f[0].to_owned(),
                    variation: f[1].to_owned(),
                    corner: int(f[2]),
                    field: match f[3] {
                        "Brake" => GuideField::Brake,
                        "Apex" => GuideField::Apex,
                        "Exit" => GuideField::Exit,
                        _ => GuideField::Mistakes,
                    },
                })
            }
            '=' => CoachArg::Text(rest.to_owned()),
            'f' => CoachArg::from(float(rest)),
            'i' => CoachArg::from(int(rest)),
            'w' => WheelRef::new(int(rest)).into(),
            _ => panic!("unknown value {text:?}"),
        }
    }

    fn engineer_arg(&self, text: &str) -> EngineerValue {
        let (kind, rest) = token(text);
        match kind {
            'L' => EngineerValue::Litres(float(rest)),
            'P' => EngineerValue::LitresPerLap(float(rest)),
            'N' => EngineerValue::LapNumber(int(rest)),
            'C' => EngineerValue::LapCount(float(rest)),
            'W' => {
                let f: Vec<&str> = rest.split('/').collect();
                EngineerValue::StopWork(StopWork::new(float(f[0]), f[1] == "1", compound(f[2]), float(f[3])))
            }
            'Y' => EngineerValue::TyreSet(compound(rest)),
            'D' => EngineerValue::DriverName(rest.to_owned()),
            'M' => EngineerValue::Minutes(float(rest)),
            'c' => EngineerValue::ChangeCount(int(rest)),
            'o' => EngineerValue::StopCount(int(rest)),
            'r' => EngineerValue::RacePosition(int(rest)),
            'X' => EngineerValue::ChangeRef(self.changes[index(rest)].clone()),
            'S' => EngineerValue::SymptomRef(self.changes[index(rest)].clone()),
            'F' => {
                let f: Vec<&str> = rest.split('/').collect();
                EngineerValue::Traffic(TrafficRef {
                    slower: int(f[0]),
                    slower_class: f[1].to_owned(),
                    rival: (f[2] != "-").then(|| f[2].to_owned()),
                })
            }
            'p' => EngineerValue::Percent(float(rest)),
            'i' => EngineerValue::Int(int(rest)),
            _ => panic!("unknown value {text:?}"),
        }
    }

    fn talk_arg(&self, text: &str) -> TalkValue {
        let (kind, rest) = token(text);
        match kind {
            'L' => TalkValue::Litres(float(rest)),
            'C' => TalkValue::LapCount(float(rest)),
            'N' => TalkValue::LapNumber(int(rest)),
            'M' => TalkValue::Minutes(float(rest)),
            'D' => TalkValue::DriverName(rest.to_owned()),
            'r' => TalkValue::RacePosition(int(rest)),
            'o' => TalkValue::StopCount(int(rest)),
            'W' => {
                let f: Vec<&str> = rest.split('/').collect();
                TalkValue::StopWork(talk_back::StopWork {
                    fuel: float(f[0]),
                    tyres: f[1] == "1",
                    compound: compound(f[2]),
                    litres_per_lap: float(f[3]),
                })
            }
            'X' => TalkValue::Change(self.changes[index(rest)].clone()),
            'p' => TalkValue::Percent(float(rest)),
            's' => TalkValue::Seconds(float(rest)),
            'l' => TalkValue::LapTimeValue(float(rest)),
            'i' => TalkValue::Int(int(rest)),
            'f' => TalkValue::Float(float(rest)),
            '=' => TalkValue::Text(rest.to_owned()),
            _ => panic!("unknown value {text:?}"),
        }
    }

    /// The phrases of a message line: "key value value | key | key value".
    fn phrases(fields: &[String]) -> Vec<(&str, &[String])> {
        fields.split(|f| f == "|").map(|group| (group[0].as_str(), &group[1..])).collect()
    }

    fn meta(m: &CoachResponseMeta) -> String {
        format!(
            "{}/{}/{}/{}/{}/{}",
            m.variant_index,
            u8::from(m.is_static),
            u8::from(m.has_audio),
            m.audio_filename.as_deref().unwrap_or("-"),
            m.language,
            hash(&m.text)
        )
    }

    fn last(&self) -> String {
        let r = &self.responses;
        format!(
            "{}/{}/{}/{}/{}/{}/{}",
            r.last_chosen_variant_index(),
            u8::from(r.last_chosen_is_static()),
            u8::from(r.last_chosen_has_audio()),
            r.last_chosen_coach(),
            r.last_chosen_trigger(),
            r.last_chosen_language(),
            hash(&r.last_chosen_text())
        )
    }

    fn translated(&self, coach: &str, lang: &str) -> String {
        let all = self.responses.get_translated_responses_for_coach(coach, lang);
        let text: String = all.iter().map(|(k, v)| format!("{k}\u{1f}{}\n", v.join("\u{1f}"))).collect();
        format!("{}|{}", all.len(), hash(&text))
    }

    /// A step of the script on the response manager's layers: the user's lines, the server's, the pack's audio.
    fn api(&mut self, step: &str) -> String {
        let r = Arc::clone(&self.responses);
        if self.api.is_none() {
            let carlo = r.get_trigger_types("Carlo");
            self.api = Some(ApiNames {
                a: carlo[0].clone(),
                b: carlo[1].clone(),
                spot: carlo.iter().find(|k| k.starts_with("spot_")).unwrap().clone(),
                jack0: r.get_trigger_types("Jack")[0].clone(),
                fred: r.get_trigger_types("Fred"),
                generated: r.built_in_generated().unwrap(),
            });
        }
        let names = self.api.as_ref().unwrap();
        let (a, b, spot, jack0, fred, generated) =
            (names.a.as_str(), names.b.as_str(), names.spot.as_str(), names.jack0.as_str(), &names.fred, names.generated);
        let all = |coach: &str, trigger: &str| r.get_all_responses(coach, trigger).join("|");
        let own = |texts: &[(&str, &[&str])]| -> Vec<(String, Vec<String>)> {
            texts.iter().map(|(t, l)| ((*t).to_owned(), l.iter().map(|s| (*s).to_owned()).collect())).collect()
        };
        let coaches = ["Jack", "Carlo", "Fred"];
        if let Some(coach) = step.strip_prefix("triggers ") {
            let triggers = r.get_trigger_types(coach);
            return format!("{}|{}", triggers.len(), hash(&triggers.join("\n")));
        }
        match step {
            "names" => r.get_coach_names().join(","),
            "generated" => generated.to_string(),
            "has" => ["en", "nl", "es-ar", "xx", "xx-yy", "ja", "-nl"]
                .iter()
                .map(|l| if r.has_translations_for_language(l) { "1" } else { "0" })
                .collect(),
            "notes" => {
                let mut text = String::new();
                for c in coaches {
                    for t in r.get_trigger_types(c) {
                        text.push_str(&format!("{c}:{t}={}\n", r.note(c, &t)));
                    }
                }
                hash(&text)
            }
            "allowed" => {
                let mut text = String::new();
                for c in coaches {
                    for t in r.get_trigger_types(c) {
                        let allowed: Vec<String> = r.allowed_placeholders(c, &t).iter().map(i32::to_string).collect();
                        text.push_str(&format!("{c}:{t}={}\n", allowed.join(",")));
                    }
                }
                hash(&text)
            }
            "placeholders" => ResponseManager::placeholders("{0} and {1:F1} {{2}} {10} {x} {3,5} {4:} {05}")
                .iter()
                .map(i32::to_string)
                .collect::<Vec<_>>()
                .join(","),
            "coach" => ["Max", "Ed", "Jack", "x"].iter().map(|c| ResponseManager::current_coach(c)).collect(),
            "spotter" => ["spot_x", "aw_flag_yellow", "aw_fcy_start", "fuel_low", "aw_off", spot]
                .iter()
                .map(|t| if ResponseManager::spotter_line(t) { "1" } else { "0" })
                .collect(),
            "u1" => r
                .set_user_texts(
                    "Carlo",
                    "en",
                    &own(&[
                        (a, &["  My own line.  ", ""]),
                        (b, &["Bad {7} line"]),
                        ("no_such_trigger", &["x {0}"]),
                        ("brace", &["x {"]),
                    ]),
                )
                .join("|"),
            "u2" => format!(
                "{}~{}~{}~{}",
                all("Carlo", a),
                joined(r.user_texts("en", "Carlo", a)),
                joined(r.user_texts("en", "Carlo", b)),
                joined(r.user_texts("en", "Carlo", "no_such_trigger"))
            ),
            "u3" => format!(
                "{}~{}~{}",
                hash(&joined(r.default_texts("en", "Carlo", a))),
                hash(&joined(r.default_texts("es-ar", "Carlo", a))),
                joined(r.default_texts("xx", "Carlo", a))
            ),
            "u4" => {
                let refused = r.set_user_texts("Max", "en", &own(&[(spot, &["Car left, mine."])])).join("|");
                format!("{refused}~{}~{}~{}", all("Carlo", spot), all("Jack", spot), all("Max", spot))
            }
            "u5" => {
                let refused = r.set_user_texts("Max", "en", &own(&[(jack0, &["Second."])])).join("|");
                format!("{refused}~{}~{}", joined(r.user_texts("en", "Jack", spot)), joined(r.user_texts("en", "Jack", jack0)))
            }
            "u6" => {
                let refused = r.set_user_texts("Jack", "en", &[]).join("|");
                format!("{refused}~{}", joined(r.user_texts("en", "Jack", spot)))
            }
            "u7" => {
                let meta = Self::meta(&r.get_random_response_with_meta("Carlo", a));
                format!("{meta}~{}", self.last())
            }
            "r1" => {
                r.set_language("es-AR");
                let meta = Self::meta(&r.get_random_response_with_meta("Carlo", b));
                format!("{}~{meta}~{}~{}", r.current_language(), self.last(), hash(&all("Carlo", b)))
            }
            "r2" => {
                r.set_language("xx");
                let meta = Self::meta(&r.get_random_response_with_meta("Carlo", b));
                format!("{}~{meta}~{}", r.current_language(), hash(&all("Carlo", b)))
            }
            "r3" => {
                r.set_language("  ");
                r.current_language()
            }
            "s1" => {
                let row = |coach: &str, trigger: &str, index: i32, text: &str, updated_unix: i64| CoachTextRow {
                    coach: coach.to_owned(),
                    trigger: trigger.to_owned(),
                    index,
                    text: text.to_owned(),
                    updated_unix,
                };
                let rows = [
                    row("Carlo", a, 1, "Tweede", generated + 10),
                    row("Carlo", a, 0, "Eerste", generated - 10),
                    row("Carlo", b, 0, "Oud", generated - 5),
                    row("Max", spot, 0, "Auto links", generated + 1),
                    row("Ed", &fred[0], 0, "  ", generated + 1),
                    row("Fred", &fred[1], 0, "Te veel {9}", generated + 1),
                    row("Ed", &fred[2], 0, "Van Ed", generated + 1),
                    row("Carlo", b, 1, "Net niet", generated),
                ];
                r.apply_server_updates("nl", &rows).to_string()
            }
            "s2" => {
                r.set_language("nl");
                format!(
                    "{}~{}~{}~{}~{}",
                    all("Carlo", a),
                    all("Carlo", spot),
                    all("Fred", &fred[2]),
                    joined(r.default_texts("nl", "Carlo", a)),
                    hash(&all("Carlo", b))
                )
            }
            "s3" => self.translated("Carlo", "nl"),
            "s4" => format!("{}~{}", r.apply_server_updates("nl", &[]), hash(&all("Carlo", a))),
            "p1" => {
                let nl = r.get_all_responses("Carlo", b);
                let entries: Vec<PackEntry> = nl
                    .iter()
                    .enumerate()
                    .map(|(i, text)| PackEntry {
                        coach: "Carlo".to_owned(),
                        trigger_type: b.to_owned(),
                        variant_index: i as i32,
                        text: if i % 2 == 0 { text.clone() } else { format!("{text} (old)") },
                        is_static: true,
                        has_audio: i != 2,
                        audio_filename: (i != 0).then(|| format!("Carlo_{b}_{i}.wav")),
                    })
                    .collect();
                r.load_translations("nl", &entries);
                let mut metas: Vec<String> = Vec::new();
                for _ in 0..8 {
                    metas.push(Self::meta(&r.get_random_response_with_meta("Carlo", b)));
                }
                format!("{}~{}", metas.join("~"), self.last())
            }
            "p2" => {
                r.forget_last_choice();
                self.last()
            }
            "p3" => {
                r.load_translations("nl", &[]);
                Self::meta(&r.get_random_response_with_meta("Carlo", b))
            }
            "c1" => {
                r.clear_user_texts();
                r.set_language("en");
                let first = hash(&all("Carlo", a));
                let meta = Self::meta(&r.get_random_response_with_meta("Carlo", "nope"));
                let last = self.last();
                format!(
                    "{first}~{meta}~{last}~{}~{}",
                    r.get_random_response("Nobody", "x"),
                    dotnet::utf16_len(&r.get_random_response_or_english("Max", jack0))
                )
            }
            _ => panic!("unknown step {step:?}"),
        }
    }

    /// What the Rust port answers to a command of the golden file.
    fn run(&mut self, command: &str, f: &[String]) -> String {
        match command {
            "MAP" => {
                self.map = Arc::new(parse_map(&f[0]));
                self.map.turns.len().to_string()
            }
            "CHG" => {
                self.changes.push(parse_change(&f[0]));
                (self.changes.len() - 1).to_string()
            }
            "KBLOAD" => self.kb.load_all().to_string(),
            "RM" => {
                let seed = int(&f[0]);
                self.responses = Arc::new(ResponseManager::from_file(&responses_file(), DotNetRandom::new(seed)));
                self.jack = CornerCoachPhrases::new(Arc::clone(&self.responses));
                self.carlo = CarloPhrases::new(Arc::clone(&self.responses));
                self.carlo.place_name = Some(Box::new(place));
                self.api = None;
                self.responses.total_responses().to_string()
            }
            "LANG" => {
                LocalizationService::set_app_language(&f[0]);
                self.responses.set_language(&f[0]);
                self.lang = f[0].clone();
                format!("{}|{}", L::lang(), self.responses.current_language())
            }
            "L" => L::get(&f[0]),
            "LH" => {
                let keys: Vec<&String> = self.en_keys.iter().filter(|k| prefix(k) == f[0]).collect();
                let text: String = keys.iter().map(|k| format!("{k}={}\n", L::get(k))).collect();
                format!("{}|{}", keys.len(), hash(&text))
            }
            "LA" => L::get_args(&f[0], &f[1..].iter().map(|a| fmt_arg(a)).collect::<Vec<_>>()),
            "NUM" => {
                let culture = L::culture();
                let said = match f[0].as_str() {
                    "f" => dotnet::f32_to_string(float(&f[1]), &f[2], culture),
                    "d" => dotnet::f64_to_string(f[1].parse().unwrap(), &f[2], culture),
                    _ => dotnet::int_to_string(f[1].parse().unwrap(), &f[2], culture),
                };
                said.unwrap_or_else(|_| "!ERR".to_owned())
            }
            "FMT" => {
                let args: Vec<FmtArg> = f[1..].iter().map(|a| fmt_arg(a)).collect();
                dotnet::format(L::culture(), &f[0], &args).unwrap_or_else(|_| "!ERR".to_owned())
            }
            "CNT" => L::count(&f[0], f[1].parse().unwrap(), &[f[2].as_str().into(), "GT4".into()]),
            "NK" => L::number_key(int(&f[0]), (f[1] != "-").then_some(f[1].as_str())),
            "AG" => L::agree(&f[0]),
            "V" => CornerCoachPhrases::value(&self.jack_arg(&f[0])),
            "CV" => self.carlo.value(&self.engineer_arg(&f[0])),
            "KV" => self.carlo.talk_value(&self.talk_arg(&f[0])),
            "W" => CarloPhrases::words(int(&f[0]), None),
            "TS" => {
                let turn = &self.map.turns[index(&f[0])];
                format!("{}|{}", CornerCoachPhrases::short_name(turn), CornerCoachPhrases::describe(turn, &self.map))
            }
            "GW" => CornerCoachPhrases::gear_word(int(&f[0])),
            "ALL" => self.translated(&f[0], &self.lang),
            "P" => {
                let mut picks: Vec<String> = Vec::new();
                for _ in 0..int(&f[2]) {
                    self.responses.get_random_response(&f[0], &f[1]);
                    picks.push(self.responses.last_chosen_variant_index().to_string());
                }
                picks.join(",")
            }
            "J" => {
                let args = f[1..].iter().map(|t| self.jack_arg(t)).collect();
                self.last_text = self.jack.format(&CoachPhrase::new(f[0].as_str(), args));
                self.last_text.clone()
            }
            "C" => {
                let args = f[1..].iter().map(|t| self.engineer_arg(t)).collect();
                self.last_text = self.carlo.format(&EngineerPhrase { key: f[0].clone(), args });
                self.last_text.clone()
            }
            "K" => {
                let args = f[1..].iter().map(|t| self.talk_arg(t)).collect();
                self.last_text = self.carlo.talk_format(&TalkPhrase { key: f[0].clone(), args });
                self.last_text.clone()
            }
            "F" => {
                self.last_text = self.responses.get_random_response(&f[0], &f[1]);
                format!("{}|{}", self.responses.last_chosen_variant_index(), hash(&self.last_text))
            }
            "SH" => hash(&format!(
                "{}\n{}",
                speech_text::for_speech(&self.last_text, &self.lang),
                speech_text::for_supertonic(&self.last_text, &self.lang)
            )),
            "CD" => self.carlo.describe(&self.changes[index(&f[0])]),
            "CR" => self.carlo.reason(&self.changes[index(&f[0])]),
            "CK" => {
                let c: Vec<&str> = f[0].split(';').collect();
                let area = CheckArea::parse(c[0], false).unwrap();
                self.carlo.check_text(&SetupCheck::new(area, float(c[1]), float(c[2]), float(c[3])))
            }
            "JM" | "MUTE" => {
                let mut message = CoachMessage::with(1, "x");
                for (key, tokens) in Self::phrases(f) {
                    message.push(key, tokens.iter().map(|t| self.jack_arg(t)).collect());
                }
                if command == "JM" {
                    self.jack.text(&message)
                } else {
                    CornerCoachVoice::mute_key(&message)
                }
            }
            "CM" => {
                let mut message = EngineerMessage::new(1, "x", 30.0);
                for (key, tokens) in Self::phrases(f) {
                    message.push(key, tokens.iter().map(|t| self.engineer_arg(t)).collect());
                }
                self.carlo.text(&message)
            }
            "SP" => speech_text::for_speech(&f[0], &self.lang),
            "ST" => speech_text::for_supertonic(&f[0], &self.lang),
            "ADV" => {
                let doc = Json::parse(&f[1]).unwrap();
                windows_lines(if f[0] == "jack" { coach_advice_builder::jack(&doc) } else { coach_advice_builder::carlo(&doc) })
            }
            "KBN" => self.kb.get_topic_names(&f[0]).join(","),
            "KB" => self.kb.get_topic_context(&f[0], &f[1]).map_or_else(|| "<null>".to_owned(), windows_lines),
            "KBM" => hash(&windows_lines(self.kb.get_multi_topic_context(&f[0], f[1].split(',')))),
            "KBT" => format!("{}{}", u8::from(self.kb.has_topic(&f[0], &f[1])), u8::from(self.kb.get_personality(&f[0]).is_some())),
            "CAP" => capitalize_sentences(&f[0]),
            "GO" => coach_trigger_groups::order(&f[0]).join(","),
            "GA" => coach_trigger_groups::all_keys().join(","),
            "G" => coach_trigger_groups::of(&f[0], &f[1]).to_owned(),
            "API" => self.api(&f[0]),
            _ => panic!("unknown command {command:?}"),
        }
    }
}

/// Every line of `testdata/phrases_golden.txt` (written by the real C#, see `testdata/PhrasesGoldenGenerator.cs`) is
/// a command and what the C# answered: the Rust port gets the same commands in the same order.
#[test]
fn the_golden_file_of_the_csharp_is_replayed() {
    let _guard = test_guard();
    let golden = include_str!("testdata/phrases_golden.txt");
    let mut replay = Replay::new();
    let mut wrong: Vec<String> = Vec::new();
    let mut kinds: Vec<(String, usize)> = Vec::new();
    let mut failed = 0usize;
    let mut lines = 0usize;
    for (number, line) in golden.split('\n').enumerate() {
        if line.is_empty() {
            continue;
        }
        lines += 1;
        let mut fields: Vec<String> = line.split('\t').map(unescape).collect();
        let expected = fields.pop().unwrap_or_default();
        let command = fields.remove(0);
        let (command, hashed) = match command.strip_suffix('#') {
            Some(c) => (c, true),
            None => (command.as_str(), false),
        };
        let (said, same) = if command == "EST" {
            // The C# wrote the float with "R": the same number, whatever its digits
            let estimate = CornerCoachPhrases::estimate_seconds(&fields[0]);
            (estimate.to_string(), expected.parse::<f32>() == Ok(estimate))
        } else {
            let said = replay.run(command, &fields);
            let same = if hashed { hash(&said) == expected } else { said == expected };
            (said, same)
        };
        if !same {
            failed += 1;
            let kind = format!("{command} {}", replay.lang);
            let seen = kinds.iter_mut().find(|(k, _)| *k == kind);
            let count = match seen {
                Some((_, n)) => {
                    *n += 1;
                    *n
                }
                None => {
                    kinds.push((kind, 1));
                    1
                }
            };
            // A few of every kind in every language
            if count <= 3 && wrong.len() < 60 {
                wrong.push(format!(
                    "line {} [{}] {command}{} {fields:?}\n   C#:   {expected:?}\n   Rust: {said:?}",
                    number + 1,
                    replay.lang,
                    if hashed { " (hash)" } else { "" },
                ));
            }
        }
    }
    assert!(lines > 40_000, "the golden file is short: {lines} lines");
    assert!(failed == 0, "{failed} of {lines} lines differ from the C# ({kinds:?}):\n{}", wrong.join("\n"));
}
