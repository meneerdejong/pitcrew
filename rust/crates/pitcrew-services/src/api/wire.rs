//! What goes over the wire, written the way the C# writes it.
//!
//! The C# builds its request bodies with `System.Text.Json`. This module writes the same text: numbers as .NET prints
//! them (`0` for a float that is zero, `1E-05`), strings with `JavaScriptEncoder.Default`'s escapes (`+` is
//! `+`, everything outside ASCII is `\uXXXX`). The server reads either spelling the same way, but one request
//! carries a key made of the body's own text (`send_telemetry_batch`), and the golden request tour
//! (`testdata/golden_requests.txt`) compares bodies byte for byte.
//!
//! Also here: `Uri.EscapeDataString`, base64, SHA-256 and gzip, the small things the client leans on.

use std::io::Write;

// The writer itself lives in the core crate, where the app's own files are written with it too
// (`pitcrew_core::dotnet::json`; its number rule is measured in `pitcrew_core::dotnet`'s testdata).
pub use pitcrew_core::dotnet::json::{to_json, to_json_indented, to_json_indented_relaxed, DotNetFormatter};
/// `Uri.EscapeDataString`: everything but letters, digits and `-._~` as %XX of its UTF-8 bytes.
pub fn escape_data_string(text: &str) -> String {
    let mut out = String::with_capacity(text.len());
    for byte in text.bytes() {
        if byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'.' | b'_' | b'~') {
            out.push(byte as char);
        } else {
            out.push_str(&format!("%{byte:02X}"));
        }
    }
    out
}

const BASE64: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

/// `Convert.ToBase64String`.
pub fn base64_encode(data: &[u8]) -> String {
    let mut out = String::with_capacity(data.len().div_ceil(3) * 4);
    for chunk in data.chunks(3) {
        let n = (chunk[0] as u32) << 16 | (*chunk.get(1).unwrap_or(&0) as u32) << 8 | *chunk.get(2).unwrap_or(&0) as u32;
        out.push(BASE64[(n >> 18) as usize & 63] as char);
        out.push(BASE64[(n >> 12) as usize & 63] as char);
        out.push(if chunk.len() > 1 { BASE64[(n >> 6) as usize & 63] as char } else { '=' });
        out.push(if chunk.len() > 2 { BASE64[n as usize & 63] as char } else { '=' });
    }
    out
}

/// `Convert.FromBase64String`: `None` where that throws a FormatException. White space is skipped, as there.
pub fn base64_decode(text: &str) -> Option<Vec<u8>> {
    let clean: Vec<u8> = text.bytes().filter(|b| !matches!(b, b' ' | b'\t' | b'\r' | b'\n')).collect();
    if clean.len() % 4 != 0 {
        return None;
    }
    let mut out = Vec::with_capacity(clean.len() / 4 * 3);
    let last = clean.len() / 4;
    for (index, quad) in clean.chunks(4).enumerate() {
        let padding = quad.iter().rev().take_while(|b| **b == b'=').count();
        if padding > 2 || (padding > 0 && index + 1 != last) {
            return None;
        }
        let mut n = 0u32;
        for (i, byte) in quad.iter().enumerate() {
            let value = if i >= 4 - padding { 0 } else { BASE64.iter().position(|c| c == byte)? as u32 };
            n = n << 6 | value;
        }
        out.push((n >> 16) as u8);
        if padding < 2 {
            out.push((n >> 8) as u8);
        }
        if padding < 1 {
            out.push(n as u8);
        }
    }
    Some(out)
}

/// SHA-256 as lower-case hex (`Convert.ToHexString(SHA256.HashData(..)).ToLowerInvariant()`).
pub fn sha256_hex(data: &[u8]) -> String {
    hex(ring::digest::digest(&ring::digest::SHA256, data).as_ref(), false)
}

pub fn hex(bytes: &[u8], upper: bool) -> String {
    bytes.iter().map(|b| if upper { format!("{b:02X}") } else { format!("{b:02x}") }).collect()
}

/// A JSON body packed as gzip (`GZipStream`, `CompressionLevel.Optimal`). The packed bytes are not those .NET's zlib
/// makes; what unpacks from them is.
pub fn gzip(raw: &[u8]) -> Vec<u8> {
    let mut encoder = flate2::write::GzEncoder::new(Vec::new(), flate2::Compression::default());
    // Writing to a Vec cannot fail
    let _ = encoder.write_all(raw);
    encoder.finish().unwrap_or_default()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn floats_as_dotnet_prints_them() {
        let f = |v: f32| to_json(&v).unwrap();
        assert_eq!(f(0.0), "0");
        assert_eq!(f(-0.0), "-0");
        assert_eq!(f(1.5), "1.5");
        assert_eq!(f(100.0), "100");
        assert_eq!(f(0.1), "0.1");
        assert_eq!(f(0.0001), "0.0001");
        assert_eq!(f(0.00001), "1E-05");
        assert_eq!(f(1e7), "10000000");
        assert_eq!(f(1e8), "100000000");
        assert_eq!(f(1e9), "1E+09");
        assert_eq!(f(12345678.0), "12345678");
        assert_eq!(f(123456790.0), "123456790");
        assert_eq!(f(1.2345678e10), "1.2345678E+10");
        assert_eq!(f(0.000012345), "1.2345E-05");
        assert_eq!(f(-2.5e-7), "-2.5E-07");
        assert_eq!(f(-83.457), "-83.457");
        let d = |v: f64| to_json(&v).unwrap();
        assert_eq!(d(1e16), "10000000000000000");
        assert_eq!(d(1e17), "1E+17");
        assert_eq!(d(1.2345678901234567e16), "12345678901234568");
        assert_eq!(d(1.2345678901234567e18), "1.2345678901234568E+18");
        assert_eq!(d(1.7976931348623157e308), "1.7976931348623157E+308");
        assert_eq!(d(0.25), "0.25");
    }

    #[test]
    fn strings_as_the_default_encoder_writes_them() {
        assert_eq!(to_json("a\"b\\c\n<é>+'&`\u{1F600}").unwrap(),
            "\"a\\u0022b\\\\c\\n\\u003C\\u00E9\\u003E\\u002B\\u0027\\u0026\\u0060\\uD83D\\uDE00\"");
        assert_eq!(to_json("\u{7f}\u{1}").unwrap(), "\"\\u007F\\u0001\"");
    }

    #[test]
    fn indented_like_write_indented() {
        let nl = if cfg!(windows) { "\r\n" } else { "\n" };
        let value = serde_json::json!({"a": [1, {"b": "é\"<"}], "c": {}, "d": []});
        let expected = format!("{{{nl}  \"a\": [{nl}    1,{nl}    {{{nl}      \"b\": \"é\\\"<\"{nl}    }}{nl}  ],{nl}  \"c\": {{}},{nl}  \"d\": []{nl}}}");
        assert_eq!(to_json_indented_relaxed(&value).unwrap(), expected);
    }

    #[test]
    fn escape_base64_and_hash() {
        assert_eq!(escape_data_string("Spa-Francorchamps GP/é~_.|"), "Spa-Francorchamps%20GP%2F%C3%A9~_.%7C");
        for data in [&b""[..], b"a", b"ab", b"abc", b"abcd\xff\x00"] {
            assert_eq!(base64_decode(&base64_encode(data)).as_deref(), Some(data));
        }
        assert_eq!(base64_encode(b"PitCrew"), "UGl0Q3Jldw==");
        assert_eq!(base64_decode("not base64!"), None);
        assert_eq!(base64_decode("abc"), None);
        assert_eq!(sha256_hex(b"abc"), "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
    }
}
