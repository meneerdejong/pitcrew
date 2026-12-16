//! Port of `SocialClient.cs`: friends and teams (6 November 2026, server routes friend_routes and team_routes). A
//! failed call gives `None` or false: the screen says so, nothing here panics. The live nudges come over the
//! signalling connection.
//!
//! Its own connection, as in the C#: 20 seconds, the bearer token and nothing else (no `X-Client-Source`).
//!
//! Where the C# reads a member of an answer that is no JSON object it throws out of the call (only the request
//! itself is guarded there); here such an answer is "failed".

use std::collections::BTreeMap;
use std::time::Duration;

use serde_json::Value;

use super::client::{call, read_reply, Body};
use super::host::Obj;
use super::wire::{self, escape_data_string as esc};

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SocialPlayer {
    pub id: i32,
    pub name: String,
    pub online: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FriendRequest {
    pub id: i32,
    pub user_id: i32,
    pub name: String,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FriendRequests {
    pub incoming: Vec<FriendRequest>,
    pub outgoing: Vec<FriendRequest>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SocialTeam {
    pub id: i32,
    pub name: String,
    pub description: String,
    pub owner_id: i32,
    pub owner: String,
    pub members: i32,
    pub conversation_id: i32,
}

/// Kind "invite": the team asks this player. Kind "request": a player asks to join a team this player owns.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct TeamWaiting {
    pub id: i32,
    pub kind: String,
    pub team_id: i32,
    pub team_name: String,
    pub user_id: i32,
    pub name: String,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MyTeams {
    pub teams: Vec<SocialTeam>,
    pub waiting: Vec<TeamWaiting>,
}

/// A player's page. `None` parts are hidden by that player.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PlayerPage {
    pub id: i32,
    pub name: String,
    pub since: String,
    pub relation: String,
    pub request_id: i32,
    pub sessions_hidden: bool,
    /// (key, value) pairs.
    pub stats: Option<Vec<(String, String)>>,
    pub teams: Option<Vec<String>>,
    pub presets: Option<Vec<String>>,
}

pub struct SocialClient {
    agent: ureq::Agent,
    base_url: Box<dyn Fn() -> String + Send + Sync>,
    token: Box<dyn Fn() -> Option<String> + Send + Sync>,
}

fn s(e: &Value, name: &str) -> String {
    e.get(name).and_then(Value::as_str).unwrap_or("").to_string()
}

fn i(e: &Value, name: &str) -> i32 {
    e.get(name).and_then(Value::as_i64).and_then(|n| i32::try_from(n).ok()).unwrap_or(0)
}

fn b(e: &Value, name: &str) -> bool {
    match e.get(name) {
        Some(Value::Bool(true)) => true,
        Some(n @ Value::Number(_)) => n.as_i64().is_some_and(|n| n != 0),
        _ => false,
    }
}

fn rows<T>(body: &Value, name: &str, one: impl Fn(&Value) -> T) -> Vec<T> {
    body.get(name).and_then(Value::as_array).map(|rows| rows.iter().map(one).collect()).unwrap_or_default()
}

fn team(t: &Value) -> SocialTeam {
    SocialTeam {
        id: i(t, "id"),
        name: s(t, "name"),
        description: s(t, "description"),
        owner_id: i(t, "owner_id"),
        owner: s(t, "owner"),
        members: i(t, "members"),
        conversation_id: i(t, "conversation_id"),
    }
}

/// `Math.Round(value, digits)` (halves to the even side) as .NET writes a number.
fn rounded(value: f64, digits: i32) -> String {
    let power = 10f64.powi(digits);
    let value = if value.abs() < 1e16 { (value * power).round_ties_even() / power } else { value };
    wire::to_json(&value).unwrap_or_default()
}

impl SocialClient {
    pub fn new(
        base_url: impl Fn() -> String + Send + Sync + 'static, token: impl Fn() -> Option<String> + Send + Sync + 'static,
    ) -> Self {
        Self {
            agent: ureq::AgentBuilder::new()
                .user_agent(concat!("PitCrew-Rust/", env!("CARGO_PKG_VERSION")))
                .timeout(Duration::from_secs(20))
                .build(),
            base_url: Box::new(base_url),
            token: Box::new(token),
        }
    }

    /// Whether the server said yes, and its answer (an empty answer is `{}`); `None` when there was no answer or it
    /// was no JSON.
    fn send(&self, method: &str, path: &str, body: Option<&str>) -> Option<(bool, Value)> {
        let url = format!("{}{path}", (self.base_url)().trim_end_matches('/'));
        let bearer = (self.token)().filter(|t| !t.is_empty()).map(|t| format!("Bearer {t}"));
        let mut headers: Vec<(&str, &str)> = Vec::new();
        if let Some(bearer) = &bearer {
            headers.push(("Authorization", bearer));
        }
        let body = match body {
            Some(json) => Body::Json(json),
            // A POST of nothing still says how long its nothing is
            None if method == "POST" || method == "PUT" => Body::Empty,
            None => Body::None,
        };
        let reply = read_reply(call(&self.agent, method, &url, &headers, &body, None).ok()?).ok()?;
        let document = if reply.body.is_empty() { Value::Object(Default::default()) } else { reply.json().ok()? };
        Some((reply.ok(), document))
    }

    /// The answer of a call that went well.
    fn good(&self, method: &str, path: &str, body: Option<&str>) -> Option<Value> {
        self.send(method, path, body).filter(|(ok, _)| *ok).map(|(_, body)| body)
    }

    fn done(&self, method: &str, path: &str, body: Option<&str>) -> bool {
        self.send(method, path, body).is_some_and(|(ok, _)| ok)
    }

    pub fn find_players(&self, text: &str) -> Option<Vec<SocialPlayer>> {
        let body = self.good("GET", &format!("/api/users/search?q={}", esc(text)), None)?;
        Some(rows(&body, "users", |u| SocialPlayer { id: i(u, "id"), name: s(u, "username"), online: false }))
    }

    pub fn friends(&self) -> Option<Vec<SocialPlayer>> {
        let body = self.good("GET", "/api/users/friends", None)?;
        Some(rows(&body, "friends", |f| SocialPlayer { id: i(f, "user_id"), name: s(f, "username"), online: b(f, "is_online") }))
    }

    pub fn friend_requests(&self) -> Option<FriendRequests> {
        let body = self.good("GET", "/api/friends/requests", None)?;
        let one = |r: &Value| FriendRequest { id: i(r, "id"), user_id: i(r, "user_id"), name: s(r, "username") };
        Some(FriendRequests { incoming: rows(&body, "incoming", one), outgoing: rows(&body, "outgoing", one) })
    }

    /// "sent", "friends", or `None` when it failed.
    pub fn ask_friend(&self, user_id: i32) -> Option<String> {
        let json = Obj::new().put("target_user_id", &user_id).finish();
        self.good("POST", "/api/friends/requests", Some(&json)).map(|body| s(&body, "status"))
    }

    pub fn accept_friend(&self, request_id: i32) -> bool {
        self.done("POST", &format!("/api/friends/requests/{request_id}/accept"), None)
    }

    pub fn drop_friend_request(&self, request_id: i32) -> bool {
        self.done("DELETE", &format!("/api/friends/requests/{request_id}"), None)
    }

    pub fn remove_friend(&self, user_id: i32) -> bool {
        self.done("DELETE", &format!("/api/friends/{user_id}"), None)
    }

    pub fn my_teams(&self) -> Option<MyTeams> {
        let body = self.good("GET", "/api/teams/mine", None)?;
        Some(MyTeams {
            teams: rows(&body, "teams", team),
            waiting: rows(&body, "waiting", |w| TeamWaiting {
                id: i(w, "id"),
                kind: s(w, "kind"),
                team_id: i(w, "team_id"),
                team_name: s(w, "team_name"),
                user_id: i(w, "user_id"),
                name: s(w, "username"),
            }),
        })
    }

    pub fn find_teams(&self, text: &str) -> Option<Vec<SocialTeam>> {
        let body = self.good("GET", &format!("/api/teams?q={}", esc(text)), None)?;
        Some(rows(&body, "teams", team))
    }

    pub fn team_members(&self, team_id: i32) -> Option<Vec<SocialPlayer>> {
        let body = self.good("GET", &format!("/api/teams/{team_id}"), None)?;
        let team = body.get("team")?;
        Some(rows(team, "member_list", |m| SocialPlayer { id: i(m, "user_id"), name: s(m, "username"), online: false }))
    }

    /// "" when it worked, "name_taken", or another reason from the server.
    pub fn create_team(&self, name: &str, description: &str) -> String {
        let json = Obj::new().put("name", name).put("description", description).finish();
        match self.send("POST", "/api/teams", Some(&json)) {
            Some((true, _)) => String::new(),
            Some((false, body)) => Some(s(&body, "error")).filter(|e| !e.trim().is_empty()).unwrap_or_else(|| "failed".to_string()),
            None => "failed".to_string(),
        }
    }

    pub fn invite(&self, team_id: i32, user_id: i32) -> bool {
        let json = Obj::new().put("user_id", &user_id).finish();
        self.done("POST", &format!("/api/teams/{team_id}/invite"), Some(&json))
    }

    pub fn ask_to_join(&self, team_id: i32) -> bool {
        self.done("POST", &format!("/api/teams/{team_id}/join"), None)
    }

    /// "member" (an invitation was waiting), "requested", or `None` when it failed.
    pub fn join_team(&self, team_id: i32) -> Option<String> {
        self.good("POST", &format!("/api/teams/{team_id}/join"), None).map(|body| s(&body, "status"))
    }

    pub fn accept_team(&self, invite_id: i32) -> bool {
        self.done("POST", &format!("/api/teams/invites/{invite_id}/accept"), None)
    }

    pub fn drop_team_invite(&self, invite_id: i32) -> bool {
        self.done("DELETE", &format!("/api/teams/invites/{invite_id}"), None)
    }

    pub fn leave(&self, team_id: i32) -> bool {
        self.done("POST", &format!("/api/teams/{team_id}/leave"), None)
    }

    pub fn remove_member(&self, team_id: i32, user_id: i32) -> bool {
        self.done("DELETE", &format!("/api/teams/{team_id}/members/{user_id}"), None)
    }

    pub fn delete_team(&self, team_id: i32) -> bool {
        self.done("DELETE", &format!("/api/teams/{team_id}"), None)
    }

    /// A player's page. The figures are written with a point (the C# writes them in the language of Windows).
    pub fn player(&self, user_id: i32) -> Option<PlayerPage> {
        let body = self.good("GET", &format!("/api/players/{user_id}"), None)?;
        let p = body.get("player")?;
        let stats = p.get("stats").filter(|stats| stats.is_object()).map(|stats| {
            [
                ("rating", "safety_rating"),
                ("level", "xp_level"),
                ("sessions", "sessions_completed"),
                ("laps", "total_laps"),
                ("tracks", "tracks_driven"),
                ("cars", "cars_driven"),
                ("distance", "total_distance_km"),
                ("hours", "total_drive_time_hours"),
            ]
            .iter()
            .filter_map(|(key, column)| {
                let v = stats.get(*column)?.as_f64()?;
                Some((key.to_string(), rounded(v, if *key == "rating" { 2 } else { 0 })))
            })
            .collect()
        });
        let names = |part: &str| p.get(part).and_then(Value::as_array).map(|list| list.iter().map(|x| s(x, "name")).collect());
        Some(PlayerPage {
            id: i(p, "id"),
            name: s(p, "username"),
            since: s(p, "created_at"),
            relation: s(p, "relation"),
            request_id: i(p, "request_id"),
            // The player endpoint explicitly grants access with false (or its numeric equivalent).
            sessions_hidden: !matches!(p.get("sessions_hidden"), Some(Value::Bool(false)))
                && !p.get("sessions_hidden").is_some_and(|v| v.as_i64() == Some(0)),
            stats,
            teams: names("teams"),
            presets: names("presets"),
        })
    }

    pub fn my_privacy(&self) -> Option<BTreeMap<String, bool>> {
        let body = self.good("GET", "/api/players/me/privacy", None)?;
        let show = body.get("show")?.as_object()?;
        Some(show.iter().map(|(name, value)| (name.clone(), *value == Value::Bool(true))).collect())
    }

    /// What others may see, in the order given.
    pub fn set_my_privacy(&self, show: &[(&str, bool)]) -> bool {
        let mut inner = Obj::new();
        for (name, value) in show {
            inner = inner.put(name, value);
        }
        let json = Obj::new().put_raw("show", &inner.finish()).finish();
        self.done("PUT", "/api/players/me/privacy", Some(&json))
    }

    /// The team's voice room (id and name), opened if it was closed.
    pub fn team_voice(&self, team_id: i32) -> Option<(i32, String)> {
        self.good("POST", &format!("/api/teams/{team_id}/voice"), None).map(|body| (i(&body, "channel_id"), s(&body, "name")))
    }
}

#[cfg(test)]
mod tests {
    use super::rounded;

    #[test]
    fn figures_round_to_even() {
        assert_eq!(rounded(3.456, 2), "3.46");
        assert_eq!(rounded(2.5, 0), "2");
        assert_eq!(rounded(3.5, 0), "4");
        assert_eq!(rounded(1234.4, 0), "1234");
        assert_eq!(rounded(3.0, 2), "3");
    }
}
