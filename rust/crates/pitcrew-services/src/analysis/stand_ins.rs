//! What the analysis uses of the parts of `PitCrew.Services` that are not ported yet (or are being ported next to
//! this), as traits and small functions: exactly what these files call, nothing more. The real types implement these
//! when they are there.
//!
//! | C# | here |
//! |---|---|
//! | `Localization.L.Get(key)` and `L.Get(key, args)` (`LocalizationService`) | [`Texts`] |
//! | `KnowledgeBase.GetMultiTopicContext(persona, topics)` | [`KnowledgeSource`] |
//! | `ResponseManager.CurrentCoach(coach)` | [`current_coach`] |
//! | `ScreenshotService` (`QueueGameWindowCapture`, `WindowTitleFor`) | nothing: the corner detection's captures are switched off in the C# (`CaptureScreenshots = false`), so the four screenshot ids of a pass are always `None` |
//! | the events `OnCornerCompleted`, `OnTrackLearned`, `OnAnalysisMessage`, `OnAnalysisComplete` | what the method that raised them returns |
//! | `CultureInfo` in `NightProposalSet.DateLabel(culture)` | the caller's own function for a long date |

use super::text::{string_format, TextArg};

/// The texts of the interface language (`Localization.L`).
pub trait Texts {
    /// `L.Get(key)`: the text of a key; English when the language lacks it, the key itself when English lacks it too.
    fn get(&self, key: &str) -> String;

    /// `L.Get(key, args)`: the text with its `{0}`, `{1}` filled in (`string.Format`); the text as it is when the
    /// arguments do not fit it. An implementation that keeps the key and the arguments (a test, a log) overrides this.
    fn format(&self, key: &str, args: &[TextArg]) -> String {
        let template = self.get(key);
        string_format(&template, args).unwrap_or(template)
    }
}

/// The research the coaches' system prompts are filled with (`KnowledgeBase`).
pub trait KnowledgeSource {
    /// `GetMultiTopicContext`: the context of these topics for a persona, each followed by an empty line; "" when
    /// there is none.
    fn multi_topic_context(&self, persona: &str, topics: &[String]) -> String;
}

/// `ResponseManager.CurrentCoach`: Max's lines are Jack's and Ed's are Fred's since the coaches were merged. The
/// response manager's own function, now that the phrases are ported.
pub fn current_coach(coach: &str) -> &str {
    crate::phrases::ResponseManager::current_coach(coach)
}

#[cfg(test)]
pub(crate) mod testing {
    use super::*;
    use std::collections::HashMap;

    /// The texts of a language as a table, for the tests: a key that is not in it comes back as itself.
    pub struct TableTexts(pub HashMap<String, String>);

    impl Texts for TableTexts {
        fn get(&self, key: &str) -> String {
            self.0.get(key).cloned().unwrap_or_else(|| key.to_string())
        }
    }

    /// No table: every text is its key, and a filled-in text is the key with its arguments.
    pub struct KeyTexts;

    impl Texts for KeyTexts {
        fn get(&self, key: &str) -> String {
            key.to_string()
        }

        fn format(&self, key: &str, args: &[TextArg]) -> String {
            let args: Vec<String> = args
                .iter()
                .map(|a| match a {
                    TextArg::Text(s) => s.clone(),
                    TextArg::Int(n) => n.to_string(),
                })
                .collect();
            format!("{key}({})", args.join("|"))
        }
    }
}
