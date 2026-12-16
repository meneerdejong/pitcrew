//! The pieces of .NET the Paint Booth leans on, kept the same so that the port finds, sorts and names files as the
//! C# does: `Path`, `Directory`, `File`, `BitConverter` (with the texts of its exceptions, which end up in what the
//! browser is shown), and the string comparers.

use std::cmp::Ordering;
use std::collections::HashMap;
use std::fs;
use std::io::{self, Read};
use std::path::Path;
use std::sync::OnceLock;
use std::time::UNIX_EPOCH;
#[cfg(test)]
use std::time::{Duration, SystemTime};

use super::{PbError, PbResult};
use crate::phrases::dotnet;

// ---- Path ----

fn is_separator(c: char) -> bool {
    c == '/' || (cfg!(windows) && c == '\\')
}

/// `Path.DirectorySeparatorChar`.
pub const SEPARATOR: char = if cfg!(windows) { '\\' } else { '/' };

fn is_rooted(path: &str) -> bool {
    let mut chars = path.chars();
    match chars.next() {
        Some(c) if is_separator(c) => true,
        Some(c) if cfg!(windows) && c.is_ascii_alphabetic() => chars.next() == Some(':'),
        _ => false,
    }
}

/// `Path.Combine(a, b)`.
pub fn combine(a: &str, b: &str) -> String {
    if b.is_empty() {
        return a.to_owned();
    }
    if a.is_empty() || is_rooted(b) {
        return b.to_owned();
    }
    let last = a.chars().next_back().unwrap_or(SEPARATOR);
    if is_separator(last) || (cfg!(windows) && last == ':') {
        format!("{a}{b}")
    } else {
        format!("{a}{SEPARATOR}{b}")
    }
}

/// `Path.Combine` of more than two parts.
pub fn combine_all(parts: &[&str]) -> String {
    let mut out = String::new();
    for part in parts {
        out = combine(&out, part);
    }
    out
}

/// `Path.GetFileName`.
pub fn file_name(path: &str) -> &str {
    let cut = path.rfind(|c: char| is_separator(c) || (cfg!(windows) && c == ':')).map_or(0, |i| i + 1);
    &path[cut..]
}

/// `Path.GetExtension`: with its point, empty when there is none (or the name ends in a point).
#[cfg(test)]
pub fn extension(path: &str) -> &str {
    let name = file_name(path);
    match name.rfind('.') {
        Some(i) if i + 1 < name.len() => &name[i..],
        _ => "",
    }
}

/// `Path.GetFileNameWithoutExtension`.
#[cfg(test)]
pub fn file_name_without_extension(path: &str) -> &str {
    let name = file_name(path);
    match name.rfind('.') {
        Some(i) => &name[..i],
        None => name,
    }
}

/// `Path.ChangeExtension(path, extension)` (the extension given with its point).
pub fn change_extension(path: &str, extension: &str) -> String {
    if path.is_empty() {
        return String::new();
    }
    let name_start = path.len() - file_name(path).len();
    let stem_end = match path[name_start..].rfind('.') {
        Some(i) => name_start + i,
        None => path.len(),
    };
    format!("{}{}", &path[..stem_end], extension)
}

// ---- Directory and File ----

pub fn dir_exists(path: &str) -> bool {
    !path.is_empty() && Path::new(path).is_dir()
}

/// `File.Exists`: there, and no folder.
pub fn file_exists(path: &str) -> bool {
    !path.is_empty() && fs::metadata(path).map(|m| !m.is_dir()).unwrap_or_else(|_| fs::symlink_metadata(path).map(|m| !m.is_dir()).unwrap_or(false))
}

fn entries(dir: &str, folders: bool) -> PbResult<Vec<String>> {
    let mut out = Vec::new();
    for entry in fs::read_dir(dir)? {
        let entry = entry?;
        let name = entry.file_name().to_string_lossy().into_owned();
        let is_dir = fs::metadata(entry.path()).map(|m| m.is_dir()).unwrap_or(false);
        if is_dir == folders {
            out.push(combine(dir, &name));
        }
    }
    Ok(out)
}

/// `Directory.GetDirectories(dir)`: in the order the file system gives them.
pub fn get_directories(dir: &str) -> PbResult<Vec<String>> {
    entries(dir, true)
}

/// `Directory.GetFiles(dir)` or `Directory.GetFiles(dir, "*.ext")` (`extension` with its point). Windows matches a
/// pattern without looking at upper and lower case, Linux does look.
pub fn get_files(dir: &str, extension: Option<&str>) -> PbResult<Vec<String>> {
    let mut files = entries(dir, false)?;
    if let Some(extension) = extension {
        files.retain(|f| {
            let name = file_name(f);
            if cfg!(windows) {
                ends_with_ignore_case(name, extension)
            } else {
                name.ends_with(extension)
            }
        });
    }
    Ok(files)
}

/// The text of a file as `File.ReadAllText` and `StreamReader` read it: a byte order mark decides, else UTF-8.
pub fn decode_text(bytes: &[u8]) -> String {
    if let Some(rest) = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]) {
        return String::from_utf8_lossy(rest).into_owned();
    }
    let utf16 = |rest: &[u8], big: bool| {
        let units: Vec<u16> =
            rest.chunks_exact(2).map(|p| if big { u16::from_be_bytes([p[0], p[1]]) } else { u16::from_le_bytes([p[0], p[1]]) }).collect();
        String::from_utf16_lossy(&units)
    };
    if let Some(rest) = bytes.strip_prefix(&[0xFF, 0xFE]) {
        return utf16(rest, false);
    }
    if let Some(rest) = bytes.strip_prefix(&[0xFE, 0xFF]) {
        return utf16(rest, true);
    }
    String::from_utf8_lossy(bytes).into_owned()
}

pub fn read_all_text(path: &str) -> PbResult<String> {
    Ok(decode_text(&fs::read(path)?))
}

pub fn read_all_bytes(path: &str) -> PbResult<Vec<u8>> {
    Ok(fs::read(path)?)
}

/// `File.WriteAllText`: UTF-8 without a byte order mark.
pub fn write_all_text(path: &str, text: &str) -> PbResult<()> {
    Ok(fs::write(path, text.as_bytes())?)
}

pub fn write_all_bytes(path: &str, bytes: &[u8]) -> PbResult<()> {
    Ok(fs::write(path, bytes)?)
}

pub fn create_directory(path: &str) -> PbResult<()> {
    Ok(fs::create_dir_all(path)?)
}

/// The first `count` bytes of a file, or fewer when it is shorter (`FileStream.Read` into a buffer).
pub fn read_prefix(path: &str, count: usize) -> io::Result<Vec<u8>> {
    let mut out = Vec::with_capacity(count);
    fs::File::open(path)?.take(count as u64).read_to_end(&mut out)?;
    Ok(out)
}

/// `FileInfo.Length` and `FileInfo.LastWriteTimeUtc.Ticks` (100 ns since the year 1).
pub fn length_and_ticks(path: &str) -> PbResult<(u64, i64)> {
    let meta = fs::metadata(path)?;
    let modified = meta.modified()?;
    let since_1970 = match modified.duration_since(UNIX_EPOCH) {
        Ok(after) => (after.as_nanos() / 100) as i64,
        Err(before) => -((before.duration().as_nanos() / 100) as i64),
    };
    Ok((meta.len(), since_1970 + 621_355_968_000_000_000))
}

/// The time a number of .NET ticks stands for (for the tests, which give their made-up game files a fixed date).
#[cfg(test)]
pub fn time_of_ticks(ticks: i64) -> SystemTime {
    let since_1970 = (ticks - 621_355_968_000_000_000).max(0) as u64;
    UNIX_EPOCH + Duration::from_nanos(since_1970 * 100)
}

// ---- text ----

/// `Encoding.Latin1.GetString`.
pub fn latin1(bytes: &[u8]) -> String {
    bytes.iter().map(|b| *b as char).collect()
}

/// `Encoding.ASCII.GetString`: a byte above 127 is a question mark.
pub fn ascii(bytes: &[u8]) -> String {
    bytes.iter().map(|b| if *b < 128 { *b as char } else { '?' }).collect()
}

fn upper_units(text: &str) -> impl Iterator<Item = u16> + '_ {
    text.chars().flat_map(|c| {
        let mut units = [0u16; 2];
        dotnet::to_upper_invariant(c).encode_utf16(&mut units).to_vec()
    })
}

/// `string.Equals(a, b, StringComparison.OrdinalIgnoreCase)`.
pub fn eq_ignore_case(a: &str, b: &str) -> bool {
    upper_units(a).eq(upper_units(b))
}

/// `StringComparer.OrdinalIgnoreCase.Compare`.
pub fn cmp_ordinal_ignore_case(a: &str, b: &str) -> Ordering {
    upper_units(a).cmp(upper_units(b))
}

/// `StringComparer.Ordinal.Compare`: by UTF-16 unit.
#[cfg(test)]
pub fn cmp_ordinal(a: &str, b: &str) -> Ordering {
    a.encode_utf16().cmp(b.encode_utf16())
}

fn upper(text: &str) -> String {
    text.chars().map(dotnet::to_upper_invariant).collect()
}

/// `a.Contains(b, StringComparison.OrdinalIgnoreCase)`.
pub fn contains_ignore_case(a: &str, b: &str) -> bool {
    upper(a).contains(&upper(b))
}

pub fn starts_with_ignore_case(a: &str, b: &str) -> bool {
    upper(a).starts_with(&upper(b))
}

pub fn ends_with_ignore_case(a: &str, b: &str) -> bool {
    upper(a).ends_with(&upper(b))
}

/// `string.Length`.
pub fn utf16_len(text: &str) -> usize {
    text.encode_utf16().count()
}

// ---- letters without their accents ----

/// What .NET says of the characters of the Basic Multilingual Plane (written by the golden generator, .NET 10):
/// which are non-spacing marks, and which fall apart (`NormalizationForm.FormD`) into something with a plain letter
/// or digit in it.
struct Fold {
    marks: Vec<(u32, u32)>,
    letters: HashMap<u32, &'static str>,
}

fn fold() -> &'static Fold {
    static FOLD: OnceLock<Fold> = OnceLock::new();
    FOLD.get_or_init(|| {
        let mut fold = Fold { marks: Vec::new(), letters: HashMap::new() };
        for line in include_str!("testdata/unicode_fold.txt").lines() {
            let mut parts = line.split(' ');
            match (parts.next(), parts.next(), parts.next()) {
                (Some("M"), Some(from), Some(to)) => {
                    if let (Ok(from), Ok(to)) = (u32::from_str_radix(from, 16), u32::from_str_radix(to, 16)) {
                        fold.marks.push((from, to));
                    }
                }
                (Some("D"), Some(code), Some(text)) => {
                    if let Ok(code) = u32::from_str_radix(code, 16) {
                        fold.letters.insert(code, text);
                    }
                }
                _ => {}
            }
        }
        fold
    })
}

/// `CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark` for a UTF-16 unit; a character outside
/// the Basic Multilingual Plane is two surrogates there, and those are no marks.
pub fn is_non_spacing_mark(c: char) -> bool {
    let code = c as u32;
    let marks = &fold().marks;
    let at = marks.partition_point(|(_, to)| *to < code);
    marks.get(at).is_some_and(|(from, _)| *from <= code)
}

/// A character as `Normalize(FormD)`, without its non-spacing marks and in lower case, leaves it: `é` is `e`. In the
/// answer a point stands for anything that is no plain letter or digit. `None`: the character stays what it is.
pub fn unaccented(c: char) -> Option<&'static str> {
    fold().letters.get(&(c as u32)).copied()
}

// ---- the order of a culture ----

/// The characters of ASCII in the order of ICU's root collation, which .NET uses for `StringComparer.CurrentCulture`
/// (checked against .NET 10 by the golden file); the letters follow.
const ASCII_ORDER: &str = " _-,;:!?.'\"()[]{}@*/\\&#%`^+<=>|~$0123456789";

struct Weights {
    primary: Vec<u32>,
    secondary: Vec<u32>,
    tertiary: Vec<u32>,
}

fn weights(text: &str) -> Weights {
    fn push(w: &mut Weights, primary: u32, secondary: u32, tertiary: u32) {
        w.primary.push(primary);
        w.secondary.push(secondary);
        w.tertiary.push(tertiary);
    }
    let mut w = Weights { primary: Vec::new(), secondary: Vec::new(), tertiary: Vec::new() };
    for c in text.chars() {
        let upper = u32::from(c.is_uppercase());
        if c.is_ascii_alphabetic() {
            push(&mut w, 1000 + u32::from(c.to_ascii_lowercase() as u8), 0, upper);
        } else if let Some(at) = ASCII_ORDER.find(c) {
            push(&mut w, 100 + at as u32, 0, 0);
        } else if c.is_ascii_whitespace() {
            push(&mut w, 50 + c as u32, 0, 0);
        } else if c.is_ascii() || is_non_spacing_mark(c) {
            // A control character weighs nothing; a loose accent only tells two equal words apart
            if let Some(last) = w.secondary.last_mut().filter(|_| !c.is_ascii()) {
                *last = c as u32;
            }
        } else if let Some(plain) = unaccented(c) {
            for (i, p) in plain.chars().enumerate() {
                let primary = if p.is_ascii_alphabetic() {
                    1000 + p as u32
                } else {
                    ASCII_ORDER.find(p).map_or(99, |at| 100 + at as u32)
                };
                push(&mut w, primary, if i == 0 { c as u32 } else { 0 }, upper);
            }
        } else {
            push(&mut w, 2000 + c as u32, 0, upper);
        }
    }
    w
}

/// `StringComparer.CurrentCulture.Compare` (`ignore_case`: `CurrentCultureIgnoreCase`), near enough for the names
/// of cars and files: first the letters and digits, then the accents, then lower case before upper case. An
/// approximation of ICU's root collation, not ICU.
pub fn cmp_culture(a: &str, b: &str, ignore_case: bool) -> Ordering {
    let (wa, wb) = (weights(a), weights(b));
    let mut order = wa.primary.cmp(&wb.primary).then_with(|| wa.secondary.cmp(&wb.secondary));
    if !ignore_case {
        order = order.then_with(|| wa.tertiary.cmp(&wb.tertiary));
    }
    order
}

// ---- BitConverter ----

/// `ArgumentOutOfRangeException` of `BitConverter` for a start outside the array.
pub const MSG_START_INDEX: &str =
    "Index was out of range. Must be non-negative and less than the size of the collection. (Parameter 'startIndex')";
/// `ArgumentException` of `BitConverter` for a value that does not fit before the end.
pub const MSG_TOO_SMALL: &str =
    "Destination array is not long enough to copy all the items in the collection. Check array index and length. (Parameter 'value')";
/// `IndexOutOfRangeException`.
pub const MSG_INDEX: &str = "Index was outside the bounds of the array.";
/// `NullReferenceException`.

/// Where `BitConverter.ToXxx(data, start)` reads `size` bytes, or the text of the exception it throws.
pub fn bc_at(len: usize, start: i64, size: usize) -> Result<usize, &'static str> {
    if start < 0 || start >= len as i64 {
        return Err(MSG_START_INDEX);
    }
    if start > len as i64 - size as i64 {
        return Err(MSG_TOO_SMALL);
    }
    Ok(start as usize)
}

pub fn bc_u16(data: &[u8], start: i64) -> Result<u16, &'static str> {
    let at = bc_at(data.len(), start, 2)?;
    Ok(u16::from_le_bytes([data[at], data[at + 1]]))
}

pub fn bc_u32(data: &[u8], start: i64) -> Result<u32, &'static str> {
    let at = bc_at(data.len(), start, 4)?;
    Ok(u32::from_le_bytes([data[at], data[at + 1], data[at + 2], data[at + 3]]))
}

pub fn bc_i32(data: &[u8], start: i64) -> Result<i32, &'static str> {
    bc_u32(data, start).map(|v| v as i32)
}

pub fn bc_f32(data: &[u8], start: i64) -> Result<f32, &'static str> {
    bc_u32(data, start).map(f32::from_bits)
}

/// `data[index]`.
pub fn byte_at(data: &[u8], index: i64) -> Result<u8, &'static str> {
    usize::try_from(index).ok().and_then(|i| data.get(i)).copied().ok_or(MSG_INDEX)
}

/// An exception of .NET itself (no PaintBoothException, no IOException), with its text.
pub fn other(message: &str) -> PbError {
    PbError::error(message)
}

/// `Math.Min(float, float)`.
pub fn min_f32(a: f32, b: f32) -> f32 {
    if a.is_nan() || b.is_nan() {
        f32::NAN
    } else if a < b || (a == b && a.is_sign_negative()) {
        a
    } else {
        b
    }
}

/// `Math.Max(float, float)`.
pub fn max_f32(a: f32, b: f32) -> f32 {
    if a.is_nan() || b.is_nan() {
        f32::NAN
    } else if a > b || (a == b && a.is_sign_positive()) {
        a
    } else {
        b
    }
}

/// The floats of an array as the bytes `Buffer.BlockCopy` gives.
pub fn f32_bytes(values: &[f32]) -> Vec<u8> {
    values.iter().flat_map(|v| v.to_le_bytes()).collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn paths_as_dotnet_builds_them() {
        let s = SEPARATOR;
        assert_eq!(combine("a", "b"), format!("a{s}b"));
        assert_eq!(combine("a/", "b"), "a/b");
        assert_eq!(combine("", "b"), "b");
        assert_eq!(combine("a", ""), "a");
        assert_eq!(combine("a", "/b"), "/b");
        assert_eq!(file_name("x/y/z.tar.gz"), "z.tar.gz");
        assert_eq!(extension("x/y.d/z"), "");
        assert_eq!(extension("z.DDS"), ".DDS");
        assert_eq!(extension("z."), "");
        assert_eq!(file_name_without_extension("x/Template_A.b.psd"), "Template_A.b");
        assert_eq!(change_extension("a/b.c/skin.color.png", ".dds"), "a/b.c/skin.color.dds");
        assert_eq!(change_extension("a/b.c/skin", ".dds"), "a/b.c/skin.dds");
        assert_eq!(change_extension("", ".dds"), "");
    }

    #[test]
    fn comparers() {
        assert!(eq_ignore_case("txDiffuse", "TXDIFFUSE"));
        assert!(!eq_ignore_case("a", "ab"));
        assert_eq!(cmp_ordinal_ignore_case("B", "a"), Ordering::Greater);
        assert_eq!(cmp_ordinal("B", "a"), Ordering::Less);
        assert_eq!(cmp_culture("b", "A", true), Ordering::Greater);
        assert_eq!(cmp_culture("a", "A", true), Ordering::Equal);
        assert_eq!(cmp_culture("a", "A", false), Ordering::Less);
        assert_eq!(cmp_culture("\u{e9}a", "eb", true), Ordering::Less);
        assert_eq!(cmp_culture("e", "\u{e9}", true), Ordering::Less);
        assert_eq!(cmp_culture("a_1", "a1", true), Ordering::Less);
        assert_eq!(unaccented('\u{0160}'), Some("s"));
        assert!(is_non_spacing_mark('\u{0301}'));
        assert!(!is_non_spacing_mark('a'));
    }

    #[test]
    fn bit_converter_refuses_as_dotnet_does() {
        let data = [1u8, 0, 0, 0, 2];
        assert_eq!(bc_i32(&data, 0), Ok(1));
        assert_eq!(bc_i32(&data, 2), Err(MSG_TOO_SMALL));
        assert_eq!(bc_i32(&data, 5), Err(MSG_START_INDEX));
        assert_eq!(bc_i32(&data, -1), Err(MSG_START_INDEX));
        assert_eq!(byte_at(&data, 5), Err(MSG_INDEX));
        assert_eq!(time_of_ticks(length_and_ticks_of(time_of_ticks(638_000_000_000_000_000))), time_of_ticks(638_000_000_000_000_000));
    }

    fn length_and_ticks_of(time: SystemTime) -> i64 {
        (time.duration_since(UNIX_EPOCH).unwrap().as_nanos() / 100) as i64 + 621_355_968_000_000_000
    }
}
