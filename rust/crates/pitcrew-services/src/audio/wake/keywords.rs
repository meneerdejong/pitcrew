use std::{collections::HashSet, fs, path::Path};
use unicode_normalization::{char::is_combining_mark, UnicodeNormalization};

pub(super) const NAMES: [&str; 3] = ["Jack", "Carlo", "Fred"];
const NAMES_PIECES: [&str; 3] = ["▁JA CK", "▁C AR LO", "▁F RE D"];
fn spell(word: &str, pieces: &HashSet<&str>, bare: bool) -> Option<Vec<String>> {
    let mut best = vec![None; word.len() + 1];
    best[0] = Some((0, 0));
    let part = |start: usize, end: usize| {
        format!(
            "{}{}",
            if start == 0 && !bare { "▁" } else { "" },
            &word[start..end]
        )
    };
    for end in 1..=word.len() {
        for start in 0..end {
            if let Some((count, _)) = best[start] {
                if best[end].is_none_or(|(n, _)| count + 1 < n)
                    && pieces.contains(part(start, end).as_str())
                {
                    best[end] = Some((count + 1, start));
                }
            }
        }
    }
    let mut end = word.len();
    let mut result = Vec::new();
    while end > 0 {
        let (_, from) = best[end]?;
        result.push(part(from, end));
        end = from;
    }
    result.reverse();
    Some(result)
}
fn phrase(text: &str, pieces: &HashSet<&str>) -> Option<String> {
    if text.chars().count() > 128 {
        return None;
    }
    let plain = text
        .nfd()
        .filter(|c| !is_combining_mark(*c))
        .collect::<String>()
        .to_uppercase();
    let mut result = Vec::new();
    for word in plain
        .split([' ', ',', '.', '!', '?', '-', ';', ':'])
        .filter(|s| !s.is_empty())
    {
        if !word.bytes().all(|c| c.is_ascii_uppercase() || c == b'\'') {
            return None;
        }
        let mut best = spell(word, pieces, false);
        if pieces.contains("▁") {
            if let Some(bare) = spell(word, pieces, true) {
                if best
                    .as_ref()
                    .is_none_or(|prefix| bare.len() + 1 < prefix.len())
                {
                    best = Some(std::iter::once("▁".into()).chain(bare).collect());
                }
            }
        }
        result.extend(best?);
    }
    (!result.is_empty()).then(|| result.join(" "))
}
pub(super) fn keywords(folder: &Path, phrases: &[String; 3]) -> Result<String, String> {
    let text = fs::read_to_string(folder.join("tokens.txt"))
        .map_err(|_| "ui.voicenote.wake_word_missing".to_owned())?;
    let pieces = text
        .lines()
        .filter_map(|line| line.rsplit_once(' ').map(|(p, _)| p))
        .collect();
    let mut lines = Vec::new();
    for (i, name) in NAMES.iter().enumerate() {
        let custom = phrases[i].trim();
        if custom.is_empty() || custom.eq_ignore_ascii_case(&format!("hey {name}")) {
            let token = NAMES_PIECES[i];
            lines.extend([
                format!("▁HE Y {token} @{name}"),
                format!("▁HE {token} @{name}"),
                format!("▁A {token} @{name}-start"),
                format!("{token} @{name}-start"),
            ]);
        } else {
            let spelled = phrase(custom, &pieces).ok_or_else(|| {
                crate::phrases::L::get_args("ui.voicenote.wake_phrase_unusable", &[(*name).into()])
            })?;
            lines.push(format!("{spelled} @{name}"));
        }
    }
    Ok(lines.join("\n"))
}
#[cfg(test)]
mod tests {
    #[test]
    fn accents_minimal_pieces_and_unspellable_characters() {
        let pieces = ["▁", "▁RA", "DI", "O", "▁C", "AR", "LO", "Y", "▁HE"]
            .into_iter()
            .collect();
        assert_eq!(
            super::phrase("rádio, Carlo!", &pieces).as_deref(),
            Some("▁RA DI O ▁C AR LO")
        );
        assert_eq!(super::phrase("yo", &pieces).as_deref(), Some("▁ Y O"));
        assert!(super::phrase("🚗", &pieces).is_none());
    }
}
