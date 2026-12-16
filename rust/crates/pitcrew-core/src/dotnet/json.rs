//! JSON text as `System.Text.Json` writes it: numbers as .NET prints them (`1`, not `1.0`; `1E-05`; `1E+09` for a
//! `float`), strings with `JavaScriptEncoder.Default`'s escapes (`+` is `+`, everything outside ASCII is
//! `\uXXXX`) or the relaxed encoder's, on one line or indented by two spaces with the platform's line ending.
//!
//! The one writer for both crates: `championship::json` (files of the app) and `pitcrew-services::api::wire`
//! (request bodies) are built on it.

use std::io::{self, Write};

use serde::Serialize;
use serde_json::ser::{CharEscape, Formatter};

use super::number::{f32_to_string, f64_to_string};

/// The line ending .NET uses on this platform (`Environment.NewLine`).
pub const NEW_LINE: &str = if cfg!(windows) { "\r\n" } else { "\n" };

/// `JsonSerializer.Serialize(value)`: the default encoder, on one line.
pub fn to_json<T: Serialize + ?Sized>(value: &T) -> Result<String, serde_json::Error> {
    write(value, DotNetFormatter::new(false, false))
}

/// `WriteIndented = true` with the default encoder.
pub fn to_json_indented<T: Serialize + ?Sized>(value: &T) -> Result<String, serde_json::Error> {
    write(value, DotNetFormatter::new(true, false))
}

/// `WriteIndented = true` with `JavaScriptEncoder.UnsafeRelaxedJsonEscaping`.
pub fn to_json_indented_relaxed<T: Serialize + ?Sized>(value: &T) -> Result<String, serde_json::Error> {
    write(value, DotNetFormatter::new(true, true))
}

fn write<T: Serialize + ?Sized>(value: &T, formatter: DotNetFormatter) -> Result<String, serde_json::Error> {
    let mut out = Vec::with_capacity(256);
    let mut serializer = serde_json::Serializer::with_formatter(&mut out, formatter);
    value.serialize(&mut serializer)?;
    // The formatter only writes UTF-8
    Ok(String::from_utf8(out).unwrap_or_default())
}

/// The formatter behind [`to_json`], for `serde_json::Serializer::with_formatter`.
pub struct DotNetFormatter {
    indented: bool,
    relaxed: bool,
    depth: usize,
    has_value: bool,
}

impl DotNetFormatter {
    pub fn new(indented: bool, relaxed: bool) -> Self {
        Self { indented, relaxed, depth: 0, has_value: false }
    }

    fn new_line<W: ?Sized + Write>(&self, writer: &mut W) -> io::Result<()> {
        writer.write_all(NEW_LINE.as_bytes())?;
        for _ in 0..self.depth {
            writer.write_all(b"  ")?;
        }
        Ok(())
    }
}

impl Formatter for DotNetFormatter {
    // NaN and infinity never get here: serde_json writes those as null (System.Text.Json throws)
    fn write_f32<W: ?Sized + Write>(&mut self, writer: &mut W, value: f32) -> io::Result<()> {
        writer.write_all(f32_to_string(value).as_bytes())
    }

    fn write_f64<W: ?Sized + Write>(&mut self, writer: &mut W, value: f64) -> io::Result<()> {
        writer.write_all(f64_to_string(value).as_bytes())
    }

    fn write_string_fragment<W: ?Sized + Write>(&mut self, writer: &mut W, fragment: &str) -> io::Result<()> {
        let mut plain_from = 0;
        for (at, c) in fragment.char_indices() {
            if !needs_escape(c, self.relaxed) {
                continue;
            }
            writer.write_all(fragment[plain_from..at].as_bytes())?;
            let mut units = [0u16; 2];
            for unit in c.encode_utf16(&mut units) {
                write!(writer, "\\u{unit:04X}")?;
            }
            plain_from = at + c.len_utf8();
        }
        writer.write_all(fragment[plain_from..].as_bytes())
    }

    fn write_char_escape<W: ?Sized + Write>(&mut self, writer: &mut W, escape: CharEscape) -> io::Result<()> {
        let text: &[u8] = match escape {
            // The default encoder writes a quote as "; the relaxed one as \"
            CharEscape::Quote if self.relaxed => b"\\\"",
            CharEscape::Quote => b"\\u0022",
            CharEscape::ReverseSolidus => b"\\\\",
            CharEscape::Solidus => b"/",
            CharEscape::Backspace => b"\\b",
            CharEscape::FormFeed => b"\\f",
            CharEscape::LineFeed => b"\\n",
            CharEscape::CarriageReturn => b"\\r",
            CharEscape::Tab => b"\\t",
            CharEscape::AsciiControl(byte) => return write!(writer, "\\u{byte:04X}"),
        };
        writer.write_all(text)
    }

    fn begin_array<W: ?Sized + Write>(&mut self, writer: &mut W) -> io::Result<()> {
        self.depth += 1;
        self.has_value = false;
        writer.write_all(b"[")
    }

    fn end_array<W: ?Sized + Write>(&mut self, writer: &mut W) -> io::Result<()> {
        self.depth -= 1;
        if self.indented && self.has_value {
            self.new_line(writer)?;
        }
        writer.write_all(b"]")
    }

    fn begin_array_value<W: ?Sized + Write>(&mut self, writer: &mut W, first: bool) -> io::Result<()> {
        if !first {
            writer.write_all(b",")?;
        }
        if self.indented {
            self.new_line(writer)?;
        }
        Ok(())
    }

    fn end_array_value<W: ?Sized + Write>(&mut self, _writer: &mut W) -> io::Result<()> {
        self.has_value = true;
        Ok(())
    }

    fn begin_object<W: ?Sized + Write>(&mut self, writer: &mut W) -> io::Result<()> {
        self.depth += 1;
        self.has_value = false;
        writer.write_all(b"{")
    }

    fn end_object<W: ?Sized + Write>(&mut self, writer: &mut W) -> io::Result<()> {
        self.depth -= 1;
        if self.indented && self.has_value {
            self.new_line(writer)?;
        }
        writer.write_all(b"}")
    }

    fn begin_object_key<W: ?Sized + Write>(&mut self, writer: &mut W, first: bool) -> io::Result<()> {
        if !first {
            writer.write_all(b",")?;
        }
        if self.indented {
            self.new_line(writer)?;
        }
        Ok(())
    }

    fn begin_object_value<W: ?Sized + Write>(&mut self, writer: &mut W) -> io::Result<()> {
        writer.write_all(if self.indented { b": " } else { b":" })
    }

    fn end_object_value<W: ?Sized + Write>(&mut self, _writer: &mut W) -> io::Result<()> {
        self.has_value = true;
        Ok(())
    }
}

/// A character `System.Text.Json` writes as `\uXXXX` (the quote, the backslash and the control characters below
/// U+0020 are handled by `write_char_escape`).
fn needs_escape(c: char, relaxed: bool) -> bool {
    let code = c as u32;
    if code > 0xFFFF {
        return true; // both encoders write a character outside the BMP as a surrogate pair
    }
    if relaxed {
        // UnsafeRelaxedJsonEscaping lets text through, not what cannot be seen: the other controls, the line and
        // paragraph separators and the format characters. (An approximation of .NET's list of Unicode categories;
        // it is only used for report.json in a zip on the player's own disk.)
        return matches!(code, 0x7F..=0xA0 | 0xAD | 0x2000..=0x200F | 0x2028..=0x202F | 0x205F..=0x2064 | 0x3000 | 0xFEFF | 0xFFF9..=0xFFFF);
    }
    !(0x20..0x7F).contains(&code) || matches!(c, '&' | '\'' | '+' | '<' | '>' | '`')
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::dotnet::number::measured;

    #[test]
    fn floats_are_what_system_text_json_wrote() {
        let mut checked = 0;
        for [kind, ty, bits, _, text] in measured() {
            if kind != "json" {
                continue;
            }
            let ours = if ty == "f32" {
                to_json(&f32::from_bits(u32::from_str_radix(bits, 16).unwrap())).unwrap()
            } else {
                to_json(&f64::from_bits(u64::from_str_radix(bits, 16).unwrap())).unwrap()
            };
            assert_eq!(ours, text, "{ty} {bits}");
            checked += 1;
        }
        assert!(checked > 80, "{checked}");
        let f = |v: f32| to_json(&v).unwrap();
        assert_eq!(f(1e9), "1E+09");
        assert_eq!(f(1e8), "100000000");
        assert_eq!(f(200.0), "200");
        assert_eq!(f(0.00001), "1E-05");
        assert_eq!(f(-0.0), "-0");
        assert_eq!(to_json(&1e17f64).unwrap(), "1E+17");
        assert_eq!(to_json(&1e16f64).unwrap(), "10000000000000000");
    }

    #[test]
    fn strings_as_the_default_encoder_writes_them() {
        assert_eq!(
            to_json("a\"b\\c\n<é>+'&`\u{1F600}").unwrap(),
            "\"a\\u0022b\\\\c\\n\\u003C\\u00E9\\u003E\\u002B\\u0027\\u0026\\u0060\\uD83D\\uDE00\""
        );
        assert_eq!(to_json("\u{7f}\u{1}").unwrap(), "\"\\u007F\\u0001\"");
    }

    #[test]
    fn indented_like_write_indented() {
        let nl = NEW_LINE;
        let value = serde_json::json!({"a": [1, {"b": "é\"<"}], "c": {}, "d": []});
        let expected = format!("{{{nl}  \"a\": [{nl}    1,{nl}    {{{nl}      \"b\": \"é\\\"<\"{nl}    }}{nl}  ],{nl}  \"c\": {{}},{nl}  \"d\": []{nl}}}");
        assert_eq!(to_json_indented_relaxed(&value).unwrap(), expected);
    }
}
