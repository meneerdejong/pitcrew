//! JSON as the C# reads it with `System.Text.Json`'s `JsonDocument`: the properties of an object in the order of the
//! file (the order of a coach's triggers and of a persona's topics is the order of the file), a name that is there
//! twice found by its last value, and a number with the text it was written with.
//!
//! `serde_json` sorts the names of an object unless the whole build asks it not to, so this is a reader of its own.
//! Strict, as `JsonDocument` is by default: no comments, no trailing commas, at most 64 levels deep.

use super::dotnet;

/// A value of a JSON document (the C# `JsonElement`).
#[derive(Debug, Clone, PartialEq)]
pub enum Json {
    Null,
    Bool(bool),
    /// The number as it was written ("124.320").
    Number(String),
    String(String),
    Array(Vec<Json>),
    Object(Vec<(String, Json)>),
}

/// `JsonValueKind`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum JsonKind {
    Undefined,
    Object,
    Array,
    String,
    Number,
    True,
    False,
    Null,
}

/// A text that is not JSON: what is wrong and where (the byte offset).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct JsonError {
    pub message: &'static str,
    pub at: usize,
}

impl std::fmt::Display for JsonError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{} at byte {}", self.message, self.at)
    }
}

const MAX_DEPTH: usize = 64;

impl Json {
    /// `JsonDocument.Parse(text).RootElement`.
    pub fn parse(text: &str) -> Result<Json, JsonError> {
        let bytes = text.strip_prefix('\u{FEFF}').unwrap_or(text).as_bytes();
        let mut parser = Parser { bytes, at: 0 };
        parser.skip_space();
        let value = parser.value(0)?;
        parser.skip_space();
        if parser.at != bytes.len() {
            return Err(parser.error("text after the value"));
        }
        Ok(value)
    }

    pub fn kind(&self) -> JsonKind {
        match self {
            Json::Null => JsonKind::Null,
            Json::Bool(true) => JsonKind::True,
            Json::Bool(false) => JsonKind::False,
            Json::Number(_) => JsonKind::Number,
            Json::String(_) => JsonKind::String,
            Json::Array(_) => JsonKind::Array,
            Json::Object(_) => JsonKind::Object,
        }
    }

    pub fn is_object(&self) -> bool {
        matches!(self, Json::Object(_))
    }

    /// `TryGetProperty`: the last property of that name. `None` too when this is not an object (where the C# throws).
    pub fn get(&self, name: &str) -> Option<&Json> {
        match self {
            Json::Object(properties) => properties.iter().rev().find(|(n, _)| n == name).map(|(_, v)| v),
            _ => None,
        }
    }

    /// `EnumerateObject`: empty when this is not an object.
    pub fn properties(&self) -> &[(String, Json)] {
        match self {
            Json::Object(properties) => properties,
            _ => &[],
        }
    }

    /// `EnumerateArray`: empty when this is not an array.
    pub fn items(&self) -> &[Json] {
        match self {
            Json::Array(items) => items,
            _ => &[],
        }
    }

    /// `GetString`: the text of a string; `None` for null and for every other kind.
    pub fn as_str(&self) -> Option<&str> {
        match self {
            Json::String(s) => Some(s),
            _ => None,
        }
    }

    /// `GetDouble` of a number.
    pub fn as_f64(&self) -> Option<f64> {
        match self {
            Json::Number(raw) => raw.parse::<f64>().ok(),
            _ => None,
        }
    }

    /// `GetInt32` of a number: `None` when it is not written as a whole number that fits (where the C# throws).
    pub fn as_i32(&self) -> Option<i32> {
        match self {
            Json::Number(raw) => raw.parse::<i32>().ok(),
            _ => None,
        }
    }

    /// `JsonElement.ToString()`: a string's text, a number as written, "True"/"False", nothing for null. An object or
    /// array is written out compactly (the C# gives the text of the file).
    pub fn text(&self) -> String {
        match self {
            Json::Null => String::new(),
            Json::Bool(true) => "True".to_owned(),
            Json::Bool(false) => "False".to_owned(),
            Json::Number(raw) => raw.clone(),
            Json::String(s) => s.clone(),
            Json::Array(_) | Json::Object(_) => {
                let mut out = String::new();
                self.write(&mut out);
                out
            }
        }
    }

    fn write(&self, out: &mut String) {
        match self {
            Json::Null => out.push_str("null"),
            Json::Bool(b) => out.push_str(if *b { "true" } else { "false" }),
            Json::Number(raw) => out.push_str(raw),
            Json::String(s) => write_string(s, out),
            Json::Array(items) => {
                out.push('[');
                for (i, item) in items.iter().enumerate() {
                    if i > 0 {
                        out.push(',');
                    }
                    item.write(out);
                }
                out.push(']');
            }
            Json::Object(properties) => {
                out.push('{');
                for (i, (name, value)) in properties.iter().enumerate() {
                    if i > 0 {
                        out.push(',');
                    }
                    write_string(name, out);
                    out.push(':');
                    value.write(out);
                }
                out.push('}');
            }
        }
    }

    /// A number, or `None` when it is missing, null or not a number: a JSON number, or a string that reads as one
    /// (`double.TryParse` with `NumberStyles.Float` and the invariant culture).
    pub fn number(&self, name: &str) -> Option<f64> {
        match self.get(name)? {
            value @ Json::Number(_) => value.as_f64(),
            Json::String(s) => dotnet::parse_double(s),
            _ => None,
        }
    }
}

fn write_string(text: &str, out: &mut String) {
    out.push('"');
    for c in text.chars() {
        match c {
            '"' => out.push_str("\\\""),
            '\\' => out.push_str("\\\\"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if (c as u32) < 0x20 => out.push_str(&format!("\\u{:04X}", c as u32)),
            c => out.push(c),
        }
    }
    out.push('"');
}

struct Parser<'a> {
    bytes: &'a [u8],
    at: usize,
}

impl Parser<'_> {
    fn error(&self, message: &'static str) -> JsonError {
        JsonError { message, at: self.at }
    }

    fn skip_space(&mut self) {
        while self.at < self.bytes.len() && matches!(self.bytes[self.at], b' ' | b'\t' | b'\n' | b'\r') {
            self.at += 1;
        }
    }

    fn peek(&self) -> Option<u8> {
        self.bytes.get(self.at).copied()
    }

    fn literal(&mut self, word: &'static str, value: Json) -> Result<Json, JsonError> {
        if self.bytes[self.at..].starts_with(word.as_bytes()) {
            self.at += word.len();
            Ok(value)
        } else {
            Err(self.error("an unknown word"))
        }
    }

    fn value(&mut self, depth: usize) -> Result<Json, JsonError> {
        if depth > MAX_DEPTH {
            return Err(self.error("too deep"));
        }
        match self.peek() {
            None => Err(self.error("the text ends where a value should be")),
            Some(b'{') => self.object(depth),
            Some(b'[') => self.array(depth),
            Some(b'"') => Ok(Json::String(self.string()?)),
            Some(b't') => self.literal("true", Json::Bool(true)),
            Some(b'f') => self.literal("false", Json::Bool(false)),
            Some(b'n') => self.literal("null", Json::Null),
            Some(b'-' | b'0'..=b'9') => self.number(),
            Some(_) => Err(self.error("not the start of a value")),
        }
    }

    fn object(&mut self, depth: usize) -> Result<Json, JsonError> {
        self.at += 1;
        let mut properties = Vec::new();
        self.skip_space();
        if self.peek() == Some(b'}') {
            self.at += 1;
            return Ok(Json::Object(properties));
        }
        loop {
            self.skip_space();
            if self.peek() != Some(b'"') {
                return Err(self.error("a property name should start here"));
            }
            let name = self.string()?;
            self.skip_space();
            if self.peek() != Some(b':') {
                return Err(self.error("a colon should follow the property name"));
            }
            self.at += 1;
            self.skip_space();
            let value = self.value(depth + 1)?;
            properties.push((name, value));
            self.skip_space();
            match self.peek() {
                Some(b',') => self.at += 1,
                Some(b'}') => {
                    self.at += 1;
                    return Ok(Json::Object(properties));
                }
                _ => return Err(self.error("a comma or the end of the object should follow")),
            }
        }
    }

    fn array(&mut self, depth: usize) -> Result<Json, JsonError> {
        self.at += 1;
        let mut items = Vec::new();
        self.skip_space();
        if self.peek() == Some(b']') {
            self.at += 1;
            return Ok(Json::Array(items));
        }
        loop {
            self.skip_space();
            items.push(self.value(depth + 1)?);
            self.skip_space();
            match self.peek() {
                Some(b',') => self.at += 1,
                Some(b']') => {
                    self.at += 1;
                    return Ok(Json::Array(items));
                }
                _ => return Err(self.error("a comma or the end of the array should follow")),
            }
        }
    }

    fn number(&mut self) -> Result<Json, JsonError> {
        let start = self.at;
        if self.peek() == Some(b'-') {
            self.at += 1;
        }
        match self.peek() {
            Some(b'0') => self.at += 1,
            Some(b'1'..=b'9') => self.digits(),
            _ => return Err(self.error("a digit should follow")),
        }
        if self.peek() == Some(b'.') {
            self.at += 1;
            if !matches!(self.peek(), Some(b'0'..=b'9')) {
                return Err(self.error("a digit should follow the point"));
            }
            self.digits();
        }
        if matches!(self.peek(), Some(b'e' | b'E')) {
            self.at += 1;
            if matches!(self.peek(), Some(b'+' | b'-')) {
                self.at += 1;
            }
            if !matches!(self.peek(), Some(b'0'..=b'9')) {
                return Err(self.error("a digit should follow the exponent"));
            }
            self.digits();
        }
        Ok(Json::Number(String::from_utf8_lossy(&self.bytes[start..self.at]).into_owned()))
    }

    fn digits(&mut self) {
        while matches!(self.peek(), Some(b'0'..=b'9')) {
            self.at += 1;
        }
    }

    fn hex4(&mut self) -> Result<u32, JsonError> {
        if self.at + 4 > self.bytes.len() {
            return Err(self.error("four hex digits should follow"));
        }
        let mut value = 0u32;
        for _ in 0..4 {
            let digit = (self.bytes[self.at] as char).to_digit(16).ok_or_else(|| self.error("not a hex digit"))?;
            value = value * 16 + digit;
            self.at += 1;
        }
        Ok(value)
    }

    fn string(&mut self) -> Result<String, JsonError> {
        self.at += 1;
        let mut out: Vec<u8> = Vec::new();
        loop {
            let Some(b) = self.peek() else {
                return Err(self.error("the text ends inside a string"));
            };
            self.at += 1;
            match b {
                b'"' => break,
                0..=0x1F => return Err(self.error("a control character inside a string")),
                b'\\' => {
                    let Some(e) = self.peek() else {
                        return Err(self.error("the text ends inside a string"));
                    };
                    self.at += 1;
                    let c = match e {
                        b'"' => '"',
                        b'\\' => '\\',
                        b'/' => '/',
                        b'b' => '\u{8}',
                        b'f' => '\u{C}',
                        b'n' => '\n',
                        b'r' => '\r',
                        b't' => '\t',
                        b'u' => {
                            let mut unit = self.hex4()?;
                            if (0xD800..0xDC00).contains(&unit) && self.bytes[self.at..].starts_with(b"\\u") {
                                let back = self.at;
                                self.at += 2;
                                let low = self.hex4()?;
                                if (0xDC00..0xE000).contains(&low) {
                                    unit = 0x10000 + ((unit - 0xD800) << 10) + (low - 0xDC00);
                                } else {
                                    self.at = back;
                                }
                            }
                            char::from_u32(unit).unwrap_or('\u{FFFD}')
                        }
                        _ => return Err(self.error("an unknown escape")),
                    };
                    let mut buffer = [0u8; 4];
                    out.extend_from_slice(c.encode_utf8(&mut buffer).as_bytes());
                }
                other => out.push(other),
            }
        }
        // The input is a str and only whole escapes were replaced: still UTF-8
        Ok(String::from_utf8_lossy(&out).into_owned())
    }
}

/// A map that gives its entries back in the order they were put in, as a C# `Dictionary` does while nothing is taken
/// out of it, and finds one by its key at once.
#[derive(Debug, Clone)]
pub struct Dict<V> {
    entries: Vec<(String, V)>,
    index: std::collections::HashMap<String, usize>,
}

impl<V> Default for Dict<V> {
    fn default() -> Self {
        Self { entries: Vec::new(), index: std::collections::HashMap::new() }
    }
}

impl<V> Dict<V> {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn len(&self) -> usize {
        self.entries.len()
    }

    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }

    pub fn get(&self, key: &str) -> Option<&V> {
        self.index.get(key).map(|&at| &self.entries[at].1)
    }

    pub fn get_mut(&mut self, key: &str) -> Option<&mut V> {
        match self.index.get(key) {
            Some(&at) => Some(&mut self.entries[at].1),
            None => None,
        }
    }

    pub fn contains_key(&self, key: &str) -> bool {
        self.index.contains_key(key)
    }

    /// The C# indexer: a key that is there keeps its place and gets the new value.
    pub fn insert(&mut self, key: &str, value: V) {
        match self.index.get(key) {
            Some(&at) => self.entries[at].1 = value,
            None => {
                self.index.insert(key.to_owned(), self.entries.len());
                self.entries.push((key.to_owned(), value));
            }
        }
    }

    /// The value at the key, put there first when it is new.
    pub fn get_or_insert_with(&mut self, key: &str, make: impl FnOnce() -> V) -> &mut V {
        let at = match self.index.get(key) {
            Some(&at) => at,
            None => {
                self.index.insert(key.to_owned(), self.entries.len());
                self.entries.push((key.to_owned(), make()));
                self.entries.len() - 1
            }
        };
        &mut self.entries[at].1
    }

    pub fn clear(&mut self) {
        self.entries.clear();
        self.index.clear();
    }

    pub fn iter(&self) -> impl Iterator<Item = (&str, &V)> {
        self.entries.iter().map(|(k, v)| (k.as_str(), v))
    }

    pub fn keys(&self) -> impl Iterator<Item = &str> {
        self.entries.iter().map(|(k, _)| k.as_str())
    }

    pub fn values(&self) -> impl Iterator<Item = &V> {
        self.entries.iter().map(|(_, v)| v)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_document_keeps_its_order_its_doubles_and_its_numbers_as_written() {
        let doc = Json::parse(r#" {"b": 1.50, "a": [true, null, "xé\n😀"], "b": -2e3, "c": {"n": "12.5"}} "#).unwrap();
        assert_eq!(doc.properties().iter().map(|(n, _)| n.as_str()).collect::<Vec<_>>(), ["b", "a", "b", "c"]);
        assert_eq!(doc.get("b").unwrap().text(), "-2e3");
        assert_eq!(doc.number("b"), Some(-2000.0));
        assert_eq!(doc.properties()[0].1.text(), "1.50");
        assert_eq!(doc.get("a").unwrap().items()[2].as_str(), Some("xé\n😀"));
        assert_eq!(doc.get("a").unwrap().items()[0].text(), "True");
        assert_eq!(doc.get("c").unwrap().number("n"), Some(12.5));
        assert_eq!(doc.get("c").unwrap().text(), r#"{"n":"12.5"}"#);
        assert_eq!(doc.get("zz"), None);
        assert_eq!(Json::parse("7").unwrap().as_i32(), Some(7));
        assert_eq!(Json::parse("7.0").unwrap().as_i32(), None);
    }

    #[test]
    fn what_json_document_refuses_is_refused() {
        for text in ["", "{", "[1,]", "{\"a\":1,}", "01", "1.", "'a'", "{a:1}", "[1] 2", "\"a\nb\"", "tru", "// c\n1", "+1"] {
            assert!(Json::parse(text).is_err(), "{text:?}");
        }
        let deep = format!("{}1{}", "[".repeat(70), "]".repeat(70));
        assert!(Json::parse(&deep).is_err());
    }

    #[test]
    fn a_dict_keeps_the_order_of_a_dictionary() {
        let mut d: Dict<i32> = Dict::new();
        d.insert("b", 1);
        d.insert("a", 2);
        d.insert("b", 3);
        *d.get_or_insert_with("c", || 0) += 9;
        assert_eq!(d.iter().collect::<Vec<_>>(), [("b", &3), ("a", &2), ("c", &9)]);
        assert!(d.contains_key("a") && !d.contains_key("z") && d.len() == 3);
    }
}
