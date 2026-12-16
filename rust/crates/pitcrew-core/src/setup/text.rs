//! The pieces of .NET the setup code leans on, kept the same so both apps read and write the same files and print the
//! same lines: character classes, how numbers are parsed and printed, and dictionaries that keep the order things
//! were put in (as a C# `Dictionary` does while nothing is removed from it).

use crate::championship::dotnet::eq_ignore_case;
use regex::Regex;
use serde::de::{MapAccess, Visitor};
use serde::ser::SerializeMap;
use serde::{Deserialize, Deserializer, Serialize, Serializer};
use std::marker::PhantomData;
use std::sync::LazyLock;

fn class_match(regex: &Regex, c: char) -> bool {
    // .NET looks at one UTF-16 unit at a time: half of a pair is never in a class
    if c as u32 > 0xFFFF {
        return false;
    }
    let mut buffer = [0u8; 4];
    regex.is_match(c.encode_utf8(&mut buffer))
}

/// `char.IsDigit`: the decimal digits of any script (no superscripts or fractions).
pub(crate) fn is_digit(c: char) -> bool {
    static DIGIT: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^\p{Nd}$").expect("digit class"));
    if c.is_ascii() {
        return c.is_ascii_digit();
    }
    class_match(&DIGIT, c)
}

/// `char.IsUpper`: an upper-case letter.
pub(crate) fn is_upper(c: char) -> bool {
    static UPPER: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"^\p{Lu}$").expect("upper class"));
    if c.is_ascii() {
        return c.is_ascii_uppercase();
    }
    class_match(&UPPER, c)
}

/// The white space `NumberStyles.Float` and `NumberStyles.Integer` allow around a number.
fn trim_number(text: &str) -> &str {
    text.trim_matches(|c: char| matches!(c, '\u{9}'..='\u{D}' | ' '))
}

/// `double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, ...)`: white space around it, a sign,
/// digits with a decimal point, an exponent; "NaN" and "Infinity" by name, but not Rust's "inf".
pub(crate) fn parse_double(text: &str) -> Option<f64> {
    let t = trim_number(text);
    if is_plain_number(t.as_bytes()) {
        return t.parse::<f64>().ok();
    }
    match t.to_ascii_lowercase().as_str() {
        "nan" => Some(f64::NAN),
        "infinity" | "+infinity" | "\u{221E}" => Some(f64::INFINITY),
        "-infinity" | "-\u{221E}" => Some(f64::NEG_INFINITY),
        _ => None,
    }
}

/// `[-+]?(digits[.digits] | .digits)([eE][-+]?digits)?`, the whole text.
pub(crate) fn is_plain_number(t: &[u8]) -> bool {
    let mut i = 0;
    if i < t.len() && (t[i] == b'-' || t[i] == b'+') {
        i += 1;
    }
    let whole = t[i..].iter().take_while(|b| b.is_ascii_digit()).count();
    i += whole;
    let mut fraction = 0;
    if i < t.len() && t[i] == b'.' {
        fraction = t[i + 1..].iter().take_while(|b| b.is_ascii_digit()).count();
        if whole == 0 && fraction == 0 {
            return false;
        }
        i += 1 + fraction;
    }
    if whole == 0 && fraction == 0 {
        return false;
    }
    if i < t.len() && (t[i] == b'e' || t[i] == b'E') {
        i += 1;
        if i < t.len() && (t[i] == b'-' || t[i] == b'+') {
            i += 1;
        }
        let exponent = t[i..].iter().take_while(|b| b.is_ascii_digit()).count();
        if exponent == 0 {
            return false;
        }
        i += exponent;
    }
    i == t.len()
}

/// `int.TryParse(text, out n)`: white space around it, a sign, digits; nothing that does not fit an `int`.
pub(crate) fn parse_int(text: &str) -> Option<i32> {
    let t = trim_number(text);
    let digits = t.strip_prefix(['-', '+']).unwrap_or(t);
    if digits.is_empty() || !digits.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    t.parse::<i32>().ok()
}

/// `value.ToString("R", CultureInfo.InvariantCulture)` of a `double` (`crate::dotnet::number`, measured).
pub(crate) fn round_trip_f64(value: f64) -> String {
    crate::dotnet::number::f64_to_string(value)
}

/// `value.ToString("R", CultureInfo.InvariantCulture)` of a `float`.
pub(crate) fn round_trip_f32(value: f32) -> String {
    crate::dotnet::number::f32_to_string(value)
}

/// `value.ToString("F<decimals>", CultureInfo.InvariantCulture)`: the exact value of the number rounded at that
/// decimal, an exact half to the even digit (0.25 is "0.2", 2.5 is "2": what .NET 10 gives, and what Rust's own
/// formatting does).
pub(crate) use crate::dotnet::number::fixed;
/// A map that gives its entries back in the order they were put in, as a C# `Dictionary` does while nothing is taken
/// out of it. For the handful of settings of one car: looked up by walking the entries.
#[derive(Debug, Clone, PartialEq)]
pub struct OrderedMap<K, V> {
    entries: Vec<(K, V)>,
}

impl<K, V> Default for OrderedMap<K, V> {
    fn default() -> Self {
        Self { entries: Vec::new() }
    }
}

impl<K: PartialEq, V> OrderedMap<K, V> {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn len(&self) -> usize {
        self.entries.len()
    }

    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }

    pub fn get(&self, key: &K) -> Option<&V> {
        self.entries.iter().find(|(k, _)| k == key).map(|(_, v)| v)
    }

    pub fn contains_key(&self, key: &K) -> bool {
        self.get(key).is_some()
    }

    /// The C# indexer: a key that is there keeps its place and gets the new value.
    pub fn insert(&mut self, key: K, value: V) {
        match self.entries.iter_mut().find(|(k, _)| *k == key) {
            Some(entry) => entry.1 = value,
            None => self.entries.push((key, value)),
        }
    }

    /// The C# `TryAdd`: only when the key is not there yet.
    pub fn try_add(&mut self, key: K, value: V) -> bool {
        if self.contains_key(&key) {
            return false;
        }
        self.entries.push((key, value));
        true
    }

    pub fn remove(&mut self, key: &K) -> Option<V> {
        let at = self.entries.iter().position(|(k, _)| k == key)?;
        Some(self.entries.remove(at).1)
    }

    pub fn clear(&mut self) {
        self.entries.clear();
    }

    pub fn iter(&self) -> impl Iterator<Item = (&K, &V)> {
        self.entries.iter().map(|(k, v)| (k, v))
    }

    pub fn keys(&self) -> impl Iterator<Item = &K> {
        self.entries.iter().map(|(k, _)| k)
    }
}

impl<K: PartialEq, V> FromIterator<(K, V)> for OrderedMap<K, V> {
    fn from_iter<I: IntoIterator<Item = (K, V)>>(items: I) -> Self {
        let mut map = Self::new();
        for (k, v) in items {
            map.insert(k, v);
        }
        map
    }
}

/// A map from text that ignores case (`StringComparer.OrdinalIgnoreCase`) and keeps the order things were put in. In
/// JSON it is an object.
#[derive(Debug, Clone, PartialEq)]
pub struct CiMap<V> {
    entries: Vec<(String, V)>,
}

impl<V> Default for CiMap<V> {
    fn default() -> Self {
        Self { entries: Vec::new() }
    }
}

impl<V> CiMap<V> {
    pub fn new() -> Self {
        Self::default()
    }

    pub fn len(&self) -> usize {
        self.entries.len()
    }

    pub fn is_empty(&self) -> bool {
        self.entries.is_empty()
    }

    fn position(&self, key: &str) -> Option<usize> {
        self.entries.iter().position(|(k, _)| eq_ignore_case(k, key))
    }

    pub fn get(&self, key: &str) -> Option<&V> {
        self.position(key).map(|at| &self.entries[at].1)
    }

    pub fn get_mut(&mut self, key: &str) -> Option<&mut V> {
        self.position(key).map(|at| &mut self.entries[at].1)
    }

    pub fn contains_key(&self, key: &str) -> bool {
        self.position(key).is_some()
    }

    /// The C# indexer: a key that is there keeps its place (and its spelling) and gets the new value.
    pub fn insert(&mut self, key: &str, value: V) {
        match self.position(key) {
            Some(at) => self.entries[at].1 = value,
            None => self.entries.push((key.to_owned(), value)),
        }
    }

    /// The value at the key, put there first when it is new.
    pub fn get_or_insert_with(&mut self, key: &str, make: impl FnOnce() -> V) -> &mut V {
        let at = match self.position(key) {
            Some(at) => at,
            None => {
                self.entries.push((key.to_owned(), make()));
                self.entries.len() - 1
            }
        };
        &mut self.entries[at].1
    }

    pub fn remove(&mut self, key: &str) -> Option<V> {
        let at = self.position(key)?;
        Some(self.entries.remove(at).1)
    }

    pub fn clear(&mut self) {
        self.entries.clear();
    }

    pub fn iter(&self) -> impl Iterator<Item = (&str, &V)> {
        self.entries.iter().map(|(k, v)| (k.as_str(), v))
    }

    pub fn keys(&self) -> impl Iterator<Item = &str> {
        self.entries.iter().map(|(k, _)| k.as_str())
    }
}

impl<V: Serialize> Serialize for CiMap<V> {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        let mut map = serializer.serialize_map(Some(self.entries.len()))?;
        for (key, value) in &self.entries {
            map.serialize_entry(key, value)?;
        }
        map.end()
    }
}

impl<'de, V: Deserialize<'de>> Deserialize<'de> for CiMap<V> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct MapVisitor<V>(PhantomData<V>);

        impl<'de, V: Deserialize<'de>> Visitor<'de> for MapVisitor<V> {
            type Value = CiMap<V>;

            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("an object")
            }

            fn visit_map<A: MapAccess<'de>>(self, mut access: A) -> Result<Self::Value, A::Error> {
                let mut map = CiMap::new();
                while let Some((key, value)) = access.next_entry::<String, V>()? {
                    map.insert(&key, value);
                }
                Ok(map)
            }

            // `null` in the file for a dictionary: an empty one here.
            fn visit_unit<E: serde::de::Error>(self) -> Result<Self::Value, E> {
                Ok(CiMap::new())
            }
        }

        deserializer.deserialize_any(MapVisitor(PhantomData))
    }
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;

    /// What the C# gave for the same cases (testdata/GoldenGenerator.cs, .NET 10).
    pub(crate) const GOLDEN: &str = include_str!("testdata/golden.txt");

    /// The lines of one section ("== name") of the golden file.
    pub(crate) fn section(name: &str) -> Vec<&'static str> {
        crate::strategy::race_plan::tests::section(GOLDEN, name)
    }

    /// Asserts line for line, so a difference shows the line it is on.
    pub(crate) fn assert_lines(ours: &[String], name: &str) {
        let theirs = section(name);
        for (n, (a, b)) in ours.iter().zip(&theirs).enumerate() {
            assert_eq!(a, b, "section '{name}', line {}", n + 1);
        }
        assert_eq!(ours.len(), theirs.len(), "section '{name}': the number of lines");
    }

    pub(crate) const FLOATS: [f32; 22] = [
        34000.0, 8800.0, 14.6, 0.35, 75.0, 100.0, 1e6, 1e7, 1.5e8, 123456790.0, 1e9, 1e10, 3.4e38, 16777216.0,
        1.2345678e-7, 0.0001, 0.00001, 0.00012345, -0.5, 0.0, -0.0, 1.0e-3,
    ];
    pub(crate) const DOUBLES: [f64; 20] = [
        -30.0, 1.3, 6500.0, 0.0, 70.0, -3.5722627639770508, 1e14, 1e15, 1e16, 1e17, 1.5e17, 0.001, 0.0001, 0.00001,
        1.5e-7, 123456.789, 28.0, 0.1, 1.0 / 3.0, -0.0,
    ];
    const FIXED: [(f64, usize); 26] = [
        (0.25, 1), (0.35, 1), (0.05, 1), (0.15, 1), (0.45, 1), (2.5, 0), (0.5, 0), (1.5, 0), (3.5, 0), (-0.04, 1),
        (-0.05, 1), (0.125, 2), (0.375, 2), (1.005, 2), (12.0, 1), (-3.46, 1), (999.95, 1), (0.0, 1), (4000.4, 0),
        (4000.5, 0), (4001.5, 0), (-0.5, 0), (0.999, 2), (7.25, 1), (7.75, 1), (1e15, 2),
    ];

    #[test]
    fn numbers_print_as_dotnet_prints_them() {
        let floats: Vec<String> = FLOATS.iter().map(|v| round_trip_f32(*v)).collect();
        assert_lines(&floats, "float R");
        let doubles: Vec<String> = DOUBLES.iter().map(|v| round_trip_f64(*v)).collect();
        assert_lines(&doubles, "double R");
        let fixed_doubles: Vec<String> = FIXED.iter().map(|(v, d)| fixed(*v, *d)).collect();
        assert_lines(&fixed_doubles, "double F");
        let fixed_floats: Vec<String> = FIXED.iter().map(|(v, d)| fixed(f64::from(*v as f32), *d)).collect();
        assert_lines(&fixed_floats, "float F");
        assert_eq!(round_trip_f64(f64::NAN), "NaN");
        assert_eq!(round_trip_f32(f32::NEG_INFINITY), "-Infinity");
        assert_eq!(fixed(f64::INFINITY, 1), "Infinity");
    }

    #[test]
    fn numbers_are_read_as_dotnet_reads_them() {
        assert_eq!(parse_double(" -27 "), Some(-27.0));
        assert_eq!(parse_double("1.25"), Some(1.25));
        assert_eq!(parse_double(".5"), Some(0.5));
        assert_eq!(parse_double("5."), Some(5.0));
        assert_eq!(parse_double("+1e3"), Some(1000.0));
        assert_eq!(parse_double("Infinity"), Some(f64::INFINITY));
        assert!(parse_double("NaN").unwrap().is_nan());
        for text in ["", "inf", "1,5", "0x10", "1e", ".", "-", "1 2", "abc", "1.2.3"] {
            assert_eq!(parse_double(text), None, "{text:?}");
        }
        assert_eq!(parse_int(" 6 "), Some(6));
        assert_eq!(parse_int("-3"), Some(-3));
        assert_eq!(parse_int("+3"), Some(3));
        for text in ["", "6.0", "P2", "99999999999", "1e2", "-"] {
            assert_eq!(parse_int(text), None, "{text:?}");
        }
    }

    #[test]
    fn character_classes() {
        assert!(is_digit('7') && is_digit('\u{0663}') && !is_digit('\u{b2}') && !is_digit('x'));
        assert!(is_upper('A') && is_upper('\u{c9}') && !is_upper('a') && !is_upper('1'));
    }

    #[test]
    fn an_ordered_map_keeps_the_order_of_a_dictionary() {
        let mut map: OrderedMap<(i32, i32), &str> = OrderedMap::new();
        map.insert((2, 0), "b");
        map.insert((1, 0), "a");
        map.insert((2, 0), "c");
        assert!(!map.try_add((1, 0), "x") && map.try_add((0, 0), "z"));
        assert_eq!(map.iter().map(|(k, v)| (*k, *v)).collect::<Vec<_>>(), [((2, 0), "c"), ((1, 0), "a"), ((0, 0), "z")]);
        assert_eq!(map.remove(&(1, 0)), Some("a"));
        assert_eq!((map.len(), map.contains_key(&(1, 0)), map.get(&(0, 0))), (2, false, Some(&"z")));
    }

    #[test]
    fn a_text_map_ignores_case_and_is_an_object_in_json() {
        let mut map: CiMap<i32> = CiMap::new();
        map.insert("Camber:Rear", 1);
        map.insert("abs:both", 2);
        map.insert("CAMBER:REAR", 3);
        assert_eq!(map.get("camber:rear"), Some(&3));
        assert_eq!(map.keys().collect::<Vec<_>>(), ["Camber:Rear", "abs:both"]);
        let text = serde_json::to_string(&map).unwrap();
        assert_eq!(text, r#"{"Camber:Rear":3,"abs:both":2}"#);
        let back: CiMap<i32> = serde_json::from_str(r#"{"z":1,"a":2,"Z":5}"#).unwrap();
        assert_eq!(back.iter().map(|(k, v)| (k, *v)).collect::<Vec<_>>(), [("z", 5), ("a", 2)]);
        assert!(serde_json::from_str::<CiMap<i32>>("null").unwrap().is_empty());
        *map.get_or_insert_with("ABS:Both", || 0) += 5;
        assert_eq!(map.remove("Abs:Both"), Some(7));
    }
}
