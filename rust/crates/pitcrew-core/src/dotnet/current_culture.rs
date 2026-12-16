//! `CultureInfo.CurrentCulture`: what `$"{x:F1}"`, `$"{x:P0}"` and `x.ToString("P0")` without a culture follow in the
//! C#. The app sets it to its own language (`LocalizationService.SetLanguage`, so a coach on a Dutch PC with English
//! chosen says "1.5"); a tool or a test that never chooses a language has the invariant culture of the generators.
//!
//! The core has no cultures of its own: the services crate installs the chosen language here
//! (`LocalizationService::set_app_language`). The core writes a number as the invariant culture does and
//! [`localize`] turns that into the current culture's way: its decimal separator, and for a percentage its pattern.
//! The fixed (`F`) and percent (`P`) formats are the ones that pass through here; they have no group separators.
//!
//! Found by the whole-session replay of the engine against the C# (`pitcrew-services` `engine/replay_tests.rs`, 9
//! December 2026): Carlo's stint line in sync.log said "top 6/6 (99 %)" where the C# app says "(99%)" in English.

use std::sync::{PoisonError, RwLock};

/// What of the current culture a number needs.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct NumberCulture {
    pub decimal: &'static str,
    /// The percent sign after a space ("99 %") or straight after the number ("99%").
    pub percent_space: bool,
}

/// The invariant culture: a point, and "99 %".
pub const INVARIANT: NumberCulture = NumberCulture { decimal: ".", percent_space: true };

static CURRENT: RwLock<NumberCulture> = RwLock::new(INVARIANT);

/// Sets the current culture (`CultureInfo.CurrentCulture = ...`).
pub fn set(culture: NumberCulture) {
    *CURRENT.write().unwrap_or_else(PoisonError::into_inner) = culture;
}

pub fn current() -> NumberCulture {
    *CURRENT.read().unwrap_or_else(PoisonError::into_inner)
}

/// The percent pattern of a language as .NET 10 (ICU) has it, measured for the app's eleven languages: "99%" (en,
/// nl, it, pl, ko, pt, ja) or "99 %" with a plain space (de, fr, es, ru); a minus in front either way.
pub fn percent_space(lang: &str) -> bool {
    matches!(lang.split('-').next().unwrap_or(""), "de" | "fr" | "es" | "ru")
}

/// A number the invariant culture wrote with `F` or `P` ("1.5", "-0.5", "99 %"), as the current culture writes it.
pub fn localize(invariant: &str) -> String {
    localize_in(current(), invariant)
}

/// As [localize], in the culture given.
pub fn localize_in(culture: NumberCulture, invariant: &str) -> String {
    let mut text = invariant.replacen('.', culture.decimal, 1);
    if !culture.percent_space {
        if let Some(number) = text.strip_suffix(" %") {
            text = format!("{number}%");
        }
    }
    text
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn numbers_follow_the_current_culture() {
        assert_eq!(localize_in(INVARIANT, "99 %"), "99 %");
        let en = NumberCulture { decimal: ".", percent_space: percent_space("en") };
        assert_eq!(localize_in(en, "99 %"), "99%");
        assert_eq!(localize_in(en, "1.5"), "1.5");
        let nl = NumberCulture { decimal: ",", percent_space: percent_space("nl") };
        assert_eq!(localize_in(nl, "-0.5"), "-0,5");
        assert_eq!(localize_in(nl, "12.3 %"), "12,3%");
        let de = NumberCulture { decimal: ",", percent_space: percent_space("de") };
        assert_eq!(localize_in(de, "12.3 %"), "12,3 %");
    }
}
