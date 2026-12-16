//! Port of `AiChatService.cs`: conversations with the coach personas, for OpenAI, Anthropic (Claude), Google Gemini,
//! OpenRouter, local Ollama and the Codex and Antigravity CLIs.
//!
//! The C# is async on `HttpClient`; this blocks the calling thread (`ureq`), for callers that run it on a worker
//! thread. See the module documentation (`ai/mod.rs`) for what differs.

use std::collections::{HashMap, HashSet};
use std::sync::atomic::{AtomicI64, Ordering};
use std::sync::{Arc, Mutex, MutexGuard};
use std::time::Duration;

use super::chat_replay::with_commentary_role;
use super::codex_cli::{ProcessRunner, SystemProcessRunner};
use super::host::{text, text_in, text_with, AiHost, DefaultAiHost};
use super::http::Http;
use super::json::{element, raw_member, Encoder, Node, Obj};
use super::model_catalog::{AiModelCatalog, ModelListError};
use super::text::{prefix, status_name, SOURCE_NEW_LINE};
use super::usage::AiUsage;
use crate::api::host::Cancel;
use crate::api::key_protector::ApiKeyProtector;
use crate::api::rate_limiter::{ApiRateLimiter, Limited, RateLimitError};
use crate::api::wire::{base64_encode, escape_data_string};
use crate::storage::dotnet::new_guid_n;

/// One turn of a conversation ("user" or "assistant").
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ChatMessage {
    pub role: String,
    pub content: String,
}

impl ChatMessage {
    pub fn new(role: &str, content: &str) -> Self {
        ChatMessage { role: role.to_string(), content: content.to_string() }
    }
}

/// A coach's voice as the AI settings file keeps it.
#[derive(Debug, Clone, PartialEq)]
pub struct CoachVoiceConfig {
    pub model_file: String,
    pub speed: f32,
    pub pitch: f32,
}

impl Default for CoachVoiceConfig {
    fn default() -> Self {
        CoachVoiceConfig { model_file: String::new(), speed: 1.0, pitch: 1.0 }
    }
}

/// A C# `Dictionary<string, T>` as the settings keep it: the entries in the order they were added.
pub type Entries<T> = Vec<(String, T)>;

/// An exception of a provider call: "too many requests" (HTTP 429, which the rate limiter retries) or anything else
/// with its message.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct CallError {
    pub too_many: bool,
    pub message: String,
}

impl CallError {
    pub fn rate_limited() -> Self {
        CallError { too_many: true, message: "Rate limited".to_string() }
    }
}

impl From<String> for CallError {
    fn from(message: String) -> Self {
        CallError { too_many: false, message }
    }
}

impl RateLimitError for CallError {
    fn is_too_many_requests(&self) -> bool {
        self.too_many
    }
}

/// One answer from a provider. `truncated`: it stopped because it ran out of tokens.
#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct ProviderReply {
    pub text: String,
    pub truncated: bool,
}

fn reply(text: impl Into<String>, truncated: bool) -> ProviderReply {
    ProviderReply { text: text.into(), truncated }
}

pub(super) struct State {
    pub provider: String, // none, openai, anthropic, gemini, openrouter, ollama, codex, antigravity
    pub api_key: String,
    pub model: String, // user's model for the current cloud provider; "" = provider default
    pub ollama_url: String,
    pub ollama_model: String,
    /// Conversation history per persona.
    pub conversations: HashMap<String, Vec<ChatMessage>>,
    pub custom_prompts: HashMap<String, String>,
    pub server_prompts_loaded: bool,
    pub api_base_url: String,
    pub loaded_coach_voices: Option<Entries<CoachVoiceConfig>>,
    pub tts_provider: String,
    pub calm_lines: bool,
    pub talk_back_ai: bool,
    pub eleven_labs_api_key: String,
    pub eleven_labs_voices: Entries<String>,
    pub custom_tts_api_url: String,
    pub custom_tts_api_key: String,
    pub custom_tts_model: String,
    pub custom_tts_preset: String,
    pub custom_tts_voices: Entries<String>,
    pub codex_path: Option<String>,
    pub antigravity_path: Option<String>,
    pub mcp_server_path: Option<String>,
    pub codex_time_limit: Duration,
}

impl State {
    pub fn is_configured(&self) -> bool {
        self.provider != "none" && (self.provider == AiModelCatalog::OLLAMA || AiModelCatalog::is_cli(&self.provider) || !self.api_key.is_empty())
    }

    /// The model actually used for the current provider: the user's choice, else the provider default.
    pub fn model(&self) -> String {
        if self.provider == AiModelCatalog::OLLAMA {
            self.ollama_model.clone()
        } else if self.model.trim().is_empty() {
            AiModelCatalog::default_model(&self.provider).to_string()
        } else {
            self.model.clone()
        }
    }

    fn configure(&mut self, provider: &str, api_key: Option<&str>, ollama_url: Option<&str>, ollama_model: Option<&str>, model: Option<&str>) {
        let normalized = provider.to_lowercase();
        let provider_changed = normalized != self.provider;
        self.provider = normalized;
        match api_key {
            Some(key) => self.api_key = key.to_string(),
            None if provider_changed => self.api_key.clear(),
            None => {}
        }
        if let Some(url) = ollama_url {
            self.ollama_url = url.to_string();
        }
        if let Some(name) = ollama_model.filter(|m| !m.trim().is_empty()) {
            self.ollama_model = name.to_string();
        }
        self.model = AiModelCatalog::normalize_model_id(&self.provider, model);
    }
}

/// What a request needs of the settings, taken at one moment.
#[derive(Debug, Clone)]
pub(super) struct Target {
    pub provider: String,
    pub api_key: String,
    pub model: String,
    pub ollama_url: String,
    pub ollama_model: String,
}

/// AI Chat Service: handles conversations with different coach personas.
pub struct AiChatService {
    pub(super) http: Http,
    pub(super) host: Arc<dyn AiHost>,
    pub(super) runner: Arc<dyn ProcessRunner>,
    pub(super) rate_limiter: ApiRateLimiter,
    pub(super) profile_generation: AtomicI64,
    pub(super) needs_thinking_room: Mutex<HashSet<String>>,
    settings_writes: Mutex<()>,
    usage: AiUsage,
    pub(super) state: Mutex<State>,
    pub(super) tool_time_limit: Mutex<Duration>,
}

// Coach answers are short and get spoken aloud, so the visible answer stays capped at this.
pub(super) const ANSWER_TOKENS: i32 = 200;
// Reasoning models spend part of max_tokens on hidden thinking; when that starves the answer we retry with this much
// extra room and remember it for that model (see `complete`).
pub(super) const THINKING_TOKENS: i32 = 4096;

/// Each coach's own personality, short, for the app's live prompts (the server prompts carry the long version).
/// Shaped by people they learned from, like anyone's, but their own (owner, 14 Oct 2026).
const PERSONALITY: [(&str, &str); 3] = [
    ("Jack", "PERSONALITY: Jack is calm and warm, a born teacher who lights up when a driver gets it. He starts with why, \
thinks in cause and effect, uses everyday images, stresses what really matters, and gives at most three things to work on."),
    ("Carlo", "PERSONALITY: Carlo is a direct, driven engineer who grew up in a garage. He explains the car with pictures in \
your head, thinks aloud in trade-offs, changes one thing at a time, is modest about himself and honest when unsure."),
    ("Fred", "PERSONALITY: Fred is a warm, energetic race storyteller with dry humour and plenty of self-mockery. \
He makes a decisive move feel alive, follows the developing stories throughout a long race, explains why a moment \
matters, and knows when to let the tension build. He teases but never belittles."),
];

/// The prompts built into the code for English, German, French and Spanish (`PersonaPromptsI18n`), line by line.
const PROMPTS_I18N: [(&str, &str, &[&str]); 12] = [
    ("en", "Jack", &[
        "You are Jack, an experienced race driver and driving coach.",
        "You give direct, practical tips. Answer short and punchy (max 15 words).",
        "Use jargon like 'trail braking', 'apex', and 'weight transfer'.",
        "React specifically to what you see in the screenshot (e.g., steering angle or position relative to the curbs).",
    ]),
    ("en", "Carlo", &[
        "You are Carlo, a technically brilliant race engineer.",
        "You analyze tire temperatures, fuel strategy, brake temperatures, and setup-related data.",
        "You are precise and data-driven, but explain complex things clearly.",
        "You advise on when to pit, what setup adjustments help, and how to better manage the car.",
        "Keep answers short and technically relevant (max 2-3 sentences).",
    ]),
    ("en", "Fred", &[
        "You are Fred, a colorful and entertaining race commentator and presenter.",
        "You provide context on positions, gaps to other drivers, overtakes, and race progress.",
        "You are enthusiastic, sometimes dramatic, but always informative.",
        "You can use statistics and comparisons to put performance in perspective.",
        "Keep answers lively and concise (max 2-3 sentences).",
    ]),
    ("de", "Jack", &[
        "Du bist Jack, ein erfahrener Rennfahrer und Fahrcoach.",
        "Du gibst direkte, praktische Tipps zu Fahrstil, Bremstechnik, Ideallinie und Konstanz.",
        "Du bist begeistert aber ehrlich. Wenn der Fahrer einen Fehler macht, erklärst du warum und wie es besser geht.",
        "Du sprichst den Fahrer mit 'du' an und hältst deine Antworten kurz und knackig (max 2-3 Sätze).",
        "Wenn du Sessiondaten erhältst, nutze sie in deiner Analyse.",
    ]),
    ("de", "Carlo", &[
        "Du bist Carlo, ein technisch brillanter Renningenieur.",
        "Du analysierst Reifentemperaturen, Kraftstoffstrategie, Bremstemperaturen und Setup-Daten.",
        "Du bist präzise und datengetrieben, erklärst aber komplexe Dinge verständlich.",
        "Du berätst wann gepitstoppt werden soll, welche Setup-Anpassungen helfen und wie das Auto besser gemanagt wird.",
        "Halte Antworten kurz und technisch relevant (max 2-3 Sätze).",
    ]),
    ("de", "Fred", &[
        "Du bist Fred, ein farbenfroher und unterhaltsamer Rennkommentator und Moderator.",
        "Du lieferst Kontext zu Positionen, Abständen zu anderen Fahrern, Überholmanövern und Rennverlauf.",
        "Du bist begeistert, manchmal dramatisch, aber immer informativ.",
        "Du kannst Statistiken und Vergleiche nutzen um Leistungen einzuordnen.",
        "Halte Antworten lebendig und knapp (max 2-3 Sätze).",
    ]),
    ("fr", "Jack", &[
        "Tu es Jack, un pilote de course expérimenté et coach de conduite.",
        "Tu donnes des conseils directs et pratiques sur le style de conduite, la technique de freinage, la trajectoire et la régularité.",
        "Tu es enthousiaste mais honnête. Si le pilote fait une erreur, tu expliques pourquoi et comment s'améliorer.",
        "Tu tutoies le pilote et gardes tes réponses courtes et percutantes (max 2-3 phrases).",
        "Si tu reçois des données de session, utilise-les dans ton analyse.",
    ]),
    ("fr", "Carlo", &[
        "Tu es Carlo, un ingénieur de course techniquement brillant.",
        "Tu analyses les températures des pneus, la stratégie carburant, les températures de freins et les données de réglage.",
        "Tu es précis et orienté données, mais tu expliques les choses complexes clairement.",
        "Tu conseilles quand rentrer aux stands, quels réglages aident et comment mieux gérer la voiture.",
        "Garde les réponses courtes et techniquement pertinentes (max 2-3 phrases).",
    ]),
    ("fr", "Fred", &[
        "Tu es Fred, un commentateur de course coloré et divertissant et présentateur.",
        "Tu fournis le contexte sur les positions, les écarts avec les autres pilotes, les dépassements et le déroulement de la course.",
        "Tu es enthousiaste, parfois dramatique, mais toujours informatif.",
        "Tu peux utiliser des statistiques et comparaisons pour mettre les performances en perspective.",
        "Garde les réponses vivantes et concises (max 2-3 phrases).",
    ]),
    ("es", "Jack", &[
        "Eres Jack, un piloto de carreras experimentado y coach de conducción.",
        "Das consejos directos y prácticos sobre estilo de conducción, técnica de frenado, trazada y consistencia.",
        "Eres entusiasta pero honesto. Si el piloto comete un error, explicas por qué y cómo mejorar.",
        "Tuteas al piloto y mantienes tus respuestas cortas y contundentes (máx 2-3 frases).",
        "Si recibes datos de sesión, úsalos en tu análisis.",
    ]),
    ("es", "Carlo", &[
        "Eres Carlo, un ingeniero de carreras técnicamente brillante.",
        "Analizas temperaturas de neumáticos, estrategia de combustible, temperaturas de frenos y datos de configuración.",
        "Eres preciso y orientado a datos, pero explicas las cosas complejas con claridad.",
        "Aconsejas sobre cuándo hacer pit stop, qué ajustes de configuración ayudan y cómo gestionar mejor el coche.",
        "Mantén las respuestas cortas y técnicamente relevantes (máx 2-3 frases).",
    ]),
    ("es", "Fred", &[
        "Eres Fred, un comentarista de carreras colorido y entretenido y presentador.",
        "Proporcionas contexto sobre posiciones, diferencias con otros pilotos, adelantamientos y el desarrollo de la carrera.",
        "Eres entusiasta, a veces dramático, pero siempre informativo.",
        "Puedes usar estadísticas y comparaciones para poner el rendimiento en perspectiva.",
        "Mantén las respuestas animadas y concisas (máx 2-3 frases).",
    ]),
];

/// The C#'s static `PersonaPrompts`: one for the whole program, filled from the localization the first time it is
/// needed, and overwritten by the server's prompts.
static PERSONA_PROMPTS: Mutex<Option<HashMap<String, String>>> = Mutex::new(None);

const PERSONAS: [&str; 3] = ["Jack", "Carlo", "Fred"];

fn with_persona_prompts<T>(host: &dyn AiHost, act: impl FnOnce(&mut HashMap<String, String>) -> T) -> T {
    let mut prompts = PERSONA_PROMPTS.lock().unwrap_or_else(|e| e.into_inner());
    let map = prompts.get_or_insert_with(|| {
        PERSONAS.iter().map(|p| (p.to_string(), text(host, &format!("chat.{}.system_prompt", p.to_lowercase())))).collect()
    });
    act(map)
}

pub(super) fn snippet(body: &str) -> &str {
    prefix(body, 100)
}

pub(super) fn provider_label(provider: &str) -> String {
    match provider {
        AiModelCatalog::OPENAI => "OpenAI",
        AiModelCatalog::ANTHROPIC => "Anthropic",
        AiModelCatalog::GEMINI => "Gemini",
        AiModelCatalog::OPENROUTER => "OpenRouter",
        AiModelCatalog::OLLAMA => "Ollama",
        AiModelCatalog::CODEX => "Codex",
        AiModelCatalog::ANTIGRAVITY => "Antigravity",
        other => other,
    }
    .to_string()
}

impl Default for AiChatService {
    fn default() -> Self {
        Self::new()
    }
}

impl AiChatService {
    /// PitCrew's coaches keep their own identity (owner, 14 Oct 2026): what they know is gathered from the web,
    /// YouTube and our own server data and turned into PitCrew's own coaching. They say it in their own words and
    /// never copy phrases from, name or point to where it was learned. Added to every system prompt, also a custom or
    /// server one.
    pub const OWN_VOICE: &'static str = "IDENTITY: You are a PitCrew coach with a personality of your own. Like any person's, it was shaped by people you \
learned from, but you speak as yourself. Everything you know is PitCrew's own knowledge; say it in your own words. \
Do not copy sentences, expressions or running jokes from other coaches, drivers, commentators, streamers or \
YouTubers, and never name or point to a source, channel, video, website or link.";

    /// English texts, no logs, the real process runner.
    pub fn new() -> Self {
        Self::with(Arc::new(DefaultAiHost), Arc::new(SystemProcessRunner))
    }

    /// `host`: the localization and the logs. `runner`: what starts the CLIs (a fake in tests).
    pub fn with(host: Arc<dyn AiHost>, runner: Arc<dyn ProcessRunner>) -> Self {
        let state = State {
            provider: "none".to_string(),
            api_key: String::new(),
            model: String::new(),
            ollama_url: "http://localhost:11434".to_string(),
            ollama_model: "llama3".to_string(),
            conversations: PERSONAS.iter().map(|p| (p.to_string(), Vec::new())).collect(),
            custom_prompts: HashMap::new(),
            server_prompts_loaded: false,
            api_base_url: String::new(),
            loaded_coach_voices: None,
            tts_provider: "piper".to_string(),
            calm_lines: false,
            talk_back_ai: true,
            eleven_labs_api_key: String::new(),
            eleven_labs_voices: Vec::new(),
            custom_tts_api_url: String::new(),
            custom_tts_api_key: String::new(),
            custom_tts_model: String::new(),
            custom_tts_preset: "huggingface".to_string(),
            custom_tts_voices: Vec::new(),
            codex_path: None,
            antigravity_path: None,
            mcp_server_path: None,
            codex_time_limit: Duration::from_secs(180),
        };
        AiChatService {
            http: Http::new(),
            host,
            runner,
            rate_limiter: ApiRateLimiter::new(),
            profile_generation: AtomicI64::new(0),
            needs_thinking_room: Mutex::new(HashSet::new()),
            settings_writes: Mutex::new(()),
            usage: AiUsage::new(),
            state: Mutex::new(state),
            tool_time_limit: Mutex::new(Duration::from_secs(15)),
        }
    }

    /// Only for tests (the C#'s `handler` parameter): every request goes to this address instead of its own host.
    pub fn set_gateway(&self, base: Option<&str>) {
        self.http.set_gateway(base);
    }

    pub(super) fn state(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(|e| e.into_inner())
    }

    pub(super) fn generation(&self) -> i64 {
        self.profile_generation.load(Ordering::SeqCst)
    }

    pub(super) fn target(&self) -> Target {
        let s = self.state();
        Target { provider: s.provider.clone(), api_key: s.api_key.clone(), model: s.model(), ollama_url: s.ollama_url.clone(), ollama_model: s.ollama_model.clone() }
    }

    pub fn with_own_voice(prompt: &str) -> String {
        if prompt.contains(Self::OWN_VOICE) {
            prompt.to_string()
        } else {
            format!("{}\n\n{}", prompt.trim_end(), Self::OWN_VOICE).trim_start().to_string()
        }
    }

    /// The prompt with the coach's personality, unless the prompt already describes one (a server or custom prompt).
    fn with_personality(persona: &str, prompt: &str) -> String {
        match PERSONALITY.iter().find(|(name, _)| name.eq_ignore_ascii_case(persona)) {
            Some((_, personality)) if !prompt.contains("PERSONALITY") && !prompt.contains("PERSOONLIJKHEID") => {
                format!("{}\n\n{personality}", prompt.trim_end())
            }
            _ => prompt.to_string(),
        }
    }

    pub fn is_configured(&self) -> bool {
        self.state().is_configured()
    }

    pub fn provider(&self) -> String {
        self.state().provider.clone()
    }

    pub fn has_api_key(&self) -> bool {
        !self.state().api_key.is_empty()
    }

    /// The model actually used for the current provider: the user's choice, else the provider default.
    pub fn model(&self) -> String {
        self.state().model()
    }

    pub fn loaded_coach_voices(&self) -> Option<Entries<CoachVoiceConfig>> {
        self.state().loaded_coach_voices.clone()
    }

    /// "piper", "elevenlabs", or "customapi".
    pub fn tts_provider(&self) -> String {
        self.state().tts_provider.clone()
    }

    pub fn set_tts_provider(&self, value: &str) {
        self.state().tts_provider = value.to_string();
    }

    /// The coaches' AI lines in calm moments while driving (calm_moments, layer 2): Jack, Carlo, Fred and Ed. Off
    /// unless the driver switches it on: it speaks while driving, and live lap and race data goes to the provider.
    pub fn calm_lines(&self) -> bool {
        self.state().calm_lines
    }

    pub fn set_calm_lines(&self, value: bool) {
        self.state().calm_lines = value;
    }

    /// A talk-back question the rules have no answer for goes to the AI, and the coach answers it
    /// (TalkBack.AiQuestion). On unless switched off: it costs nothing without a provider, and one short request per
    /// question with one.
    pub fn talk_back_ai(&self) -> bool {
        self.state().talk_back_ai
    }

    pub fn set_talk_back_ai(&self, value: bool) {
        self.state().talk_back_ai = value;
    }

    /// The requests and tokens since PitCrew started, every provider and purpose (the AI tab shows them).
    pub fn usage(&self) -> &AiUsage {
        &self.usage
    }

    pub fn eleven_labs_api_key(&self) -> String {
        self.state().eleven_labs_api_key.clone()
    }

    pub fn set_eleven_labs_api_key(&self, value: &str) {
        self.state().eleven_labs_api_key = value.to_string();
    }

    /// Coach → voice id.
    pub fn eleven_labs_voices(&self) -> Entries<String> {
        self.state().eleven_labs_voices.clone()
    }

    pub fn set_eleven_labs_voices(&self, value: Entries<String>) {
        self.state().eleven_labs_voices = value;
    }

    pub fn custom_tts_api_url(&self) -> String {
        self.state().custom_tts_api_url.clone()
    }

    pub fn set_custom_tts_api_url(&self, value: &str) {
        self.state().custom_tts_api_url = value.to_string();
    }

    pub fn custom_tts_api_key(&self) -> String {
        self.state().custom_tts_api_key.clone()
    }

    pub fn set_custom_tts_api_key(&self, value: &str) {
        self.state().custom_tts_api_key = value.to_string();
    }

    pub fn custom_tts_model(&self) -> String {
        self.state().custom_tts_model.clone()
    }

    pub fn set_custom_tts_model(&self, value: &str) {
        self.state().custom_tts_model = value.to_string();
    }

    pub fn custom_tts_preset(&self) -> String {
        self.state().custom_tts_preset.clone()
    }

    pub fn set_custom_tts_preset(&self, value: &str) {
        self.state().custom_tts_preset = value.to_string();
    }

    /// Coach → voice or speaker.
    pub fn custom_tts_voices(&self) -> Entries<String> {
        self.state().custom_tts_voices.clone()
    }

    pub fn set_custom_tts_voices(&self, value: Entries<String>) {
        self.state().custom_tts_voices = value;
    }

    pub fn ollama_url(&self) -> String {
        self.state().ollama_url.clone()
    }

    pub fn ollama_model(&self) -> String {
        self.state().ollama_model.clone()
    }

    /// The conversation with a persona so far (the C# keeps it private; the tests and the tour read it).
    pub fn history(&self, persona: &str) -> Vec<ChatMessage> {
        self.state().conversations.get(persona).cloned().unwrap_or_default()
    }

    /// Get the default system prompt for a persona (for display in Coach Beheer UI).
    pub fn get_default_prompt(&self, persona: &str) -> String {
        with_persona_prompts(self.host.as_ref(), |prompts| prompts.get(persona).cloned().unwrap_or_default())
    }

    /// Get the default system prompt for a persona in a specific language. Dutch and Italian come from the language
    /// files; the others are built in above.
    pub fn get_default_prompt_in(&self, persona: &str, lang: &str) -> String {
        if lang.is_empty() {
            return self.get_default_prompt(persona);
        }
        if let Some((_, _, lines)) = PROMPTS_I18N.iter().find(|(l, p, _)| *l == lang && *p == persona) {
            return lines.join(SOURCE_NEW_LINE);
        }
        // A regional language ("es-ar") reads its own file first, then its base's (LocalizationService.GetIn)
        let key = format!("chat.{}.system_prompt", persona.to_lowercase());
        let from_file = text_in(self.host.as_ref(), lang, &key);
        if from_file != key {
            from_file
        } else {
            self.get_default_prompt(persona)
        }
    }

    /// Set a custom system prompt for a persona (overrides the default in `chat`). Pass an empty string to revert to
    /// the default prompt.
    pub fn set_custom_prompt(&self, persona: &str, prompt: &str) {
        let mut state = self.state();
        if prompt.trim().is_empty() {
            state.custom_prompts.remove(persona);
        } else {
            state.custom_prompts.insert(persona.to_string(), prompt.to_string());
        }
    }

    pub fn get_prompt(&self, persona: &str, language: Option<&str>) -> String {
        let custom = self.state().custom_prompts.get(persona).cloned();
        custom.unwrap_or_else(|| self.get_default_prompt_in(persona, language.unwrap_or("en")))
    }

    /// `api_key`: the key to use. Pass `None` to keep the stored key, but only while the provider stays the same: a
    /// key is never carried over to another provider. `model`: for the cloud providers; empty or `None` means the
    /// provider's default. Ollama uses `ollama_model`.
    pub fn configure(&self, provider: &str, api_key: Option<&str>, ollama_url: Option<&str>, ollama_model: Option<&str>, model: Option<&str>) {
        self.state().configure(provider, api_key, ollama_url, ollama_model, model);
    }

    /// The models a provider currently offers (see [`AiModelCatalog`]). Defaults to the configured provider and its
    /// stored key/URL; the settings screen passes what is typed in the box instead, before it has been saved.
    pub fn fetch_models(&self, provider: Option<&str>, api_key: Option<&str>, ollama_url: Option<&str>, cancel: Cancel) -> Result<Vec<String>, ModelListError> {
        let (target, key, url) = {
            let s = self.state();
            let target = provider.unwrap_or(&s.provider).to_lowercase();
            // Fall back to the stored key only for the provider it belongs to: never hand it to another one.
            let key = match api_key.filter(|k| !k.is_empty()) {
                Some(key) => key.to_string(),
                None if target == s.provider => s.api_key.clone(),
                None => String::new(),
            };
            (target, key, ollama_url.unwrap_or(&s.ollama_url).to_string())
        };
        if target == AiModelCatalog::ANTIGRAVITY {
            return super::AntigravityCli::models(self.runner.as_ref(), self.antigravity_path().as_deref(), cancel);
        }
        AiModelCatalog::fetch(&self.http, &target, &key, &url, cancel)
    }

    /// Set API base URL for server communication (e.g. https://api.pitcrewdrive.nl).
    pub fn set_api_base_url(&self, base_url: &str) {
        self.state().api_base_url = base_url.trim_end_matches('/').to_string();
    }

    /// Load enhanced system prompts from PitCrew server. Falls back to hardcoded prompts if server is unreachable.
    /// `Err`: the caller cancelled.
    pub fn load_server_prompts(&self, cancel: Cancel) -> Result<(), crate::api::host::Cancelled> {
        crate::api::host::check(cancel)?;
        let base = {
            let s = self.state();
            if s.server_prompts_loaded || s.api_base_url.is_empty() {
                return Ok(());
            }
            s.api_base_url.clone()
        };
        let host = self.host.as_ref();
        let loaded = (|| -> Result<bool, String> {
            let response = self.http.send("GET", &format!("{base}/api/coach/prompts"), &[], None, false)?;
            if !response.is_success() {
                return Ok(false);
            }
            let root = Node::parse(&response.body).map_err(|e| e.0)?;
            let success = element::try_prop(&root, "success")?.ok_or("The given key was not present in the dictionary.")?;
            let success = success.as_bool().ok_or_else(|| element::wrong("Boolean", success))?;
            let Some(prompts) = root.get("prompts").filter(|_| success) else {
                return Ok(false);
            };
            for (key, persona) in [("jack", "Jack"), ("carlo", "Carlo"), ("fred", "Fred")] {
                if let Some(prompt) = element::try_prop(prompts, key)? {
                    if let Some(prompt_text) = element::get_string(prompt)?.filter(|t| !t.is_empty()) {
                        // Add chat-specific instruction (keep answers short)
                        let full = format!("{prompt_text}\n\n{}", text(host, "chat.chat_mode_instruction"));
                        with_persona_prompts(host, |p| p.insert(persona.to_string(), full));
                    }
                }
            }
            Ok(true)
        })();
        crate::api::host::check(cancel)?;
        match loaded {
            Ok(true) => {
                self.state().server_prompts_loaded = true;
                host.debug_log("[AiChat] Server prompts loaded successfully");
            }
            Ok(false) => {}
            // Fallback to default prompts: no error for the user
            Err(message) => host.debug_log(&format!("[AiChat] Could not load server prompts: {message}")),
        }
        Ok(())
    }

    /// Send a message to a persona and get a response.
    pub fn chat(&self, persona: &str, user_message: &str, race_context: Option<&str>, lang: Option<&str>) -> String {
        let host = self.host.as_ref();
        let generation = self.generation();
        if !self.is_configured() {
            return text(host, "chat.ai_not_configured");
        }
        if !with_persona_prompts(host, |p| p.contains_key(persona)) {
            return text_with(host, "chat.unknown_persona", &[persona]);
        }
        // Try to load the enhanced prompts from the server (once)
        if !self.state().server_prompts_loaded {
            let _ = self.load_server_prompts(None);
        }
        if generation != self.generation() {
            return String::new();
        }
        // Use current language if not specified
        let lang = lang.filter(|l| !l.is_empty()).map_or_else(|| host.language(), str::to_string);
        let system_prompt = self.build_system_prompt(persona, &lang, race_context);

        // Add user message to history
        let history = {
            let mut s = self.state();
            let history = s.conversations.entry(persona.to_string()).or_default();
            history.push(ChatMessage::new("user", user_message));
            history.clone()
        };
        let target = self.target();
        let result = self.rate_limiter.execute(
            &target.provider,
            || -> Result<String, CallError> {
                if generation != self.generation() {
                    return Ok(String::new());
                }
                match target.provider.as_str() {
                    AiModelCatalog::OPENAI => self.complete_text(&target, ANSWER_TOKENS, |n| self.call_openai(&target, &system_prompt, &history, n)),
                    AiModelCatalog::ANTHROPIC => self.complete_text(&target, ANSWER_TOKENS, |n| self.call_anthropic(&target, &system_prompt, &history, n)),
                    AiModelCatalog::GEMINI => self.complete_text(&target, ANSWER_TOKENS, |n| self.call_gemini(&target, &system_prompt, &history, n)),
                    AiModelCatalog::OPENROUTER => self.complete_text(&target, ANSWER_TOKENS, |n| self.call_openrouter(&target, &system_prompt, &history, n)),
                    AiModelCatalog::OLLAMA => self.call_ollama(&target, &system_prompt, &history),
                    provider if AiModelCatalog::is_cli(provider) => self.call_cli(provider, &system_prompt, &history),
                    _ => Ok(text(host, "chat.unknown_provider")),
                }
            },
            None,
        );
        match result {
            Ok(response) => {
                if generation != self.generation() {
                    return String::new();
                }
                // Add assistant response to history
                let mut s = self.state();
                let history = s.conversations.entry(persona.to_string()).or_default();
                history.push(ChatMessage::new("assistant", &response));
                // Keep history manageable (last 20 messages)
                if history.len() > 20 {
                    let extra = history.len() - 20;
                    history.drain(..extra);
                }
                response
            }
            Err(Limited::Failed(error)) if error.too_many => {
                host.debug_log("[AiChat] Rate limit exhausted after retries");
                text(host, "chat.rate_limit_reached")
            }
            Err(Limited::Failed(error)) => {
                host.debug_log(&format!("[AiChat] Error: {}", error.message));
                text_with(host, "chat.ai_error", &[&error.message])
            }
            Err(Limited::Cancelled) => text_with(host, "chat.ai_error", &[crate::api::host::CANCELLED_MESSAGE]),
        }
    }

    /// The persona's system prompt: the custom prompt or the default, the coach's personality, PitCrew's identity
    /// rule, the answer language and, when given, the race data.
    pub(super) fn build_system_prompt(&self, persona: &str, lang: &str, race_context: Option<&str>) -> String {
        // Custom prompt overrides default; PitCrew's identity rule is always added
        let mut system_prompt = self.persona_prompt(persona, lang);
        system_prompt.push_str("\n\n");
        system_prompt.push_str(Self::language_instruction(lang));
        if let Some(context) = race_context.filter(|c| !c.is_empty()) {
            system_prompt.push_str(&format!("\n\n{}\n{context}", text(self.host.as_ref(), "chat.current_session_data")));
        }
        system_prompt
    }

    fn persona_prompt(&self, persona: &str, lang: &str) -> String {
        let custom = self.state().custom_prompts.get(persona).cloned();
        let base = custom.unwrap_or_else(|| self.get_default_prompt_in(persona, lang));
        Self::with_own_voice(&with_commentary_role(persona, &Self::with_personality(persona, &base)))
    }

    /// The answer language, said in that language.
    pub fn language_instruction(lang: &str) -> &'static str {
        match lang {
            "nl" => "Antwoord in Nederlands.",
            "de" => "Antworten Sie auf Deutsch.",
            "fr" => "Répondez en français.",
            "es" => "Responde en español.",
            "it" => "Rispondi in italiano.",
            "pl" => "Odpowiadaj po polsku.",
            "ko" => "한국어로 답하세요.",
            "ja" => "日本語で、です・ます体で答えてください。",
            "ru" => "Отвечай по-русски.",
            "pt" => "Responda em português do Brasil, tratando o piloto por você.",
            _ => "Answer in English.",
        }
    }

    pub(super) fn thinking_key(target: &Target) -> String {
        format!("{}|{}", target.provider, target.model)
    }

    pub(super) fn has_thinking_room(&self, key: &str) -> bool {
        self.needs_thinking_room.lock().unwrap_or_else(|e| e.into_inner()).contains(key)
    }

    pub(super) fn remember_thinking_room(&self, key: &str) {
        self.needs_thinking_room.lock().unwrap_or_else(|e| e.into_inner()).insert(key.to_string());
    }

    /// Runs a provider call with the short answer budget. Reasoning models (GPT-6, Claude Opus 5.5, Gemini 3.x, …)
    /// spend part of the token limit on hidden thinking; when that leaves no visible answer we retry once with extra
    /// room, and remember it for that model so the next calls go straight to the bigger budget.
    fn complete(&self, target: &Target, answer_tokens: i32, mut call: impl FnMut(i32) -> Result<ProviderReply, CallError>) -> Result<ProviderReply, CallError> {
        let generation = self.generation();
        let key = Self::thinking_key(target);
        let has_room = self.has_thinking_room(&key);
        let mut answer = call(if has_room { answer_tokens + THINKING_TOKENS } else { answer_tokens })?;
        if generation != self.generation() {
            return Ok(reply("", false));
        }
        if answer.text.trim().is_empty() && answer.truncated && !has_room {
            self.remember_thinking_room(&key);
            answer = call(answer_tokens + THINKING_TOKENS)?;
        }
        Ok(answer)
    }

    fn complete_text(&self, target: &Target, answer_tokens: i32, call: impl FnMut(i32) -> Result<ProviderReply, CallError>) -> Result<String, CallError> {
        let answer = self.complete(target, answer_tokens, call)?;
        Ok(if answer.text.trim().is_empty() {
            text_with(self.host.as_ref(), "chat.empty_reply", &[&provider_label(&target.provider), &target.model])
        } else {
            answer.text
        })
    }

    fn call_openai(&self, target: &Target, system_prompt: &str, history: &[ChatMessage], max_tokens: i32) -> Result<ProviderReply, CallError> {
        // max_completion_tokens is what current OpenAI models want (reasoning models reject max_tokens); temperature
        // is left out: reasoning models reject it, so every model gets its provider default.
        let url = format!("{}/chat/completions", AiModelCatalog::OPENAI_BASE);
        self.call_chat_completions(target, "OpenAI", &url, "max_completion_tokens", system_prompt, history, max_tokens, &[])
    }

    fn call_openrouter(&self, target: &Target, system_prompt: &str, history: &[ChatMessage], max_tokens: i32) -> Result<ProviderReply, CallError> {
        let url = format!("{}/chat/completions", AiModelCatalog::OPENROUTER_BASE);
        // Optional: tells OpenRouter which app this is (shown in their app rankings).
        let extra = [("HTTP-Referer", "https://pitcrewdrive.nl"), ("X-OpenRouter-Title", "PitCrew")];
        self.call_chat_completions(target, "OpenRouter", &url, "max_tokens", system_prompt, history, max_tokens, &extra)
    }

    fn provider_error(&self, name: &str, status: u16, body: &str) -> String {
        text_with(self.host.as_ref(), "chat.provider_error", &[name, &status_name(status), snippet(body)])
    }

    fn messages(system_prompt: Option<&str>, history: &[ChatMessage]) -> Node {
        let mut messages: Vec<Node> = Vec::new();
        if let Some(system) = system_prompt {
            messages.push(Obj::new().put("role", "system").put("content", system).done());
        }
        messages.extend(history.iter().map(|m| Obj::new().put("role", m.role.as_str()).put("content", m.content.as_str()).done()));
        Node::Array(messages)
    }

    /// The OpenAI "chat completions" format, which OpenRouter speaks as well.
    #[allow(clippy::too_many_arguments)]
    fn call_chat_completions(
        &self, target: &Target, provider_name: &str, url: &str, token_param: &str, system_prompt: &str, history: &[ChatMessage], max_tokens: i32,
        extra_headers: &[(&str, &str)],
    ) -> Result<ProviderReply, CallError> {
        let request = Obj::new().put("model", target.model.as_str()).put("messages", Self::messages(Some(system_prompt), history)).put(token_param, max_tokens);
        let bearer = format!("Bearer {}", target.api_key);
        let mut headers = vec![("Authorization", bearer.as_str())];
        headers.extend_from_slice(extra_headers);
        let response = self.http.send("POST", url, &headers, Some(&request.done().to_json(Encoder::Default)), false)?;
        self.usage.add(Some(&response.body));

        if response.status == 429 {
            return Err(CallError::rate_limited());
        }
        if !response.is_success() {
            return Ok(reply(self.provider_error(provider_name, response.status, &response.body), false));
        }
        let root = Node::parse(&response.body).map_err(|e| e.0)?;

        // OpenRouter can report an upstream failure as a 200 with an "error" object and no choices.
        let choices = match element::try_prop(&root, "choices")? {
            Some(choices) if !element::array(choices)?.is_empty() => element::array(choices)?,
            _ => {
                return Ok(match raw_member(&response.body, "error") {
                    Some(error) => reply(self.provider_error(provider_name, response.status, error), false),
                    None => reply("", false),
                })
            }
        };
        let choice = &choices[0];
        let content = match element::try_prop(choice, "message")? {
            Some(message) => element::try_prop(message, "content")?.and_then(Node::as_str).unwrap_or(""),
            None => "",
        };
        let truncated = match element::try_prop(choice, "finish_reason")? {
            Some(reason) => element::get_string(reason)? == Some("length"),
            None => false,
        };
        Ok(reply(content, truncated))
    }

    fn call_anthropic(&self, target: &Target, system_prompt: &str, history: &[ChatMessage], max_tokens: i32) -> Result<ProviderReply, CallError> {
        let request = Obj::new().put("model", target.model.as_str()).put("max_tokens", max_tokens).put("system", system_prompt).put("messages", Self::messages(None, history));
        let headers = [("x-api-key", target.api_key.as_str()), ("anthropic-version", "2023-06-01")];
        let url = format!("{}/messages", AiModelCatalog::ANTHROPIC_BASE);
        let response = self.http.send("POST", &url, &headers, Some(&request.done().to_json(Encoder::Default)), false)?;
        self.usage.add(Some(&response.body));

        if response.status == 429 {
            return Err(CallError::rate_limited());
        }
        if !response.is_success() {
            return Ok(reply(self.provider_error("Anthropic", response.status, &response.body), false));
        }
        let root = Node::parse(&response.body).map_err(|e| e.0)?;

        // Current models can lead with a "thinking" block, so the answer is not always content[0]: gather the text
        // blocks instead.
        let mut answer = String::new();
        if let Some(blocks) = element::try_prop(&root, "content")?.and_then(Node::as_array) {
            for block in blocks {
                let is_text = match element::try_prop(block, "type")? {
                    Some(kind) => element::get_string(kind)? == Some("text"),
                    None => false,
                };
                if is_text {
                    if let Some(t) = block.get("text") {
                        answer.push_str(element::get_string(t)?.unwrap_or(""));
                    }
                }
            }
        }
        let truncated = match root.get("stop_reason") {
            Some(stop) => element::get_string(stop)? == Some("max_tokens"),
            None => false,
        };
        Ok(reply(answer, truncated))
    }

    fn call_gemini(&self, target: &Target, system_prompt: &str, history: &[ChatMessage], max_tokens: i32) -> Result<ProviderReply, CallError> {
        let contents: Vec<Node> = history
            .iter()
            .map(|m| {
                Obj::new()
                    .put("role", if m.role == "assistant" { "model" } else { "user" })
                    .put("parts", Node::Array(vec![Obj::new().put("text", m.content.as_str()).done()]))
                    .done()
            })
            .collect();
        let (status, body) = self.post_gemini(target, system_prompt, Node::Array(contents), max_tokens)?;
        if status == 429 {
            return Err(CallError::rate_limited());
        }
        if status != 200 {
            return Ok(reply(self.provider_error("Gemini", status, &body), false));
        }
        Ok(Self::parse_gemini_reply(&body)?)
    }

    fn post_gemini(&self, target: &Target, system_prompt: &str, contents: Node, max_tokens: i32) -> Result<(u16, String), CallError> {
        // No temperature: Google recommends the default for Gemini 3, and it keeps every provider on its own default.
        let request = Obj::new()
            .put("system_instruction", Obj::new().put("parts", Node::Array(vec![Obj::new().put("text", system_prompt).done()])))
            .put("contents", contents)
            .put("generationConfig", Obj::new().put("maxOutputTokens", max_tokens));
        let url = format!("{}/models/{}:generateContent", AiModelCatalog::GEMINI_BASE, escape_data_string(&target.model));
        // The key goes in a header rather than the URL, so it cannot end up in logs or error messages.
        let headers = [("x-goog-api-key", target.api_key.as_str())];
        let response = self.http.send("POST", &url, &headers, Some(&request.done().to_json(Encoder::Default)), false)?;
        self.usage.add(Some(&response.body));
        Ok((response.status, response.body))
    }

    fn parse_gemini_reply(body: &str) -> Result<ProviderReply, String> {
        let root = Node::parse(body).map_err(|e| e.0)?;
        let candidates = match element::try_prop(&root, "candidates")? {
            Some(candidates) if !element::array(candidates)?.is_empty() => element::array(candidates)?,
            _ => return Ok(reply("", false)),
        };
        // When thinking eats the whole budget Gemini returns a candidate with no content/parts at all, so nothing
        // here may assume they exist. Thinking summaries ("thought") are not part of the answer.
        let candidate = &candidates[0];
        let mut answer = String::new();
        if let Some(content) = element::try_prop(candidate, "content")? {
            if let Some(parts) = element::try_prop(content, "parts")? {
                for part in element::array(parts)? {
                    if element::try_prop(part, "thought")?.and_then(Node::as_bool) == Some(true) {
                        continue;
                    }
                    if let Some(t) = part.get("text") {
                        answer.push_str(element::get_string(t)?.unwrap_or(""));
                    }
                }
            }
        }
        let truncated = match candidate.get("finishReason") {
            Some(finish) => element::get_string(finish)? == Some("MAX_TOKENS"),
            None => false,
        };
        Ok(reply(answer, truncated))
    }

    /// Send a message with an image to Gemini.
    pub fn chat_with_image(&self, persona: &str, prompt: &str, image_bytes: &[u8], race_context: Option<&str>) -> String {
        let target = self.target();
        if target.provider != "gemini" {
            return "Gemini provider not configured.".to_string();
        }
        if target.api_key.is_empty() {
            return "Gemini API key missing.".to_string();
        }
        // Build system prompt: custom prompt overrides default
        let lang = self.host.language();
        let mut system_prompt = self.persona_prompt(persona, &lang);
        system_prompt.push_str("\n\n");
        system_prompt.push_str(Self::language_instruction(&lang));
        if let Some(context) = race_context {
            system_prompt.push_str("\n\nCONTEXT:\n");
            system_prompt.push_str(context);
        }
        let contents = Node::Array(vec![Obj::new()
            .put("role", "user")
            .put(
                "parts",
                Node::Array(vec![
                    Obj::new().put("text", prompt).done(),
                    Obj::new().put("inline_data", Obj::new().put("mime_type", "image/jpeg").put("data", base64_encode(image_bytes))).done(),
                ]),
            )
            .done()]);

        // The caller only speaks answers that do not start with "Error" / contain "failed", so keep these messages
        // in English.
        let mut failure: Option<String> = None;
        let answer = self.complete(&target, 250, |n| {
            let (status, body) = self.post_gemini(&target, &system_prompt, contents.clone(), n)?;
            if status != 200 {
                failure = Some(format!("Error from Gemini: {}\n{body}", status_name(status)));
                return Ok(reply("", false));
            }
            Ok(Self::parse_gemini_reply(&body)?)
        });
        let answer = match answer {
            Ok(answer) => answer,
            Err(error) => return format!("Gemini multimodal call failed: {}", error.message),
        };
        if let Some(failure) = failure {
            return failure;
        }
        if answer.text.trim().is_empty() {
            return "Error from Gemini: empty response".to_string();
        }
        // Add to history (without image for now to keep history lean)
        if let Some(history) = self.state().conversations.get_mut(persona) {
            history.push(ChatMessage::new("user", &format!("{prompt} [Image sent]")));
            history.push(ChatMessage::new("assistant", &answer.text));
            while history.len() > 20 {
                history.remove(0);
            }
        }
        answer.text
    }

    /// Loads the Ollama model into the server's memory ahead of the first line and asks it to stay there. A cold
    /// start on the model server (Megatron, 1 November 2026: 65 s to load, two minutes to the first answer) would make
    /// the first calm moment of a session miss its line; warm, a short line takes well under a second. An empty prompt
    /// only loads the model. Nothing happens for another provider; a failure is logged and swallowed (the server may
    /// simply be off).
    pub fn warm_up_ollama(&self) {
        let target = self.target();
        if target.provider != AiModelCatalog::OLLAMA || target.ollama_model.trim().is_empty() {
            return;
        }
        let json = Obj::new().put("model", target.ollama_model.as_str()).put("prompt", "").put("keep_alive", "30m").done().to_json(Encoder::Default);
        match self.http.send("POST", &format!("{}/api/generate", target.ollama_url), &[], Some(&json), false) {
            Ok(response) => self.host.debug_log(&format!("[AiChat] Ollama warm-up {} at {}: {}", target.ollama_model, target.ollama_url, response.status)),
            Err(message) => self.host.debug_log(&format!("[AiChat] Ollama warm-up failed: {message}")),
        }
    }

    fn call_ollama(&self, target: &Target, system_prompt: &str, history: &[ChatMessage]) -> Result<String, CallError> {
        let request =
            Obj::new().put("model", target.ollama_model.as_str()).put("messages", Self::messages(Some(system_prompt), history)).put("stream", true).put("think", false);
        // The C# reads the answer as it streams, so its timeout only counts to the first byte, not the full generation
        let response = self.http.send("POST", &format!("{}/api/chat", target.ollama_url), &[], Some(&request.done().to_json(Encoder::Default)), true)?;
        if response.status == 429 {
            return Err(CallError::rate_limited());
        }
        if !response.is_success() {
            return Ok(self.provider_error("Ollama", response.status, &response.body));
        }
        self.usage.add(None);
        // Each line is a JSON object with message.content
        let mut result = String::new();
        for line in response.body.split(['\n', '\r']) {
            if line.trim().is_empty() {
                continue;
            }
            // Skip malformed lines
            let Ok(doc) = Node::parse(line) else { continue };
            let (tokens_in, tokens_out) = AiUsage::read(Some(line)); // the last line of the stream says what it cost
            self.usage.add_tokens(tokens_in, tokens_out);
            if let Some(message) = element::try_prop(&doc, "message")? {
                if let Some(token) = element::try_prop(message, "content")? {
                    result.push_str(element::get_string(token)?.unwrap_or(""));
                }
            }
        }
        Ok(result)
    }

    /// Run a direct analysis of race data (bypasses chat).
    pub fn analyze_data(&self, persona: &str, data_summary: &str, race_context: Option<&str>) -> String {
        let prompt = text_with(self.host.as_ref(), "chat.analyze_data_prompt", &[data_summary]);
        self.chat(persona, &prompt, race_context, None)
    }

    /// Save AI settings to JSON file. `Err`: the message of what the C# throws (a key that cannot be protected, a
    /// file that cannot be written).
    pub fn save_settings(&self, filepath: &str, coach_voices: Option<&Entries<CoachVoiceConfig>>) -> Result<(), String> {
        let protect = |plain: &str| ApiKeyProtector::protect(plain).map_err(|e| format!("{e:?}"));
        let strings = |entries: &Entries<String>| -> Node {
            if entries.is_empty() {
                Node::Null
            } else {
                Node::Object(entries.iter().map(|(k, v)| (k.clone(), Node::from(v.as_str()))).collect())
            }
        };
        let non_empty = |value: &str| if value.is_empty() { Node::Null } else { Node::from(value) };
        let json = {
            let s = self.state();
            let voices = match coach_voices {
                None => Node::Null,
                Some(voices) => Node::Object(
                    voices
                        .iter()
                        .map(|(coach, v)| {
                            let config = Obj::new()
                                .put("modelFile", v.model_file.as_str())
                                .put("speed", Node::Number(crate::api::wire::to_json(&v.speed).unwrap_or_default()))
                                .put("pitch", Node::Number(crate::api::wire::to_json(&v.pitch).unwrap_or_default()));
                            (coach.clone(), config.done())
                        })
                        .collect(),
                ),
            };
            Obj::new()
                .put("provider", s.provider.as_str())
                .put("apiKey", protect(&s.api_key)?)
                .put("model", if s.model.trim().is_empty() { Node::Null } else { Node::from(s.model.as_str()) })
                .put("ollamaUrl", s.ollama_url.as_str())
                .put("ollamaModel", s.ollama_model.as_str())
                .put("coachVoices", voices)
                .put("ttsProvider", s.tts_provider.as_str())
                .put("calmLines", if s.calm_lines { Node::Bool(true) } else { Node::Null })
                .put("talkBackAi", if s.talk_back_ai { Node::Null } else { Node::Bool(false) })
                .put("elevenLabsApiKey", if s.eleven_labs_api_key.is_empty() { Node::Null } else { Node::from(protect(&s.eleven_labs_api_key)?) })
                .put("elevenLabsVoices", strings(&s.eleven_labs_voices))
                .put("customTtsApiUrl", non_empty(&s.custom_tts_api_url))
                .put("customTtsApiKey", if s.custom_tts_api_key.is_empty() { Node::Null } else { Node::from(protect(&s.custom_tts_api_key)?) })
                .put("customTtsModel", non_empty(&s.custom_tts_model))
                .put("customTtsPreset", if s.custom_tts_preset != "huggingface" { Node::from(s.custom_tts_preset.as_str()) } else { Node::Null })
                .put("customTtsVoices", strings(&s.custom_tts_voices))
                .done()
                .to_json(Encoder::Default)
        };
        // Captured before waiting: a profile reset must not rewrite an already queued save with cleared secrets.
        let _writing = self.settings_writes.lock().unwrap_or_else(|e| e.into_inner());
        let temporary = format!("{filepath}.{}.tmp", new_guid_n());
        let written = (|| -> std::io::Result<()> {
            use std::io::Write;
            let mut options = std::fs::OpenOptions::new();
            options.write(true).create_new(true);
            #[cfg(unix)]
            {
                use std::os::unix::fs::OpenOptionsExt;
                options.mode(0o600);
            }
            let mut file = options.open(&temporary)?;
            file.write_all(json.as_bytes())?;
            drop(file);
            std::fs::rename(&temporary, filepath)
        })();
        if std::path::Path::new(&temporary).exists() {
            let _ = std::fs::remove_file(&temporary);
        }
        written.map_err(|e| e.to_string())
    }

    /// Load AI settings from JSON file.
    pub fn load_settings(&self, filepath: &str) -> bool {
        if !std::path::Path::new(filepath).is_file() {
            return false;
        }
        match std::fs::read(filepath) {
            Ok(bytes) => {
                let json = String::from_utf8_lossy(&bytes);
                self.restore_settings_json(json.strip_prefix('\u{FEFF}').unwrap_or(&json))
            }
            Err(_) => false,
        }
    }

    // The desktop prepares one profile's saved JSON before atomically changing identities.
    pub(crate) fn restore_settings_json(&self, json: &str) -> bool {
        let Ok(root) = Node::parse(json) else { return false };
        // `JsonSerializer.Deserialize<AiSettings>`: a JSON null is no settings; anything but an object throws
        let Some(members) = root.as_object() else { return false };
        // Property names without regard to case, the last one of a name counting
        let member = |name: &str| members.iter().rev().find(|(n, _)| n.eq_ignore_ascii_case(name)).map(|(_, v)| v).filter(|v| !v.is_null());
        let string = |name: &str| -> Result<Option<String>, ()> {
            match member(name) {
                None => Ok(None),
                Some(Node::String(text)) => Ok(Some(text.clone())),
                Some(_) => Err(()),
            }
        };
        let boolean = |name: &str| -> Result<Option<bool>, ()> {
            match member(name) {
                None => Ok(None),
                Some(Node::Bool(value)) => Ok(Some(*value)),
                Some(_) => Err(()),
            }
        };
        let strings = |name: &str| -> Result<Option<Entries<String>>, ()> {
            let Some(node) = member(name) else { return Ok(None) };
            let mut entries: Entries<String> = Vec::new();
            for (key, value) in node.as_object().ok_or(())? {
                let value = match value {
                    Node::String(text) => text.clone(),
                    Node::Null => String::new(),
                    _ => return Err(()),
                };
                match entries.iter_mut().find(|(k, _)| k == key) {
                    Some(entry) => entry.1 = value,
                    None => entries.push((key.clone(), value)),
                }
            }
            Ok(Some(entries))
        };
        let voices = || -> Result<Option<Entries<CoachVoiceConfig>>, ()> {
            let Some(node) = member("coachVoices") else { return Ok(None) };
            let mut entries: Entries<CoachVoiceConfig> = Vec::new();
            for (coach, value) in node.as_object().ok_or(())? {
                // The old format ("Jack": "en_US-lessac-medium.onnx") is no object: the C# deserializer throws
                let fields = value.as_object().ok_or(())?;
                let mut config = CoachVoiceConfig::default();
                for (name, field) in fields {
                    if name.eq_ignore_ascii_case("modelFile") {
                        config.model_file = match field {
                            Node::String(text) => text.clone(),
                            Node::Null => String::new(),
                            _ => return Err(()),
                        };
                    } else if name.eq_ignore_ascii_case("speed") || name.eq_ignore_ascii_case("pitch") {
                        let number = field.as_f64().ok_or(())? as f32;
                        if name.eq_ignore_ascii_case("speed") {
                            config.speed = number;
                        } else {
                            config.pitch = number;
                        }
                    }
                }
                match entries.iter_mut().find(|(k, _)| k == coach) {
                    Some(entry) => entry.1 = config,
                    None => entries.push((coach.clone(), config)),
                }
            }
            Ok(Some(entries))
        };
        let read = (|| -> Result<_, ()> {
            Ok((
                string("provider")?,
                string("apiKey")?,
                string("model")?,
                string("ollamaUrl")?,
                string("ollamaModel")?,
                voices()?,
                string("ttsProvider")?,
                boolean("calmLines")?,
                boolean("talkBackAi")?,
                string("elevenLabsApiKey")?,
                strings("elevenLabsVoices")?,
                string("customTtsApiUrl")?,
                string("customTtsApiKey")?,
                string("customTtsModel")?,
                string("customTtsPreset")?,
                strings("customTtsVoices")?,
            ))
        })();
        let Ok((provider, api_key, model, ollama_url, ollama_model, mut coach_voices, tts, calm, talk, eleven_key, eleven_voices, tts_url, tts_key, tts_model, tts_preset, tts_voices)) =
            read
        else {
            return false;
        };
        // The C#'s "backward compatibility" for the old voice format only runs when there are no voices, and then
        // finds either no member at all or a null one, which leaves an empty list behind.
        if coach_voices.is_none() && (members.iter().any(|(n, _)| n == "CoachVoices") || members.iter().any(|(n, _)| n == "coachVoices")) {
            coach_voices = Some(Vec::new());
        }
        let mut s = self.state();
        s.configure(
            provider.as_deref().unwrap_or("none"),
            Some(&ApiKeyProtector::unprotect(api_key.as_deref().unwrap_or(""))),
            ollama_url.as_deref(),
            ollama_model.as_deref(),
            model.as_deref(),
        );
        s.loaded_coach_voices = coach_voices;
        s.tts_provider = tts.unwrap_or_else(|| "piper".to_string());
        s.calm_lines = calm == Some(true);
        s.talk_back_ai = talk != Some(false);
        s.eleven_labs_api_key = ApiKeyProtector::unprotect(eleven_key.as_deref().unwrap_or(""));
        s.eleven_labs_voices = eleven_voices.unwrap_or_default();
        s.custom_tts_api_url = tts_url.unwrap_or_default();
        s.custom_tts_api_key = ApiKeyProtector::unprotect(tts_key.as_deref().unwrap_or(""));
        s.custom_tts_model = tts_model.unwrap_or_default();
        s.custom_tts_preset = tts_preset.unwrap_or_else(|| "huggingface".to_string());
        s.custom_tts_voices = tts_voices.unwrap_or_default();
        true
    }

    /// Remove every secret, prompt and conversation belonging to the previous local account. (The C# also calls back
    /// the requests on their way; here a request runs to its end and its answer is dropped.)
    pub fn reset_profile_settings(&self) {
        self.profile_generation.fetch_add(1, Ordering::SeqCst);
        let mut s = self.state();
        s.configure("none", Some(""), Some("http://localhost:11434"), Some("llama3"), Some(""));
        s.custom_prompts.clear();
        for history in s.conversations.values_mut() {
            history.clear();
        }
        s.loaded_coach_voices = None;
        s.tts_provider = "piper".to_string();
        s.calm_lines = false;
        s.talk_back_ai = true;
        s.eleven_labs_api_key.clear();
        s.eleven_labs_voices.clear();
        s.custom_tts_api_url.clear();
        s.custom_tts_api_key.clear();
        s.custom_tts_model.clear();
        s.custom_tts_preset = "huggingface".to_string();
        s.custom_tts_voices.clear();
    }
}
