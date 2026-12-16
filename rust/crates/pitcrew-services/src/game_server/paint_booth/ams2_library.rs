//! AMS2 library discovery, livery definitions and override slots.
use std::sync::LazyLock;
use regex::Regex;

use super::host::PaintBoothHost;
use super::json::{Json, JsonObject};
use super::util::{self, cmp_culture, combine, combine_all, eq_ignore_case, file_name, other};
use super::{CarEntry, PbError, PbResult};
use crate::phrases::dotnet;



const ALIASES: [(&str, &str); 11] = [
    ("bmw_m1_procar", "bmw_m1"),
    ("bmw_m3_e30_a", "bmw_m3_e30_groupa"),
    ("brabham_bt46", "brabham_bt46b"),
    ("corvette_73", "chevrolet_corvette_73"),
    ("corvette_c5r", "chevrolet_corvette_c5r"),
    ("corvette_c8_sc", "chevrolet_corvette_c8_sc"),
    ("corvette_c8r", "chevrolet_corvette_c8r"),
    ("corvette_z06_gt3r", "chevrolet_corvette_z06_gt3r"),
    ("ligier_js2r", "ligier_js2_r"),
    ("milano_gt55", "milano_55gt"),
    ("mini_coopers_1965b", "mini_coopers_1965_b"),
];

fn rx(pattern: &str) -> Regex {
    Regex::new(pattern).expect("a valid pattern")
}

// A `$` of .NET also matches before a last line feed: `\n?\z` here.
static VDF_PATH: LazyLock<Regex> = LazyLock::new(|| rx(r#""path"\s+"([^"]+)""#));
static BASE_LIVERY: LazyLock<Regex> = LazyLock::new(|| rx(r#"(?i)<BASELIVERY\b[^>]*?\bNAME\s*=\s*"([^"]+)""#));
static BASE_LIVERY_BLOCK: LazyLock<Regex> =
    LazyLock::new(|| rx(r#"(?i)<BASELIVERY\b[^>]*?\bNAME\s*=\s*"([^"]+)"[^>]*>([\s\S]*?)</BASELIVERY>"#));
static REPLACE_TAG: LazyLock<Regex> = LazyLock::new(|| rx(r"(?i)<REPLACE\b[^>]*>"));
static TEXTURE_ATTR: LazyLock<Regex> = LazyLock::new(|| rx(r#"(?i)TEXTURE\s*=\s*"([^"]*)""#));
static NAME_ATTR: LazyLock<Regex> = LazyLock::new(|| rx(r#"(?i)NAME\s*=\s*"([^"]*)""#));
static NEW_TEXTURE: LazyLock<Regex> = LazyLock::new(|| rx(r#"(?i)NEWTEXTURE\s*=\s*"([^"]*)""#));
static NEW_MATERIAL: LazyLock<Regex> = LazyLock::new(|| rx(r#"(?i)NEWMATERIAL\s*=\s*"([^"]+)""#));
static NAMES_BLOCK: LazyLock<Regex> = LazyLock::new(|| rx(r#"(?i)<NAMES\s+INPUT\s*=\s*"LIVERY"\s*>([\s\S]*?)</NAMES>"#));
static LIVERY_NAME: LazyLock<Regex> = LazyLock::new(|| rx(r#"(?i)<NAME\b[^>]*?\bLIVERY\s*=\s*"(\d+)"[^>]*?\bNAME\s*=\s*"([^"]*)""#));
static CONDITION: LazyLock<Regex> = LazyLock::new(|| rx(r#"(?i)<CONDITION\s+LIVERY\s*=\s*"(\d+)"\s*>([\s\S]*?)</CONDITION>"#));
static COMMON_PAINT: LazyLock<Regex> = LazyLock::new(|| rx(r"(?i)common_paint\.dds\n?\z"));
static OVERRIDES_FILE: LazyLock<Regex> = LazyLock::new(|| rx(r#"(?i)USEROVERRIDESFILE\s+VALUE\s*=\s*"([^"]+)""#));
static DIST_XML: LazyLock<Regex> = LazyLock::new(|| rx(r"(?i)_dist\.xml\n?\z"));
static COMMENT: LazyLock<Regex> = LazyLock::new(|| rx(r"<!--[\s\S]*?-->"));
static OVERRIDE_TAG: LazyLock<Regex> = LazyLock::new(|| rx(r"(?i)<LIVERY_OVERRIDE\b([^>]*)>"));
static OVERRIDE_ID: LazyLock<Regex> = LazyLock::new(|| rx(r#"(?i)\bLIVERY\s*=\s*"(\d+)""#));
static OVERRIDE_NAME: LazyLock<Regex> = LazyLock::new(|| rx(r#"(?i)\bNAME\s*=\s*"([^"]*)""#));
static OVERRIDE_BASE: LazyLock<Regex> = LazyLock::new(|| rx(r#"(?i)\bBASELIVERY\s*=\s*"([^"]*)""#));
/// `int.Parse` of digits a pattern found: a number too large for an int is an OverflowException there.
fn parse_int(digits: &str) -> PbResult<i32> {
    digits.trim().parse::<i32>().map_err(|_| other("Value was either too large or too small for an Int32."))
}

/// `Regex.Match(text, @"(?<![A-Za-z])NAME\s*=\s*""([^""]*)""")`: the first match of `pattern` that no letter stands
/// before (the regex crate has no look-behind). Gives the first group.
fn attribute<'a>(pattern: &Regex, text: &'a str) -> Option<&'a str> {
    let mut from = 0;
    while from <= text.len() {
        let found = pattern.captures_at(text, from)?;
        let whole = found.get(0)?;
        let after_letter = text[..whole.start()].chars().next_back().is_some_and(|c| c.is_ascii_alphabetic());
        if !after_letter {
            return found.get(1).map(|m| m.as_str());
        }
        // Go on one character further: a match may begin inside the one that was refused
        from = whole.start() + text[whole.start()..].chars().next().map_or(1, char::len_utf8);
    }
    None
}

fn normalized(texture: &str) -> String {
    dotnet::to_lower_invariant(&texture.replace('\\', "/"))
}

/// `SteamLibraries()`: the Steam libraries on this PC (also used for Assetto Corsa, BeamNG and Le Mans Ultimate).
/// Where the C# reads Steam's folder from the registry itself (the current user's `SteamPath`), this takes
/// `pitcrew-core`'s list, which also knows the machine's `InstallPath`.
pub fn steam_libraries() -> Vec<String> {
    let mut steam_dirs: Vec<String> = Vec::new();
    let fixed = [std::env::var("ProgramFiles(x86)").ok(), std::env::var("ProgramFiles").ok(), Some(r"C:\Program Files (x86)".to_owned()), Some(r"C:\Program Files".to_owned())];
    for folder in fixed.into_iter().flatten().filter(|p| !p.is_empty()) {
        steam_dirs.push(combine(&folder, "Steam"));
    }
    for path in pitcrew_core::install::steam_library::install_paths() {
        let path = path.to_string_lossy().into_owned();
        steam_dirs.push(if cfg!(windows) { path.replace('/', "\\") } else { path });
    }
    let mut roots: Vec<String> = Vec::new();
    for steam in distinct_ignore_case(steam_dirs) {
        if !util::dir_exists(&steam) {
            continue;
        }
        // No vdf: only the folder itself
        if let Ok(vdf) = util::read_all_text(&combine_all(&[&steam, "steamapps", "libraryfolders.vdf"])) {
            roots.push(steam);
            roots.extend(VDF_PATH.captures_iter(&vdf).map(|m| m[1].replace("\\\\", "\\")));
        } else {
            roots.push(steam);
        }
    }
    distinct_ignore_case(roots)
}

fn distinct_ignore_case(list: Vec<String>) -> Vec<String> {
    let mut out: Vec<String> = Vec::new();
    for item in list {
        if !out.iter().any(|seen| eq_ignore_case(seen, &item)) {
            out.push(item);
        }
    }
    out
}

/// What `ParseRcfText` finds in a car's .rcf.
#[derive(Debug, Clone, PartialEq)]
pub struct Rcf {
    pub base: Vec<String>,
    pub slots: JsonObject,
    pub livery_slots: Vec<Json>,
    pub overrides_file: Option<String>,
    pub replace_tags: usize,
}

/// `Ams2Library`.
pub struct Ams2Library {
    host: PaintBoothHost,
}

impl Ams2Library {
    pub fn new(host: PaintBoothHost) -> Self {
        Self { host }
    }

    // ---- the install ----
    fn is_ams2(dir: &str) -> bool {
        !dir.is_empty()
            && util::dir_exists(&combine_all(&[dir, "Pakfiles", "Vehicles"]))
            && util::dir_exists(&combine_all(&[dir, "Vehicles", "Textures", "CustomLiveries", "Overrides"]))
    }

    /// `FindAms2Dir()`.
    pub fn find_ams2_dir(&self) -> Option<String> {
        let mut candidates = Vec::new();
        if let Some(env) = self.host.env_var("AMS2_DIR") {
            candidates.push(env);
        }
        if let Ok(text) = util::read_all_text(&self.host.dir_file()) {
            candidates.push(text.trim().to_owned()); // not set otherwise
        }
        for library in (self.host.steam_libraries)() {
            candidates.push(combine_all(&[&library, "steamapps", "common", "Automobilista 2"]));
        }
        candidates.into_iter().find(|c| Self::is_ams2(c))
    }

    /// `SetAms2Dir(dir)`.
    pub fn set_ams2_dir(&self, dir: &str) -> PbResult<String> {
        if !Self::is_ams2(dir) {
            return Err(PbError::error("That folder does not look like an Automobilista 2 install (no Pakfiles\\Vehicles and CustomLiveries\\Overrides)."));
        }
        util::create_directory(&self.host.root)?;
        util::write_all_text(&self.host.dir_file(), dir)?;
        Ok(dir.to_owned())
    }

    /// `BffMap(dir)`: the files of Pakfiles\Vehicles by their name in lower case.
    fn bff_map(dir: &str) -> PbResult<Vec<(String, String)>> {
        let mut map: Vec<(String, String)> = Vec::new();
        for file in util::get_files(&combine_all(&[dir, "Pakfiles", "Vehicles"]), None)? {
            let name = file_name(&file);
            let lower = dotnet::to_lower_invariant(name);
            if !map.iter().any(|(key, _)| *key == lower) {
                map.push((lower, name.to_owned()));
            }
        }
        Ok(map)
    }

    /// `ArchiveFor(bffs, id)`: the archive's base name and its file.
    fn archive_for(bffs: &[(String, String)], id: &str) -> Option<(String, String)> {
        let alias = ALIASES.iter().find(|(from, _)| *from == id).map(|(_, to)| *to);
        [Some(id), alias].into_iter().flatten().find_map(|base| {
            let wanted = format!("{base}.bff");
            bffs.iter().find(|(key, _)| *key == wanted).map(|(_, file)| (base.to_owned(), file.clone()))
        })
    }

    /// Return the base name and on-disk filename used by the same car in the paintable library.
    pub fn model_archive(dir:&str,id:&str)->PbResult<Option<(String,String)>> {
        Ok(Self::archive_for(&Self::bff_map(dir)?,id))
    }

    fn pretty(id: &str) -> PbResult<String> {
        let mut words = Vec::new();
        for word in id.split('_') {
            if util::utf16_len(word) <= 3 && word.chars().any(dotnet::is_digit) {
                words.push(word.chars().map(dotnet::to_upper_invariant).collect::<String>());
            } else {
                // An empty word (two underscores in a row) is an IndexOutOfRangeException in the C#
                let mut chars = word.chars();
                let first = chars.next().ok_or_else(|| other(util::MSG_INDEX))?;
                words.push(format!("{}{}", dotnet::to_upper_invariant(first), chars.as_str()));
            }
        }
        Ok(words.join(" "))
    }

    /// `ListCars(dir)`: every folder in CustomLiveries\Overrides is a car with liveries of its own; it must also
    /// have a .bff.
    pub fn list_cars(&self, dir: &str) -> PbResult<Vec<CarEntry>> {
        let overrides = combine_all(&[dir, "Vehicles", "Textures", "CustomLiveries", "Overrides"]);
        let bffs = Self::bff_map(dir)?;
        let mut list = Vec::new();
        for folder in util::get_directories(&overrides)? {
            let name = file_name(&folder);
            if name.is_empty() || name.starts_with('.') {
                continue;
            }
            let id = dotnet::to_lower_invariant(name);
            list.push(CarEntry { name: Self::pretty(&id)?, folder: name.to_owned(), available: Self::archive_for(&bffs, &id).is_some(), id });
        }
        list.sort_by(|a, b| cmp_culture(&a.name, &b.name, true));
        Ok(list)
    }

    fn base_file_name(path: &str) -> String {
        dotnet::to_lower_invariant(path.replace('\\', "/").rsplit('/').next().unwrap_or(""))
    }

    /// `ParseRcfText(text)`: the car's .rcf: base liveries (finishes), which texture slots can be overridden and
    /// the livery slots of the game.
    pub fn parse_rcf_text(text: &str) -> PbResult<Rcf> {
        let mut base: Vec<String> = Vec::new();
        for found in BASE_LIVERY.captures_iter(text) {
            if !base.iter().any(|b| *b == found[1]) {
                base.push(found[1].to_owned());
            }
        }
        let mut slots = JsonObject::new();
        let mut replace_tags = 0;
        for tag in REPLACE_TAG.find_iter(text) {
            replace_tags += 1;
            let texture = attribute(&TEXTURE_ATTR, tag.as_str());
            let name = attribute(&NAME_ATTR, tag.as_str());
            if let (Some(texture), Some(name)) = (texture, name) {
                let key: String = name.chars().map(dotnet::to_upper_invariant).collect();
                if !slots.contains_key(&key) {
                    slots.set(&key, JsonObject::new().with("texture", normalized(texture)));
                }
            }
        }

        // Which finish (BASELIVERY) does each generic paint material belong to? e.g. livery_matte_black.mtx -> Matte
        let mut material_to_finish: Vec<(String, String)> = Vec::new();
        for block in BASE_LIVERY_BLOCK.captures_iter(text) {
            for material in NEW_MATERIAL.captures_iter(&block[2]) {
                let key = Self::base_file_name(&material[1]);
                if !material_to_finish.iter().any(|(k, _)| *k == key) {
                    material_to_finish.push((key, block[1].to_owned()));
                }
            }
        }

        // The livery slots the game knows. A livery of one's own can only REPLACE one.
        let mut names: Vec<(String, String)> = Vec::new();
        if let Some(block) = NAMES_BLOCK.captures(text) {
            for found in LIVERY_NAME.captures_iter(&block[1]) {
                put(&mut names, &found[1], &found[2]);
            }
        }
        let mut default_finish: Vec<(String, String)> = Vec::new();
        let mut slot_body: Vec<(String, String)> = Vec::new();
        let mut banner_to: Vec<(String, String)> = Vec::new();
        let banner_texture = slots.get("BANNER").and_then(|slot| slot.get("texture")).and_then(Json::as_str).map(str::to_owned);
        for condition in CONDITION.captures_iter(text) {
            let slot = &condition[1];
            let mut finish = "Default";
            for material in NEW_MATERIAL.captures_iter(&condition[2]) {
                let key = Self::base_file_name(&material[1]);
                if let Some((_, found)) = material_to_finish.iter().find(|(k, _)| *k == key) {
                    finish = found;
                    break;
                }
            }
            put(&mut default_finish, slot, finish);
            for replace in REPLACE_TAG.find_iter(&condition[2]) {
                let from = attribute(&TEXTURE_ATTR, replace.as_str());
                let to = NEW_TEXTURE.captures(replace.as_str()).and_then(|m| m.get(1)).map(|m| m.as_str());
                let (Some(from), Some(to)) = (from, to) else { continue };
                if COMMON_PAINT.is_match(from) {
                    put(&mut slot_body, slot, &normalized(to));
                }
                if let Some(banner) = banner_texture.as_deref().filter(|banner| normalized(from) == *banner) {
                    let new_texture = normalized(to);
                    if new_texture != banner {
                        put(&mut banner_to, slot, &new_texture);
                    }
                }
            }
        }
        let mut seen: Vec<&str> = Vec::new();
        let mut ids: Vec<i32> = Vec::new();
        for (key, _) in names.iter().chain(default_finish.iter()) {
            if !seen.contains(&key.as_str()) {
                seen.push(key);
                ids.push(parse_int(key)?);
            }
        }
        ids.sort();
        let get = |list: &[(String, String)], key: &str| list.iter().find(|(k, _)| k == key).map(|(_, v)| v.clone());
        let mut livery_slots = Vec::new();
        for id in ids {
            let key = id.to_string();
            livery_slots.push(Json::Obj(
                JsonObject::new()
                    .with("id", id)
                    .with("name", get(&names, &key).filter(|name| !name.is_empty()).unwrap_or_else(|| format!("Livery {id}")))
                    .with("finish", get(&default_finish, &key).unwrap_or_else(|| "Default".to_owned()))
                    .with("texture", get(&slot_body, &key))
                    .with("bannerLocked", banner_to.iter().any(|(k, _)| *k == key)),
            ));
        }
        let overrides_file = OVERRIDES_FILE.captures(text).map(|m| m[1].to_owned());
        Ok(Rcf { base, slots, livery_slots, overrides_file, replace_tags })
    }

    /// `GetOverrides(dir, id)`: which livery slots does the player's own overrides .xml replace already? (reads only
    /// that text file)
    pub fn get_overrides(&self, dir: &str, id: &str) -> PbResult<Vec<JsonObject>> {
        let mut result = Vec::new();
        let Some(car) = self.list_cars(dir)?.into_iter().find(|c| c.id == id) else { return Ok(result) };
        let folder_path = combine_all(&[dir, "Vehicles", "Textures", "CustomLiveries", "Overrides", &car.folder]);
        let mut xml_path = combine(&folder_path, &format!("{}.xml", car.folder));
        if !util::file_exists(&xml_path) {
            let other_xml = if util::dir_exists(&folder_path) {
                util::get_files(&folder_path, Some(".xml"))?.into_iter().find(|f| !DIST_XML.is_match(file_name(f)))
            } else {
                None
            };
            match other_xml {
                Some(path) => xml_path = path,
                None => return Ok(result),
            }
        }
        let text = util::read_all_text(&xml_path)?;
        let text = COMMENT.replace_all(&text, "");
        for tag in OVERRIDE_TAG.captures_iter(&text) {
            let attributes = &tag[1];
            let Some(slot) = OVERRIDE_ID.captures(attributes) else { continue };
            let value = |pattern: &Regex| pattern.captures(attributes).map_or(String::new(), |m| m[1].to_owned());
            result.push(JsonObject::new().with("id", parse_int(&slot[1])?).with("name", value(&OVERRIDE_NAME)).with("base", value(&OVERRIDE_BASE)));
        }
        Ok(result)
    }

}

fn put(list: &mut Vec<(String, String)>, key: &str, value: &str) {
    match list.iter_mut().find(|(k, _)| k == key) {
        Some(slot) => slot.1 = value.to_owned(),
        None => list.push((key.to_owned(), value.to_owned())),
    }
}
