use pitcrew_services::{
    api::PitCrewApiClient,
    phrases::L,
    storage::dotnet::{new_guid_n, DateTime},
};
use serde_json::{json, Value};
use std::{
    collections::HashMap,
    fs::{File, OpenOptions},
    io::{Read, Seek, Write},
    path::Path,
};

pub(super) fn field(row: &Value, key: &str) -> String {
    match &row[key] {
        Value::String(s) => s.clone(),
        Value::Number(n) => n.to_string(),
        _ => String::new(),
    }
}
pub(super) fn int(row: &Value, key: &str) -> i32 {
    field(row, key).parse().unwrap_or_default()
}
pub(super) fn number(row: &Value, key: &str) -> f64 {
    field(row, key)
        .parse::<f64>()
        .ok()
        .filter(|v| v.is_finite())
        .unwrap_or_default()
}
pub(super) fn rows<'a>(root: &'a Value, key: &str) -> Option<&'a [Value]> {
    root.get(key)?.as_array().map(Vec::as_slice)
}
pub(super) fn stake(raw: &str) -> Option<String> {
    let s = raw.trim().replace(',', ".");
    let (whole, frac) = s.split_once('.').unwrap_or((&s, ""));
    let frac = frac.trim_end_matches('0');
    if whole.is_empty() && frac.is_empty()
        || frac.len() > 2
        || !whole
            .bytes()
            .chain(frac.bytes())
            .all(|b| b.is_ascii_digit())
    {
        return None;
    }
    let whole = if whole.is_empty() {
        0
    } else {
        whole.parse::<u32>().ok()?
    };
    let cents = whole
        .checked_mul(100)?
        .checked_add(format!("{frac:0<2}").parse::<u32>().ok()?)?;
    (1..=10_000_000)
        .contains(&cents)
        .then(|| format!("{}.{:02}", cents / 100, cents % 100))
}
pub(super) fn subjects(
    championships: &Value,
    races: &Value,
    now: DateTime,
) -> Option<(Vec<Value>, Vec<Value>)> {
    let valid = rows(championships, "championships")?
        .iter()
        .filter(|r| {
            let priced = r["priced_at"]
                .as_str()
                .or_else(|| r["opened_at"].as_str())
                .and_then(DateTime::try_parse_universal);
            int(r, "id") > 0
                && int(r, "entrants") > 0
                && int(r, "rounds_total") > 0
                && int(r, "rounds_done") < int(r, "rounds_total")
                && priced.is_some_and(|date| now.seconds_since(&date) < 14. * 86400.)
        })
        .cloned()
        .collect::<Vec<_>>();
    let mut next = HashMap::new();
    for row in &valid {
        next.entry(field(row, "external_ref"))
            .or_insert(int(row, "rounds_done").saturating_add(1));
    }
    let races = rows(races, "races")?
        .iter()
        .filter(|r| {
            int(r, "id") > 0
                && int(r, "entrants") > 0
                && r["external_ref"]
                    .as_str()
                    .and_then(|s| s.rsplit_once("-r"))
                    .filter(|(k, _)| !k.is_empty())
                    .and_then(|(k, _)| next.get(k))
                    == Some(&int(r, "round_number"))
        })
        .cloned()
        .collect();
    Some((valid, races))
}
#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) struct Book {
    pub id: i32,
    pub title: bool,
}
impl Book {
    pub fn path(self) -> String {
        format!(
            "/api/betting/{}/{}",
            if self.title { "championships" } else { "races" },
            self.id
        )
    }
}
#[derive(Clone)]
pub(super) struct Pick {
    pub book: Book,
    pub driver: String,
    pub name: String,
    pub market: &'static str,
    pub odds: f64,
    pub stake: String,
}
pub(super) fn market(title: bool, kind: &str) -> &'static str {
    match (title, kind) {
        (true, "win") => "ui.bet.market_title",
        (true, "podium") => "ui.bet.market_title_top3",
        (true, _) => "ui.bet.market_title_top10",
        (false, "win") => "ui.bet.market_win",
        (false, "podium") => "ui.bet.market_podium",
        _ => "ui.bet.market_points",
    }
}
pub(super) fn eligible(b: &Value) -> bool {
    b["eligible"] == true && int(b, "season_id") > 0 && int(b, "round_number") > 0
}
pub(super) fn get(api: &PitCrewApiClient, path: &str, msg: &str) -> Result<Value, String> {
    let (status, data) = api.get_json_with_status(path);
    data.filter(|data| (200..300).contains(&status) && data.is_object())
        .ok_or_else(|| L::get(msg))
}
// This profile-local token survives a crash or a lost response. Holding its file lock across the POST
// prevents a second app instance from acknowledging or sending the same unresolved click.
fn locked(path: &Path) -> Result<(File, String), String> {
    let mut file = OpenOptions::new()
        .create(true)
        .truncate(false)
        .read(true)
        .write(true)
        .open(path)
        .map_err(|e| e.to_string())?;
    file.try_lock()
        .map_err(|_| L::get("ui.bet.result_unknown"))?;
    let mut bytes = Vec::new();
    (&mut file)
        .take(65)
        .read_to_end(&mut bytes)
        .map_err(|e| e.to_string())?;
    Ok((file, String::from_utf8_lossy(&bytes).into_owned()))
}
fn write_token(f: &mut File, token: &str) -> Result<(), String> {
    f.rewind()
        .and_then(|_| f.set_len(0))
        .and_then(|_| f.write_all(token.as_bytes()))
        .and_then(|_| f.sync_all())
        .map_err(|e| e.to_string())
}
pub(super) fn token(path: &Path) -> Result<String, String> {
    locked(path).map(|(_, s)| s)
}
pub(super) fn acknowledge(path: &Path, reviewed: &str) -> Result<(), String> {
    let (mut f, pending) = locked(path)?;
    if reviewed.is_empty() || reviewed != pending {
        return Err(L::get("ui.bet.result_unknown"));
    }
    write_token(&mut f, "")
}
pub(super) fn place(
    api: &PitCrewApiClient,
    path: &Path,
    pick: &Pick,
    current: impl Fn() -> bool,
) -> Result<String, String> {
    if !current() {
        return Err(L::get("ui.bet.not_placed"));
    }
    let (mut f, old) = locked(path)?;
    if !old.is_empty() {
        return Err(L::get("ui.bet.result_unknown"));
    }
    let normalized = stake(&pick.stake).ok_or_else(|| L::get("ui.bet.invalid_stake"))?;
    if pick.book.id <= 0
        || pick.driver.is_empty()
        || !matches!(pick.market, "win" | "podium" | "points")
        || !(pick.odds > 0. && pick.odds.is_finite())
    {
        return Err(L::get("ui.bet.not_placed"));
    }
    write_token(&mut f, &new_guid_n())?;
    if !current() {
        write_token(&mut f, "")?;
        return Err(L::get("ui.bet.not_placed"));
    }
    let id = if pick.book.title {
        "championship_id"
    } else {
        "race_id"
    };
    let (code, body) = api.post_json_with_status(
        "/api/betting/bets",
        &json!({id:pick.book.id,"driver_ref":pick.driver,"market":pick.market,"stake":normalized}),
    );
    let Some(reply) = body.filter(|b| {
        current() && (200..300).contains(&code) && b["success"] == true && int(b, "bet_id") > 0
    }) else {
        return Err(L::get("ui.bet.result_unknown"));
    };
    write_token(&mut f, "")?;
    let payout = field(&reply, "potential_payout");
    Ok(if payout.is_empty() {
        "—".into()
    } else {
        payout
    })
}
pub(super) fn refund(api: &PitCrewApiClient, book: &Value, reason: &str) -> Result<String, String> {
    let reason = reason.trim();
    if !eligible(book) || reason.is_empty() || reason.chars().count() > 255 {
        return Err(L::get("ui.refund.refused"));
    }
    let (code, body) = api.post_json_with_status(
        &format!(
            "/api/championship/secure/seasons/{}/rounds/{}/void",
            int(book, "season_id"),
            int(book, "round_number")
        ),
        &json!({"confirm":true,"reason":reason}),
    );
    let body = body.unwrap_or(Value::Null);
    if code == 200 && body["success"] == true {
        return Ok(L::get(if body["replayed"] == true {
            "ui.refund.replayed"
        } else {
            "ui.refund.done"
        }));
    }
    Err(L::get(if code == 0 || code >= 500 {
        "ui.refund.unknown"
    } else {
        match body["code"].as_str() {
            Some("too_early") => "ui.refund.too_early",
            Some("result_exists") => "ui.refund.result_exists",
            _ => "ui.refund.refused",
        }
    }))
}
