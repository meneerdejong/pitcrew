//! The little of `System.Text.Json.Nodes` the Paint Booth uses: a JSON value that keeps the order of its properties
//! and the text of its numbers (a material copied from a game file is written back as it was read), read strictly or
//! leniently (comments and trailing commas, as BeamNG's files have them) and written as `ToJsonString` writes it,
//! with `JavaScriptEncoder.Default`'s escapes.
//!
//! `serde_json`'s own value sorts its properties and reads a number into a float, so it cannot stand in here.

use std::fmt::Write as _;

/// A `JsonNode`. A number keeps its text.
#[derive(Debug, Clone, PartialEq)]
pub enum Json {
    Null,
    Bool(bool),
    Num(String),
    Str(String),
    Arr(Vec<Json>),
    Obj(JsonObject),
}

/// A `JsonObject`: its properties in the order they were added.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct JsonObject(pub Vec<(String, Json)>);

impl JsonObject {
    pub fn new() -> Self {
        Self(Vec::new())
    }

    /// `obj[key]`: `None` for a property that is not there and for one that is `null`.
    pub fn get(&self, key: &str) -> Option<&Json> {
        self.0.iter().find(|(k, _)| k == key).map(|(_, v)| v).filter(|v| !matches!(v, Json::Null))
    }

    pub fn get_mut(&mut self, key: &str) -> Option<&mut Json> {
        self.0.iter_mut().find(|(k, _)| k == key).map(|(_, v)| v)
    }

    pub fn contains_key(&self, key: &str) -> bool {
        self.0.iter().any(|(k, _)| k == key)
    }

    /// `obj[key] = value`: a property that is there keeps its place.
    pub fn set(&mut self, key: &str, value: impl Into<Json>) {
        let value = value.into();
        match self.0.iter_mut().find(|(k, _)| k == key) {
            Some(slot) => slot.1 = value,
            None => self.0.push((key.to_owned(), value)),
        }
    }

    /// Builder form of [`set`](Self::set).
    pub fn with(mut self, key: &str, value: impl Into<Json>) -> Self {
        self.set(key, value);
        self
    }

    pub fn remove(&mut self, key: &str) {
        self.0.retain(|(k, _)| k != key);
    }

    pub fn len(&self) -> usize {
        self.0.len()
    }

    pub fn is_empty(&self) -> bool {
        self.0.is_empty()
    }

    /// A property by its name without looking at upper and lower case (`PropertyNameCaseInsensitive`); the last one
    /// in the text wins, as it does for the serializer.
    pub fn get_ignore_case(&self, key: &str) -> Option<&Json> {
        self.0.iter().rev().find(|(k, _)| super::util::eq_ignore_case(k, key)).map(|(_, v)| v)
    }

    pub fn to_json_string(&self) -> String {
        let mut out = String::new();
        write_object(&mut out, self, None, 0);
        out
    }

    pub fn to_json_indented(&self) -> String {
        let mut out = String::new();
        write_object(&mut out, self, Some(NEW_LINE), 0);
        out
    }
}

impl From<JsonObject> for Json {
    fn from(v: JsonObject) -> Self {
        Json::Obj(v)
    }
}
impl From<Vec<Json>> for Json {
    fn from(v: Vec<Json>) -> Self {
        Json::Arr(v)
    }
}
impl From<&str> for Json {
    fn from(v: &str) -> Self {
        Json::Str(v.to_owned())
    }
}
impl From<String> for Json {
    fn from(v: String) -> Self {
        Json::Str(v)
    }
}
impl From<&String> for Json {
    fn from(v: &String) -> Self {
        Json::Str(v.clone())
    }
}
impl From<bool> for Json {
    fn from(v: bool) -> Self {
        Json::Bool(v)
    }
}
impl From<i32> for Json {
    fn from(v: i32) -> Self {
        Json::Num(v.to_string())
    }
}
impl From<i64> for Json {
    fn from(v: i64) -> Self {
        Json::Num(v.to_string())
    }
}
impl From<usize> for Json {
    fn from(v: usize) -> Self {
        Json::Num(v.to_string())
    }
}
impl From<f32> for Json {
    fn from(v: f32) -> Self {
        Json::Num(dotnet_number(&format!("{v:e}"), 9))
    }
}
impl From<f64> for Json {
    fn from(v: f64) -> Self {
        Json::Num(dotnet_number(&format!("{v:e}"), 17))
    }
}
impl<T: Into<Json>> From<Option<T>> for Json {
    fn from(v: Option<T>) -> Self {
        v.map_or(Json::Null, Into::into)
    }
}

impl Json {
    pub fn as_object(&self) -> Option<&JsonObject> {
        match self {
            Json::Obj(o) => Some(o),
            _ => None,
        }
    }

    pub fn as_array(&self) -> Option<&[Json]> {
        match self {
            Json::Arr(a) => Some(a),
            _ => None,
        }
    }

    pub fn as_str(&self) -> Option<&str> {
        match self {
            Json::Str(s) => Some(s),
            _ => None,
        }
    }

    pub fn as_bool(&self) -> Option<bool> {
        match self {
            Json::Bool(b) => Some(*b),
            _ => None,
        }
    }

    /// `GetInt32`: a number written as a whole number that fits.
    pub fn as_i32(&self) -> Option<i32> {
        match self {
            Json::Num(n) => n.parse().ok(),
            _ => None,
        }
    }

    pub fn as_i64(&self) -> Option<i64> {
        match self {
            Json::Num(n) => n.parse().ok(),
            _ => None,
        }
    }

    /// `GetSingle`.
    pub fn as_f32(&self) -> Option<f32> {
        match self {
            Json::Num(n) => n.parse().ok(),
            _ => None,
        }
    }

    /// `node[key]` of an object; `None` for anything else, a missing property and a `null`.
    pub fn get(&self, key: &str) -> Option<&Json> {
        self.as_object().and_then(|o| o.get(key))
    }

    /// `JsonNode.ToString()`: a string as it is, anything else as its (indented) JSON.
    pub fn to_display_string(&self) -> String {
        match self {
            Json::Str(s) => s.clone(),
            other => other.to_json_indented(),
        }
    }

    pub fn to_json_string(&self) -> String {
        let mut out = String::new();
        write_value(&mut out, self, None, 0);
        out
    }

    pub fn to_json_indented(&self) -> String {
        let mut out = String::new();
        write_value(&mut out, self, Some(NEW_LINE), 0);
        out
    }

    /// `JsonNode.Parse(text)`: strict JSON.
    pub fn parse(text: &str) -> Result<Json, String> {
        Parser::new(text, false).document()
    }

    /// `JsonNode.Parse(text, null, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = Skip })`.
    pub fn parse_lenient(text: &str) -> Result<Json, String> {
        Parser::new(text, true).document()
    }

    /// `JsonNode.Parse(bytes)`: UTF-8, strict.
    pub fn parse_bytes(bytes: &[u8]) -> Result<Json, String> {
        let text = std::str::from_utf8(bytes).map_err(|_| "The JSON text is not valid UTF-8.".to_owned())?;
        Json::parse(text)
    }
}

/// `Environment.NewLine`, which `WriteIndented` breaks its lines with.
const NEW_LINE: &str = if cfg!(windows) { "\r\n" } else { "\n" };

fn new_line(out: &mut String, indent: Option<&str>, depth: usize) {
    if let Some(line) = indent {
        out.push_str(line);
        for _ in 0..depth {
            out.push_str("  ");
        }
    }
}

fn write_object(out: &mut String, object: &JsonObject, indent: Option<&str>, depth: usize) {
    out.push('{');
    for (i, (key, value)) in object.0.iter().enumerate() {
        if i > 0 {
            out.push(',');
        }
        new_line(out, indent, depth + 1);
        write_string(out, key);
        out.push_str(if indent.is_some() { ": " } else { ":" });
        write_value(out, value, indent, depth + 1);
    }
    if !object.0.is_empty() {
        new_line(out, indent, depth);
    }
    out.push('}');
}

fn write_value(out: &mut String, value: &Json, indent: Option<&str>, depth: usize) {
    match value {
        Json::Null => out.push_str("null"),
        Json::Bool(true) => out.push_str("true"),
        Json::Bool(false) => out.push_str("false"),
        Json::Num(n) => out.push_str(n),
        Json::Str(s) => write_string(out, s),
        Json::Arr(items) => {
            out.push('[');
            for (i, item) in items.iter().enumerate() {
                if i > 0 {
                    out.push(',');
                }
                new_line(out, indent, depth + 1);
                write_value(out, item, indent, depth + 1);
            }
            if !items.is_empty() {
                new_line(out, indent, depth);
            }
            out.push(']');
        }
        Json::Obj(object) => write_object(out, object, indent, depth),
    }
}

/// A string with the escapes of `JavaScriptEncoder.Default`: everything outside printable ASCII, and `"&'+<>` and
/// the backtick, as `\uXXXX`.
pub fn write_string(out: &mut String, text: &str) {
    out.push('"');
    for c in text.chars() {
        match c {
            '\\' => out.push_str("\\\\"),
            '\u{8}' => out.push_str("\\b"),
            '\u{c}' => out.push_str("\\f"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            ' '..='~' if !matches!(c, '"' | '&' | '\'' | '+' | '<' | '>' | '`') => out.push(c),
            _ => {
                let mut units = [0u16; 2];
                for unit in c.encode_utf16(&mut units) {
                    let _ = write!(out, "\\u{unit:04X}");
                }
            }
        }
    }
    out.push('"');
}

/// A float the way `Utf8JsonWriter` prints it: the shortest digits that read back as the same number, in scientific
/// notation when the decimal point lies more than `precision` (9 for a float, 17 for a double) digits to the right
/// or more than four to the left. `scientific` is Rust's `{:e}` of the number. (The same rule as `api::wire`, where
/// it is private.)
fn dotnet_number(scientific: &str, precision: usize) -> String {
    let (negative, body) = match scientific.strip_prefix('-') {
        Some(rest) => (true, rest),
        None => (false, scientific),
    };
    let Some((mantissa, exponent)) = body.split_once('e') else {
        return scientific.to_string();
    };
    let Ok(exponent) = exponent.parse::<i32>() else {
        return scientific.to_string();
    };
    let digits: String = mantissa.chars().filter(char::is_ascii_digit).collect();
    let mut out = String::new();
    if negative {
        out.push('-');
    }
    if digits.chars().all(|d| d == '0') {
        out.push('0');
        return out;
    }
    let point = exponent + 1;
    let count = digits.len() as i32;
    if point > precision as i32 || point < -3 {
        out.push_str(&digits[..1]);
        if count > 1 {
            out.push('.');
            out.push_str(&digits[1..]);
        }
        out.push('E');
        out.push(if exponent < 0 { '-' } else { '+' });
        out.push_str(&format!("{:02}", exponent.abs()));
    } else if point <= 0 {
        out.push_str("0.");
        out.push_str(&"0".repeat((-point) as usize));
        out.push_str(&digits);
    } else if point >= count {
        out.push_str(&digits);
        out.push_str(&"0".repeat((point - count) as usize));
    } else {
        out.push_str(&digits[..point as usize]);
        out.push('.');
        out.push_str(&digits[point as usize..]);
    }
    out
}

/// `JsonDocumentOptions.MaxDepth`'s default.
const MAX_DEPTH: usize = 64;

struct Parser<'a> {
    text: &'a str,
    bytes: &'a [u8],
    at: usize,
    lenient: bool,
}

impl<'a> Parser<'a> {
    fn new(text: &'a str, lenient: bool) -> Self {
        Self { text, bytes: text.as_bytes(), at: 0, lenient }
    }

    fn error<T>(&self, what: &str) -> Result<T, String> {
        Err(format!("{what} at position {} of the JSON text.", self.at))
    }

    fn skip(&mut self) -> Result<(), String> {
        loop {
            while matches!(self.bytes.get(self.at), Some(b' ' | b'\t' | b'\r' | b'\n')) {
                self.at += 1;
            }
            if !self.lenient || self.bytes.get(self.at) != Some(&b'/') {
                return Ok(());
            }
            match self.bytes.get(self.at + 1) {
                Some(b'/') => {
                    while !matches!(self.bytes.get(self.at), None | Some(b'\n' | b'\r')) {
                        self.at += 1;
                    }
                }
                Some(b'*') => match self.text[self.at + 2..].find("*/") {
                    Some(end) => self.at += 2 + end + 2,
                    None => return self.error("A comment without an end"),
                },
                _ => return self.error("An unexpected '/'"),
            }
        }
    }

    fn document(mut self) -> Result<Json, String> {
        self.skip()?;
        let value = self.value(0)?;
        self.skip()?;
        if self.at != self.bytes.len() {
            return self.error("Text after the JSON value");
        }
        Ok(value)
    }

    fn value(&mut self, depth: usize) -> Result<Json, String> {
        if depth > MAX_DEPTH {
            return self.error("The JSON is nested too deep");
        }
        match self.bytes.get(self.at) {
            Some(b'{') => self.object(depth),
            Some(b'[') => self.array(depth),
            Some(b'"') => Ok(Json::Str(self.string()?)),
            Some(b't') => self.word("true", Json::Bool(true)),
            Some(b'f') => self.word("false", Json::Bool(false)),
            Some(b'n') => self.word("null", Json::Null),
            Some(b'-' | b'0'..=b'9') => self.number(),
            Some(_) => self.error("An unexpected character"),
            None => self.error("The JSON text ends early"),
        }
    }

    fn word(&mut self, word: &str, value: Json) -> Result<Json, String> {
        if self.text[self.at..].starts_with(word) {
            self.at += word.len();
            Ok(value)
        } else {
            self.error("An unknown word")
        }
    }

    fn digits(&mut self) -> usize {
        let start = self.at;
        while matches!(self.bytes.get(self.at), Some(b'0'..=b'9')) {
            self.at += 1;
        }
        self.at - start
    }

    fn number(&mut self) -> Result<Json, String> {
        let start = self.at;
        if self.bytes.get(self.at) == Some(&b'-') {
            self.at += 1;
        }
        let leading_zero = self.bytes.get(self.at) == Some(&b'0');
        let whole = self.digits();
        if whole == 0 || (leading_zero && whole > 1) {
            return self.error("A number that is not JSON");
        }
        if self.bytes.get(self.at) == Some(&b'.') {
            self.at += 1;
            if self.digits() == 0 {
                return self.error("A number that is not JSON");
            }
        }
        if matches!(self.bytes.get(self.at), Some(b'e' | b'E')) {
            self.at += 1;
            if matches!(self.bytes.get(self.at), Some(b'+' | b'-')) {
                self.at += 1;
            }
            if self.digits() == 0 {
                return self.error("A number that is not JSON");
            }
        }
        Ok(Json::Num(self.text[start..self.at].to_owned()))
    }

    fn hex4(&mut self) -> Result<u16, String> {
        let digits = self.text.get(self.at..self.at + 4).filter(|d| d.bytes().all(|b| b.is_ascii_hexdigit()));
        match digits.and_then(|d| u16::from_str_radix(d, 16).ok()) {
            Some(unit) => {
                self.at += 4;
                Ok(unit)
            }
            None => self.error("A \\u escape that is not four hex digits"),
        }
    }

    fn string(&mut self) -> Result<String, String> {
        self.at += 1;
        let mut out = String::new();
        loop {
            let start = self.at;
            while !matches!(self.bytes.get(self.at), None | Some(b'"' | b'\\' | 0..=0x1F)) {
                self.at += 1;
            }
            out.push_str(&self.text[start..self.at]);
            match self.bytes.get(self.at) {
                Some(b'"') => {
                    self.at += 1;
                    return Ok(out);
                }
                Some(b'\\') => {
                    self.at += 1;
                    let escape = self.bytes.get(self.at).copied();
                    self.at += 1;
                    match escape {
                        Some(b'"') => out.push('"'),
                        Some(b'\\') => out.push('\\'),
                        Some(b'/') => out.push('/'),
                        Some(b'b') => out.push('\u{8}'),
                        Some(b'f') => out.push('\u{c}'),
                        Some(b'n') => out.push('\n'),
                        Some(b'r') => out.push('\r'),
                        Some(b't') => out.push('\t'),
                        Some(b'u') => {
                            let first = self.hex4()?;
                            let mut units = vec![first];
                            if (0xD800..0xDC00).contains(&first) && self.text[self.at..].starts_with("\\u") {
                                let back = self.at;
                                self.at += 2;
                                let second = self.hex4()?;
                                if (0xDC00..0xE000).contains(&second) {
                                    units.push(second);
                                } else {
                                    self.at = back;
                                }
                            }
                            out.push_str(&String::from_utf16_lossy(&units));
                        }
                        _ => {
                            self.at -= 1;
                            return self.error("An unknown escape");
                        }
                    }
                }
                Some(_) => return self.error("A control character in a string"),
                None => return self.error("A string without an end"),
            }
        }
    }

    fn array(&mut self, depth: usize) -> Result<Json, String> {
        self.at += 1;
        let mut items = Vec::new();
        loop {
            self.skip()?;
            if self.bytes.get(self.at) == Some(&b']') && (items.is_empty() || self.lenient) {
                self.at += 1;
                return Ok(Json::Arr(items));
            }
            items.push(self.value(depth + 1)?);
            self.skip()?;
            match self.bytes.get(self.at) {
                Some(b',') => self.at += 1,
                Some(b']') => {
                    self.at += 1;
                    return Ok(Json::Arr(items));
                }
                _ => return self.error("A ',' or ']' is missing"),
            }
            if !self.lenient {
                self.skip()?;
                if self.bytes.get(self.at) == Some(&b']') {
                    return self.error("A trailing comma");
                }
            }
        }
    }

    fn object(&mut self, depth: usize) -> Result<Json, String> {
        self.at += 1;
        let mut object = JsonObject::new();
        loop {
            self.skip()?;
            if self.bytes.get(self.at) == Some(&b'}') && (object.is_empty() || self.lenient) {
                self.at += 1;
                return Ok(Json::Obj(object));
            }
            if self.bytes.get(self.at) != Some(&b'"') {
                return self.error("A property name is missing");
            }
            let key = self.string()?;
            self.skip()?;
            if self.bytes.get(self.at) != Some(&b':') {
                return self.error("A ':' is missing");
            }
            self.at += 1;
            self.skip()?;
            let value = self.value(depth + 1)?;
            // A name that comes twice: the last value, at the first one's place
            match object.0.iter_mut().find(|(k, _)| *k == key) {
                Some(slot) => slot.1 = value,
                None => object.0.push((key, value)),
            }
            self.skip()?;
            match self.bytes.get(self.at) {
                Some(b',') => self.at += 1,
                Some(b'}') => {
                    self.at += 1;
                    return Ok(Json::Obj(object));
                }
                _ => return self.error("A ',' or '}' is missing"),
            }
            if !self.lenient {
                self.skip()?;
                if self.bytes.get(self.at) == Some(&b'}') {
                    return self.error("A trailing comma");
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_and_writes_back_what_it_read() {
        let golden: serde_json::Value = serde_json::from_str(include_str!("testdata/reference.json")).unwrap();
        let json = Json::parse(golden["jsonInput"].as_str().unwrap()).unwrap();
        assert_eq!(json.to_json_string(), golden["jsonOutput"].as_str().unwrap());
        assert_eq!(json.get("b").and_then(Json::as_i32), None);
        assert_eq!(json.get("b").and_then(Json::as_f32), Some(1.0));
        assert!(Json::parse("{\"a\":1,}").is_err());
        assert!(Json::parse("[1,]").is_err());
        assert!(Json::parse("// x\n{}").is_err());
        assert!(Json::parse("01").is_err());
        assert!(Json::parse("{} x").is_err());
    }

    #[test]
    fn lenient_as_beamng_writes() {
        let json = Json::parse_lenient("{ // name\n \"Name\": \"ETK\", /* brand */ \"Brand\": \"ETK\",\n \"list\": [1, 2,],\n}").unwrap();
        assert_eq!(json.to_json_string(), r#"{"Name":"ETK","Brand":"ETK","list":[1,2]}"#);
    }

    #[test]
    fn writes_as_dotnet() {
        let nl = NEW_LINE;
        let object = JsonObject::new()
            .with("name", "it's <a> \"b\" + \u{1F600}")
            .with("n", 3)
            .with("f", 0.85f32)
            .with("d", 0.2f64)
            .with("big", f32::MAX)
            .with("none", Json::Null)
            .with("list", vec![Json::from(1), Json::from(true)])
            .with("empty", Vec::<Json>::new());
        let golden: serde_json::Value = serde_json::from_str(include_str!("testdata/reference.json")).unwrap();
        assert_eq!(object.to_json_string(), golden["encoded"].as_str().unwrap());
        let small = JsonObject::new().with("a", vec![Json::from(1)]).with("b", JsonObject::new());
        assert_eq!(small.to_json_indented(), format!("{{{nl}  \"a\": [{nl}    1{nl}  ],{nl}  \"b\": {{}}{nl}}}"));
        let mut object = JsonObject::new().with("a", 1).with("b", 2);
        object.set("a", 3);
        object.remove("b");
        assert_eq!(object.to_json_string(), r#"{"a":3}"#);
    }
}
