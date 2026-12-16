//! Port of `Coaching/SpokenNames.cs`.

use super::text::is_digit;

/// A car as the coaches say it. Assetto Corsa gives the car's folder ("tatuusfa1", "ks_toyota_gt86",
/// "tcc_renault_laguna_st") and ACC its model key ("bmw_m4_gt3"): Fred read those out in the opening of 89 of the 904
/// sessions of other players replayed in the night of 26 October 2026, nearly every Assetto Corsa session. The id
/// stays the key everywhere (history, setups, the server); only what is said changes.
pub struct SpokenNames;

impl SpokenNames {
    /// The name the game shows (`display_name`, from AC's ui_car.json; "" when there is none), else the id made
    /// readable: "bmw_m4_gt3" is "BMW M4 GT3", "ks_toyota_gt86" is "Toyota GT86". A name that already reads as one
    /// stays as it is.
    pub fn car(car: &str, display_name: &str) -> String {
        if !display_name.trim().is_empty() {
            return display_name.trim().to_string();
        }
        let s = car.trim();
        if !Self::is_id(s) {
            return s.to_string();
        }
        let mut words: Vec<&str> = s.split('_').filter(|w| !w.is_empty()).collect();
        if words.len() > 1 && words[0] == "ks" {
            words.remove(0); // Kunos' own cars
        }
        words.iter().map(|w| word(w)).collect::<Vec<_>>().join(" ")
    }

    /// A folder or model id rather than a name: no spaces, no capitals, and an underscore or a digit in it.
    pub fn is_id(s: &str) -> bool {
        !s.is_empty() && !s.contains(' ') && s == s.to_lowercase() && (s.contains('_') || s.chars().any(is_digit))
    }
}

// Short words and model codes in capitals (BMW, GT3, MP412C), the rest with a capital first letter
fn word(w: &str) -> String {
    let length = w.chars().count();
    if length <= 3 && w.chars().all(char::is_alphabetic) || length <= 6 && w.chars().any(is_digit) {
        w.to_uppercase()
    } else {
        let mut chars = w.chars();
        match chars.next() {
            Some(first) => first.to_uppercase().collect::<String>() + chars.as_str(),
            None => String::new(),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn an_id_is_made_readable_and_a_name_stays_as_it_is() {
        assert_eq!(SpokenNames::car("bmw_m4_gt3", ""), "BMW M4 GT3");
        assert_eq!(SpokenNames::car("ks_toyota_gt86", ""), "Toyota GT86");
        assert_eq!(SpokenNames::car("tcc_renault_laguna_st", ""), "TCC Renault Laguna ST");
        assert_eq!(SpokenNames::car("tatuusfa1", ""), "Tatuusfa1");
        assert_eq!(SpokenNames::car("mclaren_mp412c_gt3", ""), "Mclaren MP412C GT3");
        assert_eq!(SpokenNames::car("ks", ""), "ks", "no underscore and no digit: a name");
        assert_eq!(SpokenNames::car("ks_", ""), "KS");
        assert_eq!(SpokenNames::car(" Porsche 992 GT3 R ", ""), "Porsche 992 GT3 R");
        assert_eq!(SpokenNames::car("Formula_Vee", ""), "Formula_Vee", "capitals: already a name");
        assert_eq!(SpokenNames::car("bmw_m4_gt3", " BMW M4 GT3 (2022) "), "BMW M4 GT3 (2022)");
        assert_eq!(SpokenNames::car("", "  "), "");
    }

    #[test]
    fn what_counts_as_an_id() {
        assert!(SpokenNames::is_id("bmw_m4_gt3") && SpokenNames::is_id("tatuusfa1") && SpokenNames::is_id("a_b"));
        assert!(!SpokenNames::is_id("") && !SpokenNames::is_id("porsche") && !SpokenNames::is_id("bmw m4"));
        assert!(!SpokenNames::is_id("Bmw_m4"));
    }
}
