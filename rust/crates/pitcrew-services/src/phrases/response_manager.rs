//! Port of `ResponseManager.cs`: what the coaches say. Per language, coach and trigger a list of variants, one picked
//! at random.
//!
//! The lines are data, not code (`Resources/coaching_responses.json`, every language). Three layers, each replacing a
//! trigger's whole list:
//! 1. built in: the JSON shipped with the app;
//! 2. server: lines PitCrew changed after this app was built (an admin edit, an approved user suggestion), given with
//!    [`ResponseManager::apply_server_updates`]; a server line older than the built-in text is ignored, so a server
//!    that has not been updated can never bring back older wording;
//! 3. user: the user's own edits (Coach settings > Response templates), [`ResponseManager::set_user_texts`].
//!
//! A language without a trigger falls back to English, so a coach never goes silent for want of a translation; a user
//! who empties a trigger's list does silence it.
//!
//! The C# reads the JSON from the assembly in its constructor; here it is given
//! ([`load_built_in`](ResponseManager::load_built_in), [`load_built_in_file`](ResponseManager::load_built_in_file)).
//! The C# `Random` comes from `ReplayMode.NewRandom()`: the caller gives a [`DotNetRandom`], seeded in a replay.

use super::json::{Dict, Json, JsonError};
use pitcrew_core::championship::DotNetRandom;
use pitcrew_core::coaching::RaceAwareness;
use regex::Regex;
use std::collections::{BTreeSet, HashMap, VecDeque};
use std::path::Path;
use std::sync::{LazyLock, Mutex, MutexGuard, PoisonError};

/// lang -> coach -> trigger -> variants
type Layer = Dict<Dict<Dict<Vec<String>>>>;

static PLACEHOLDER: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\{(\d+)(?::[^{}]*)?\}").expect("placeholder pattern"));

/// One line from the server: a variant of a trigger, and when it last changed (Unix seconds, UTC).
#[derive(Debug, Clone, PartialEq)]
pub struct CoachTextRow {
    pub coach: String,
    pub trigger: String,
    pub index: i32,
    pub text: String,
    pub updated_unix: i64,
}

/// Extended response metadata including translation and audio information. Used for the hybrid playback system
/// (pre-recorded audio vs speech made in the app).
#[derive(Debug, Clone, PartialEq)]
pub struct CoachResponseMeta {
    pub text: String,
    pub variant_index: i32,
    pub is_static: bool,
    pub has_audio: bool,
    pub audio_filename: Option<String>,
    pub language: String,
}

impl Default for CoachResponseMeta {
    fn default() -> Self {
        Self { text: String::new(), variant_index: 0, is_static: false, has_audio: false, audio_filename: None, language: "en".to_owned() }
    }
}

/// A line of a language pack with its audio metadata (the tuple the C# `LoadTranslations` takes, and its
/// `TranslatedResponse`).
#[derive(Debug, Clone, PartialEq)]
pub struct PackEntry {
    pub coach: String,
    pub trigger_type: String,
    pub variant_index: i32,
    pub text: String,
    pub is_static: bool,
    pub has_audio: bool,
    pub audio_filename: Option<String>,
}

struct Inner {
    built_in: Layer,
    server: Layer,
    user: Layer,
    /// "{lang}:{coach}_{trigger}" -> the language pack's lines with their pre-recorded audio
    pack_audio: HashMap<String, Vec<PackEntry>>,
    notes: Dict<Dict<String>>,
    coach_order: Vec<String>,
    random: DotNetRandom,
    current_lang: String,
    built_in_generated: Option<i64>,
    /// The variants a trigger used last, per language, coach and trigger.
    recent_picks: HashMap<String, VecDeque<usize>>,
    last_variant_index: i32,
    last_is_static: bool,
    last_has_audio: bool,
    last_coach: String,
    last_trigger: String,
    last_text: String,
    last_language: String,
}

pub struct ResponseManager {
    inner: Mutex<Inner>,
}

impl ResponseManager {
    /// A manager without lines yet; `random` picks the variants.
    pub fn new(random: DotNetRandom) -> Self {
        Self {
            inner: Mutex::new(Inner {
                built_in: Dict::new(),
                server: Dict::new(),
                user: Dict::new(),
                pack_audio: HashMap::new(),
                notes: Dict::new(),
                coach_order: Vec::new(),
                random,
                current_lang: "en".to_owned(),
                built_in_generated: None,
                recent_picks: HashMap::new(),
                last_variant_index: 0,
                last_is_static: false,
                last_has_audio: false,
                last_coach: String::new(),
                last_trigger: String::new(),
                last_text: String::new(),
                last_language: String::new(),
            }),
        }
    }

    /// A manager with the lines of a coaching_responses.json; a file that cannot be read leaves it without lines (as
    /// the C# constructor, which only notes the failure).
    pub fn from_file(path: &Path, random: DotNetRandom) -> Self {
        let manager = Self::new(random);
        let _ = manager.load_built_in_file(path);
        manager
    }

    fn lock(&self) -> MutexGuard<'_, Inner> {
        self.inner.lock().unwrap_or_else(PoisonError::into_inner)
    }

    // ── Built-in lines ──

    pub fn load_built_in_file(&self, path: &Path) -> Result<(), String> {
        let text = std::fs::read_to_string(path).map_err(|e| e.to_string())?;
        self.load_built_in(&text).map_err(|e| e.to_string())
    }

    /// Read the lines from the text of a coaching_responses.json.
    pub fn load_built_in(&self, json: &str) -> Result<(), JsonError> {
        let doc = Json::parse(json)?;
        let mut inner = self.lock();
        for (lang, value) in doc.properties() {
            match lang.as_str() {
                "_generated" => {
                    if let Some(generated) = value.as_str().and_then(parse_utc_seconds) {
                        inner.built_in_generated = Some(generated);
                    }
                    continue;
                }
                "_notes" => {
                    for (coach, notes) in value.properties() {
                        let mut per_trigger = Dict::new();
                        for (trigger, note) in notes.properties() {
                            per_trigger.insert(trigger, note.as_str().unwrap_or("").to_owned());
                        }
                        inner.notes.insert(coach, per_trigger);
                    }
                    continue;
                }
                _ => {}
            }
            if lang.starts_with('_') || !value.is_object() {
                continue;
            }
            for (coach, triggers) in value.properties() {
                if lang == "en" && !inner.coach_order.iter().any(|c| c == coach) {
                    inner.coach_order.push(coach.clone());
                }
                for (trigger, variants) in triggers.properties() {
                    let texts: Vec<String> = variants
                        .items()
                        .iter()
                        .map(|v| match v {
                            Json::String(s) => s.clone(),
                            other => other.get("t").and_then(Json::as_str).unwrap_or("").to_owned(),
                        })
                        .filter(|t| !t.is_empty())
                        .collect();
                    layer(&mut inner.built_in, lang, coach).insert(trigger, texts);
                }
            }
        }
        Ok(())
    }

    /// When the built-in lines were made (the JSON's _generated, Unix seconds UTC): a server line counts only when
    /// it is newer. `None`: not known (the C# `DateTime.MinValue`).
    pub fn built_in_generated(&self) -> Option<i64> {
        self.lock().built_in_generated
    }

    // ── The last choice ──

    /// The variant index of the last response returned by [`get_random_response`](Self::get_random_response).
    pub fn last_chosen_variant_index(&self) -> i32 {
        self.lock().last_variant_index
    }

    /// Whether the last returned response was a static message (no placeholders).
    pub fn last_chosen_is_static(&self) -> bool {
        self.lock().last_is_static
    }

    /// Whether the last returned response has pre-recorded audio available.
    pub fn last_chosen_has_audio(&self) -> bool {
        self.lock().last_has_audio
    }

    pub fn last_chosen_coach(&self) -> String {
        self.lock().last_coach.clone()
    }

    pub fn last_chosen_trigger(&self) -> String {
        self.lock().last_trigger.clone()
    }

    /// The exact text of the last response returned.
    pub fn last_chosen_text(&self) -> String {
        self.lock().last_text.clone()
    }

    /// The language in which the last response was resolved.
    pub fn last_chosen_language(&self) -> String {
        self.lock().last_language.clone()
    }

    /// What is said is not the last chosen text alone (two texts one after the other): then the recording of that
    /// text does not fit it.
    pub fn forget_last_choice(&self) {
        let mut inner = self.lock();
        inner.last_has_audio = false;
        inner.last_is_static = false;
        inner.last_coach.clear();
        inner.last_trigger.clear();
        inner.last_text.clear();
        inner.last_language.clear();
    }

    // ── Language ──

    /// Set the active language for coaching responses.
    pub fn set_language(&self, lang: &str) {
        self.lock().current_lang =
            if super::dotnet::is_blank(lang) { "en".to_owned() } else { super::dotnet::to_lower_invariant(lang) };
    }

    /// Current active language code (e.g., "en", "nl", "de").
    pub fn current_language(&self) -> String {
        self.lock().current_lang.clone()
    }

    /// The app has lines in this language (built in or from the server).
    pub fn has_translations_for_language(&self, lang: &str) -> bool {
        let inner = self.lock();
        let mut lang = lang;
        loop {
            if lang == "en" || inner.built_in.contains_key(lang) || inner.server.contains_key(lang) {
                return true;
            }
            match dash(lang) {
                Some(d) => lang = &lang[..d],
                None => return false,
            }
        }
    }

    // ── Choosing a line ──

    /// A random response for a coach and trigger type, in the current language, else in English.
    pub fn get_random_response(&self, coach_name: &str, trigger_type: &str) -> String {
        self.choose(coach_name, trigger_type).text
    }

    /// As [`get_random_response`](Self::get_random_response) (the C# kept the older name for Jack's corner coaching).
    pub fn get_random_response_or_english(&self, coach_name: &str, trigger_type: &str) -> String {
        self.get_random_response(coach_name, trigger_type)
    }

    /// A random response with full metadata (text, audio info, variant index).
    pub fn get_random_response_with_meta(&self, coach_name: &str, trigger_type: &str) -> CoachResponseMeta {
        self.choose(coach_name, trigger_type)
    }

    /// Every variant of a trigger in the current language (else its base language, else English), for lines made
    /// ready ahead of time.
    pub fn get_all_responses(&self, coach_name: &str, trigger_type: &str) -> Vec<String> {
        let inner = self.lock();
        let lang = inner.current_lang.as_str();
        let mut list = inner.resolve(lang, coach_name, trigger_type);
        if list.is_none() {
            if let Some(d) = dash(lang) {
                list = inner.resolve(&lang[..d], coach_name, trigger_type);
            }
        }
        if list.is_none() && lang != "en" {
            list = inner.resolve("en", coach_name, trigger_type);
        }
        list.cloned().unwrap_or_default()
    }

    fn choose(&self, coach: &str, trigger: &str) -> CoachResponseMeta {
        let mut inner = self.lock();
        let mut lang = inner.current_lang.clone();
        let mut list = inner.resolve(&lang, coach, trigger).cloned();
        // A regional language ("es-ar") has only the lines that differ from its base ("es")
        if list.is_none() {
            if let Some(d) = dash(&lang) {
                lang.truncate(d);
                list = inner.resolve(&lang, coach, trigger).cloned();
            }
        }
        if list.is_none() && lang != "en" {
            lang = "en".to_owned();
            list = inner.resolve(&lang, coach, trigger).cloned();
        }
        let list = match list {
            Some(list) if !list.is_empty() => list,
            _ => {
                inner.last_variant_index = 0;
                inner.last_is_static = false;
                inner.last_has_audio = false;
                inner.last_coach.clear();
                inner.last_trigger.clear();
                inner.last_text.clear();
                inner.last_language = lang.clone();
                return CoachResponseMeta { language: lang, ..CoachResponseMeta::default() };
            }
        };
        let index = inner.pick_fresh(&format!("{lang}:{coach}:{trigger}"), list.len());
        let text = list[index].clone();
        let audio = inner
            .pack_audio
            .get(&format!("{lang}:{coach}_{trigger}"))
            .and_then(|pack| pack.iter().find(|p| p.variant_index == index as i32 && p.has_audio && p.text == text))
            .cloned();

        inner.last_variant_index = index as i32;
        inner.last_is_static = !has_placeholder(&text);
        inner.last_has_audio = audio.is_some();
        inner.last_coach = coach.to_owned();
        inner.last_trigger = trigger.to_owned();
        inner.last_text = text.clone();
        inner.last_language = lang.clone();
        CoachResponseMeta {
            text,
            variant_index: index as i32,
            is_static: inner.last_is_static,
            has_audio: audio.is_some(),
            audio_filename: audio.and_then(|a| a.audio_filename),
            language: lang,
        }
    }

    // ── Lists (the editor, the tests) ──

    /// The lines a coach speaks in a language, per trigger: only the triggers the language has (English has all).
    /// In the order of the English triggers, then the language's own.
    pub fn get_translated_responses_for_coach(&self, coach_name: &str, lang: &str) -> Vec<(String, Vec<String>)> {
        let inner = self.lock();
        let mut triggers: Vec<String> = Vec::new();
        if let Some(en) = inner.built_in.get("en").and_then(|c| c.get(coach_name)) {
            triggers.extend(en.keys().map(str::to_owned));
        }
        for layer in [&inner.built_in, &inner.server, &inner.user] {
            if let Some(own) = layer.get(lang).and_then(|c| c.get(coach_name)) {
                for trigger in own.keys() {
                    if !triggers.iter().any(|t| t == trigger) {
                        triggers.push(trigger.to_owned());
                    }
                }
            }
        }
        let mut result: Dict<Vec<String>> = Dict::new();
        for trigger in &triggers {
            if let Some(list) = inner.resolve(lang, coach_name, trigger) {
                result.insert(trigger, list.clone());
            }
        }
        result.iter().map(|(k, v)| (k.to_owned(), v.clone())).collect()
    }

    /// All trigger types for a coach (in the order of the English lines).
    pub fn get_trigger_types(&self, coach_name: &str) -> Vec<String> {
        let inner = self.lock();
        match inner.built_in.get("en").and_then(|c| c.get(coach_name)) {
            Some(triggers) => triggers.keys().map(str::to_owned).collect(),
            None => Vec::new(),
        }
    }

    pub fn get_coach_names(&self) -> Vec<String> {
        self.lock().coach_order.clone()
    }

    pub fn total_responses(&self) -> usize {
        let inner = self.lock();
        match inner.built_in.get("en") {
            Some(en) => en.values().map(|t| t.values().map(Vec::len).sum::<usize>()).sum(),
            None => 0,
        }
    }

    /// What the {n} of a trigger hold, where the data says ("{0} = player, {1} = position"); empty when it does not.
    pub fn note(&self, coach: &str, trigger: &str) -> String {
        self.lock().notes.get(coach).and_then(|n| n.get(trigger)).cloned().unwrap_or_default()
    }

    /// The lines without the user's edits: the server's update, else the built-in ones. `None` when the language
    /// has none.
    pub fn default_texts(&self, lang: &str, coach: &str, trigger: &str) -> Option<Vec<String>> {
        let inner = self.lock();
        let mut list = find(&inner.server, lang, coach, trigger).or_else(|| find(&inner.built_in, lang, coach, trigger));
        if list.is_none() {
            if let Some(d) = dash(lang) {
                // "es-ar" -> "es"
                list = find(&inner.server, &lang[..d], coach, trigger).or_else(|| find(&inner.built_in, &lang[..d], coach, trigger));
            }
        }
        list.cloned()
    }

    /// The user's own lines for a trigger, `None` when there are none.
    pub fn user_texts(&self, lang: &str, coach: &str, trigger: &str) -> Option<Vec<String>> {
        find(&self.lock().user, lang, coach, trigger).cloned()
    }

    // ── Placeholders ──

    /// The numbers of the {n} in a text: "{0} and {1:F1}" gives 0 and 1.
    pub fn placeholders(text: &str) -> BTreeSet<i32> {
        PLACEHOLDER.captures_iter(text).filter_map(|m| m[1].parse::<i32>().ok()).collect()
    }

    /// The {n} a trigger's lines may use: those of its built-in English lines, which is what the code fills in. A
    /// line with another one would make the app fail on it (string.Format), so such a line is refused.
    pub fn allowed_placeholders(&self, coach: &str, trigger: &str) -> BTreeSet<i32> {
        self.lock().allowed_placeholders(coach, trigger)
    }

    // ── The user's edits ──

    /// The user's own lines for a coach in a language, per trigger (all of them: what is not in here goes back to
    /// the default). A trigger whose lines use a {n} the code never fills in is not taken; those triggers come back.
    pub fn set_user_texts(&self, coach: &str, lang: &str, texts: &[(String, Vec<String>)]) -> Vec<String> {
        let merged = coach != Self::current_coach(coach);
        let coach = Self::current_coach(coach);
        let mut inner = self.lock();
        let mut refused = Vec::new();
        let mut accepted: Dict<Vec<String>> = Dict::new();
        for (trigger, list) in texts {
            let clean: Vec<String> = list.iter().map(|t| dotnet_trim(t).to_owned()).filter(|t| !t.is_empty()).collect();
            if inner.usable(coach, trigger, &clean) {
                accepted.insert(trigger, clean);
            } else {
                refused.push(trigger.clone());
            }
        }
        let coaches = inner.user.get_or_insert_with(lang, Dict::new);
        // Edits saved for Max or Ed join Jack's or Fred's (their triggers have their own names, nothing is overwritten)
        match coaches.get_mut(coach) {
            Some(own) if merged => {
                for (trigger, list) in accepted.iter() {
                    own.insert(trigger, list.clone());
                }
            }
            _ => coaches.insert(coach, accepted),
        }
        refused
    }

    /// The coach who says a line now. Max's spotter lines and flags went to Jack and Ed's to Fred (23 October 2026,
    /// the owner: one voice less each, PitCrew lighter on the PC): edits and server rows saved under the old names
    /// land there.
    pub fn current_coach(coach: &str) -> &str {
        match coach {
            "Max" => "Jack",
            "Ed" => "Fred",
            other => other,
        }
    }

    /// A spotter call or a flag he calls: Carlo's lines since 30 October 2026, Jack's (and Max's) before.
    pub fn spotter_line(trigger: &str) -> bool {
        trigger.starts_with("spot_") || RaceAwareness::is_spotter_flag(trigger)
    }

    /// Forget all the user's own lines (another user logs in).
    pub fn clear_user_texts(&self) {
        self.lock().user.clear();
    }

    // ── Server updates ──

    /// Lay the server's lines for a language over the built-in ones: per trigger, all its variants, when one of them
    /// changed after this app's lines were made. Older rows are left out: the server may not have this app's newest
    /// wording yet. Replaces what an earlier call gave for the language. Returns the number of triggers taken.
    pub fn apply_server_updates(&self, lang: &str, rows: &[CoachTextRow]) -> usize {
        let mut inner = self.lock();
        let built_in_unix = inner.built_in_generated.unwrap_or(0);
        // GroupBy: the groups in the order their first row came, the rows of a group in the order they came
        let mut groups: Vec<((&str, &str), Vec<&CoachTextRow>)> = Vec::new();
        let mut group_of: HashMap<(&str, &str), usize> = HashMap::new();
        for row in rows {
            let key = (row.coach.as_str(), row.trigger.as_str());
            let at = *group_of.entry(key).or_insert_with(|| {
                groups.push((key, Vec::new()));
                groups.len() - 1
            });
            groups[at].1.push(row);
        }
        let mut new_layer: Dict<Dict<Vec<String>>> = Dict::new();
        let mut taken = 0;
        for ((group_coach, trigger), mut group) in groups {
            if group.iter().map(|r| r.updated_unix).max().unwrap_or(i64::MIN) <= built_in_unix {
                continue;
            }
            group.sort_by_key(|r| r.index);
            let texts: Vec<String> = group.iter().map(|r| r.text.clone()).filter(|t| !super::dotnet::is_blank(t)).collect();
            let mut coach = Self::current_coach(group_coach);
            if coach == "Jack" && Self::spotter_line(trigger) {
                coach = "Carlo"; // a server that still has them as Jack's
            }
            if texts.is_empty() || !inner.usable(coach, trigger, &texts) {
                continue;
            }
            new_layer.get_or_insert_with(coach, Dict::new).insert(trigger, texts);
            taken += 1;
        }
        inner.server.insert(lang, new_layer);
        taken
    }

    // ── Language pack audio ──

    /// The language pack's lines (from the server or the local cache): only for their pre-recorded audio, which
    /// plays when the line chosen is exactly the line that was recorded. The text itself comes from the layers
    /// above.
    pub fn load_translations(&self, lang: &str, entries: &[PackEntry]) {
        let mut inner = self.lock();
        let prefix = format!("{lang}:");
        inner.pack_audio.retain(|key, _| !key.starts_with(&prefix));
        for entry in entries {
            let key = format!("{lang}:{}_{}", entry.coach, entry.trigger_type);
            inner.pack_audio.entry(key).or_default().push(entry.clone());
        }
    }
}

impl Inner {
    /// The user's lines, else the server's, else the built-in ones; `None` when the language has none.
    fn resolve(&self, lang: &str, coach: &str, trigger: &str) -> Option<&Vec<String>> {
        let coach = ResponseManager::current_coach(coach);
        // The spotter's lines were Jack's until 30 October 2026: a driver's own edits of them, saved under Jack,
        // still count
        let before = (coach == "Carlo" && ResponseManager::spotter_line(trigger)).then_some("Jack");
        find(&self.user, lang, coach, trigger)
            .or_else(|| before.and_then(|b| find(&self.user, lang, b, trigger)))
            .or_else(|| find(&self.server, lang, coach, trigger))
            .or_else(|| find(&self.built_in, lang, coach, trigger))
    }

    /// A random variant that was not among the last ones of this trigger (half its variants, at most all but one):
    /// in the race at Imola on 2 October Fred's overtake line came 49 times from 6 variants, picked at random,
    /// sometimes the same one twice in a row.
    fn pick_fresh(&mut self, key: &str, count: usize) -> usize {
        if count <= 1 {
            return 0;
        }
        let recent = self.recent_picks.entry(key.to_owned()).or_default();
        let allowed: Vec<usize> = (0..count).filter(|i| !recent.contains(i)).collect();
        let index = if allowed.is_empty() {
            self.random.next_max(count as i32) as usize
        } else {
            allowed[self.random.next_max(allowed.len() as i32) as usize]
        };
        recent.push_back(index);
        let keep = (count - 1).min((count / 2).max(1));
        while recent.len() > keep {
            recent.pop_front();
        }
        index
    }

    fn allowed_placeholders(&self, coach: &str, trigger: &str) -> BTreeSet<i32> {
        let mut allowed = BTreeSet::new();
        if let Some(texts) = find(&self.built_in, "en", coach, trigger) {
            for text in texts {
                allowed.extend(ResponseManager::placeholders(text));
            }
        }
        allowed
    }

    fn usable(&self, coach: &str, trigger: &str, texts: &[String]) -> bool {
        let allowed = self.allowed_placeholders(coach, trigger);
        texts.iter().all(|t| {
            ResponseManager::placeholders(t).is_subset(&allowed)
                && t.chars().filter(|&c| c == '{').count() == t.chars().filter(|&c| c == '}').count()
        })
    }
}

fn layer<'a>(layer: &'a mut Layer, lang: &str, coach: &str) -> &'a mut Dict<Vec<String>> {
    layer.get_or_insert_with(lang, Dict::new).get_or_insert_with(coach, Dict::new)
}

fn find<'a>(layer: &'a Layer, lang: &str, coach: &str, trigger: &str) -> Option<&'a Vec<String>> {
    layer.get(lang)?.get(coach)?.get(trigger)
}

/// `lang.IndexOf('-') is > 0`.
fn dash(lang: &str) -> Option<usize> {
    lang.find('-').filter(|&d| d > 0)
}

fn has_placeholder(text: &str) -> bool {
    PLACEHOLDER.is_match(text)
}

/// `string.Trim()`.
fn dotnet_trim(text: &str) -> &str {
    text.trim_matches(super::dotnet::is_white_space)
}

/// The moment an ISO date and time names, in Unix seconds UTC: "2026-11-13T20:30:00Z", with or without fractions of
/// a second and with "Z", an offset ("+01:00") or nothing (taken as UTC), or a date alone. The C#
/// `DateTime.TryParse` reads more ways of writing a date; the app's own file uses this one.
fn parse_utc_seconds(text: &str) -> Option<i64> {
    static ISO: LazyLock<Regex> = LazyLock::new(|| {
        Regex::new(r"^\s*(\d{4})-(\d{2})-(\d{2})(?:[T ](\d{2}):(\d{2})(?::(\d{2})(?:\.\d+)?)?)?\s*(Z|z|[+-]\d{2}:?\d{2})?\s*$")
            .expect("date pattern")
    });
    let m = ISO.captures(text)?;
    let number = |i: usize| m.get(i).map_or(Some(0), |g| g.as_str().parse::<i64>().ok());
    let (year, month, day) = (number(1)?, number(2)?, number(3)?);
    let (hour, minute, second) = (number(4)?, number(5)?, number(6)?);
    if !(1..=12).contains(&month) || !(1..=31).contains(&day) || hour > 23 || minute > 59 || second > 59 {
        return None;
    }
    // Days since 1970-01-01 (the civil-from-days arithmetic, the other way round)
    let y = if month <= 2 { year - 1 } else { year };
    let era = y.div_euclid(400);
    let yoe = y.rem_euclid(400);
    let doy = (153 * (if month > 2 { month - 3 } else { month + 9 }) + 2) / 5 + day - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    let days = era * 146_097 + doe - 719_468;
    let mut seconds = days * 86_400 + hour * 3600 + minute * 60 + second;
    if let Some(zone) = m.get(7).map(|g| g.as_str()).filter(|z| !z.eq_ignore_ascii_case("z")) {
        let digits: String = zone.chars().filter(char::is_ascii_digit).collect();
        let offset = digits[..2].parse::<i64>().ok()? * 3600 + digits[2..].parse::<i64>().ok()? * 60;
        seconds -= if zone.starts_with('-') { -offset } else { offset };
    }
    Some(seconds)
}

#[cfg(test)]
mod tests {
    use super::*;

    const LINES: &str = r#"{
      "_about": "test",
      "_generated": "2026-11-13T20:30:00Z",
      "_notes": {"Jack": {"lap": "{0} = the lap"}},
      "en": {
        "Jack": {"lap": ["Lap {0}.", "That was lap {0}.", {"t": "Lap {0} done."}, ""], "hello": ["Hi."], "aw_flag_yellow": ["Old yellow."]},
        "Carlo": {"spot_left": ["Car left."], "aw_flag_yellow": ["Yellow flag."], "fuel": ["{0} left, {1:F1} a lap."]},
        "Fred": {"start": ["Lights out."]}
      },
      "nl": {"Jack": {"lap": ["Ronde {0}."]}},
      "es": {"Jack": {"hello": ["Hola."]}}
    }"#;

    fn manager() -> ResponseManager {
        let m = ResponseManager::new(DotNetRandom::new(1));
        m.load_built_in(LINES).unwrap();
        m
    }

    #[test]
    fn the_lines_load_in_the_order_of_the_file() {
        let m = manager();
        assert_eq!(m.get_coach_names(), ["Jack", "Carlo", "Fred"]);
        assert_eq!(m.get_trigger_types("Jack"), ["lap", "hello", "aw_flag_yellow"]);
        assert_eq!(m.total_responses(), 9);
        assert_eq!(m.built_in_generated(), Some(1_794_601_800));
        assert_eq!(m.note("Jack", "lap"), "{0} = the lap");
        assert_eq!(m.note("Jack", "hello"), "");
        assert!(m.has_translations_for_language("nl") && m.has_translations_for_language("es-ar"));
        assert!(!m.has_translations_for_language("de"));
        assert_eq!(parse_utc_seconds("1970-01-02"), Some(86_400));
        assert_eq!(parse_utc_seconds("2026-11-13T21:30:00+01:00"), Some(1_794_601_800));
        assert_eq!(parse_utc_seconds("13 November 2026"), None);
    }

    #[test]
    fn a_line_comes_in_the_language_else_its_base_else_english_and_never_twice_in_a_row() {
        let m = manager();
        m.set_language("NL");
        assert_eq!(m.get_random_response("Jack", "lap"), "Ronde {0}.");
        assert_eq!(m.last_chosen_language(), "nl");
        assert!(!m.last_chosen_is_static());
        assert_eq!(m.get_random_response("Jack", "hello"), "Hi.");
        assert_eq!((m.last_chosen_language().as_str(), m.last_chosen_is_static()), ("en", true));
        m.set_language("es-ar");
        assert_eq!(m.get_random_response("Max", "hello"), "Hola.");
        assert_eq!(m.get_all_responses("Jack", "hello"), ["Hola."]);
        let none = m.get_random_response_with_meta("Jack", "nothing");
        assert_eq!((none.text.as_str(), none.language.as_str()), ("", "en"));
        assert_eq!(m.last_chosen_trigger(), "");
        m.set_language("en");
        let mut last = usize::MAX;
        for _ in 0..40 {
            let meta = m.get_random_response_with_meta("Jack", "lap");
            assert_ne!(meta.variant_index as usize, last);
            last = meta.variant_index as usize;
        }
        m.forget_last_choice();
        assert_eq!(m.last_chosen_text(), "");
    }

    #[test]
    fn the_users_lines_win_and_a_line_with_an_unknown_placeholder_is_refused() {
        let m = manager();
        let refused = m.set_user_texts(
            "Jack",
            "en",
            &[("hello".to_owned(), vec!["  Hey.  ".to_owned(), " ".to_owned()]), ("lap".to_owned(), vec!["Lap {1}".to_owned()])],
        );
        assert_eq!(refused, ["lap"]);
        assert_eq!(m.get_random_response("Jack", "hello"), "Hey.");
        assert_eq!(m.user_texts("en", "Jack", "hello"), Some(vec!["Hey.".to_owned()]));
        assert_eq!(m.default_texts("en", "Jack", "hello"), Some(vec!["Hi.".to_owned()]));
        assert_eq!(m.default_texts("es-ar", "Jack", "hello"), Some(vec!["Hola.".to_owned()]));
        // Max's edits join Jack's; a spotter line the driver edited as Jack's still counts for Carlo
        m.set_user_texts("Max", "en", &[("aw_flag_yellow".to_owned(), vec!["My yellow.".to_owned()])]);
        assert_eq!(m.get_random_response("Jack", "hello"), "Hey.");
        assert_eq!(m.get_random_response("Carlo", "aw_flag_yellow"), "My yellow.");
        // An emptied list silences the trigger
        m.set_user_texts("Fred", "en", &[("start".to_owned(), vec![])]);
        assert_eq!(m.get_random_response("Fred", "start"), "");
        m.clear_user_texts();
        assert_eq!(m.get_random_response("Fred", "start"), "Lights out.");
        assert_eq!(ResponseManager::placeholders("{0} and {12:F1} {x}"), BTreeSet::from([0, 12]));
        assert_eq!(m.allowed_placeholders("Carlo", "fuel"), BTreeSet::from([0, 1]));
    }

    #[test]
    fn server_lines_count_only_when_newer_than_the_built_in_ones() {
        let m = manager();
        let row = |coach: &str, trigger: &str, index: i32, text: &str, updated: i64| CoachTextRow {
            coach: coach.to_owned(),
            trigger: trigger.to_owned(),
            index,
            text: text.to_owned(),
            updated_unix: updated,
        };
        let newer = 1_794_601_801;
        let taken = m.apply_server_updates(
            "en",
            &[
                row("Jack", "hello", 1, "Second.", newer),
                row("Jack", "hello", 0, "First.", 5),
                row("Fred", "start", 0, "Old.", 1_794_601_800),
                row("Max", "spot_left", 0, "On your left.", newer),
                row("Jack", "lap", 0, "Lap {3}.", newer),
                row("Ed", "start", 0, " ", newer),
            ],
        );
        assert_eq!(taken, 2);
        assert_eq!(m.default_texts("en", "Jack", "hello"), Some(vec!["First.".to_owned(), "Second.".to_owned()]));
        assert_eq!(m.get_all_responses("Carlo", "spot_left"), ["On your left."]);
        assert_eq!(m.get_all_responses("Fred", "start"), ["Lights out."]);
        let all = m.get_translated_responses_for_coach("Jack", "nl");
        assert_eq!(all, [("lap".to_owned(), vec!["Ronde {0}.".to_owned()])]);
        assert_eq!(m.apply_server_updates("en", &[]), 0);
        assert_eq!(m.default_texts("en", "Jack", "hello"), Some(vec!["Hi.".to_owned()]));
    }

    #[test]
    fn a_pack_line_has_audio_only_when_it_is_the_line_chosen() {
        let m = manager();
        let entry = |text: &str, has_audio: bool| PackEntry {
            coach: "Jack".to_owned(),
            trigger_type: "hello".to_owned(),
            variant_index: 0,
            text: text.to_owned(),
            is_static: true,
            has_audio,
            audio_filename: Some("Jack_hello_0.wav".to_owned()),
        };
        m.load_translations("en", &[entry("Hi.", true)]);
        let meta = m.get_random_response_with_meta("Jack", "hello");
        assert!(meta.has_audio && m.last_chosen_has_audio());
        assert_eq!(meta.audio_filename.as_deref(), Some("Jack_hello_0.wav"));
        m.load_translations("en", &[entry("Hello there.", true)]);
        assert!(!m.get_random_response_with_meta("Jack", "hello").has_audio);
    }
}
