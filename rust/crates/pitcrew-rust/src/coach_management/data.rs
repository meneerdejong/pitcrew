use pitcrew_services::{
    analysis::{NightProposal, NightProposalStore},
    phrases::ResponseManager,
    storage::{DateTime, LocalTelemetryStore},
};
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;

pub type Result<T> = std::result::Result<T, String>;
type Lines = BTreeMap<String, Vec<String>>;
type Texts = BTreeMap<String, Lines>;
pub type Decisions = BTreeMap<String, Decision>;
pub const COACHES: [&str; 3] = ["Jack", "Carlo", "Fred"];
const DECISIONS: &str = "ui_night_proposal_decisions";
pub const DIRTY: &str = "ui_night_export_dirty";

#[derive(Clone, Default, Serialize, Deserialize)]
#[serde(default, rename_all = "PascalCase")]
pub struct Decision {
    pub status: String,
    pub when: String,
    previous_own: Option<Vec<String>>,
    applied_own: Option<Vec<String>>,
    applied_own_recorded: bool,
}
fn setting<T: serde::de::DeserializeOwned + Default>(
    store: &LocalTelemetryStore,
    key: &str,
) -> Result<T> {
    match store
        .get_coach_setting(key)
        .map_err(|e| e.to_string())?
        .filter(|s| !s.trim().is_empty())
    {
        Some(json) => serde_json::from_str(&json).map_err(|e| e.to_string()),
        None => Ok(Default::default()),
    }
}
pub fn decisions(store: &LocalTelemetryStore) -> Result<Decisions> {
    setting(store, DECISIONS)
}
pub(super) fn read_texts(store: &LocalTelemetryStore, coach: &str) -> Result<Texts> {
    setting(store, &key(coach))
}
fn key(coach: &str) -> String {
    format!("{}_coach_texts", coach.to_lowercase())
}
fn entries(lines: &Lines) -> Vec<(String, Vec<String>)> {
    lines.iter().map(|(k, v)| (k.clone(), v.clone())).collect()
}
pub fn load(store: &LocalTelemetryStore, r: &ResponseManager) {
    r.clear_user_texts();
    for coach in COACHES {
        if let Ok(texts) = setting::<Texts>(store, &key(coach)) {
            for (lang, lines) in texts {
                r.set_user_texts(coach, &lang, &entries(&lines));
            }
        }
    }
}
pub fn effective(r: &ResponseManager, coach: &str, lang: &str, trigger: &str) -> Vec<String> {
    r.user_texts(lang, coach, trigger)
        .unwrap_or_else(|| defaults(r, coach, lang, trigger))
}
pub fn defaults(r: &ResponseManager, coach: &str, lang: &str, trigger: &str) -> Vec<String> {
    r.default_texts(lang, coach, trigger)
        .or_else(|| r.default_texts("en", coach, trigger))
        .unwrap_or_default()
}
fn valid(r: &ResponseManager, coach: &str, lang: &str, trigger: &str) -> bool {
    COACHES.contains(&coach)
        && crate::resources::LANGUAGES
            .iter()
            .any(|(code, _)| *code == lang)
        && r.get_trigger_types(coach).iter().any(|t| t == trigger)
}
pub fn set(
    store: &LocalTelemetryStore,
    r: &ResponseManager,
    coach: &str,
    lang: &str,
    trigger: &str,
    draft: &str,
) -> Result<bool> {
    if !valid(r, coach, lang, trigger) {
        return Ok(false);
    }
    let texts: Texts = setting(store, &key(coach))?;
    let lines: Vec<String> = draft
        .lines()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(str::to_owned)
        .collect();
    // An emptied trigger stays silent. Only the reset action writes the default lines back.
    let own = (lines != defaults(r, coach, lang, trigger)).then_some(lines);
    change(store, r, coach, lang, trigger, texts, own, None)
}
#[allow(clippy::too_many_arguments)]
fn change(
    store: &LocalTelemetryStore,
    r: &ResponseManager,
    coach: &str,
    lang: &str,
    trigger: &str,
    mut texts: Texts,
    own: Option<Vec<String>>,
    choices: Option<&Decisions>,
) -> Result<bool> {
    let old = texts.get(lang).cloned().unwrap_or_default();
    let after = texts.entry(lang.into()).or_default();
    match own {
        Some(v) => {
            after.insert(trigger.into(), v);
        }
        None => {
            after.remove(trigger);
        }
    }
    if !r.set_user_texts(coach, lang, &entries(after)).is_empty() {
        r.set_user_texts(coach, lang, &entries(&old));
        return Ok(false);
    }
    if after.is_empty() {
        texts.remove(lang);
    }
    let name = key(coach);
    let json = if texts.is_empty() {
        String::new()
    } else {
        serde_json::to_string(&texts).expect("strings")
    };
    let mut values = vec![(name.as_str(), json.as_str())];
    let choice_json;
    if let Some(choices) = choices {
        choice_json = serde_json::to_string(choices).expect("strings");
        values.extend([(DECISIONS, choice_json.as_str()), (DIRTY, "1")]);
    }
    if let Err(e) = store.save_coach_settings_atomically(&values, true) {
        r.set_user_texts(coach, lang, &entries(&old));
        return Err(e.to_string());
    }
    Ok(true)
}
#[derive(Clone, Copy)]
pub enum Action {
    Take,
    Leave,
    Undo,
}
pub fn decide(
    store: &LocalTelemetryStore,
    r: &ResponseManager,
    p: &NightProposal,
    action: Action,
) -> Result<String> {
    let mut choices = decisions(store)?;
    let previous = choices.get(&p.id).filter(|d| d.status == "taken").cloned();
    if let Some(d) = previous.as_ref() {
        if !matches!(action, Action::Undo) {
            return Ok(d.status.clone());
        }
    }
    let mut choice = Decision {
        when: DateTime::utc_now().to_o(),
        ..Default::default()
    };
    match action {
        Action::Leave => choice.status = "left".into(),
        Action::Take if !valid(r, &p.coach, &p.lang, &p.trigger) => {
            choice.status = "refused".into()
        }
        Action::Take | Action::Undo => {
            let texts: Texts = setting(store, &key(&p.coach))?;
            let own = texts.get(&p.lang).and_then(|v| v.get(&p.trigger)).cloned();
            let default = r.default_texts(&p.lang, &p.coach, &p.trigger);
            if matches!(action, Action::Undo) {
                let Some(d) = previous else {
                    return Ok("gone".into());
                };
                let expected = if d.applied_own_recorded {
                    d.applied_own
                } else {
                    d.previous_own
                        .clone()
                        .or(default)
                        .and_then(|b| NightProposalStore::apply(&b, &p.current, &p.proposed))
                };
                if expected.is_none() || expected != own {
                    return Ok("gone".into());
                }
                choices.remove(&p.id);
                return Ok(if change(
                    store,
                    r,
                    &p.coach,
                    &p.lang,
                    &p.trigger,
                    texts,
                    d.previous_own,
                    Some(&choices),
                )? {
                    "undone"
                } else {
                    "refused"
                }
                .into());
            }
            if let Some(after) = own
                .clone()
                .or(default)
                .and_then(|b| NightProposalStore::apply(&b, &p.current, &p.proposed))
            {
                choice.status = "taken".into();
                choice.previous_own = own;
                choice.applied_own = Some(after.clone());
                choice.applied_own_recorded = true;
                choices.insert(p.id.clone(), choice.clone());
                if change(
                    store,
                    r,
                    &p.coach,
                    &p.lang,
                    &p.trigger,
                    texts,
                    Some(after),
                    Some(&choices),
                )? {
                    return Ok("taken".into());
                }
                choice = Decision {
                    status: "refused".into(),
                    when: choice.when,
                    ..Default::default()
                };
            } else {
                choice.status = "gone".into()
            }
        }
    }
    let status = choice.status.clone();
    choices.insert(p.id.clone(), choice);
    let json = serde_json::to_string(&choices).expect("strings");
    store
        .save_coach_settings_atomically(&[(DECISIONS, &json), (DIRTY, "1")], true)
        .map_err(|e| e.to_string())?;
    Ok(status)
}
