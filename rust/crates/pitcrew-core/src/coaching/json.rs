//! JSON read with the members of an object in the order of the file, as `JsonElement.EnumerateObject` gives them.
//! `serde_json::Value` sorts them by name; the track guides are written out in the order of the file, and the track
//! history is searched in it.

use std::fmt;

use serde::de::{Deserialize, Deserializer, MapAccess, SeqAccess, Visitor};

#[derive(Debug, Clone, PartialEq)]
pub(crate) enum Json {
    Null,
    Bool(bool),
    Int(i64),
    UInt(u64),
    Float(f64),
    String(String),
    Array(Vec<Json>),
    Object(Vec<(String, Json)>),
}

impl Json {
    pub fn parse(text: &str) -> Result<Json, serde_json::Error> {
        serde_json::from_str(text.trim_start_matches('\u{feff}'))
    }

    /// `TryGetProperty`: the member of that name (the last one when it is there twice), `None` when this is no object
    /// or has none.
    pub fn get(&self, name: &str) -> Option<&Json> {
        match self {
            Json::Object(members) => members.iter().rev().find(|(k, _)| k == name).map(|(_, v)| v),
            _ => None,
        }
    }

    pub fn members(&self) -> &[(String, Json)] {
        match self {
            Json::Object(members) => members,
            _ => &[],
        }
    }

    pub fn items(&self) -> &[Json] {
        match self {
            Json::Array(items) => items,
            _ => &[],
        }
    }

    pub fn as_str(&self) -> Option<&str> {
        match self {
            Json::String(s) => Some(s),
            _ => None,
        }
    }

    /// A string member, "" when it is missing or no string.
    pub fn str_of(&self, name: &str) -> &str {
        self.get(name).and_then(Json::as_str).unwrap_or("")
    }

    /// `TryGetInt32`: only a number written as a whole number that fits.
    pub fn as_i32(&self) -> Option<i32> {
        match *self {
            Json::Int(v) => i32::try_from(v).ok(),
            Json::UInt(v) => i32::try_from(v).ok(),
            _ => None,
        }
    }

    /// `GetSingle` of a number.
    pub fn as_f32(&self) -> Option<f32> {
        match *self {
            Json::Int(v) => Some(v as f32),
            Json::UInt(v) => Some(v as f32),
            Json::Float(v) => Some(v as f32),
            _ => None,
        }
    }

    /// `GetRawText` for the values the guides print that way: a number as it is written.
    pub fn raw_text(&self) -> String {
        match self {
            Json::Null => "null".to_string(),
            Json::Bool(b) => b.to_string(),
            Json::Int(v) => v.to_string(),
            Json::UInt(v) => v.to_string(),
            Json::Float(v) => v.to_string(),
            Json::String(s) => serde_json::to_string(s).unwrap_or_default(),
            Json::Array(_) | Json::Object(_) => String::new(),
        }
    }
}

impl<'de> Deserialize<'de> for Json {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Json, D::Error> {
        struct JsonVisitor;

        impl<'de> Visitor<'de> for JsonVisitor {
            type Value = Json;

            fn expecting(&self, f: &mut fmt::Formatter) -> fmt::Result {
                f.write_str("any JSON value")
            }
            fn visit_bool<E>(self, v: bool) -> Result<Json, E> {
                Ok(Json::Bool(v))
            }
            fn visit_i64<E>(self, v: i64) -> Result<Json, E> {
                Ok(Json::Int(v))
            }
            fn visit_u64<E>(self, v: u64) -> Result<Json, E> {
                Ok(i64::try_from(v).map(Json::Int).unwrap_or(Json::UInt(v)))
            }
            fn visit_f64<E>(self, v: f64) -> Result<Json, E> {
                Ok(Json::Float(v))
            }
            fn visit_str<E>(self, v: &str) -> Result<Json, E> {
                Ok(Json::String(v.to_string()))
            }
            fn visit_string<E>(self, v: String) -> Result<Json, E> {
                Ok(Json::String(v))
            }
            fn visit_unit<E>(self) -> Result<Json, E> {
                Ok(Json::Null)
            }
            fn visit_none<E>(self) -> Result<Json, E> {
                Ok(Json::Null)
            }
            fn visit_seq<A: SeqAccess<'de>>(self, mut seq: A) -> Result<Json, A::Error> {
                let mut items = Vec::new();
                while let Some(item) = seq.next_element()? {
                    items.push(item);
                }
                Ok(Json::Array(items))
            }
            fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<Json, A::Error> {
                let mut members = Vec::new();
                while let Some((name, value)) = map.next_entry::<String, Json>()? {
                    members.push((name, value));
                }
                Ok(Json::Object(members))
            }
        }

        deserializer.deserialize_any(JsonVisitor)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn members_keep_the_order_of_the_file() {
        let json = Json::parse(r#"{"zeta": 1, "alpha": [true, null, 2.5, "x"], "mid": {"b": 1, "a": 2}, "zeta": 7}"#).unwrap();
        let names: Vec<&str> = json.members().iter().map(|(k, _)| k.as_str()).collect();
        assert_eq!(names, ["zeta", "alpha", "mid", "zeta"]);
        assert_eq!(json.get("zeta").and_then(Json::as_i32), Some(7));
        assert_eq!(json.get("alpha").unwrap().items().len(), 4);
        assert_eq!(json.get("alpha").unwrap().items()[2].as_i32(), None);
        assert_eq!(json.get("alpha").unwrap().items()[2].as_f32(), Some(2.5));
        assert_eq!(json.get("mid").unwrap().members()[0].0, "b");
        assert_eq!(json.str_of("nothing"), "");
        assert_eq!(Json::Int(12).raw_text(), "12");
    }
}
