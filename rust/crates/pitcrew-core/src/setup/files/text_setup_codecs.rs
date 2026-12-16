//! Port of `Setup/Files/TextSetupCodecs.cs`.
//!
//! The three plain-text formats: AC's ini, LMU's svm and RBR's lsp. Read as Latin-1, so a character is a byte: the
//! file is walked as bytes here, and a place in the text is a place in the file.

use super::setup_file::{format_error, SetupFormat, SetupFormatError, SetupValue, SetupValueKind};
use super::setup_files;
use crate::championship::dotnet::{ignore_case_key, is_letter_or_digit, to_upper_invariant};
use crate::setup::setup_file_reader;
use crate::setup::setup_model::{Axle, SetupParam};
use crate::setup::text::is_plain_number;
use std::collections::HashMap;

/// A number as these files write one: a sign, digits with a decimal point, an exponent.
pub(crate) fn is_number(s: &str) -> bool {
    is_plain_number(s.as_bytes())
}

fn latin1(bytes: &[u8]) -> String {
    bytes.iter().map(|b| *b as char).collect()
}

/// `char.IsWhiteSpace` for a Latin-1 character.
fn is_white(b: u8) -> bool {
    matches!(b, 0x09..=0x0d | 0x20 | 0x85 | 0xa0)
}

fn trim_start(b: &[u8]) -> &[u8] {
    let lead = b.iter().take_while(|c| is_white(**c)).count();
    &b[lead..]
}

fn trim_end(b: &[u8]) -> &[u8] {
    let tail = b.iter().rev().take_while(|c| is_white(**c)).count();
    &b[..b.len() - tail]
}

fn trim(b: &[u8]) -> &[u8] {
    trim_end(trim_start(b))
}

fn find(haystack: &[u8], needle: &[u8], from: usize) -> Option<usize> {
    if from > haystack.len() {
        return None;
    }
    haystack[from..].windows(needle.len()).position(|w| w == needle).map(|at| at + from)
}

/// The lines of the file with where each starts; the line has no line break.
fn lines(text: &[u8]) -> Vec<(usize, &[u8])> {
    let mut lines = Vec::new();
    let mut i = 0;
    while i < text.len() {
        let nl = text[i..].iter().position(|b| *b == b'\n').map(|at| at + i);
        let end = nl.unwrap_or(text.len());
        let mut len = end - i;
        if len > 0 && text[end - 1] == b'\r' {
            len -= 1;
        }
        lines.push((i, &text[i..i + len]));
        i = nl.map_or(text.len(), |nl| nl + 1);
    }
    lines
}

/// The file is text: RaceRoom's .svm is encrypted, AMS2's .vts too; what is not text is refused rather than misread.
pub(crate) fn check_text(data: &[u8], format: SetupFormat) -> Result<(), SetupFormatError> {
    let start = if data.starts_with(&[0xEF, 0xBB, 0xBF]) { 3 } else { 0 };
    // RBR pads some of its files with NUL bytes after the last bracket; those are not part of the text.
    let mut end = data.len();
    while end > start && data[end - 1] == 0 {
        end -= 1;
    }
    let odd = data[start..end].iter().filter(|b| **b < 0x09 || (**b > 0x0d && **b < 0x20)).count();
    if odd > 0 {
        return format_error(format!(
            "{}: this file is not text (encrypted or binary); it cannot be read.",
            setup_files::game_name(format)
        ));
    }
    Ok(())
}

/// A key that is new keeps its name; one that repeats gets `#2`, `#3`.
fn unique(seen: &mut HashMap<String, i32>, key: String) -> String {
    let n = seen.entry(ignore_case_key(&key)).or_insert(0);
    *n += 1;
    if *n == 1 {
        key
    } else {
        format!("{key}#{n}")
    }
}

fn kind_of(raw: &str) -> SetupValueKind {
    if is_number(raw) {
        SetupValueKind::Number
    } else {
        SetupValueKind::Text
    }
}

// ---- Assetto Corsa ---------------------------------------------------------------------------------------------------

pub(crate) fn read_ac_ini(data: &[u8]) -> Result<Vec<SetupValue>, SetupFormatError> {
    check_text(data, SetupFormat::AcIni)?;
    let mut values = Vec::new();
    let mut seen = HashMap::new();
    let mut section = String::new();
    for (start, line) in lines(data) {
        let t = trim(line);
        if t.first() == Some(&b'[') && t.last() == Some(&b']') && t.len() >= 2 {
            section = latin1(trim(&t[1..t.len() - 1]));
            continue;
        }
        if t.is_empty() || t[0] == b';' || t[0] == b'#' {
            continue;
        }
        let Some(eq) = line.iter().position(|b| *b == b'=') else { continue };
        let name = latin1(trim(&line[..eq]));
        let mut v_start = eq + 1;
        while v_start < line.len() && line[v_start] == b' ' {
            v_start += 1;
        }
        let mut v_end = line.len();
        while v_end > v_start && is_white(line[v_end - 1]) {
            v_end -= 1;
        }
        let raw = latin1(&line[v_start..v_end]);

        // [CAMBER_LF] VALUE=-27: the section is the setting. Other keys ([CAR] MODEL=) keep both names.
        let is_value = name.eq_ignore_ascii_case("VALUE");
        let key = if is_value { section.clone() } else { format!("{section}/{name}") };
        let upper = to_upper_invariant(&section);
        let kind = kind_of(&raw);
        values.push(SetupValue {
            param: if is_value { setup_file_reader::ac_param(&upper) } else { None },
            axle: if is_value { ac_axle(&upper) } else { Axle::Both },
            ..SetupValue::at(unique(&mut seen, key), raw, kind, start + v_start, v_end - v_start)
        });
    }
    Ok(values)
}

fn ac_axle(s: &str) -> Axle {
    if s.ends_with("_LF") || s.ends_with("_RF") || s.ends_with("_FRONT") || s == "WING_1" {
        Axle::Front
    } else if s.ends_with("_LR") || s.ends_with("_RR") || s.ends_with("_REAR") || s.starts_with("WING_") {
        Axle::Rear
    } else {
        Axle::Both
    }
}

// ---- Le Mans Ultimate (rFactor 2 .svm) -------------------------------------------------------------------------------

pub(crate) fn read_svm(data: &[u8]) -> Result<Vec<SetupValue>, SetupFormatError> {
    check_text(data, SetupFormat::LmuSvm)?;
    let mut values = Vec::new();
    let mut seen = HashMap::new();
    let mut section = String::new();
    for (start, line) in lines(data) {
        let t = trim_start(line);
        let lead = line.len() - t.len();
        if t.first() == Some(&b'[') && trim_end(t).last() == Some(&b']') {
            let whole = trim(t);
            section = if whole.len() >= 2 { latin1(&whole[1..whole.len() - 1]) } else { String::new() };
            continue;
        }

        // "//FrontAntiSwaySetting=6//60 N/mm": a setting on its default. "//VEH=C:\..." and "//Note:" are comments.
        let commented = t.starts_with(b"//");
        let body_at = lead + if commented { 2 } else { 0 };
        let body = &line[body_at..];
        let Some(eq) = body.iter().position(|b| *b == b'=').filter(|eq| *eq > 0) else { continue };
        let name = latin1(trim(&body[..eq]));
        if name.is_empty() || name.chars().any(|c| !is_letter_or_digit(c) && c != '_') {
            continue;
        }
        if commented && !name.to_ascii_lowercase().ends_with("setting") {
            continue;
        }

        let v_start = eq + 1;
        let sep = find(body, b"//", v_start);
        let mut v_end = sep.unwrap_or(body.len());
        while v_end > v_start && is_white(body[v_end - 1]) {
            v_end -= 1;
        }
        let raw = latin1(&body[v_start..v_end]);
        let shown = sep.map(|sep| latin1(trim(&body[sep + 2..])));

        let upper = section.to_ascii_uppercase();
        let mut axle = if upper.starts_with("FRONT") {
            Axle::Front
        } else if upper.starts_with("REAR") {
            Axle::Rear
        } else if upper.ends_with("FRONT") {
            Axle::Front
        } else if upper.ends_with("REAR") {
            Axle::Rear
        } else {
            Axle::Both
        };
        let param = setup_file_reader::svm_param(&name, &mut axle);
        let key = if section.is_empty() { name } else { format!("{section}/{name}") };
        let kind = kind_of(&raw);
        values.push(SetupValue {
            shown,
            is_default: commented,
            param,
            axle: if param.is_none() { Axle::Both } else { axle },
            comment_start: if commented { Some(start + lead) } else { None },
            shown_start: sep.map(|_| start + body_at + v_end),
            shown_length: if sep.is_some() { body.len() - v_end } else { 0 },
            ..SetupValue::at(unique(&mut seen, key), raw, kind, start + body_at + v_start, v_end - v_start)
        });
    }
    Ok(values)
}

// ---- Richard Burns Rally (.lsp) --------------------------------------------------------------------------------------

#[derive(Clone, Copy, PartialEq, Eq)]
enum Tok {
    Open,
    Close,
    Str,
    Word,
}

pub(crate) fn read_lsp(data: &[u8]) -> Result<Vec<SetupValue>, SetupFormatError> {
    check_text(data, SetupFormat::RbrLsp)?;
    let text = data;
    let mut toks: Vec<(Tok, usize, usize)> = Vec::new();
    let mut i = 0;
    while i < text.len() {
        let c = text[i];
        if is_white(c) {
            i += 1;
            continue;
        }
        if c == b'(' {
            toks.push((Tok::Open, i, 1));
            i += 1;
            continue;
        }
        if c == b')' {
            toks.push((Tok::Close, i, 1));
            i += 1;
            continue;
        }
        if c == b'"' {
            let Some(end) = find(text, b"\"", i + 1) else {
                return format_error("Richard Burns Rally: a quote is not closed.");
            };
            toks.push((Tok::Str, i, end - i + 1));
            i = end + 1;
            continue;
        }
        let s = i;
        while i < text.len() && !is_white(text[i]) && !matches!(text[i], b'(' | b')' | b'"') {
            i += 1;
        }
        toks.push((Tok::Word, s, i - s));
    }

    let mut values = Vec::new();
    let mut seen = HashMap::new();
    let mut stack: Vec<Option<String>> = Vec::new();
    let mut closed_top = false;
    let word = |k: usize| latin1(&text[toks[k].1..toks[k].1 + toks[k].2]);
    let mut k = 0;
    while k < toks.len() {
        let (kind, _, _) = toks[k];
        if kind == Tok::Open {
            // "Drive (":-D" ...)": the word before the bracket names the section.
            let name = if k > 0 && toks[k - 1].0 == Tok::Word && !is_number(&word(k - 1)) { Some(word(k - 1)) } else { None };
            stack.push(name);
            k += 1;
            continue;
        }
        if kind == Tok::Close {
            if stack.is_empty() {
                // Some setups end in one ")" too many ("))        )"); the game reads them, so the setup is complete.
                if closed_top {
                    break;
                }
                return format_error("Richard Burns Rally: a bracket closes that was never opened.");
            }
            stack.pop();
            if stack.is_empty() {
                closed_top = true;
            }
            k += 1;
            continue;
        }
        if kind != Tok::Word || k + 1 >= toks.len() || toks[k + 1].0 != Tok::Word {
            k += 1;
            continue;
        }
        let key = word(k);
        let raw = word(k + 1);
        if is_number(&key) || !is_number(&raw) {
            k += 1;
            continue;
        }

        let mut parts: Vec<&str> = stack.iter().flatten().map(String::as_str).collect();
        parts.push(&key);
        let path = parts.join("/");
        values.push(SetupValue {
            param: rbr_param(&path),
            axle: rbr_axle(&path),
            ..SetupValue::at(unique(&mut seen, path.clone()), raw, SetupValueKind::Number, toks[k + 1].1, toks[k + 1].2)
        });
        k += 2;
    }
    if !stack.is_empty() {
        return format_error("Richard Burns Rally: a bracket is not closed.");
    }
    Ok(values)
}

fn rbr_axle(path: &str) -> Axle {
    if path.contains("LF/") || path.contains("RF/") || path.contains("/Front") {
        Axle::Front
    } else if path.contains("LB/") || path.contains("RB/") || path.contains("/Rear") {
        Axle::Rear
    } else {
        Axle::Both
    }
}

fn rbr_param(path: &str) -> Option<SetupParam> {
    let key = &path[path.rfind('/').map_or(0, |at| at + 1)..];
    if key.ends_with("RollBarStiffness") {
        return Some(SetupParam::AntiRollBar);
    }
    if key.starts_with("MaxBrakePressure") {
        return Some(SetupParam::BrakePressure);
    }
    if key.starts_with("GearId") {
        return Some(SetupParam::GearRatios);
    }
    if key == "FinalDriveId" {
        return Some(SetupParam::FinalDrive);
    }
    if path.starts_with("Wheel") {
        return match key {
            "Camber" => Some(SetupParam::Camber),
            "Toe" => Some(SetupParam::Toe),
            "Caster" => Some(SetupParam::Caster),
            _ => None,
        };
    }
    if path.starts_with("SpringDamper") {
        return match key {
            "SpringStiffness" => Some(SetupParam::Springs),
            "RideHeight" | "SpringLength" => Some(SetupParam::RideHeight),
            "BumpStopLength" | "HelperSpringLength" => Some(SetupParam::Packers),
            _ if key.starts_with("Bump") && key.contains("Fast") => Some(SetupParam::FastBump),
            _ if key.starts_with("Bump") => Some(SetupParam::SlowBump),
            _ if key.starts_with("Rebound") && key.contains("Fast") => Some(SetupParam::FastRebound),
            _ if key.starts_with("Rebound") => Some(SetupParam::SlowRebound),
            _ => None,
        };
    }
    if path.starts_with("Tyre") && key.contains("Pressure") {
        return Some(SetupParam::TyrePressure);
    }
    None
}
