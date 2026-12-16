//! Port of `Localization/L.cs`: the shorthand for localized strings (`L::get("ui.status.loading")`), over the app's
//! one [`LocalizationService`], with the counted forms of Polish and Russian.

use super::dotnet::{self, Culture, FmtArg};
use super::localization_service::LocalizationService;
use std::sync::{PoisonError, RwLockReadGuard};

/// Static shorthand for localized strings.
pub struct L;

fn service() -> RwLockReadGuard<'static, LocalizationService> {
    LocalizationService::instance().read().unwrap_or_else(PoisonError::into_inner)
}

impl L {
    pub fn get(key: &str) -> String {
        service().get(key)
    }

    /// `L.Get(key, args)`.
    pub fn get_args(key: &str, args: &[FmtArg]) -> String {
        service().get_args(key, args)
    }

    pub fn lang() -> String {
        service().current_language().to_owned()
    }

    pub fn culture() -> Culture {
        service().culture()
    }

    /// A counted text in the form its number asks for. Most of the app's languages have one form for "more than
    /// one" (the key itself; "one" has keys of its own in the code). Polish has three: 2-4, 22-24, ... take key_few
    /// ("2 litry"), the other whole numbers the key itself ("5 litrów"), a fraction key_frac ("1,5 litra"). Russian
    /// has the same three, and one more: 21, 31, 101, ... take key_one ("21 литр", where Polish says "21 litrów"). A
    /// language file without those forms gets the key.
    pub fn count(key: &str, n: f64, args: &[FmtArg]) -> String {
        let service = service();
        let mut key = key.to_owned();
        if let Some(form) = plural_form(service.current_language(), n) {
            let with_form = format!("{key}{form}");
            if service.has_own(&with_form) {
                key = with_form;
            }
        }
        service.get_args(&key, args)
    }

    /// The key of the number word for a counted text: "speech.num.2", or "speech.num.2_f" when the language marks
    /// the text's noun as feminine (key_fem in its file) and has a feminine word for the number (Polish "dwie
    /// zmiany", against "dwa okrążenia").
    pub fn number_key(n: i32, for_key: Option<&str>) -> String {
        let plain = format!("speech.num.{n}");
        let Some(for_key) = for_key else {
            return plain;
        };
        let service = service();
        if service.has_own(&format!("{for_key}_fem")) && service.has_own(&format!("{plain}_f")) {
            format!("{plain}_f")
        } else {
            plain
        }
    }

    /// A filled-in coach line with its counted nouns in the form the number in front of them asks for. Polish and
    /// Russian coach lines are written with the form for five and up ("{0} okrążeń", "{0} кругов"); this makes
    /// "1 okrążenie", "3 okrążenia", "5 okrążeń" and "2,5 okrążenia" of them (Russian also "21 круг"), so a
    /// template does not need a variant per number. A noun that is already right stays as it is, so filling a text
    /// twice does no harm. Other languages get the text unchanged.
    pub fn agree(text: &str) -> String {
        agree_in(&Self::lang(), text)
    }
}

fn plural_form(lang: &str, n: f64) -> Option<&'static str> {
    if lang != "pl" && lang != "ru" {
        return None;
    }
    if (n - n.round_ties_even()).abs() > 1e-6 {
        return Some("_frac");
    }
    let i = n.round_ties_even().abs() as i64;
    if lang == "ru" && i % 10 == 1 && i % 100 != 11 {
        return Some("_one");
    }
    if (2..=4).contains(&(i % 10)) && !(12..=14).contains(&(i % 100)) {
        Some("_few")
    } else {
        None
    }
}

/// [`L::agree`] for a given language.
pub fn agree_in(lang: &str, text: &str) -> String {
    if (lang != "pl" && lang != "ru") || text.is_empty() {
        return text.to_owned();
    }
    let nouns = if lang == "ru" { RUSSIAN_NOUNS } else { POLISH_NOUNS };
    let chars: Vec<char> = text.chars().collect();
    let mut out = String::with_capacity(text.len() + 8);
    let mut i = 0;
    while i < chars.len() {
        match counted(&chars, i) {
            Some(m) => {
                let number: String = chars[i..m.number_end].iter().collect();
                let space: String = chars[m.number_end..m.noun_start].iter().collect();
                let noun: String = chars[m.noun_start..m.end].iter().collect();
                out.push_str(&agreed(lang, nouns, &number, &space, &noun));
                i = m.end;
            }
            None => {
                out.push(chars[i]);
                i += 1;
            }
        }
    }
    out
}

struct Counted {
    number_end: usize,
    noun_start: usize,
    end: usize,
}

/// `(?<![\d.,])(\d+(?:[.,]\d+)?)(\s+)(\p{L}+)` at `start`.
fn counted(chars: &[char], start: usize) -> Option<Counted> {
    if !dotnet::is_digit(chars[start]) {
        return None;
    }
    if start > 0 && (dotnet::is_digit(chars[start - 1]) || matches!(chars[start - 1], '.' | ',')) {
        return None;
    }
    let run = |from: usize, class: fn(char) -> bool| chars[from..].iter().take_while(|&&c| class(c)).count();
    let mut at = start + run(start, dotnet::is_digit);
    if at + 1 < chars.len() && matches!(chars[at], '.' | ',') && dotnet::is_digit(chars[at + 1]) {
        at += 1 + run(at + 1, dotnet::is_digit);
    }
    let number_end = at;
    let spaces = run(at, dotnet::is_space);
    if spaces == 0 {
        return None;
    }
    let noun_start = at + spaces;
    let letters = run(noun_start, dotnet::is_letter);
    if letters == 0 {
        return None;
    }
    Some(Counted { number_end, noun_start, end: noun_start + letters })
}

fn agreed(lang: &str, nouns: &[Noun], number: &str, space: &str, noun: &str) -> String {
    let whole = || format!("{number}{space}{noun}");
    let lower = dotnet::to_lower_invariant(noun);
    let Some(&(_, one, few, frac)) = nouns.iter().find(|(many, ..)| *many == lower) else {
        return whole();
    };
    let form: String = if number.contains(',') || number.contains('.') {
        frac.to_owned()
    } else {
        // long.TryParse: ASCII digits that fit
        let Some(n) = number.bytes().all(|b| b.is_ascii_digit()).then(|| number.parse::<i64>().ok()).flatten() else {
            return whole();
        };
        match plural_form(lang, n as f64) {
            Some("_one") => one.to_owned(),
            Some("_few") => few.to_owned(),
            _ => {
                if n == 1 {
                    one.to_owned()
                } else {
                    noun.to_owned()
                }
            }
        }
    };
    let mut form_chars = form.chars();
    let form = match (noun.chars().next(), form_chars.next()) {
        (Some(first), Some(head)) if dotnet::is_upper(first) => {
            format!("{}{}", dotnet::to_upper_invariant(head), form_chars.as_str())
        }
        _ => form,
    };
    format!("{number}{space}{form}")
}

/// (form for five and up, one, two to four, fraction).
type Noun = (&'static str, &'static str, &'static str, &'static str);

const POLISH_NOUNS: &[Noun] = &[
    ("okrążeń", "okrążenie", "okrążenia", "okrążenia"),
    ("litrów", "litr", "litry", "litra"),
    ("stopni", "stopień", "stopnie", "stopnia"),
    ("sekund", "sekunda", "sekundy", "sekundy"),
    ("minut", "minuta", "minuty", "minuty"),
    ("godzin", "godzina", "godziny", "godziny"),
    ("metrów", "metr", "metry", "metra"),
    ("kilometrów", "kilometr", "kilometry", "kilometra"),
    ("milimetrów", "milimetr", "milimetry", "milimetra"),
    ("kilogramów", "kilogram", "kilogramy", "kilograma"),
    ("barów", "bar", "bary", "bara"),
    ("aut", "auto", "auta", "auta"),
    ("kół", "koło", "koła", "koła"),
    ("opon", "opona", "opony", "opony"),
    ("pozycji", "pozycja", "pozycje", "pozycji"),
    ("miejsc", "miejsce", "miejsca", "miejsca"),
    ("zakrętów", "zakręt", "zakręty", "zakrętu"),
    ("punktów", "punkt", "punkty", "punktu"),
    ("postojów", "postój", "postoje", "postoju"),
    ("zmian", "zmiana", "zmiany", "zmiany"),
    ("kliknięć", "kliknięcie", "kliknięcia", "kliknięcia"),
    ("klas", "klasa", "klasy", "klasy"),
    ("kierowców", "kierowca", "kierowcy", "kierowcy"),
    ("dziesiątych", "dziesiąta", "dziesiąte", "dziesiątej"),
    ("setnych", "setna", "setne", "setnej"),
    ("razy", "raz", "razy", "razy"),
];

/// Russian: form for five and up, then (one, also 21, 31, ...; two to four; fraction).
const RUSSIAN_NOUNS: &[Noun] = &[
    ("кругов", "круг", "круга", "круга"),
    ("литров", "литр", "литра", "литра"),
    ("градусов", "градус", "градуса", "градуса"),
    ("секунд", "секунда", "секунды", "секунды"),
    ("минут", "минута", "минуты", "минуты"),
    ("часов", "час", "часа", "часа"),
    ("метров", "метр", "метра", "метра"),
    ("километров", "километр", "километра", "километра"),
    ("миллиметров", "миллиметр", "миллиметра", "миллиметра"),
    ("килограммов", "килограмм", "килограмма", "килограмма"),
    ("бар", "бар", "бара", "бара"),
    ("машин", "машина", "машины", "машины"),
    ("автомобилей", "автомобиль", "автомобиля", "автомобиля"),
    ("колёс", "колесо", "колеса", "колеса"),
    ("шин", "шина", "шины", "шины"),
    ("позиций", "позиция", "позиции", "позиции"),
    ("мест", "место", "места", "места"),
    ("поворотов", "поворот", "поворота", "поворота"),
    ("очков", "очко", "очка", "очка"),
    // "пит-стопов" is in the C# list too, but a pattern of letters never holds the hyphen: never found
    ("пит-стопов", "пит-стоп", "пит-стопа", "пит-стопа"),
    ("остановок", "остановка", "остановки", "остановки"),
    ("смен", "смена", "смены", "смены"),
    ("щелчков", "щелчок", "щелчка", "щелчка"),
    ("кликов", "клик", "клика", "клика"),
    ("классов", "класс", "класса", "класса"),
    ("пилотов", "пилот", "пилота", "пилота"),
    ("гонщиков", "гонщик", "гонщика", "гонщика"),
    ("десятых", "десятая", "десятых", "десятых"),
    ("сотых", "сотая", "сотых", "сотых"),
    ("раз", "раз", "раза", "раза"),
    ("процентов", "процент", "процента", "процента"),
    ("обгонов", "обгон", "обгона", "обгона"),
    ("трюков", "трюк", "трюка", "трюка"),
];

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn counted_nouns_take_the_form_of_their_number() {
        assert_eq!(agree_in("pl", "Zostało 1 okrążeń, 3 okrążeń, 5 okrążeń i 2,5 okrążeń."), "Zostało 1 okrążenie, 3 okrążenia, 5 okrążeń i 2,5 okrążenia.");
        assert_eq!(agree_in("pl", "22 Litrów, 12 litrów, 21 litrów"), "22 Litry, 12 litrów, 21 litrów");
        assert_eq!(agree_in("ru", "21 кругов, 11 кругов, 3 кругов, 1.5 кругов"), "21 круг, 11 кругов, 3 круга, 1.5 круга");
        // Part of a longer number, an unknown noun, another language: as it is
        assert_eq!(agree_in("pl", "1.234,5 litrów i 3 koni"), "1.234,5 litrów i 3 koni");
        assert_eq!(agree_in("nl", "3 okrążeń"), "3 okrążeń");
        assert_eq!(agree_in("pl", ""), "");
    }

    #[test]
    fn the_plural_form_follows_the_number() {
        assert_eq!(plural_form("en", 2.0), None);
        assert_eq!(plural_form("pl", 2.0), Some("_few"));
        assert_eq!(plural_form("pl", 12.0), None);
        assert_eq!(plural_form("pl", 21.0), None);
        assert_eq!(plural_form("ru", 21.0), Some("_one"));
        assert_eq!(plural_form("ru", 11.0), None);
        assert_eq!(plural_form("pl", 1.5), Some("_frac"));
        assert_eq!(plural_form("ru", -3.0), Some("_few"));
    }
}
