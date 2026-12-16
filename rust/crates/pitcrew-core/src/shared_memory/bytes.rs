//! Reading a game's memory as bytes: little-endian numbers and C strings at an offset.
//!
//! Every reader copies the game's bytes first and parses the copy, so a parser is a plain function of `&[u8]` that
//! can be tested anywhere. These helpers panic when the offset is outside the slice, like any slice index: a parser
//! checks the length of its copy once, before the first read.

/// The C# `MemoryMarshal.Read<ushort>` / `accessor.ReadUInt16`.
#[inline]
pub fn u16_at(b: &[u8], o: usize) -> u16 {
    u16::from_le_bytes([b[o], b[o + 1]])
}

#[inline]
pub fn i16_at(b: &[u8], o: usize) -> i16 {
    i16::from_le_bytes([b[o], b[o + 1]])
}

#[inline]
pub fn u32_at(b: &[u8], o: usize) -> u32 {
    u32::from_le_bytes([b[o], b[o + 1], b[o + 2], b[o + 3]])
}

#[inline]
pub fn i32_at(b: &[u8], o: usize) -> i32 {
    u32_at(b, o) as i32
}

#[inline]
pub fn f32_at(b: &[u8], o: usize) -> f32 {
    f32::from_bits(u32_at(b, o))
}

#[inline]
pub fn f64_at(b: &[u8], o: usize) -> f64 {
    let mut raw = [0u8; 8];
    raw.copy_from_slice(&b[o..o + 8]);
    f64::from_le_bytes(raw)
}

/// `N` floats in a row.
#[inline]
pub fn f32s_at<const N: usize>(b: &[u8], o: usize) -> [f32; N] {
    std::array::from_fn(|i| f32_at(b, o + i * 4))
}

/// `N` unsigned integers in a row.
#[inline]
pub fn u32s_at<const N: usize>(b: &[u8], o: usize) -> [u32; N] {
    std::array::from_fn(|i| u32_at(b, o + i * 4))
}

/// The bytes of a C string in a `char[max]` field: up to the first NUL, or the whole field when there is none.
#[inline]
pub fn c_bytes(b: &[u8], o: usize, max: usize) -> &[u8] {
    let field = &b[o..o + max];
    let len = field.iter().position(|&c| c == 0).unwrap_or(max);
    &field[..len]
}

/// A C string as UTF-8, bytes that are not UTF-8 becoming U+FFFD (the C# `Encoding.UTF8.GetString`).
pub fn c_string_utf8_lossy(b: &[u8], o: usize, max: usize) -> String {
    String::from_utf8_lossy(c_bytes(b, o, max)).into_owned()
}

/// A C string that is UTF-8 when it is valid UTF-8, and Latin-1 otherwise (older rFactor 2 content: mods, names).
/// Not trimmed.
pub fn c_string_utf8_or_latin1(b: &[u8], o: usize, max: usize) -> String {
    let bytes = c_bytes(b, o, max);
    match std::str::from_utf8(bytes) {
        Ok(text) => text.to_owned(),
        Err(_) => bytes.iter().map(|&c| c as char).collect(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn numbers_are_little_endian() {
        let b = [0x01, 0x02, 0x03, 0x04, 0x00, 0x00, 0x80, 0x3F, 0xFF, 0xFF];
        assert_eq!(u16_at(&b, 0), 0x0201);
        assert_eq!(u32_at(&b, 0), 0x0403_0201);
        assert_eq!(f32_at(&b, 4), 1.0);
        assert_eq!(i16_at(&b, 8), -1);
        assert_eq!(f64_at(&2.5f64.to_le_bytes(), 0), 2.5);
        assert_eq!(i32_at(&(-7i32).to_le_bytes(), 0), -7);
        let floats: [f32; 2] = f32s_at(&[0, 0, 0x80, 0x3F, 0, 0, 0, 0x40], 0);
        assert_eq!(floats, [1.0, 2.0]);
    }

    #[test]
    fn c_strings_stop_at_the_first_nul_or_the_field_end() {
        let b = *b"Spa\0junk";
        assert_eq!(c_string_utf8_lossy(&b, 0, 8), "Spa");
        assert_eq!(c_string_utf8_lossy(&b, 4, 4), "junk");
        assert_eq!(c_string_utf8_lossy(&[0xFF, b'a', 0], 0, 3), "\u{FFFD}a");
    }

    #[test]
    fn strict_utf8_falls_back_to_latin1() {
        // "Zolder é" in UTF-8, and "é" as the single Latin-1 byte 0xE9.
        assert_eq!(c_string_utf8_or_latin1("é\0".as_bytes(), 0, 3), "é");
        assert_eq!(c_string_utf8_or_latin1(&[b'R', 0xE9, b'n', 0], 0, 4), "Rén");
    }
}
