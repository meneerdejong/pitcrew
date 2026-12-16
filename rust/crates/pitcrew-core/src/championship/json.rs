//! JSON as `System.Text.Json` writes and reads it, so a season, career or grid file written by one app loads in the
//! other. Writing: the same property names and order, indented by two spaces with the platform's line ending, numbers
//! in .NET's shortest form (`1`, not `1.0`; `1E-05`), and text escaped as .NET's default encoder does (everything
//! outside plain ASCII as `\uXXXX`). Reading: a property that is missing keeps its default, an unknown one is skipped,
//! and `null` for a value that has a default gives that default.

use serde::de::DeserializeOwned;
use serde::{Deserialize, Deserializer, Serialize};

pub use crate::dotnet::json::NEW_LINE;

/// `null` in the file for a value that is never null here: the default.
pub fn null_default<'de, D, T>(deserializer: D) -> Result<T, D::Error>
where
    D: Deserializer<'de>,
    T: Default + Deserialize<'de>,
{
    Ok(Option::<T>::deserialize(deserializer)?.unwrap_or_default())
}

/// `JsonIgnoreCondition.WhenWritingNull`: a value that is not there is not written.
pub trait SkipNull {
    fn skip_null(&self) -> bool {
        false
    }
}

impl SkipNull for i32 {}
impl SkipNull for f32 {}
impl SkipNull for f64 {}
impl SkipNull for bool {}
impl SkipNull for String {}
impl<T> SkipNull for Vec<T> {}
impl<T> SkipNull for Option<T> {
    fn skip_null(&self) -> bool {
        self.is_none()
    }
}

/// A plain data class of the C#: public fields, the C# initialisers as `Default`, PascalCase property names in JSON.
macro_rules! dto {
    ($(#[$m:meta])* pub struct $name:ident { $( $(#[$fm:meta])* pub $f:ident : $t:ty = $d:expr ),* $(,)? }) => {
        $(#[$m])*
        #[derive(Debug, Clone, PartialEq, serde::Serialize, serde::Deserialize)]
        #[serde(rename_all = "PascalCase", default)]
        pub struct $name {
            $(
                $(#[$fm])*
                #[serde(
                    deserialize_with = "crate::championship::json::null_default",
                    skip_serializing_if = "crate::championship::json::SkipNull::skip_null"
                )]
                pub $f: $t
            ),*
        }
        impl Default for $name {
            fn default() -> Self {
                Self { $( $f: $d ),* }
            }
        }
        impl crate::championship::json::SkipNull for $name {}
    };
}
pub(crate) use dto;

/// An enum that is a number in JSON (what `System.Text.Json` does without a converter). A number that is no variant
/// reads as the first one.
macro_rules! int_enum {
    ($(#[$m:meta])* pub enum $name:ident { $first:ident = $fn:expr $(, $v:ident = $n:expr )* $(,)? }) => {
        $(#[$m])*
        #[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
        #[repr(i32)]
        pub enum $name { $first = $fn $(, $v = $n )* }
        impl Default for $name {
            fn default() -> Self {
                $name::$first
            }
        }
        impl serde::Serialize for $name {
            fn serialize<S: serde::Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
                serializer.serialize_i32(*self as i32)
            }
        }
        impl<'de> serde::Deserialize<'de> for $name {
            fn deserialize<D: serde::Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
                let n = <i32 as serde::Deserialize>::deserialize(deserializer)?;
                Ok(match n { $( x if x == $n => $name::$v, )* _ => $name::$first })
            }
        }
        impl crate::championship::json::SkipNull for $name {}
    };
}
pub(crate) use int_enum;

/// `JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true })`.
pub fn to_string_indented<T: Serialize + ?Sized>(value: &T) -> String {
    write(value, true)
}

/// `JsonSerializer.Serialize(value)`.
pub fn to_string<T: Serialize + ?Sized>(value: &T) -> String {
    write(value, false)
}

/// `JsonSerializer.Deserialize<T>(text)`; a byte order mark in front is skipped, as `File.ReadAllText` does.
pub fn from_str<T: DeserializeOwned>(text: &str) -> Result<T, serde_json::Error> {
    serde_json::from_str(text.strip_prefix('\u{feff}').unwrap_or(text))
}

fn write<T: Serialize + ?Sized>(value: &T, indented: bool) -> String {
    // The one writer of both crates (`crate::dotnet::json`): numbers and text as System.Text.Json writes them
    let text = if indented { crate::dotnet::json::to_json_indented(value) } else { crate::dotnet::json::to_json(value) };
    text.expect("a value of these types always serialises")
}
#[cfg(test)]
mod tests {
    use super::*;

    // What System.Text.Json (.NET 10) wrote for the same values
    #[test]
    fn numbers_are_written_as_dotnet_writes_them() {
        let floats: [f32; 17] =
            [1.0, 0.0, 1e-5, 0.0001, 0.85, 1e7, 1.5e8, 123456.7, 16777216.0, 1e15, 1e16, 1.2345678e-7, -0.5, 0.00012345, 1e8, 1e9, 1.5e9];
        assert_eq!(
            to_string(&floats[..]),
            "[1,0,1E-05,0.0001,0.85,10000000,150000000,123456.7,16777216,1E+15,1E+16,1.2345679E-07,-0.5,0.00012345,100000000,1E+09,1.5E+09]"
        );
        let doubles: [f64; 12] = [1.0, 0.0, 1e-5, 0.0001, 95.5, 1e14, 1e15, 1e16, 123456789012345678.0, 1.5e-7, 77.03, 100.0];
        assert_eq!(
            to_string(&doubles[..]),
            "[1,0,1E-05,0.0001,95.5,100000000000000,1000000000000000,10000000000000000,1.2345678901234568E+17,1.5E-07,77.03,100]"
        );
    }

    #[test]
    fn text_is_escaped_as_dotnet_escapes_it() {
        assert_eq!(
            to_string("é'\"<>&+`\t\n\u{7f}\u{a0}ñ/\\ 日本 😀"),
            r#""\u00E9\u0027\u0022\u003C\u003E\u0026\u002B\u0060\t\n\u007F\u00A0\u00F1/\\ \u65E5\u672C \uD83D\uDE00""#
        );
        let back: String = from_str(&to_string("é'\"<>&+`\t\n ñ 日本 😀")).unwrap();
        assert_eq!(back, "é'\"<>&+`\t\n ñ 日本 😀");
    }

    dto! {
        pub struct Inner {
            pub name: String = "x".to_string(),
            pub level: Option<i32> = None,
        }
    }

    dto! {
        pub struct Outer {
            pub season_id: String = String::new(),
            pub is_active: bool = true,
            pub items: Vec<Inner> = Vec::new(),
            pub empty: Vec<i32> = Vec::new(),
            pub inner: Option<Inner> = None,
        }
    }

    #[test]
    fn indented_like_dotnet_and_nulls_left_out() {
        let value = Outer { season_id: "s".into(), items: vec![Inner::default(), Inner { name: "y".into(), level: Some(4) }], ..Default::default() };
        let expected = [
            "{",
            "  \"SeasonId\": \"s\",",
            "  \"IsActive\": true,",
            "  \"Items\": [",
            "    {",
            "      \"Name\": \"x\"",
            "    },",
            "    {",
            "      \"Name\": \"y\",",
            "      \"Level\": 4",
            "    }",
            "  ],",
            "  \"Empty\": []",
            "}",
        ]
        .join(NEW_LINE);
        assert_eq!(to_string_indented(&value), expected);
        assert_eq!(from_str::<Outer>(&expected).unwrap(), value);
    }

    #[test]
    fn missing_unknown_and_null_properties_read_as_dotnet_reads_them() {
        let read: Outer = from_str("\u{feff}{\"SeasonId\":null,\"Items\":null,\"Later\":{\"a\":[1]},\"Inner\":{\"Level\":null}}").unwrap();
        assert_eq!(read, Outer { inner: Some(Inner::default()), ..Default::default() });
        // Property names are compared exactly, as System.Text.Json does by default
        assert_eq!(from_str::<Outer>("{\"seasonId\":\"s\"}").unwrap().season_id, "");
    }

    int_enum! {
        pub enum Colour { Red = 0, Green = 1, Blue = 2 }
    }

    #[test]
    fn enums_are_numbers() {
        assert_eq!(to_string(&[Colour::Green, Colour::Blue][..]), "[1,2]");
        assert_eq!(from_str::<Vec<Colour>>("[2,0,9]").unwrap(), vec![Colour::Blue, Colour::Red, Colour::Red]);
    }
}
