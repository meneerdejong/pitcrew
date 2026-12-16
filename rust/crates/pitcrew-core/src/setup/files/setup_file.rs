//! Port of `Setup/Files/SetupFile.cs`: a setup file as the game wrote it, its values, and changing them without
//! touching the rest of the file.

use super::proto_setup_codec;
use super::setup_files;
use crate::championship::dotnet::{ignore_case_key, parse_float_invariant};
use crate::championship::json;
use crate::setup::setup_model::{named_enum, Axle, SetupParam};
use crate::setup::text::{parse_double, round_trip_f64};
use std::collections::{BTreeMap, HashMap};
use std::path::PathBuf;

named_enum! {
    /// The kinds of setup file PitCrew can read and write.
    pub enum SetupFormat {
        /// Assetto Corsa: `[SECTION]` blocks with `VALUE=`, clicks or physical units per car.
        AcIni,
        /// Assetto Corsa Competizione: JSON, every number a click of the garage list.
        AccJson,
        /// Le Mans Ultimate (rFactor 2 family): `NameSetting=step//shown`, commented when on the default.
        LmuSvm,
        /// Richard Burns Rally: a Lisp-like list of sections with key/value pairs in physical units.
        RbrLsp,
        /// BeamNG.drive vehicle configuration (.pc): JSON with parts and the tuning `vars`.
        BeamNgPc,
        /// Assetto Corsa EVO: protobuf without a published schema; values are named by their field path.
        AcEvoProto,
    }
}

named_enum! {
    pub enum SetupValueKind { Number, Text, Bool }
}

/// How a value sits in the file: plain text, a JSON string, a 4-byte float or a varint (the last two: AC EVO).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub(crate) enum ValueEncoding {
    #[default]
    Text,
    JsonString,
    Float32,
    Varint,
}

/// One value in a setup file, with where it sits in the file so it can be replaced without touching the rest.
#[derive(Debug, Clone, PartialEq)]
pub struct SetupValue {
    /// Stable name of the value inside its file: `CAMBER_LF` (AC), `basicSetup.tyres.tyrePressure[0]` (ACC),
    /// `SUSPENSION/FrontAntiSwaySetting` (LMU), `Drive/FrontDiffMaxTorque` (RBR), `vars.$camber_F` (BeamNG),
    /// `2[0].1` (AC EVO field path). A name that repeats in one section gets `#2`, `#3`.
    pub key: String,

    /// The value as the file holds it (for JSON text: without the quotes).
    pub raw: String,

    pub kind: SetupValueKind,

    /// What the game shows for it, when the file says (LMU: the part after `//`, "60 N/mm").
    pub shown: Option<String>,

    /// LMU writes a setting on its default commented out; writing it un-comments the line.
    pub is_default: bool,

    /// The setting this is in PitCrew's terms, where known.
    pub param: Option<SetupParam>,
    pub axle: Axle,

    // Where the value sits (byte offsets in the original file).
    pub(crate) start: usize,
    pub(crate) length: usize,
    /// LMU: the "//" before a commented setting.
    pub(crate) comment_start: Option<usize>,
    /// LMU: the "//shown" after the value; it is dropped when the value changes, so it cannot lie.
    pub(crate) shown_start: Option<usize>,
    pub(crate) shown_length: usize,
    /// AC EVO: the value is a 4-byte float, a varint or a JSON string.
    pub(crate) encoding: ValueEncoding,
}

impl SetupValue {
    /// A value of this kind at this place in the file; the rest as a value has it when nothing more is known.
    pub(crate) fn at(key: String, raw: String, kind: SetupValueKind, start: usize, length: usize) -> Self {
        Self {
            key,
            raw,
            kind,
            shown: None,
            is_default: false,
            param: None,
            axle: Axle::Both,
            start,
            length,
            comment_start: None,
            shown_start: None,
            shown_length: 0,
            encoding: ValueEncoding::Text,
        }
    }

    pub fn number(&self) -> Option<f64> {
        if self.kind == SetupValueKind::Number {
            parse_double(&self.raw)
        } else {
            None
        }
    }
}

impl std::fmt::Display for SetupValue {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{}={}", self.key, self.raw)?;
        if let Some(shown) = self.shown.as_deref().filter(|s| !s.is_empty()) {
            write!(f, " ({shown})")?;
        }
        if self.is_default {
            f.write_str(" [default]")?;
        }
        Ok(())
    }
}

/// A file that is not a setup PitCrew can read, or a change the file cannot hold (the C# `SetupFormatException`).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SetupFormatError(pub String);

impl std::fmt::Display for SetupFormatError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for SetupFormatError {}

pub(crate) fn format_error<T>(message: impl Into<String>) -> Result<T, SetupFormatError> {
    Err(SetupFormatError(message.into()))
}

/// A setup file as the game wrote it. Values can be read and changed; [`SetupFile::to_bytes`] gives the file back
/// with only the changed values replaced, every other byte as it was (so an unchanged file comes back identical).
#[derive(Debug, Clone, PartialEq)]
pub struct SetupFile {
    format: SetupFormat,
    original: Vec<u8>,
    values: Vec<SetupValue>,
    /// The first value of each key, the key without regard to case.
    by_key: HashMap<String, usize>,
    changes: BTreeMap<String, String>,

    pub path: Option<PathBuf>,
    pub car: String,
    pub track: String,
    pub name: String,
}

impl SetupFile {
    pub(crate) fn new(format: SetupFormat, original: Vec<u8>, values: Vec<SetupValue>) -> Self {
        let mut by_key = HashMap::new();
        for (index, v) in values.iter().enumerate() {
            by_key.entry(ignore_case_key(&v.key)).or_insert(index);
        }
        Self {
            format,
            original,
            values,
            by_key,
            changes: BTreeMap::new(),
            path: None,
            car: String::new(),
            track: String::new(),
            name: String::new(),
        }
    }

    pub fn format(&self) -> SetupFormat {
        self.format
    }

    pub fn game(&self) -> &'static str {
        setup_files::game_name(self.format)
    }

    pub fn values(&self) -> &[SetupValue] {
        &self.values
    }

    pub fn has_changes(&self) -> bool {
        !self.changes.is_empty()
    }

    /// The changes made, by the key of the value.
    pub fn changes(&self) -> &BTreeMap<String, String> {
        &self.changes
    }

    pub fn find(&self, key: &str) -> Option<&SetupValue> {
        self.by_key.get(&ignore_case_key(key)).map(|index| &self.values[*index])
    }

    /// The value now: the change when there is one, otherwise what the file holds.
    pub fn get(&self, key: &str) -> Option<&str> {
        let v = self.find(key)?;
        Some(self.changes.get(&v.key).unwrap_or(&v.raw))
    }

    /// The values of one PitCrew setting (all wheels / axles), for Carlo.
    pub fn of(&self, p: SetupParam) -> impl Iterator<Item = &SetupValue> {
        self.values.iter().filter(move |v| v.param == Some(p))
    }

    /// Change a value to a number (written the shortest way that reads back the same).
    pub fn set_number(&mut self, key: &str, value: f64) -> Result<(), SetupFormatError> {
        self.set(key, &round_trip_f64(value))
    }

    /// Change a value. Checked now: an unknown name, or a number where the file has text, is an error.
    pub fn set(&mut self, key: &str, raw: &str) -> Result<(), SetupFormatError> {
        let Some(v) = self.find(key) else {
            return format_error(format!("{}: no value '{key}' in this setup.", self.game()));
        };
        check(self.format, v, raw)?;
        let key = v.key.clone();
        let as_in_the_file = raw == v.raw && !v.is_default;
        if as_in_the_file {
            self.changes.remove(&key);
        } else {
            self.changes.insert(key, raw.to_owned());
        }
        Ok(())
    }

    pub fn reset(&mut self) {
        self.changes.clear();
    }

    /// The file with its changes: only the changed values replaced.
    pub fn to_bytes(&self) -> Result<Vec<u8>, SetupFormatError> {
        if self.changes.is_empty() {
            return Ok(self.original.clone());
        }
        apply(&self.original, self, &self.changes)
    }

    pub fn original_bytes(&self) -> &[u8] {
        &self.original
    }
}

fn check(format: SetupFormat, v: &SetupValue, raw: &str) -> Result<(), SetupFormatError> {
    if v.kind == SetupValueKind::Number {
        let Some(d) = parse_double(raw).filter(|d| d.is_finite()) else {
            return format_error(format!("{}: '{raw}' is not a number.", v.key));
        };
        // A whole-number setting (a click, a step) stays whole: the game would not read "3.5" as a step.
        let was_whole = !v.raw.contains('.') && !v.raw.contains(['e', 'E']);
        if was_whole && v.encoding != ValueEncoding::Float32 && d != d.floor() {
            return format_error(format!("{}: '{raw}' must be a whole number (it is a step or a click).", v.key));
        }
        if v.encoding == ValueEncoding::Varint && d < 0.0 {
            return format_error(format!("{}: '{raw}' cannot be negative.", v.key));
        }
    } else if v.kind == SetupValueKind::Bool && raw != "true" && raw != "false" {
        return format_error(format!("{}: '{raw}' must be true or false.", v.key));
    }

    if v.encoding == ValueEncoding::Text
        && (raw.chars().any(|c| c > '\u{7e}' || c < '\u{20}') || raw.contains("//") || raw.contains('\n'))
    {
        return format_error(format!("{}: '{raw}' has characters this file cannot hold.", v.key));
    }
    if format == SetupFormat::RbrLsp && raw.chars().any(|c| c.is_whitespace() || matches!(c, '(' | ')' | '"')) {
        return format_error(format!("{}: '{raw}' cannot hold spaces or brackets.", v.key));
    }
    Ok(())
}

/// Replaces values in the original bytes: the edits in the order they sit in the file, the bytes between them as
/// they were.
fn apply(original: &[u8], file: &SetupFile, changes: &BTreeMap<String, String>) -> Result<Vec<u8>, SetupFormatError> {
    let mut edits: Vec<(usize, usize, Vec<u8>)> = Vec::new();
    for (key, raw) in changes {
        let v = file.find(key).expect("a change is of a value of this file");
        edits.push((v.start, v.length, encode(v, raw)?));
        if let Some(comment) = v.comment_start {
            edits.push((comment, 2, Vec::new()));
        }
        if let Some(shown) = v.shown_start {
            edits.push((shown, v.shown_length, Vec::new()));
        }
    }
    edits.sort_by_key(|e| e.0);
    for i in 1..edits.len() {
        if edits[i].0 < edits[i - 1].0 + edits[i - 1].1 {
            return format_error("Two changes overlap in the file.");
        }
    }

    let mut out = Vec::with_capacity(original.len() + 64);
    let mut at = 0;
    for (start, length, with) in &edits {
        out.extend_from_slice(&original[at..*start]);
        out.extend_from_slice(with);
        at = start + length;
    }
    out.extend_from_slice(&original[at..]);
    Ok(out)
}

fn encode(v: &SetupValue, raw: &str) -> Result<Vec<u8>, SetupFormatError> {
    match v.encoding {
        ValueEncoding::Float32 => match parse_float_invariant(raw) {
            Some(value) => Ok(value.to_le_bytes().to_vec()),
            None => format_error(format!("{}: '{raw}' is not a number.", v.key)),
        },
        ValueEncoding::Varint => {
            let whole = raw.split('.').next().unwrap_or("").trim().trim_start_matches('+');
            let Ok(value) = whole.parse::<u64>() else {
                return format_error(format!("{}: '{raw}' is not a whole number.", v.key));
            };
            let bytes = proto_setup_codec::varint(value);
            // A longer or shorter varint would shift every length around it; AC EVO's values are floats, so this is
            // rare.
            if bytes.len() != v.length {
                return format_error(format!("{}: {raw} does not fit in the {} bytes the file has for it.", v.key, v.length));
            }
            Ok(bytes)
        }
        ValueEncoding::JsonString => Ok(json::to_string(raw).into_bytes()),
        ValueEncoding::Text => {
            let text = if v.kind == SetupValueKind::Number {
                match parse_double(raw) {
                    Some(value) => round_trip_f64(value),
                    None => return format_error(format!("{}: '{raw}' is not a number.", v.key)),
                }
            } else {
                raw.to_owned()
            };
            // Latin-1: a character is a byte (the check let nothing else through).
            Ok(text.chars().map(|c| if (c as u32) < 256 { c as u8 } else { b'?' }).collect())
        }
    }
}
