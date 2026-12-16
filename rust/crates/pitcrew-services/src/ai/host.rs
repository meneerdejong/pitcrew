//! Stand-ins, not from the C#: what the AI layer reaches through statics there and that is not ported here yet.
//!
//! * [`AiHost`]: the localization (`L.Get`, `LocalizationService.Instance.CurrentLanguage` and `GetIn`) and the logs
//!   (`AppLog.Sync`, `Debug.WriteLine`). The phrases module takes the localization over when it is ported.
//! * [`SessionAnalyzer`] and [`SessionAnalysis`]: `PostSessionAnalyzer.AnalyzeSession` and the part of its result the
//!   coach tools read. The analysis module takes it over.
//! * [`SetupAdvisor`] and [`SetupAdvice`]: `LocalSetupAdvisor.Diagnose` and the part of its result the tools read.
//! * [`CoachLive`], [`FieldCar`], [`CoachLine`]: `ICoachLive` (that one is from `Ai/CoachTools.cs`) with
//!   `ParticipantTracker.Driver` cut down to what the tools read.

use std::sync::Arc;

use pitcrew_core::strategy::StrategySnapshot;

/// The localization and the logs.
pub trait AiHost: Send + Sync {
    /// `L.Get(key)`: the text in the app's language, or `None` for the English text built in here.
    fn text(&self, _key: &str) -> Option<String> {
        None
    }

    /// `LocalizationService.Instance.GetIn(lang, key)`: the text of that language's own file (a regional language
    /// falls back to its base), or `None` when neither has it: the English text built in here is used then.
    fn text_in(&self, _lang: &str, _key: &str) -> Option<String> {
        None
    }

    /// `LocalizationService.Instance.CurrentLanguage` ("en", "nl", ...).
    fn language(&self) -> String {
        "en".to_string()
    }

    /// A line for sync.log (`AppLog.Sync.Append`). The C# puts `[HH:mm:ss.fff] ` of the local clock in front and a
    /// line end behind; here the line comes without them and the log adds them.
    fn sync_log(&self, _line: &str) {}

    /// `Debug.WriteLine`: only seen with a debugger attached.
    fn debug_log(&self, _line: &str) {}
}

/// A host with every default: English, no logs.
pub struct DefaultAiHost;
impl AiHost for DefaultAiHost {}

/// The English texts of the keys the AI layer uses (Localization/Strings/en.json).
const ENGLISH: &[(&str, &str)] = &[
    ("ui.ai.antigravity_not_installed", "Antigravity isn't installed. Open the Start menu, type PowerShell and open it. Type irm https://antigravity.google/cli/install.ps1 | iex and press Enter. Close PowerShell and open it again, type agy login, press Enter and sign in with Google in the browser. Then come back here: PitCrew checks again."),
    ("ui.ai.antigravity_linux_not_installed", "Install Antigravity CLI, then run agy login in a terminal and sign in with Google."),
    ("ui.ai.codex_not_installed", "Codex isn't installed. Open the Start menu, type PowerShell and open it. Type npm install -g @openai/codex and press Enter (npm comes with Node.js, from nodejs.org), then codex login and Enter, and sign in with ChatGPT in the browser. Then come back here: PitCrew checks again."),
    ("chat.jack.system_prompt", "You are Jack, an experienced race driver and driving coach. You give direct, practical tips. Answer short and punchy (max 15 words). Use jargon like 'trail braking', 'apex', and 'weight transfer'. React specifically to what you see in the screenshot (e.g., steering angle or position relative to the curbs)."),
    ("chat.carlo.system_prompt", "You are Carlo, a technically brilliant race engineer.\nYou analyze tire temperatures, fuel strategy, brake temperatures, and setup-related data.\nYou are precise and data-driven, but explain complex things clearly.\nYou advise on when to pit, what setup adjustments help, and how to better manage the car.\nKeep answers short and technically relevant (max 2-3 sentences)."),
    ("chat.fred.system_prompt", "You are Fred, a colorful and entertaining race commentator and presenter.\nYou provide context on positions, gaps to other drivers, overtakes, and race progress.\nYou are enthusiastic, sometimes dramatic, but always informative.\nYou can use statistics and comparisons to put performance in perspective.\nKeep answers lively and concise (max 2-3 sentences)."),
    ("chat.chat_mode_instruction", "IMPORTANT: In this chat mode, keep your answers short and punchy (max 2-3 sentences). Longer analyses only when the user explicitly asks for them."),
    ("chat.ai_not_configured", "⚠ AI is not configured. Go to the 🧠 AI tab to set up a provider."),
    ("chat.unknown_persona", "⚠ Unknown persona: {0}"),
    ("chat.current_session_data", "Current session data:"),
    ("chat.unknown_provider", "⚠ Unknown provider"),
    ("chat.rate_limit_reached", "⚠ Rate limit reached — try again in a minute."),
    ("chat.ai_error", "⚠ AI call error: {0}"),
    ("chat.provider_error", "⚠ {0} error ({1}): {2}"),
    ("chat.empty_reply", "⚠ {0} returned no answer (model: {1}). Try another model in the 🧠 AI tab."),
    ("chat.numbers_unbacked", "⚠ {0} answered with numbers that aren't in your PitCrew data, so the answer isn't shown. Ask again or try another model in the 🧠 AI tab."),
    ("chat.analyze_data_prompt", "Analyze the following driving data and provide concrete improvement points:\n\n{0}"),
];

fn english(key: &str) -> &str {
    ENGLISH.iter().find(|(k, _)| *k == key).map_or(key, |(_, v)| v)
}

/// `L.Get(key)`: the host's text, else the English one, else the key itself.
pub fn text(host: &dyn AiHost, key: &str) -> String {
    host.text(key).unwrap_or_else(|| english(key).to_string())
}

/// `L.Get(key, args)`: the text with `{0}`, `{1}` filled in; a template that does not fit its arguments comes back
/// as it is (the C#'s `catch (FormatException)`).
pub fn text_with(host: &dyn AiHost, key: &str, args: &[&str]) -> String {
    let template = text(host, key);
    format_template(&template, args).unwrap_or(template)
}

/// `LocalizationService.Instance.GetIn(lang, key)`: the language's own text, else English, else the key.
pub fn text_in(host: &dyn AiHost, lang: &str, key: &str) -> String {
    host.text_in(lang, key).unwrap_or_else(|| english(key).to_string())
}

/// `string.Format` for texts whose arguments are already text: `{0}`, `{1:anything}`, `{{` and `}}`. `None` where
/// .NET throws a FormatException (a lone brace, an index with no argument).
pub fn format_template(template: &str, args: &[&str]) -> Option<String> {
    let chars: Vec<char> = template.chars().collect();
    let mut out = String::with_capacity(template.len() + 16);
    let mut i = 0;
    while i < chars.len() {
        match chars[i] {
            '{' if chars.get(i + 1) == Some(&'{') => {
                out.push('{');
                i += 2;
            }
            '}' if chars.get(i + 1) == Some(&'}') => {
                out.push('}');
                i += 2;
            }
            '{' => {
                let close = (i + 1..chars.len()).find(|j| chars[*j] == '}')?;
                let inside: String = chars[i + 1..close].iter().collect();
                let index = inside.split([',', ':']).next().unwrap_or("").trim();
                if index.is_empty() || !index.bytes().all(|b| b.is_ascii_digit()) {
                    return None;
                }
                out.push_str(args.get(index.parse::<usize>().ok()?)?);
                i = close + 1;
            }
            '}' => return None,
            c => {
                out.push(c);
                i += 1;
            }
        }
    }
    Some(out)
}

// ── The session analysis (PostSessionAnalyzer) ──────────────────────────────────────────────

/// `PostSessionAnalyzer.AnalyzeSession`.
pub trait SessionAnalyzer: Send + Sync {
    /// The analysis of a session, in the app's language (wheel labels and tyre diagnoses are texts). An error is the
    /// message of the exception the C# analyzer throws.
    fn analyze_session(&self, session_id: i32) -> Result<SessionAnalysis, String>;
}

/// The part of the C# `SessionAnalysis` the coach tools read, with the C# names in snake_case.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct SessionAnalysis {
    pub has_data: bool,
    pub track: String,
    pub car: String,
    pub session_type: String,
    pub game_name: String,
    pub started_at: String,
    pub setup_wing_front: f32,
    pub setup_wing_rear: f32,
    pub setup_anti_lock: i32,
    pub setup_traction_control: i32,
    pub ambient_temp: f32,
    pub track_temp: f32,
    pub rain_density: f32,
    pub track_length: f32,
    pub duration_minutes: f32,
    /// `LapTimes.Count`.
    pub lap_count: i32,
    pub best_lap_time: f32,
    pub avg_lap_time: f32,
    pub consistency_laps: i32,
    pub lap_time_std: f32,
    pub consistency_rating: String,
    /// NaN with fewer than four comparable laps.
    pub lap_time_trend_seconds: f32,
    pub safety_metrics: Option<SafetyMetrics>,
    pub fuel_analysis: Option<FuelAnalysis>,
    pub tyre_degradation: Option<TyreDegradation>,
    pub tyre_surface_analysis: Option<Vec<WheelSurface>>,
    pub brake_temperatures: Option<BrakeTemperatures>,
    pub ride_height_analysis: Option<RideHeight>,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct SafetyMetrics {
    pub surface_known: bool,
    pub off_track_events: i32,
    pub crash_count: i32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct FuelAnalysis {
    pub fuel_start: f32,
    pub fuel_end: f32,
    pub fuel_per_lap: f32,
    pub fuel_used_total: f32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct TyreDegradation {
    pub per_lap_data: Vec<TyreLap>,
    pub temp_trend: String,
    /// FL, FR, RL, RR.
    pub total_wear: [f32; 4],
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct TyreLap {
    pub lap: i32,
    /// FL, FR, RL, RR.
    pub avg_temp: [f32; 4],
    pub wear: [f32; 4],
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct WheelSurface {
    pub wheel: String,
    pub inner_temp: f32,
    pub center_temp: f32,
    pub outer_temp: f32,
    pub pressure: f32,
    pub diagnosis: String,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct BrakeTemperatures {
    /// FL, FR, RL, RR.
    pub avg: [f32; 4],
    pub max: [f32; 4],
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct RideHeight {
    pub avg_fl_mm: f32,
    /// FL, FR, RL, RR.
    pub min_mm: [f32; 4],
    pub bottoming_pct: f32,
    pub rake_mm: f32,
}

// ── The setup advice (LocalSetupAdvisor) ────────────────────────────────────────────────────

/// `new LocalSetupAdvisor().Diagnose(analysis)`. It gets the session too, because the stand-in analysis here does
/// not hold everything the C# advisor reads.
pub trait SetupAdvisor: Send + Sync {
    fn diagnose(&self, session_id: i32, analysis: &SessionAnalysis) -> SetupAdvice;
}

/// The part of `SetupAdviceResult` the setup_advice tool reads.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct SetupAdvice {
    pub is_wet: bool,
    pub priority_recommendations: Vec<SetupRecommendation>,
    pub narrative: String,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct SetupRecommendation {
    pub severity: String,
    pub text: String,
    pub detail: String,
    pub adjustments: Option<Vec<SetupAdjustment>>,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct SetupAdjustment {
    pub setting: String,
    pub direction: String,
    pub label: String,
}

// ── The live session (ICoachLive) ───────────────────────────────────────────────────────────

/// What the coaches see while a session runs (`ICoachLive`). The app gives it; a test tool or the MCP server has
/// none (no live session), and the live tools then say so.
pub trait CoachLive: Send + Sync {
    /// The session being recorded now; 0 when none.
    fn session_id(&self) -> i32;
    /// Carlo's latest fuel and stop plan (RaceEngineer.LatestSnapshot).
    fn strategy(&self) -> Option<StrategySnapshot>;
    /// The cars in the session in order (ParticipantTracker.Field); empty outside a race with a field.
    fn field(&self) -> Vec<FieldCar>;
    fn gap_between(&self, ahead: &str, behind: &str) -> Option<f32>;
    /// What the coaches said this session, oldest first.
    fn recent_lines(&self) -> Vec<CoachLine>;
}

/// `ParticipantTracker.Driver`, the fields the race_state tool reads.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct FieldCar {
    pub name: String,
    pub position: i32,
    pub class_position: i32,
    pub class: String,
    pub best_lap: f32,
    pub laps_completed: i32,
    pub in_pit: bool,
    pub pit_stops: i32,
    pub is_player: bool,
    pub grid: i32,
}

/// A line a coach said. `at`: seconds on the clock the tools are given (the C# `DateTime`).
#[derive(Debug, Clone, PartialEq)]
pub struct CoachLine {
    pub at: f64,
    pub coach: String,
    pub text: String,
}

/// An analyzer for a place that has none yet: every session "has no recorded data".
pub struct NoAnalyzer;

impl SessionAnalyzer for NoAnalyzer {
    fn analyze_session(&self, _session_id: i32) -> Result<SessionAnalysis, String> {
        Ok(SessionAnalysis::default())
    }
}

/// An advisor without advice.
pub struct NoAdvisor;

impl SetupAdvisor for NoAdvisor {
    fn diagnose(&self, _session_id: i32, _analysis: &SessionAnalysis) -> SetupAdvice {
        SetupAdvice::default()
    }
}

pub type SharedHost = Arc<dyn AiHost>;

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_text_is_filled_in_as_string_format_does() {
        let host = DefaultAiHost;
        assert_eq!(text_with(&host, "chat.provider_error", &["OpenAI", "NotFound", "{0} {1}"]), "⚠ OpenAI error (NotFound): {0} {1}");
        assert_eq!(text_with(&host, "chat.unknown_persona", &["Max"]), "⚠ Unknown persona: Max");
        assert_eq!(text(&host, "no.such.key"), "no.such.key");
        assert_eq!(format_template("a {{0}} {0:F1} {1,5}", &["x", "y"]).as_deref(), Some("a {0} x y"));
        assert_eq!(format_template("{2}", &["x"]), None);
        assert_eq!(format_template("lone } brace", &[]), None);
        assert_eq!(format_template("open {", &[]), None);
    }
}
