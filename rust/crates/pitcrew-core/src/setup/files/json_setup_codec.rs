//! Port of `Setup/Files/JsonSetupCodec.cs`.
//!
//! ACC's setups and BeamNG's vehicle configurations are JSON. Every number, text and true/false becomes a value named
//! by its path (`advancedSetup.dampers.bumpSlow[2]`), with its byte position, so a change replaces just that token
//! and the game's own layout (tabs, key order, number spelling) stays.
//!
//! The C# walks the file with `Utf8JsonReader` (comments skipped, trailing commas allowed); here a reader of the same
//! strictness gives the tokens with their places.

use super::setup_file::{format_error, SetupFormat, SetupFormatError, SetupValue, SetupValueKind, ValueEncoding};
use super::setup_files;
use crate::setup::setup_model::{Axle, SetupParam};
use crate::setup::text::parse_int;

/// As deep as `Utf8JsonReader` goes by default.
const MAX_DEPTH: usize = 64;

enum Token {
    PropertyName(String),
    Start { array: bool },
    End,
    /// A number, text or true/false: where the token starts, how long it is in the file, and its value (text
    /// without its quotes and escapes).
    Value { kind: SetupValueKind, start: usize, length: usize, raw: String },
    Null,
}

struct Reader<'a> {
    b: &'a [u8],
    i: usize,
    tokens: Vec<Token>,
}

impl Reader<'_> {
    fn peek(&self) -> Option<u8> {
        self.b.get(self.i).copied()
    }

    /// White space and comments (`// ...` to the end of the line, `/* ... */`).
    fn skip(&mut self) -> Result<(), String> {
        loop {
            match self.peek() {
                Some(b' ' | b'\t' | b'\n' | b'\r') => self.i += 1,
                Some(b'/') => match self.b.get(self.i + 1) {
                    Some(b'/') => {
                        self.i += 2;
                        while !matches!(self.peek(), None | Some(b'\n' | b'\r')) {
                            self.i += 1;
                        }
                    }
                    Some(b'*') => {
                        let Some(end) = self.b[self.i + 2..].windows(2).position(|w| w == b"*/") else {
                            return Err("a comment is not closed".to_owned());
                        };
                        self.i += 2 + end + 2;
                    }
                    _ => return Err(format!("'/' is not expected at byte {}", self.i)),
                },
                _ => return Ok(()),
            }
        }
    }

    fn unexpected<T>(&self) -> Result<T, String> {
        match self.peek() {
            Some(c) => Err(format!("'{}' is not expected at byte {}", c as char, self.i)),
            None => Err("the file ends in the middle of a value".to_owned()),
        }
    }

    fn value(&mut self, depth: usize) -> Result<(), String> {
        match self.peek() {
            Some(b'{') => {
                if depth >= MAX_DEPTH {
                    return Err(format!("deeper than {MAX_DEPTH} levels"));
                }
                self.i += 1;
                self.tokens.push(Token::Start { array: false });
                self.skip()?;
                loop {
                    match self.peek() {
                        Some(b'}') => break,
                        Some(b'"') => {}
                        _ => return self.unexpected(),
                    }
                    let (_, _, name) = self.string()?;
                    self.tokens.push(Token::PropertyName(name));
                    self.skip()?;
                    if self.peek() != Some(b':') {
                        return self.unexpected();
                    }
                    self.i += 1;
                    self.skip()?;
                    self.value(depth + 1)?;
                    self.skip()?;
                    match self.peek() {
                        Some(b',') => {
                            self.i += 1;
                            self.skip()?; // a comma before the closing bracket is allowed
                        }
                        Some(b'}') => break,
                        _ => return self.unexpected(),
                    }
                }
                self.i += 1;
                self.tokens.push(Token::End);
                Ok(())
            }
            Some(b'[') => {
                if depth >= MAX_DEPTH {
                    return Err(format!("deeper than {MAX_DEPTH} levels"));
                }
                self.i += 1;
                self.tokens.push(Token::Start { array: true });
                self.skip()?;
                loop {
                    if self.peek() == Some(b']') {
                        break;
                    }
                    self.value(depth + 1)?;
                    self.skip()?;
                    match self.peek() {
                        Some(b',') => {
                            self.i += 1;
                            self.skip()?;
                        }
                        Some(b']') => break,
                        _ => return self.unexpected(),
                    }
                }
                self.i += 1;
                self.tokens.push(Token::End);
                Ok(())
            }
            Some(b'"') => {
                let (start, length, raw) = self.string()?;
                self.tokens.push(Token::Value { kind: SetupValueKind::Text, start, length, raw });
                Ok(())
            }
            Some(b'-' | b'0'..=b'9') => self.number(),
            Some(b't') => self.literal("true", Some(SetupValueKind::Bool)),
            Some(b'f') => self.literal("false", Some(SetupValueKind::Bool)),
            Some(b'n') => self.literal("null", None),
            _ => self.unexpected(),
        }
    }

    /// After a number or a word comes white space, a comma, a closing bracket, a comment or the end.
    fn at_delimiter(&self) -> bool {
        matches!(self.peek(), None | Some(b' ' | b'\t' | b'\n' | b'\r' | b',' | b'}' | b']' | b'/'))
    }

    fn literal(&mut self, word: &str, kind: Option<SetupValueKind>) -> Result<(), String> {
        if !self.b[self.i..].starts_with(word.as_bytes()) {
            return self.unexpected();
        }
        let start = self.i;
        self.i += word.len();
        if !self.at_delimiter() {
            return self.unexpected();
        }
        self.tokens.push(match kind {
            Some(kind) => Token::Value { kind, start, length: word.len(), raw: word.to_owned() },
            None => Token::Null,
        });
        Ok(())
    }

    fn digits(&mut self) -> usize {
        let from = self.i;
        while matches!(self.peek(), Some(b'0'..=b'9')) {
            self.i += 1;
        }
        self.i - from
    }

    fn number(&mut self) -> Result<(), String> {
        let start = self.i;
        if self.peek() == Some(b'-') {
            self.i += 1;
        }
        match self.peek() {
            Some(b'0') => self.i += 1,
            Some(b'1'..=b'9') => {
                self.digits();
            }
            _ => return self.unexpected(),
        }
        if self.peek() == Some(b'.') {
            self.i += 1;
            if self.digits() == 0 {
                return self.unexpected();
            }
        }
        if matches!(self.peek(), Some(b'e' | b'E')) {
            self.i += 1;
            if matches!(self.peek(), Some(b'+' | b'-')) {
                self.i += 1;
            }
            if self.digits() == 0 {
                return self.unexpected();
            }
        }
        if !self.at_delimiter() {
            return self.unexpected();
        }
        let raw = String::from_utf8_lossy(&self.b[start..self.i]).into_owned();
        self.tokens.push(Token::Value { kind: SetupValueKind::Number, start, length: self.i - start, raw });
        Ok(())
    }

    fn hex4(&mut self) -> Result<u32, String> {
        let text = self.b.get(self.i..self.i + 4).and_then(|h| std::str::from_utf8(h).ok());
        let unit = text.filter(|t| t.bytes().all(|b| b.is_ascii_hexdigit())).and_then(|t| u32::from_str_radix(t, 16).ok());
        match unit {
            Some(unit) => {
                self.i += 4;
                Ok(unit)
            }
            None => Err(format!("a \\u escape at byte {} is not four hex digits", self.i)),
        }
    }

    /// A text between quotes: where it starts (the quote), its length in the file with both quotes, and what it
    /// says.
    fn string(&mut self) -> Result<(usize, usize, String), String> {
        let start = self.i;
        self.i += 1;
        let mut text: Vec<u8> = Vec::new();
        loop {
            let Some(c) = self.peek() else { return Err("a text is not closed".to_owned()) };
            self.i += 1;
            match c {
                b'"' => break,
                b'\\' => {
                    let Some(escape) = self.peek() else { return Err("a text is not closed".to_owned()) };
                    self.i += 1;
                    match escape {
                        b'"' | b'\\' | b'/' => text.push(escape),
                        b'b' => text.push(8),
                        b'f' => text.push(12),
                        b'n' => text.push(b'\n'),
                        b'r' => text.push(b'\r'),
                        b't' => text.push(b'\t'),
                        b'u' => {
                            let mut unit = self.hex4()?;
                            if (0xD800..0xDC00).contains(&unit) {
                                // The first half of a pair: the second has to follow.
                                if !self.b[self.i..].starts_with(b"\\u") {
                                    return Err("half a character in a text".to_owned());
                                }
                                self.i += 2;
                                let low = self.hex4()?;
                                if !(0xDC00..0xE000).contains(&low) {
                                    return Err("half a character in a text".to_owned());
                                }
                                unit = 0x10000 + ((unit - 0xD800) << 10) + (low - 0xDC00);
                            }
                            let Some(ch) = char::from_u32(unit) else { return Err("half a character in a text".to_owned()) };
                            let mut buffer = [0u8; 4];
                            text.extend_from_slice(ch.encode_utf8(&mut buffer).as_bytes());
                        }
                        _ => return Err(format!("'\\{}' is no escape in a text", escape as char)),
                    }
                }
                0..=0x1f => return Err(format!("a control character in a text at byte {}", self.i - 1)),
                _ => text.push(c),
            }
        }
        match String::from_utf8(text) {
            Ok(text) => Ok((start, self.i - start, text)),
            Err(_) => Err("a text is not UTF-8".to_owned()),
        }
    }
}

fn tokens(data: &[u8]) -> Result<Vec<Token>, String> {
    let mut reader = Reader { b: data, i: 0, tokens: Vec::new() };
    reader.skip()?;
    if reader.peek().is_none() {
        return Err("the file holds no JSON".to_owned());
    }
    reader.value(0)?;
    reader.skip()?;
    if reader.peek().is_some() {
        return reader.unexpected();
    }
    Ok(reader.tokens)
}

pub(crate) fn read(data: &[u8], format: SetupFormat) -> Result<Vec<SetupValue>, SetupFormatError> {
    // A byte-order mark is not JSON; skip it and keep the offsets in the whole file.
    let bom = if data.starts_with(&[0xEF, 0xBB, 0xBF]) { 3 } else { 0 };
    let tokens = match tokens(&data[bom..]) {
        Ok(tokens) => tokens,
        Err(message) => {
            return format_error(format!("{}: the file is not valid JSON ({message}).", setup_files::game_name(format)));
        }
    };
    let mut values = Vec::new();
    // One frame per open object or array: its path, and for an array the next index.
    let mut frames: Vec<(String, bool, usize)> = Vec::new();
    let mut property: Option<String> = None;

    fn here(frames: &mut [(String, bool, usize)], property: &Option<String>) -> String {
        let Some(f) = frames.last_mut() else { return String::new() };
        if f.1 {
            f.2 += 1;
            return format!("{}[{}]", f.0, f.2 - 1);
        }
        let p = property.as_deref().unwrap_or("");
        if f.0.is_empty() {
            p.to_owned()
        } else {
            format!("{}.{p}", f.0)
        }
    }

    for token in tokens {
        match token {
            Token::PropertyName(name) => property = Some(name),
            Token::Start { array } => {
                let path = here(&mut frames, &property);
                frames.push((path, array, 0));
            }
            Token::End => {
                frames.pop();
            }
            Token::Value { kind, start, length, raw } => {
                let path = here(&mut frames, &property);
                let (param, axle) = if format == SetupFormat::AccJson { acc_param(&path) } else { (None, Axle::Both) };
                values.push(SetupValue {
                    param,
                    axle,
                    encoding: if kind == SetupValueKind::Text { ValueEncoding::JsonString } else { ValueEncoding::Text },
                    ..SetupValue::at(path, raw, kind, bom + start, length)
                });
            }
            Token::Null => {}
        }
    }
    Ok(values)
}

/// ACC's names to ours. Arrays of four run LF, RF, LR, RR; brakeDuct is [front, rear]. The numbers are clicks of the
/// garage list, not pressures or degrees: what a click is worth differs per car.
fn acc_param(path: &str) -> (Option<SetupParam>, Axle) {
    let leaf = &path[path.rfind('.').map_or(0, |dot| dot + 1)..];
    let bracket = leaf.find('[');
    let index = match bracket {
        None => -1,
        Some(bracket) => {
            let close = leaf.find(']').filter(|close| *close > bracket);
            match close.and_then(|close| parse_int(&leaf[bracket + 1..close])) {
                Some(index) => index,
                None => return (None, Axle::Both),
            }
        }
    };
    let name = &leaf[..bracket.unwrap_or(leaf.len())];
    // The pit stops repeat the tyre block; those are not the car's setup.
    if path.contains("pitStrategy") {
        return (None, Axle::Both);
    }

    let four_wheels = match index {
        0 | 1 => Axle::Front,
        2 | 3 => Axle::Rear,
        _ => Axle::Both,
    };
    match name {
        "tyrePressure" => (Some(SetupParam::TyrePressure), four_wheels),
        "camber" => (Some(SetupParam::Camber), four_wheels),
        "toe" => (Some(SetupParam::Toe), four_wheels),
        "casterLF" | "casterRF" => (Some(SetupParam::Caster), Axle::Front),
        "tC1" => (Some(SetupParam::TractionControl), Axle::Both),
        "abs" => (Some(SetupParam::Abs), Axle::Both),
        "eCUMap" => (Some(SetupParam::EngineMap), Axle::Both),
        "aRBFront" => (Some(SetupParam::AntiRollBar), Axle::Front),
        "aRBRear" => (Some(SetupParam::AntiRollBar), Axle::Rear),
        "wheelRate" => (Some(SetupParam::Springs), four_wheels),
        "bumpStopWindow" => (Some(SetupParam::Packers), four_wheels),
        "brakeTorque" => (Some(SetupParam::BrakePressure), Axle::Both),
        "brakeBias" => (Some(SetupParam::BrakeBias), Axle::Both),
        "bumpSlow" => (Some(SetupParam::SlowBump), four_wheels),
        "bumpFast" => (Some(SetupParam::FastBump), four_wheels),
        "reboundSlow" => (Some(SetupParam::SlowRebound), four_wheels),
        "reboundFast" => (Some(SetupParam::FastRebound), four_wheels),
        "rideHeight" => (Some(SetupParam::RideHeight), Axle::Both),
        "splitter" => (Some(SetupParam::FrontWing), Axle::Front),
        "rearWing" => (Some(SetupParam::RearWing), Axle::Rear),
        "brakeDuct" => (
            Some(SetupParam::BrakeDucts),
            match index {
                0 => Axle::Front,
                1 => Axle::Rear,
                _ => Axle::Both,
            },
        ),
        "preload" => (Some(SetupParam::DiffPreload), Axle::Both),
        _ => (None, Axle::Both),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn keys(text: &str) -> Vec<String> {
        read(text.as_bytes(), SetupFormat::BeamNgPc).unwrap().iter().map(|v| format!("{}={}", v.key, v.raw)).collect()
    }

    #[test]
    fn values_are_named_by_their_path() {
        assert_eq!(
            keys(r#"{"a": 1, "b": {"c": [true, "x", null, [2.5e3, {"d": false}]], "": -0.5}, "e": []}"#),
            ["a=1", "b.c[0]=true", "b.c[1]=x", "b.c[2][0]=2.5e3", "b.c[2][1].d=false", "b.=-0.5"],
            "a null is no value and takes no number in its list, as in the C#"
        );
        assert_eq!(keys("7"), ["=7"], "a file that is one value has no path");
        assert_eq!(keys(r#"[1, [2], {"a": 3}]"#), ["[0]=1", "[1][0]=2", "[2].a=3"]);
    }

    #[test]
    fn comments_trailing_commas_and_escapes_are_read_as_the_csharp_reads_them() {
        let text = "\u{feff}// a setup\n{ /* tyres */ \"p\": [1, 2,], \"n\": \"a\\\"b\\u00e9\\ud83d\\ude00\\n\", }";
        let values = read(text.as_bytes(), SetupFormat::BeamNgPc).unwrap();
        assert_eq!(values.len(), 3);
        assert_eq!(values[2].raw, "a\"b\u{e9}\u{1f600}\n");
        assert_eq!(values[2].kind, SetupValueKind::Text);
        // The place of a text is its token with both quotes; of a number its digits.
        let bytes = text.as_bytes();
        assert_eq!(&bytes[values[0].start..values[0].start + values[0].length], b"1");
        let token = &bytes[values[2].start..values[2].start + values[2].length];
        assert!(token.starts_with(b"\"a\\\"b") && token.ends_with(b"\\n\""));
    }

    #[test]
    fn what_is_not_json_is_refused() {
        for text in [
            "", "   ", "{", "[1, 2", "{\"a\" 1}", "{\"a\": }", "{a: 1}", "[1 2]", "01", "1.", "-", "1e", "tru", "truex",
            "\"abc", "\"a\\x\"", "\"a\\u12\"", "\"\\ud83d\"", "\"a\tb\"", "{} {}", "[1,,2]", "{,}", "/* open", "nul",
            "{\"a\": 1} x", "[1]]", "+1", ".5",
        ] {
            let result = read(text.as_bytes(), SetupFormat::AccJson);
            let message = result.expect_err(text).0;
            assert!(message.starts_with("Assetto Corsa Competizione: the file is not valid JSON ("), "{text}: {message}");
        }
        let deep = format!("{}1{}", "[".repeat(65), "]".repeat(65));
        assert!(read(deep.as_bytes(), SetupFormat::AccJson).is_err());
        let deep_enough = format!("{}1{}", "[".repeat(64), "]".repeat(64));
        assert!(read(deep_enough.as_bytes(), SetupFormat::AccJson).is_ok());
    }

    #[test]
    fn accs_names_become_settings() {
        let p = |path: &str| acc_param(path);
        assert_eq!(p("basicSetup.tyres.tyrePressure[1]"), (Some(SetupParam::TyrePressure), Axle::Front));
        assert_eq!(p("basicSetup.tyres.tyrePressure[3]"), (Some(SetupParam::TyrePressure), Axle::Rear));
        assert_eq!(p("advancedSetup.aeroBalance.brakeDuct[0]"), (Some(SetupParam::BrakeDucts), Axle::Front));
        assert_eq!(p("advancedSetup.aeroBalance.brakeDuct[1]"), (Some(SetupParam::BrakeDucts), Axle::Rear));
        assert_eq!(p("advancedSetup.aeroBalance.rideHeight[0]"), (Some(SetupParam::RideHeight), Axle::Both));
        assert_eq!(p("advancedSetup.mechanicalBalance.aRBRear"), (Some(SetupParam::AntiRollBar), Axle::Rear));
        assert_eq!(p("basicSetup.electronics.tC1"), (Some(SetupParam::TractionControl), Axle::Both));
        assert_eq!(p("basicSetup.alignment.casterLF"), (Some(SetupParam::Caster), Axle::Front));
        assert_eq!(p("basicSetup.strategy.pitStrategy[0].tyres.tyrePressure[0]"), (None, Axle::Both));
        assert_eq!(p("carName"), (None, Axle::Both));
        assert_eq!(p("basicSetup.alignment.camber[7]"), (Some(SetupParam::Camber), Axle::Both));
    }
}
