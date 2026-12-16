//! Port of `Strategy/TyreCompounds.cs`.
//!
//! Makes a kind of the tyre name the game gives. AMS2, LMU and AC all call their tyres something else ("Soft",
//! "Slick Medium", "Wet", "Rain", "Intermediate", "SM", ...); for the strategy all that matters is whether it is a
//! rain tyre and how soft it is.

use crate::championship::dotnet::to_lower_invariant;

/// Kind of tyre, apart from what the game calls it.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Default)]
pub enum CompoundKind {
    #[default]
    Unknown,
    Soft,
    Medium,
    Hard,
    Inter,
    Wet,
}

impl CompoundKind {
    /// The name as the C# `ToString()` gives it.
    pub fn name(self) -> &'static str {
        match self {
            CompoundKind::Unknown => "Unknown",
            CompoundKind::Soft => "Soft",
            CompoundKind::Medium => "Medium",
            CompoundKind::Hard => "Hard",
            CompoundKind::Inter => "Inter",
            CompoundKind::Wet => "Wet",
        }
    }
}

impl std::fmt::Display for CompoundKind {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(self.name())
    }
}

/// The kind of a tyre from the name the game gives it; an empty name is unknown.
pub fn classify(name: &str) -> CompoundKind {
    if name.trim().is_empty() {
        return CompoundKind::Unknown;
    }
    let n = to_lower_invariant(name.trim());
    let n = n.as_str();

    if n.contains("inter") {
        return CompoundKind::Inter;
    }
    if n.contains("wet")
        || n.contains("rain")
        || n.contains("monsoon")
        || n.contains("extreme")
        || n.contains("chuva")
        || n.contains("regen")
    {
        return CompoundKind::Wet;
    }
    if n.contains("soft") || n.contains("qual") || n.contains("macio") || matches!(n, "s" | "ss" | "us") {
        return CompoundKind::Soft;
    }
    if n.contains("med") || n == "m" {
        return CompoundKind::Medium;
    }
    if n.contains("hard") || n.contains("duro") || n == "h" {
        return CompoundKind::Hard;
    }
    CompoundKind::Unknown
}

pub fn is_wet(k: CompoundKind) -> bool {
    matches!(k, CompoundKind::Inter | CompoundKind::Wet)
}

/// How long a tyre lasts against a medium. A general rule of thumb for when only the wear of the tyre on the car is
/// measured; when Carlo measures the other tyre too, that measurement goes first.
pub fn life_factor(k: CompoundKind) -> f32 {
    match k {
        CompoundKind::Soft => 0.7,
        CompoundKind::Hard => 1.35,
        _ => 1.0,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_of_the_games_become_kinds() {
        let cases = [
            ("Soft", CompoundKind::Soft),
            ("Slick Medium", CompoundKind::Medium),
            ("  Hard ", CompoundKind::Hard),
            ("Wet", CompoundKind::Wet),
            ("Rain", CompoundKind::Wet),
            ("Intermediate", CompoundKind::Inter),
            ("Chuva", CompoundKind::Wet),
            ("Regenband", CompoundKind::Wet),
            ("Extreme", CompoundKind::Wet),
            ("Qualifying", CompoundKind::Soft),
            ("Macio", CompoundKind::Soft),
            ("Duro", CompoundKind::Hard),
            ("S", CompoundKind::Soft),
            ("SS", CompoundKind::Soft),
            ("us", CompoundKind::Soft),
            ("M", CompoundKind::Medium),
            ("H", CompoundKind::Hard),
            ("SM", CompoundKind::Unknown),
            ("", CompoundKind::Unknown),
            ("   ", CompoundKind::Unknown),
            ("Slick", CompoundKind::Unknown),
        ];
        for (name, kind) in cases {
            assert_eq!(classify(name), kind, "{name:?}");
        }
        // "inter" goes before "wet": an "Intermediate Wet" is an intermediate.
        assert_eq!(classify("Intermediate Wet"), CompoundKind::Inter);
    }

    #[test]
    fn rain_tyres_and_life() {
        assert!(is_wet(CompoundKind::Inter) && is_wet(CompoundKind::Wet));
        assert!(!is_wet(CompoundKind::Soft) && !is_wet(CompoundKind::Unknown));
        assert_eq!(life_factor(CompoundKind::Soft), 0.7);
        assert_eq!(life_factor(CompoundKind::Hard), 1.35);
        assert_eq!(life_factor(CompoundKind::Medium), 1.0);
        assert_eq!(life_factor(CompoundKind::Wet), 1.0);
        assert_eq!(CompoundKind::Inter.to_string(), "Inter");
    }
}
