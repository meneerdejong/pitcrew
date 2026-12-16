//! Text helpers the C# gets from .NET: a name reduced to its letters and digits without accents
//! (`Normalize(FormD)` + `char.IsLetterOrDigit`), and numbers formatted to a fixed number of decimals (`F0`, `0.0`).

/// The base letter of an accented Latin letter (what is left of it after `Normalize(NormalizationForm.FormD)` once
/// the combining marks are dropped), or the character itself.
///
/// Covers Latin-1 and Latin Extended-A, which is what track and driver names use. Other scripts stay as they are:
/// the keys made here are only ever compared with other keys made here or with plain ASCII words.
pub(crate) fn base_letter(c: char) -> char {
    let u = c as u32;
    let cased = |upper: char, is_upper: bool| if is_upper { upper } else { upper.to_ascii_lowercase() };
    let even = u % 2 == 0;
    match u {
        0xC0..=0xC5 => 'A',
        0xC7 => 'C',
        0xC8..=0xCB => 'E',
        0xCC..=0xCF => 'I',
        0xD1 => 'N',
        0xD2..=0xD6 => 'O',
        0xD9..=0xDC => 'U',
        0xDD => 'Y',
        0xE0..=0xE5 => 'a',
        0xE7 => 'c',
        0xE8..=0xEB => 'e',
        0xEC..=0xEF => 'i',
        0xF1 => 'n',
        0xF2..=0xF6 => 'o',
        0xF9..=0xFC => 'u',
        0xFD | 0xFF => 'y',
        0x100..=0x105 => cased('A', even),
        0x106..=0x10D => cased('C', even),
        0x10E..=0x10F => cased('D', even),
        0x112..=0x11B => cased('E', even),
        0x11C..=0x123 => cased('G', even),
        0x124..=0x125 => cased('H', even),
        0x128..=0x12F => cased('I', even),
        0x130 => 'I',
        0x134..=0x135 => cased('J', even),
        0x136..=0x137 => cased('K', even),
        0x139..=0x13E => cased('L', !even),
        0x143..=0x148 => cased('N', !even),
        0x14C..=0x151 => cased('O', even),
        0x154..=0x159 => cased('R', even),
        0x15A..=0x161 => cased('S', even),
        0x162..=0x165 => cased('T', even),
        0x168..=0x173 => cased('U', even),
        0x174..=0x175 => cased('W', even),
        0x176..=0x177 => cased('Y', even),
        0x178 => 'Y',
        0x179..=0x17E => cased('Z', !even),
        _ => c,
    }
}

/// `char.IsDigit`: a decimal digit. Rust's `is_numeric` also takes superscripts and fractions, which .NET does not.
pub(crate) fn is_digit(c: char) -> bool {
    c.is_ascii_digit() || (c.is_numeric() && !matches!(c, '\u{b2}' | '\u{b3}' | '\u{b9}' | '\u{bc}'..='\u{be}') && !c.is_ascii())
}

/// `char.IsLetterOrDigit`.
pub(crate) fn is_letter_or_digit(c: char) -> bool {
    c.is_alphabetic() || is_digit(c)
}

/// A name as a key: its letters and digits, accents off, lower case ("Spa-Francorchamps" → "spafrancorchamps",
/// "Nürburgring" → "nurburgring"). What `TrackGuides.Key` and `CornerNameCatalog.Key` do.
pub(crate) fn key(s: &str) -> String {
    s.chars().map(base_letter).filter(|&c| is_letter_or_digit(c)).collect::<String>().to_lowercase()
}

/// A number with a fixed number of decimals, as .NET's `F0`/`F2` write it: the exact value rounded at that decimal,
/// an exact half to the even digit (2.5 is "2", 0.125 is "0.12": measured on .NET 10, `crate::dotnet`). Infinity is
/// the sign the app's sentences show. The decimal separator is the current culture's (`$"{x:F1}"` in the C#, which
/// follows the app's language: `crate::dotnet::current_culture`).
pub(crate) fn fixed(x: f64, decimals: usize) -> String {
    if x.is_infinite() {
        return if x > 0.0 { "∞".to_string() } else { "-∞".to_string() };
    }
    crate::dotnet::current_culture::localize(&crate::dotnet::number::fixed(x, decimals))
}
#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_key_is_letters_and_digits_without_accents() {
        assert_eq!(key("Spa-Francorchamps"), "spafrancorchamps");
        assert_eq!(key("Nürburgring_2025"), "nurburgring2025");
        assert_eq!(key("Autódromo José Carlos Pace"), "autodromojosecarlospace");
        assert_eq!(key("Österreichring"), "osterreichring");
        assert_eq!(key("Portimão"), "portimao");
        assert_eq!(key("Łódź Čáslav Ōita"), "łodzcaslavoita");
        assert_eq!(key("  "), "");
    }

    #[test]
    fn fixed_decimals_round_a_half_to_the_even_digit() {
        // What .NET 10 printed (dotnet/testdata/numbers.tsv): an exact half goes to the even digit
        assert_eq!(fixed(2.5, 0), "2");
        assert_eq!(fixed(-2.5, 0), "-2");
        assert_eq!(fixed(1.5, 0), "2");
        assert_eq!(fixed(0.125, 2), "0.12");
        assert_eq!(fixed(-0.04, 1), "-0.0");
        assert_eq!(fixed(17.04, 1), "17.0");
        assert_eq!(fixed(112.4, 0), "112");
        assert_eq!(fixed(f64::NAN, 1), "NaN");
    }
}
