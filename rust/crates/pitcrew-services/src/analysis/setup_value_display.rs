//! Port of `SetupValueDisplay.cs`: one value of a setup as a line for the setup panels ("Tyre wear: FL 12.5% · FR 3%").
//!
//! The C# takes a `JsonElement`; here it is the `serde_json::Value` the server client of this crate hands out. Two
//! things follow from that: the members of an object come in the order of their names (a `Value` does not keep the
//! order of the document), and an object or list inside a value is written compactly, not as it stood in the text.

use super::text::custom_f64;
use pitcrew_core::championship::dotnet::{char_to_upper_invariant, contains_ignore_case, to_upper_invariant};
use serde_json::Value;

pub fn format(name: &str, value: &Value) -> String {
    let mut label = name.replace('_', " ");
    if let Some(first) = label.chars().next() {
        label = format!("{}{}", char_to_upper_invariant(first), &label[first.len_utf8()..]);
    }
    let temp = contains_ignore_case(name, "temp");
    let share = contains_ignore_case(name, "wear");
    let number = |v: &Value| -> String {
        let Value::Number(n) = v else {
            // (`JsonElement.ToString()`)
            return match v {
                Value::String(s) => s.clone(),
                Value::Bool(true) => "True".to_string(),
                Value::Bool(false) => "False".to_string(),
                Value::Null => String::new(),
                other => other.to_string(),
            };
        };
        let d = n.as_f64().unwrap_or(f64::NAN);
        if share && d.abs() <= 1.0 {
            return format!("{}%", custom_f64(d * 100.0, 1, 0, 1));
        }
        if temp {
            format!("{} °C", custom_f64(d, 1, 0, 0))
        } else {
            custom_f64(d, 1, 0, 2)
        }
    };
    match value {
        Value::Object(members) => {
            let parts: Vec<String> = members.iter().map(|(key, v)| format!("{} {}", to_upper_invariant(key), number(v))).collect();
            format!("{label}: {}", parts.join(" · "))
        }
        Value::Array(items) => format!("{label}: {}", items.iter().map(number).collect::<Vec<_>>().join(" · ")),
        _ => format!("{label}: {}", number(value)),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn a_setup_value_is_a_line_with_its_name_and_unit() {
        assert_eq!(format("wing_rear", &json!(7)), "Wing rear: 7");
        assert_eq!(format("brake_bias", &json!(58.456)), "Brake bias: 58.46");
        assert_eq!(format("tyre_temp", &json!({ "fl": 88.6, "fr": 91.2 })), "Tyre temp: FL 89 °C · FR 91 °C");
        assert_eq!(format("tyre_wear", &json!([0.125, 0.03, 12.5])), "Tyre wear: 12.5% · 3% · 12.5");
        assert_eq!(format("compound", &json!("Soft")), "Compound: Soft");
        assert_eq!(format("", &json!(true)), ": True");
        assert_eq!(format("x", &json!(null)), "X: ");
    }
}
