//! Port of `Localization/LocalizationService.cs`: the app's texts per language, from one JSON file per language
//! (`Localization/Strings/<lang>.json`: a flat object of key and text). Fallback chain: the current language, then
//! English, then the key itself, so a missing translation shows.
//!
//! The C# builds the files into the assembly and reads them from there; here they are read from a folder given to
//! [`LocalizationService::initialize`]. As in the C# there is one service for the whole app
//! ([`LocalizationService::instance`]), which [`L`](super::l::L) reads.

use super::dotnet::{self, Culture, FmtArg};
use super::json::Json;
use std::collections::HashMap;
use std::path::{Path, PathBuf};
use std::sync::{Arc, LazyLock, Mutex, PoisonError, RwLock};

type Strings = Arc<HashMap<String, String>>;
type Listener = Box<dyn Fn(&str) + Send + Sync>;

pub struct LocalizationService {
    dir: Option<PathBuf>,
    bundled: Option<fn(&str) -> Option<String>>,
    current_lang: String,
    culture: Culture,
    current: Strings,
    /// Always English.
    fallback: Strings,
    by_language: Mutex<HashMap<String, Strings>>,
}

static INSTANCE: LazyLock<RwLock<LocalizationService>> = LazyLock::new(|| RwLock::new(LocalizationService::empty()));
static LISTENERS: Mutex<Vec<Listener>> = Mutex::new(Vec::new());

impl LocalizationService {
    fn empty() -> Self {
        let none: Strings = Arc::new(HashMap::new());
        Self {
            dir: None,
            bundled: None,
            current_lang: "en".to_owned(),
            culture: Culture::of("en"),
            current: Arc::clone(&none),
            fallback: none,
            by_language: Mutex::new(HashMap::new()),
        }
    }

    /// A service of its own over a folder of language files, with English loaded (the C# constructor). The app uses
    /// the shared one, see [`initialize`](Self::initialize).
    pub fn new(strings_dir: &Path) -> Self {
        let mut service = Self::empty();
        service.dir = Some(strings_dir.to_path_buf());
        service.fallback = Arc::new(service.load("en"));
        service.current = Arc::clone(&service.fallback);
        service
    }

    /// The one service of the app (the C# `LocalizationService.Instance`).
    pub fn instance() -> &'static RwLock<LocalizationService> {
        &INSTANCE
    }

    /// Point the app's service at the folder with the language files and load English; the language chosen before
    /// stays chosen. Until this is called every text is its key.
    pub fn initialize(strings_dir: &Path) {
        let mut service = INSTANCE.write().unwrap_or_else(PoisonError::into_inner);
        let lang = service.current_lang.clone();
        *service = LocalizationService::new(strings_dir);
        service.set_language(&lang);
    }

    /// Use the same language packs embedded in the desktop executable.
    pub fn initialize_bundled(loader: fn(&str) -> Option<String>) {
        let mut service = INSTANCE.write().unwrap_or_else(PoisonError::into_inner);
        let lang = service.current_lang.clone();
        *service = Self::empty();
        service.bundled = Some(loader);
        service.fallback = Arc::new(service.load("en"));
        service.set_language(&lang);
    }

    fn load(&self, lang: &str) -> HashMap<String, String> {
        if let Some(loader) = self.bundled {
            return loader(lang).map_or_else(HashMap::new, |text| parse_strings(&text));
        }
        load_json(self.dir.as_deref(), lang)
    }

    /// Switch the language of the app's service and tell the listeners (the C# `SetLanguage` with its
    /// `LanguageChanged` event).
    pub fn set_app_language(lang: &str) {
        let chosen = {
            let mut service = INSTANCE.write().unwrap_or_else(PoisonError::into_inner);
            service.set_language(lang);
            service.current_lang.clone()
        };
        // Numbers follow the app's language, not the PC's regional settings: the C# sets CultureInfo.CurrentCulture
        // here, which every `$"{x:F1}"` without a culture follows, in the core too.
        let culture = Culture::of(&chosen);
        pitcrew_core::dotnet::current_culture::set(pitcrew_core::dotnet::current_culture::NumberCulture {
            decimal: culture.decimal,
            percent_space: pitcrew_core::dotnet::current_culture::percent_space(culture.name),
        });
        for listener in LISTENERS.lock().unwrap_or_else(PoisonError::into_inner).iter() {
            listener(&chosen);
        }
    }

    /// Called with the new language code whenever [`set_app_language`](Self::set_app_language) changes it.
    pub fn on_language_changed(listener: impl Fn(&str) + Send + Sync + 'static) {
        LISTENERS.lock().unwrap_or_else(PoisonError::into_inner).push(Box::new(listener));
    }

    pub fn current_language(&self) -> &str {
        &self.current_lang
    }

    /// The culture of the interface language: what {0:F1} in a string follows.
    pub fn culture(&self) -> Culture {
        self.culture
    }

    /// Switch the active language: loads its file. Numbers follow the app's language, not the PC's regional
    /// settings.
    pub fn set_language(&mut self, lang: &str) {
        let lang = if dotnet::is_blank(lang) { "en".to_owned() } else { dotnet::to_lower_invariant(lang) };
        self.culture = Culture::of(&lang);
        if lang == "en" {
            self.current = Arc::clone(&self.fallback);
        } else {
            // A regional language ("es-ar") holds only what differs from its base ("es"): the base fills in the
            // rest, English what both lack.
            let mut loaded = self.load(&lang);
            if let Some(dash) = lang.find('-').filter(|&d| d > 0) {
                let mut basis = self.load(&lang[..dash]);
                basis.extend(loaded);
                loaded = basis;
            }
            self.current = if loaded.is_empty() { Arc::clone(&self.fallback) } else { Arc::new(loaded) };
        }
        self.current_lang = lang;
    }

    /// A localized string by key. Returns the key itself if not found.
    pub fn get(&self, key: &str) -> String {
        if let Some(value) = self.current.get(key) {
            return value.clone();
        }
        if let Some(value) = self.fallback.get(key) {
            return value.clone();
        }
        key.to_owned()
    }

    /// A localized string with `string.Format` parameters; mismatched arguments give the template as it is.
    pub fn get_args(&self, key: &str, args: &[FmtArg]) -> String {
        let template = self.get(key);
        match dotnet::format(self.culture, &template, args) {
            Ok(text) => text,
            Err(_) => template,
        }
    }

    /// The current language's own file has this key (no fallback to English): for forms only some languages have.
    pub fn has_own(&self, key: &str) -> bool {
        self.current.contains_key(key)
    }

    /// A string in the given language, whichever language the interface is in. Falls back to English, then to the
    /// key.
    pub fn get_in(&self, lang: &str, key: &str) -> String {
        let lang = if dotnet::is_blank(lang) { "en".to_owned() } else { dotnet::to_lower_invariant(lang) };
        let strings = {
            let mut by_language = self.by_language.lock().unwrap_or_else(PoisonError::into_inner);
            match by_language.get(&lang) {
                Some(strings) => Arc::clone(strings),
                None => {
                    let strings =
                        if lang == "en" { Arc::clone(&self.fallback) } else { Arc::new(self.load(&lang)) };
                    by_language.insert(lang.clone(), Arc::clone(&strings));
                    strings
                }
            }
        };
        if let Some(value) = strings.get(key) {
            return value.clone();
        }
        if let Some(dash) = lang.find('-').filter(|&d| d > 0) {
            return self.get_in(&lang[..dash], key); // "es-ar" -> "es" -> English
        }
        self.fallback.get(key).cloned().unwrap_or_else(|| key.to_owned())
    }
}

/// The texts of `<dir>/<lang>.json`; nothing when the file is not there or is not an object of texts.
fn load_json(dir: Option<&Path>, lang: &str) -> HashMap<String, String> {
    let Some(dir) = dir else {
        return HashMap::new();
    };
    if lang.is_empty() || !lang.chars().all(|c| c.is_ascii_alphanumeric() || c == '-' || c == '_') {
        return HashMap::new();
    }
    let Ok(text) = std::fs::read_to_string(dir.join(format!("{lang}.json"))) else {
        return HashMap::new();
    };
    parse_strings(&text)
}

fn parse_strings(text: &str) -> HashMap<String, String> {
    let Ok(Json::Object(properties)) = Json::parse(text) else {
        return HashMap::new();
    };
    let mut strings = HashMap::with_capacity(properties.len());
    for (name, value) in properties {
        match value {
            Json::String(s) => {
                strings.insert(name, s);
            }
            _ => return HashMap::new(),
        }
    }
    strings
}

/// For the tests of this crate: the app's service is one for the whole process, so a test that sets its language
/// holds this while it runs. Points the service at the repository's language files.
#[cfg(test)]
pub(crate) fn test_guard() -> std::sync::MutexGuard<'static, ()> {
    static LOCK: Mutex<()> = Mutex::new(());
    let guard = LOCK.lock().unwrap_or_else(PoisonError::into_inner);
    LocalizationService::initialize(&super::tests::strings_dir());
    LocalizationService::set_app_language("en");
    guard
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_text_falls_back_to_english_and_then_to_its_key() {
        let mut service = LocalizationService::new(&crate::phrases::tests::strings_dir());
        assert_eq!(service.get("speech.lap_one"), "one lap");
        assert_eq!(service.get("no.such.key"), "no.such.key");
        service.set_language("NL");
        assert_eq!(service.current_language(), "nl");
        assert_eq!(service.culture().decimal, ",");
        assert_ne!(service.get("speech.lap_one"), "one lap");
        assert_eq!(service.get_args("speech.lap_n", &[FmtArg::from(12)]), service.get("speech.lap_n").replace("{0}", "12"));
        assert_eq!(service.get_in("en", "speech.lap_one"), "one lap");
        assert_eq!(service.get_in("xx", "speech.lap_one"), "one lap");
        assert!(!service.has_own("speech.litres_few"));
        service.set_language("pl");
        assert!(service.has_own("speech.litres_few"));
        // A language without a file: English texts, its own code
        service.set_language("xx");
        assert_eq!((service.current_language(), service.get("speech.lap_one").as_str()), ("xx", "one lap"));
        // Too few arguments: the template as it is
        assert_eq!(service.get_args("speech.work_and", &[FmtArg::from("a")]), "{0} and {1}");
    }

    #[test]
    fn without_files_every_text_is_its_key() {
        let service = LocalizationService::new(Path::new("no-such-folder"));
        assert_eq!(service.get("speech.lap_one"), "speech.lap_one");
    }
}
