//! JSON as the C# AI layer handles it, not from the C#: `System.Text.Json.Nodes` keeps the members of an object in
//! the order they came and writes a number back with the digits it was read with, so what a provider sent goes back
//! to it unchanged (thinking blocks, signatures, tool calls). `serde_json::Value` sorts the members and reads the
//! numbers, so the AI layer has this small tree of its own: a parser, and a writer with the two encoders the C# uses
//! (`JavaScriptEncoder.Default` for requests, `UnsafeRelaxedJsonEscaping` for tool results).

use crate::api::wire;

/// A JSON value. A number is kept as the text it was read with (or written from a .NET number).
#[derive(Debug, Clone, PartialEq)]
pub enum Node {
    Null,
    Bool(bool),
    Number(String),
    String(String),
    Array(Vec<Node>),
    Object(Vec<(String, Node)>),
}

/// Which characters a string is written with.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Encoder {
    /// `JavaScriptEncoder.Default`: everything outside ASCII and `"&'+<>` + backtick as `\uXXXX`.
    Default,
    /// `JavaScriptEncoder.UnsafeRelaxedJsonEscaping`: accents and Korean stay readable.
    Relaxed,
}

/// `JsonException`: the text is no JSON.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct JsonError(pub String);

impl std::fmt::Display for JsonError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.0)
    }
}

impl From<&str> for Node {
    fn from(text: &str) -> Self {
        Node::String(text.to_string())
    }
}

impl From<String> for Node {
    fn from(text: String) -> Self {
        Node::String(text)
    }
}

impl From<bool> for Node {
    fn from(value: bool) -> Self {
        Node::Bool(value)
    }
}

impl From<i32> for Node {
    fn from(value: i32) -> Self {
        Node::Number(value.to_string())
    }
}

impl From<i64> for Node {
    fn from(value: i64) -> Self {
        Node::Number(value.to_string())
    }
}

impl From<f64> for Node {
    /// A `double` as `System.Text.Json` writes it.
    fn from(value: f64) -> Self {
        Node::Number(wire::to_json(&value).unwrap_or_else(|_| "0".to_string()))
    }
}

impl<T: Into<Node>> From<Option<T>> for Node {
    fn from(value: Option<T>) -> Self {
        value.map_or(Node::Null, Into::into)
    }
}

impl<T: Into<Node>> From<Vec<T>> for Node {
    fn from(items: Vec<T>) -> Self {
        Node::Array(items.into_iter().map(Into::into).collect())
    }
}

/// An object under construction: members in the order they are put.
#[derive(Debug, Clone, Default)]
pub struct Obj(Vec<(String, Node)>);

impl Obj {
    pub fn new() -> Self {
        Obj(Vec::new())
    }

    /// A member, written also when it is null.
    pub fn put(mut self, name: &str, value: impl Into<Node>) -> Self {
        self.0.push((name.to_string(), value.into()));
        self
    }

    /// A member that is left out when it is null (`JsonIgnoreCondition.WhenWritingNull`).
    pub fn opt(self, name: &str, value: impl Into<Node>) -> Self {
        match value.into() {
            Node::Null => self,
            node => self.put(name, node),
        }
    }

    pub fn done(self) -> Node {
        Node::Object(self.0)
    }
}

impl From<Obj> for Node {
    fn from(object: Obj) -> Self {
        object.done()
    }
}

impl Node {
    pub fn is_null(&self) -> bool {
        matches!(self, Node::Null)
    }

    /// `JsonElement.TryGetProperty`: the member as it is, a JSON null included (the last one of a name that is there
    /// twice); `None` when this is no object or has no such member.
    pub fn get(&self, name: &str) -> Option<&Node> {
        match self {
            Node::Object(members) => members.iter().rev().find(|(n, _)| n == name).map(|(_, v)| v),
            _ => None,
        }
    }

    /// `JsonNode`'s `node?[name]`: the member, `None` also for a JSON null.
    pub fn node(&self, name: &str) -> Option<&Node> {
        self.get(name).filter(|n| !n.is_null())
    }

    pub fn as_str(&self) -> Option<&str> {
        match self {
            Node::String(text) => Some(text),
            _ => None,
        }
    }

    pub fn as_bool(&self) -> Option<bool> {
        match self {
            Node::Bool(value) => Some(*value),
            _ => None,
        }
    }

    pub fn as_array(&self) -> Option<&Vec<Node>> {
        match self {
            Node::Array(items) => Some(items),
            _ => None,
        }
    }

    pub fn as_object(&self) -> Option<&Vec<(String, Node)>> {
        match self {
            Node::Object(members) => Some(members),
            _ => None,
        }
    }

    pub fn is_object(&self) -> bool {
        matches!(self, Node::Object(_))
    }

    /// The text of a number.
    pub fn raw_number(&self) -> Option<&str> {
        match self {
            Node::Number(text) => Some(text),
            _ => None,
        }
    }

    /// `JsonElement.TryGetInt32`: a whole number written without point or exponent that fits.
    pub fn as_i32(&self) -> Option<i32> {
        self.raw_number().filter(|t| !t.contains(['.', 'e', 'E'])).and_then(|t| t.parse::<i32>().ok())
    }

    /// `JsonElement.TryGetInt64`.
    pub fn as_i64(&self) -> Option<i64> {
        self.raw_number().filter(|t| !t.contains(['.', 'e', 'E'])).and_then(|t| t.parse::<i64>().ok())
    }

    /// `JsonElement.TryGetDouble`.
    pub fn as_f64(&self) -> Option<f64> {
        self.raw_number().and_then(|t| t.parse::<f64>().ok())
    }

    /// Sets or replaces a member of an object (`node[name] = value`); nothing on anything else.
    pub fn set(&mut self, name: &str, value: impl Into<Node>) {
        if let Node::Object(members) = self {
            let value = value.into();
            match members.iter_mut().find(|(n, _)| n == name) {
                Some(member) => member.1 = value,
                None => members.push((name.to_string(), value)),
            }
        }
    }

    /// `JsonNode.ToJsonString()` / `JsonSerializer.Serialize`: on one line.
    pub fn to_json(&self, encoder: Encoder) -> String {
        let mut out = String::new();
        self.write(&mut out, encoder);
        out
    }

    /// `GetRawText()` of a value PitCrew wrote itself: the same as [`Self::to_json`] with the default encoder.
    pub fn to_json_default(&self) -> String {
        self.to_json(Encoder::Default)
    }

    fn write(&self, out: &mut String, encoder: Encoder) {
        match self {
            Node::Null => out.push_str("null"),
            Node::Bool(true) => out.push_str("true"),
            Node::Bool(false) => out.push_str("false"),
            Node::Number(text) => out.push_str(text),
            Node::String(text) => write_string(out, text, encoder),
            Node::Array(items) => {
                out.push('[');
                for (i, item) in items.iter().enumerate() {
                    if i > 0 {
                        out.push(',');
                    }
                    item.write(out, encoder);
                }
                out.push(']');
            }
            Node::Object(members) => {
                out.push('{');
                for (i, (name, value)) in members.iter().enumerate() {
                    if i > 0 {
                        out.push(',');
                    }
                    write_string(out, name, encoder);
                    out.push(':');
                    value.write(out, encoder);
                }
                out.push('}');
            }
        }
    }

    /// `JsonNode.Parse` / `JsonDocument.Parse`: strict JSON, nothing but white space around it.
    pub fn parse(text: &str) -> Result<Node, JsonError> {
        let mut parser = Parser { bytes: text.as_bytes(), text, at: 0, depth: 0 };
        parser.skip_space();
        if parser.at >= parser.bytes.len() {
            return Err(JsonError(
                "The input does not contain any JSON tokens. Expected the input to start with a valid JSON token, when isFinalBlock is true. LineNumber: 0 | BytePositionInLine: 0.".to_string(),
            ));
        }
        let node = parser.value()?;
        parser.skip_space();
        if parser.at < parser.bytes.len() {
            return Err(parser.error("is invalid after a single JSON value. Expected end of data."));
        }
        Ok(node)
    }
}

/// `JsonElement.GetRawText()` of a member of the object `text` is: the member's value exactly as it stands in the
/// text (the last one of a name that is there twice). `None` when the text is no JSON object or has no such member.
pub fn raw_member<'a>(text: &'a str, name: &str) -> Option<&'a str> {
    let mut parser = Parser { bytes: text.as_bytes(), text, at: 0, depth: 0 };
    parser.skip_space();
    if parser.bytes.get(parser.at) != Some(&b'{') {
        return None;
    }
    parser.at += 1;
    let mut found = None;
    loop {
        parser.skip_space();
        match parser.bytes.get(parser.at) {
            Some(b'}') => return found,
            Some(b',') => parser.at += 1,
            Some(b'"') => {
                let member = parser.string().ok()?;
                parser.skip_space();
                if parser.bytes.get(parser.at) != Some(&b':') {
                    return None;
                }
                parser.at += 1;
                parser.skip_space();
                let from = parser.at;
                parser.value().ok()?;
                if member == name {
                    found = Some(&text[from..parser.at]);
                }
            }
            _ => return None,
        }
    }
}

/// Reading a node the way `JsonElement` is read in the C#: a wrong kind is an error with the message of the
/// InvalidOperationException .NET throws, which the C# hands on to the user in "AI call error: ...".
pub mod element {
    use super::Node;

    /// `JsonValueKind`.
    pub fn kind(node: &Node) -> &'static str {
        match node {
            Node::Null => "Null",
            Node::Bool(true) => "True",
            Node::Bool(false) => "False",
            Node::Number(_) => "Number",
            Node::String(_) => "String",
            Node::Array(_) => "Array",
            Node::Object(_) => "Object",
        }
    }

    pub fn wrong(required: &str, node: &Node) -> String {
        format!("The requested operation requires an element of type '{required}', but the target element has type '{}'.", kind(node))
    }

    /// `TryGetProperty`: throws on what is no object.
    pub fn try_prop<'a>(node: &'a Node, name: &str) -> Result<Option<&'a Node>, String> {
        if node.is_object() {
            Ok(node.get(name))
        } else {
            Err(wrong("Object", node))
        }
    }

    /// `GetString`: null for a JSON null, throws on anything else that is no string.
    pub fn get_string(node: &Node) -> Result<Option<&str>, String> {
        match node {
            Node::String(text) => Ok(Some(text)),
            Node::Null => Ok(None),
            other => Err(wrong("String", other)),
        }
    }

    /// `EnumerateArray` / `GetArrayLength`.
    pub fn array(node: &Node) -> Result<&Vec<Node>, String> {
        node.as_array().ok_or_else(|| wrong("Array", node))
    }
}

/// A JSON string with the escapes of the encoder.
pub fn write_string(out: &mut String, text: &str, encoder: Encoder) {
    out.push('"');
    for c in text.chars() {
        match c {
            '"' if encoder == Encoder::Relaxed => out.push_str("\\\""),
            '"' => out.push_str("\\u0022"),
            '\\' => out.push_str("\\\\"),
            '\u{8}' => out.push_str("\\b"),
            '\u{c}' => out.push_str("\\f"),
            '\n' => out.push_str("\\n"),
            '\r' => out.push_str("\\r"),
            '\t' => out.push_str("\\t"),
            c if needs_escape(c, encoder) => {
                let mut units = [0u16; 2];
                for unit in c.encode_utf16(&mut units) {
                    out.push_str(&format!("\\u{unit:04X}"));
                }
            }
            c => out.push(c),
        }
    }
    out.push('"');
}

/// The characters either encoder writes as `\uXXXX` (as `api::wire` has them: the relaxed list is the characters
/// .NET's encoders never let through: controls, separators other than the space, format characters).
fn needs_escape(c: char, encoder: Encoder) -> bool {
    let code = c as u32;
    if code > 0xFFFF || code < 0x20 {
        return true;
    }
    match encoder {
        Encoder::Relaxed => {
            matches!(code, 0x7F..=0xA0 | 0xAD | 0x2000..=0x200F | 0x2028..=0x202F | 0x205F..=0x2064 | 0x3000 | 0xFEFF | 0xFFF9..=0xFFFF)
        }
        Encoder::Default => code >= 0x7F || matches!(c, '&' | '\'' | '+' | '<' | '>' | '`'),
    }
}

struct Parser<'a> {
    bytes: &'a [u8],
    text: &'a str,
    at: usize,
    depth: usize,
}

impl Parser<'_> {
    fn error(&self, what: &str) -> JsonError {
        let found = self.text[self.at.min(self.text.len())..].chars().next().map_or("end of data".to_string(), |c| format!("'{c}'"));
        JsonError(format!("{found} {what} BytePositionInLine: {}.", self.at))
    }

    fn skip_space(&mut self) {
        while self.at < self.bytes.len() && matches!(self.bytes[self.at], b' ' | b'\t' | b'\r' | b'\n') {
            self.at += 1;
        }
    }

    fn literal(&mut self, word: &str, node: Node) -> Result<Node, JsonError> {
        if self.bytes[self.at..].starts_with(word.as_bytes()) {
            self.at += word.len();
            Ok(node)
        } else {
            Err(self.error("is an invalid start of a value."))
        }
    }

    fn value(&mut self) -> Result<Node, JsonError> {
        self.skip_space();
        let Some(&byte) = self.bytes.get(self.at) else {
            return Err(self.error("Expected a value."));
        };
        match byte {
            b'{' => self.object(),
            b'[' => self.array(),
            b'"' => Ok(Node::String(self.string()?)),
            b't' => self.literal("true", Node::Bool(true)),
            b'f' => self.literal("false", Node::Bool(false)),
            b'n' => self.literal("null", Node::Null),
            b'-' | b'0'..=b'9' => self.number(),
            _ => Err(self.error("is an invalid start of a value.")),
        }
    }

    fn enter(&mut self) -> Result<(), JsonError> {
        self.depth += 1;
        // System.Text.Json's default: 64 levels
        if self.depth > 64 {
            return Err(self.error("The maximum configured depth of 64 has been exceeded."));
        }
        Ok(())
    }

    fn object(&mut self) -> Result<Node, JsonError> {
        self.enter()?;
        self.at += 1;
        let mut members = Vec::new();
        self.skip_space();
        if self.bytes.get(self.at) == Some(&b'}') {
            self.at += 1;
            self.depth -= 1;
            return Ok(Node::Object(members));
        }
        loop {
            self.skip_space();
            if self.bytes.get(self.at) != Some(&b'"') {
                return Err(self.error("is an invalid start of a property name. Expected a '\"'."));
            }
            let name = self.string()?;
            self.skip_space();
            if self.bytes.get(self.at) != Some(&b':') {
                return Err(self.error("is invalid after a property name. Expected a ':'."));
            }
            self.at += 1;
            let value = self.value()?;
            members.push((name, value));
            self.skip_space();
            match self.bytes.get(self.at) {
                Some(b',') => self.at += 1,
                Some(b'}') => {
                    self.at += 1;
                    self.depth -= 1;
                    return Ok(Node::Object(members));
                }
                _ => return Err(self.error("is invalid after a value. Expected either ',', '}', or ']'.")),
            }
        }
    }

    fn array(&mut self) -> Result<Node, JsonError> {
        self.enter()?;
        self.at += 1;
        let mut items = Vec::new();
        self.skip_space();
        if self.bytes.get(self.at) == Some(&b']') {
            self.at += 1;
            self.depth -= 1;
            return Ok(Node::Array(items));
        }
        loop {
            items.push(self.value()?);
            self.skip_space();
            match self.bytes.get(self.at) {
                Some(b',') => self.at += 1,
                Some(b']') => {
                    self.at += 1;
                    self.depth -= 1;
                    return Ok(Node::Array(items));
                }
                _ => return Err(self.error("is invalid after a value. Expected either ',', '}', or ']'.")),
            }
        }
    }

    fn number(&mut self) -> Result<Node, JsonError> {
        let start = self.at;
        if self.bytes[self.at] == b'-' {
            self.at += 1;
        }
        let digits = |p: &mut Self| {
            let from = p.at;
            while p.at < p.bytes.len() && p.bytes[p.at].is_ascii_digit() {
                p.at += 1;
            }
            p.at - from
        };
        let whole_from = self.at;
        let whole = digits(self);
        if whole == 0 || (whole > 1 && self.bytes[whole_from] == b'0') {
            return Err(self.error("is an invalid number."));
        }
        if self.bytes.get(self.at) == Some(&b'.') {
            self.at += 1;
            if digits(self) == 0 {
                return Err(self.error("is an invalid end of a number. Expected a digit."));
            }
        }
        if matches!(self.bytes.get(self.at), Some(b'e' | b'E')) {
            self.at += 1;
            if matches!(self.bytes.get(self.at), Some(b'+' | b'-')) {
                self.at += 1;
            }
            if digits(self) == 0 {
                return Err(self.error("is an invalid end of a number. Expected a digit."));
            }
        }
        Ok(Node::Number(self.text[start..self.at].to_string()))
    }

    fn hex4(&mut self) -> Result<u32, JsonError> {
        let Some(part) = self.text.get(self.at..self.at + 4) else {
            return Err(self.error("is an invalid escapable character within a JSON string."));
        };
        let unit = u32::from_str_radix(part, 16).map_err(|_| self.error("is not a hex digit."))?;
        self.at += 4;
        Ok(unit)
    }

    fn string(&mut self) -> Result<String, JsonError> {
        self.at += 1; // the opening quote
        let mut out = String::new();
        loop {
            let run = self.at;
            while self.at < self.bytes.len() && !matches!(self.bytes[self.at], b'"' | b'\\') && self.bytes[self.at] >= 0x20 {
                self.at += 1;
            }
            out.push_str(&self.text[run..self.at]);
            match self.bytes.get(self.at) {
                Some(b'"') => {
                    self.at += 1;
                    return Ok(out);
                }
                Some(b'\\') => {
                    self.at += 1;
                    let Some(&escape) = self.bytes.get(self.at) else {
                        return Err(self.error("Expected end of string, but instead reached end of data."));
                    };
                    self.at += 1;
                    match escape {
                        b'"' => out.push('"'),
                        b'\\' => out.push('\\'),
                        b'/' => out.push('/'),
                        b'b' => out.push('\u{8}'),
                        b'f' => out.push('\u{c}'),
                        b'n' => out.push('\n'),
                        b'r' => out.push('\r'),
                        b't' => out.push('\t'),
                        b'u' => {
                            let unit = self.hex4()?;
                            let code = if (0xD800..0xDC00).contains(&unit) && self.bytes[self.at..].starts_with(b"\\u") {
                                let back = self.at;
                                self.at += 2;
                                let low = self.hex4()?;
                                if (0xDC00..0xE000).contains(&low) {
                                    0x10000 + ((unit - 0xD800) << 10) + (low - 0xDC00)
                                } else {
                                    self.at = back;
                                    unit
                                }
                            } else {
                                unit
                            };
                            // Half a surrogate pair is no character: U+FFFD, where .NET throws when the text is read
                            out.push(char::from_u32(code).unwrap_or('\u{FFFD}'));
                        }
                        _ => {
                            self.at -= 1;
                            return Err(self.error("is an invalid escapable character within a JSON string. The string should be correctly escaped."));
                        }
                    }
                }
                Some(_) => return Err(self.error("is invalid within a JSON string. The string should be correctly escaped.")),
                None => return Err(self.error("Expected end of string, but instead reached end of data.")),
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn what_was_read_is_written_back_in_order_with_its_numbers() {
        let text = r#"{"z":1.50,"a":[1e3,-0.0,true,null],"m":{"k":"v"},"s":"é<\"\n\u00e9\ud83d\ude00"}"#;
        let node = Node::parse(text).unwrap();
        assert_eq!(
            node.to_json(Encoder::Default),
            r#"{"z":1.50,"a":[1e3,-0.0,true,null],"m":{"k":"v"},"s":"\u00E9\u003C\u0022\n\u00E9\uD83D\uDE00"}"#
        );
        assert_eq!(
            node.to_json(Encoder::Relaxed),
            r#"{"z":1.50,"a":[1e3,-0.0,true,null],"m":{"k":"v"},"s":"é<\"\né\uD83D\uDE00"}"#
        );
        assert_eq!(node.get("z").and_then(Node::as_i32), None);
        assert_eq!(node.get("z").and_then(Node::as_f64), Some(1.5));
        assert_eq!(node.get("a").and_then(Node::as_array).map(Vec::len), Some(4));
        assert!(node.node("missing").is_none());
    }

    #[test]
    fn what_is_no_json_is_refused() {
        for text in ["", "  ", "{", "[1,]", "{\"a\":1,}", "01", "1.", "'a'", "{} x", "tru", "\"a\nb\"", "{\"a\" 1}", "nul"] {
            assert!(Node::parse(text).is_err(), "{text}");
        }
        assert_eq!(Node::parse(" null ").unwrap(), Node::Null);
        assert_eq!(Node::parse("12").unwrap().as_i32(), Some(12));
        assert_eq!(Node::parse("12.0").unwrap().as_i32(), None);
        assert_eq!(Node::parse("3000000000").unwrap().as_i32(), None);
    }

    #[test]
    fn an_object_is_built_member_by_member() {
        let node = Obj::new().put("b", 1).opt("gone", Node::Null).put("kept", Node::Null).put("a", Some("x")).opt("d", Some(2.5)).done();
        assert_eq!(node.to_json(Encoder::Relaxed), r#"{"b":1,"kept":null,"a":"x","d":2.5}"#);
        let mut node = node;
        node.set("b", "two");
        node.set("new", vec![1, 2]);
        assert_eq!(node.to_json(Encoder::Relaxed), r#"{"b":"two","kept":null,"a":"x","d":2.5,"new":[1,2]}"#);
    }
}
