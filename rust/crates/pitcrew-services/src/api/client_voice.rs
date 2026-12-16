//! Port of `PitCrewApiClient.cs`, the regions Voice Chat, Community & Messaging and User Relationships, and of
//! `PitCrewApiClient.SetupCapabilities.cs` (the one request the setup-capability cache makes).

use std::time::Duration;

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

use pitcrew_core::setup::{Axle, SetupCapabilityCar, SetupCapabilityState, SetupParam};

use super::client::{Body, PitCrewApiClient, Reply};
use super::dto::*;
use super::host::{self, is_cancelled, Cancel, Obj, Read, Thrown};
use super::wire::{self, escape_data_string as esc};

/// What the server said to a room password: in, wrong password, too many wrong ones, or another problem.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RoomAccess {
    Granted,
    WrongPassword,
    TooManyTries,
    Failed,
}

/// A room to switch to: its id and name, or why not.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct VoiceRoomResult {
    pub access: RoomAccess,
    pub channel_id: Option<i32>,
    pub name: Option<String>,
    pub kind: Option<String>,
}

impl VoiceRoomResult {
    fn refused(access: RoomAccess) -> Self {
        Self { access, channel_id: None, name: None, kind: None }
    }
}

/// What a player reports about one setting of a car's garage menu (`SetupCapabilityEdit`).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct SetupCapabilityEdit {
    pub parameter: SetupParam,
    pub axle: Axle,
    pub state: SetupCapabilityState,
}

/// The votes for one setting (`SetupCapabilityVote`).
#[derive(Debug, Clone, Default, PartialEq, Eq, Deserialize)]
pub struct SetupCapabilityVote {
    #[serde(default)]
    pub parameter: Option<String>,
    #[serde(default)]
    pub axle: Option<String>,
    #[serde(default)]
    pub adjustable: i32,
    #[serde(default)]
    pub fixed: i32,
    #[serde(default)]
    pub mine: Option<String>,
}

/// The server's answer about a car (`SetupCapabilityResponse`). An answer without "options" has none here (null in
/// the C#).
#[derive(Debug, Clone, Default, PartialEq, Eq, Deserialize)]
pub struct SetupCapabilityResponse {
    #[serde(default, deserialize_with = "null_as_default")]
    pub options: Vec<SetupCapabilityVote>,
    #[serde(default)]
    pub rejected: bool,
}

fn null_as_default<'de, D: serde::Deserializer<'de>, T: Default + Deserialize<'de>>(deserializer: D) -> Result<T, D::Error> {
    Ok(Option::<T>::deserialize(deserializer)?.unwrap_or_default())
}

/// `^(stun|stuns|turn|turns):[^\s,]+$`, without regard to case.
fn is_ice_url(url: &str) -> bool {
    let Some((scheme, rest)) = url.split_once(':') else { return false };
    ["stun", "stuns", "turn", "turns"].iter().any(|s| scheme.eq_ignore_ascii_case(s))
        && !rest.is_empty()
        && !rest.chars().any(|c| c.is_whitespace() || c == ',')
}

fn access_from(reply: &Reply) -> RoomAccess {
    match reply.status {
        403 => RoomAccess::WrongPassword,
        429 => RoomAccess::TooManyTries,
        _ => RoomAccess::Failed,
    }
}

impl PitCrewApiClient {
    fn at(&self, rest: &str) -> String {
        format!("{}{rest}", self.base_url())
    }

    // ── Voice chat ──

    /// Get the ICE server configuration for WebRTC.
    pub fn get_ice_config(&self) -> Option<Vec<IceServer>> {
        let read = || -> Read<Option<Vec<IceServer>>> {
            let reply = self.get(&self.at("/api/voice/ice-config")).map_err(|_| Thrown)?;
            if !reply.ok() {
                return Ok(None);
            }
            let json = reply.json()?;
            if !host::boolean(host::prop(&json, "success")?)? {
                return Ok(None);
            }
            Ok(Some(Self::parse_ice_servers(host::prop(&json, "ice_servers")?)))
        };
        read().unwrap_or_else(|Thrown| {
            self.debug("[API] GetIceConfig error");
            None
        })
    }

    /// The ICE servers as the server passes them on from Cloudflare. "urls" may be one URL or a list of them (WebRTC
    /// allows both, Cloudflare sends lists); reading it as a string threw on a list, the whole configuration was
    /// lost and the peers had no STUN or TURN at all. One server per URL, with the credentials of its entry.
    ///
    /// The C# also asks SIPSorcery's `STUNUri.TryParse` whether it reads the URL; that parser is not here, so the
    /// check of the scheme is the only one.
    pub fn parse_ice_servers(ice_servers: &Value) -> Vec<IceServer> {
        let mut servers = Vec::new();
        let Some(list) = ice_servers.as_array() else { return servers };
        for s in list {
            let Some(urls) = s.as_object().and_then(|o| o.get("urls")) else { continue };
            let list: Vec<&str> = match urls {
                Value::String(url) => vec![url.as_str()],
                Value::Array(urls) => urls.iter().filter_map(Value::as_str).collect(),
                _ => Vec::new(),
            };
            let username = host::str_member(s, "username");
            let credential = host::str_member(s, "credential");
            for url in list {
                // The scheme is checked first: a parser may also accept text that is no URL at all.
                let url = url.trim();
                if url.is_empty() || !is_ice_url(url) {
                    continue;
                }
                servers.push(IceServer { urls: url.to_string(), username: username.clone(), credential: credential.clone() });
            }
        }
        servers
    }

    /// The password of a team room, given once before joining it (over HTTPS, in the body: never in the URL and
    /// never over the voice socket).
    pub fn unlock_voice_channel(&self, channel_id: i32, password: &str) -> RoomAccess {
        let json = Obj::new().put("password", password).finish();
        match self.post_json(&self.at(&format!("/api/voice/channels/{channel_id}/unlock")), &json) {
            Ok(reply) if reply.ok() => RoomAccess::Granted,
            Ok(reply) => access_from(&reply),
            Err(_) => {
                self.debug("[API] UnlockVoiceChannel error");
                RoomAccess::Failed
            }
        }
    }

    /// The team room of this name: the open one when the password fits, else a new one with this password.
    pub fn join_team_room(&self, name: &str, password: &str) -> VoiceRoomResult {
        let json = Obj::new().put("name", name).put("password", password).finish();
        let read = || -> Read<VoiceRoomResult> {
            let reply = self.post_json(&self.at("/api/voice/team-room"), &json).map_err(|_| Thrown)?;
            if !reply.ok() {
                return Ok(VoiceRoomResult::refused(access_from(&reply)));
            }
            let body = reply.json()?;
            Ok(VoiceRoomResult {
                access: RoomAccess::Granted,
                channel_id: Some(host::int32(host::prop(&body, "channel_id")?)?),
                name: match host::try_prop(&body, "name")? {
                    Some(n) => host::string(n)?,
                    None => Some(name.to_string()),
                },
                kind: Some("team".to_string()),
            })
        };
        read().unwrap_or_else(|Thrown| {
            self.debug("[API] JoinTeamRoom error");
            VoiceRoomResult::refused(RoomAccess::Failed)
        })
    }

    /// The open room to switch back to: the race room of the online race this driver is in, else the PitCrew Lobby.
    /// Kind is "race" or "lobby".
    pub fn get_public_room(&self) -> VoiceRoomResult {
        let read = || -> Read<VoiceRoomResult> {
            let reply = self.get(&self.at("/api/voice/public-room")).map_err(|_| Thrown)?;
            if !reply.ok() {
                return Ok(VoiceRoomResult::refused(RoomAccess::Failed));
            }
            let body = reply.json()?;
            let text = |name: &str| -> Read<Option<String>> {
                match host::try_prop(&body, name)? {
                    Some(v) => host::string(v),
                    None => Ok(None),
                }
            };
            Ok(VoiceRoomResult {
                access: RoomAccess::Granted,
                channel_id: Some(host::int32(host::prop(&body, "channel_id")?)?),
                name: text("name")?,
                kind: text("kind")?,
            })
        };
        read().unwrap_or_else(|Thrown| {
            self.debug("[API] GetPublicRoom error");
            VoiceRoomResult::refused(RoomAccess::Failed)
        })
    }

    /// A new voice channel: its id, or `None` with the server's reason. It closes by itself once nobody is in it.
    /// With a password it is a team room (the server keeps only a hash).
    pub fn create_voice_channel(&self, name: &str, password: Option<&str>) -> (Option<i32>, Option<String>) {
        let json = Obj::new().put("name", name).put_some("password", &password.filter(|p| !p.is_empty())).finish();
        let reply = match self.post_json(&self.at("/api/voice/channels"), &json) {
            Ok(reply) => reply,
            Err(message) => {
                self.debug(&format!("[API] CreateVoiceChannel error: {message}"));
                return (None, Some(message));
            }
        };
        let read = || -> Read<(Option<i32>, Option<String>)> {
            let body = reply.json()?;
            if reply.ok() {
                if let Some(id) = host::try_prop(&body, "channel_id")? {
                    // TryGetInt32 throws on anything that is no number
                    if !id.is_number() {
                        return Err(Thrown);
                    }
                    if let Some(channel_id) = host::try_int32(id) {
                        return Ok((Some(channel_id), None));
                    }
                }
            }
            Ok((
                None,
                match host::try_prop(&body, "error")? {
                    Some(err) => host::string(err)?,
                    None => Some(format!("HTTP {}", reply.status)),
                },
            ))
        };
        read().unwrap_or_else(|Thrown| {
            self.debug("[API] CreateVoiceChannel error: no JSON of the expected shape");
            (None, Some(super::client::SHAPE_MESSAGE.to_string()))
        })
    }

    /// Get the voice channel list.
    pub fn get_voice_channels(&self) -> Option<Value> {
        self.get_json_or_none(&self.at("/api/voice/channels"))
    }

    /// Report race presence for detection.
    pub fn update_race_presence(
        &self, player_name: &str, track_name: &str, session_type: &str, participant_names: &[&str], lobby_id: Option<&str>,
    ) -> Option<RaceDetectionResult> {
        self.send_race_presence(None, player_name, track_name, session_type, participant_names, lobby_id)
    }

    /// Keep a telemetry job bound to the driver who enabled race matching.
    pub fn update_race_presence_for_profile(
        &self, auth: &super::SetupCapabilityAuth, player_name: &str, track_name: &str,
        session_type: &str, participant_names: &[&str], lobby_id: Option<&str>,
    ) -> Option<RaceDetectionResult> {
        self.send_race_presence(Some(auth), player_name, track_name, session_type, participant_names, lobby_id)
    }

    fn send_race_presence(
        &self, auth: Option<&super::SetupCapabilityAuth>, player_name: &str, track_name: &str,
        session_type: &str, participant_names: &[&str], lobby_id: Option<&str>,
    ) -> Option<RaceDetectionResult> {
        let json = Obj::new()
            .put("player_name", player_name)
            .put("track_name", track_name)
            .put("session_type", session_type)
            .put("participant_names", participant_names)
            // Assetto Corsa: the online server (hashed); servers before 8 October 2026 ignore it
            .put_some("lobby_id", &lobby_id)
            .finish();
        let read = || -> Read<Option<RaceDetectionResult>> {
            let path = "/api/voice/race-presence";
            let reply = match auth {
                Some(auth) => self.community_post(auth, path, &json).ok_or(Thrown)?,
                None => self.post_json(&self.at(path), &json).map_err(|_| Thrown)?,
            };
            if !reply.ok() {
                return Ok(None);
            }
            let json = reply.json()?;
            if !host::boolean(host::prop(&json, "success")?)? {
                return Ok(None);
            }
            let mut result = RaceDetectionResult::default();
            if let Some(channel) = host::try_prop(&json, "race_channel_id")?.filter(|c| c.is_number()) {
                result.race_channel_id = Some(host::int32(channel)?);
            }
            if let Some(users) = host::try_prop(&json, "pitcrew_users_in_race")? {
                for u in host::array(users)? {
                    result.pit_crew_users.push(RaceUser {
                        user_id: host::int32(host::prop(u, "user_id")?)?,
                        ams_name: host::string(host::prop(u, "ams2_player_name")?)?.unwrap_or_default(),
                        username: host::string(host::prop(u, "username")?)?.unwrap_or_default(),
                    });
                }
            }
            Ok(Some(result))
        };
        read().unwrap_or_else(|Thrown| {
            self.debug("[API] UpdateRacePresence error");
            None
        })
    }

    pub fn clear_race_presence_for_profile(&self, auth: &super::SetupCapabilityAuth) {
        if self.capability_auth().is_some_and(|active| std::ptr::eq(active.as_ref(), auth)) {
            let url = format!("{}/api/voice/race-presence", auth.base_url);
            if let Err(message) = self.send_as(Some(&auth.token), "DELETE", &url, &[], Body::None, None) {
                self.debug(&format!("[API] ClearRacePresence error: {message}"));
            }
        }
    }

    /// Clear race presence when leaving the race.
    pub fn clear_race_presence(&self) {
        if let Err(message) = self.send("DELETE", &self.at("/api/voice/race-presence"), Body::None) {
            self.debug(&format!("[API] ClearRacePresence error: {message}"));
        }
    }

    /// Get the saved audio settings.
    pub fn get_audio_settings(&self) -> Option<Value> {
        self.get_json_or_none(&self.at("/api/voice/audio-settings"))
    }

    /// Save the audio settings, written as they serialize (the C# writes the caller's object with snake_case names
    /// and its nulls left out; the caller's type does that here).
    pub fn save_audio_settings<T: Serialize + ?Sized>(&self, settings: &T) -> bool {
        let Ok(json) = wire::to_json(settings) else { return false };
        self.send("PUT", &self.at("/api/voice/audio-settings"), Body::Json(&json)).is_ok_and(|r| r.ok())
    }

    // ── Community & messaging ──
    // The C# hands these back as dictionaries of name and value; so does this.

    /// Get the list of online users.
    pub fn get_online_users(&self) -> Option<Vec<Map<String, Value>>> {
        let read = || -> Read<Option<Vec<Map<String, Value>>>> {
            let reply = self.get(&self.at("/api/users/online")).map_err(|_| Thrown)?;
            self.debug(&format!("[API] GetOnlineUsers status: {}", reply.status));
            if !reply.ok() {
                self.debug(&format!("[API] GetOnlineUsers FAILED: {}", reply.text()));
                return Ok(None);
            }
            let json = reply.json()?;
            let mut users = Vec::new();
            if let Some(arr) = host::try_prop(&json, "users")? {
                for u in host::array(arr)? {
                    let mut dict = Map::new();
                    if let Some(id) = host::try_prop(u, "user_id")? {
                        dict.insert("user_id".to_string(), host::int32(id)?.into());
                    }
                    if let Some(name) = host::try_prop(u, "username")? {
                        dict.insert("username".to_string(), host::string(name)?.unwrap_or_default().into());
                    }
                    if let Some(src) = host::try_prop(u, "last_active_source")? {
                        dict.insert("last_active_source".to_string(), host::string(src)?.unwrap_or_default().into());
                    }
                    users.push(dict);
                }
            }
            self.debug(&format!("[API] GetOnlineUsers OK: {} users", users.len()));
            Ok(Some(users))
        };
        read().unwrap_or_else(|Thrown| {
            self.debug("[API] GetOnlineUsers error");
            None
        })
    }

    /// Get the conversations list.
    pub fn get_conversations(&self) -> Option<Vec<Map<String, Value>>> {
        let read = || -> Read<Option<Vec<Map<String, Value>>>> {
            let reply = self.get(&self.at("/api/conversations")).map_err(|_| Thrown)?;
            self.debug(&format!("[API] GetConversations status: {}", reply.status));
            if !reply.ok() {
                self.debug(&format!("[API] GetConversations FAILED: {}", reply.text()));
                return Ok(None);
            }
            let json = reply.json()?;
            let mut conversations = Vec::new();
            if let Some(arr) = host::try_prop(&json, "conversations")? {
                for c in host::array(arr)? {
                    let mut dict = Map::new();
                    if let Some(id) = host::try_prop(c, "id")? {
                        dict.insert("id".to_string(), host::int32(id)?.into());
                    }
                    // For DMs, the partner name comes from other_user.username
                    let mut partner_name = String::new();
                    if let Some(other) = host::try_prop(c, "other_user")?.filter(|o| o.is_object()) {
                        if let Some(name) = host::try_prop(other, "username")? {
                            partner_name = host::string(name)?.unwrap_or_default();
                        }
                        if let Some(id) = host::try_prop(other, "id")?.filter(|i| i.is_number()) {
                            dict.insert("other_user_id".to_string(), host::int32(id)?.into());
                        }
                    } else if let Some(name) = host::try_prop(c, "name")? {
                        partner_name = host::string(name)?.unwrap_or_else(|| "Groep".to_string());
                    }
                    dict.insert("partner_name".to_string(), partner_name.into());
                    let last = host::try_prop(c, "last_message")?.and_then(Value::as_str).unwrap_or("");
                    dict.insert("last_message".to_string(), last.into());
                    let unread = match host::try_prop(c, "unread_count")? {
                        Some(unread) => host::int32(unread)?,
                        None => 0,
                    };
                    dict.insert("unread_count".to_string(), unread.into());
                    conversations.push(dict);
                }
            }
            self.debug(&format!("[API] GetConversations OK: {} conversations", conversations.len()));
            Ok(Some(conversations))
        };
        read().unwrap_or_else(|Thrown| {
            self.debug("[API] GetConversations error");
            None
        })
    }

    // A profile may change while a community request is waiting for its reply. Never pick up the
    // next driver's credentials between creating their predecessor's DM and sending its first text.
    fn community_post(&self, auth: &super::SetupCapabilityAuth, path: &str, body: &str) -> Option<Reply> {
        if !self.capability_auth().is_some_and(|active| std::ptr::eq(active.as_ref(), auth)) {
            return None;
        }
        let url = format!("{}{path}", auth.base_url);
        self.send_as(Some(&auth.token), "POST", &url, &[], Body::Json(body), None).ok().filter(Reply::ok)
    }

    /// Keep a newly assigned conversation id even when sending fails, so a retry targets that DM.
    pub fn send_chat_for_profile(
        &self, auth: &super::SetupCapabilityAuth, mut id: i32, peer: Option<i32>, text: &str,
    ) -> (i32, bool) {
        if text.trim().is_empty() || id < 0 {
            return (id, false);
        }
        if id == 0 {
            let Some(user) = peer.filter(|&user| user > 0 && user != auth.user) else { return (0, false) };
            let json = Obj::new().put("user_id", &user).finish();
            let created = self.community_post(auth, "/api/conversations", &json)
                .and_then(|r| r.json().ok())
                .and_then(|v| i32::try_from(v.get("conversation_id")?.as_i64()?).ok())
                .filter(|&value| value > 0);
            let Some(created) = created else { return (0, false) };
            id = created;
        }
        let json = Obj::new().put("body", text).finish();
        let sent = self.community_post(auth, &format!("/api/conversations/{id}/messages"), &json).is_some();
        (id, sent)
    }

    pub fn mark_read_for_profile(&self, auth: &super::SetupCapabilityAuth, id: i32) -> bool {
        id > 0 && self.community_post(auth, &format!("/api/conversations/{id}/read"), "{}").is_some()
    }

    /// Relationship menu in Community → Text. A friendship is requested through SocialClient.
    pub fn moderate_for_profile(&self, auth: &super::SetupCapabilityAuth, target: i32, relation: &str) -> bool {
        if target <= 0 || target == auth.user || !matches!(relation, "muted" | "blocked") {
            return false;
        }
        let json = Obj::new().put("target_user_id", &target).put("type", relation).finish();
        self.community_post(auth, "/api/users/relationships", &json).is_some()
    }

    /// Create or get the conversation with a user.
    pub fn create_conversation(&self, user_id: i32) -> Option<Map<String, Value>> {
        let json = Obj::new().put("user_id", &user_id).finish();
        let read = || -> Read<Option<Map<String, Value>>> {
            let reply = self.post_json(&self.at("/api/conversations"), &json).map_err(|_| Thrown)?;
            if !reply.ok() {
                return Ok(None);
            }
            let json = reply.json()?;
            let mut dict = Map::new();
            if let Some(id) = host::try_prop(&json, "conversation_id")? {
                dict.insert("conversation_id".to_string(), host::int32(id)?.into());
            }
            Ok(Some(dict))
        };
        read().unwrap_or_else(|Thrown| {
            self.debug("[API] CreateConversation error");
            None
        })
    }

    /// Get the messages of a conversation.
    pub fn get_messages(&self, conversation_id: i32) -> Option<Vec<Map<String, Value>>> {
        let read = || -> Read<Option<Vec<Map<String, Value>>>> {
            let reply = self.get(&self.at(&format!("/api/conversations/{conversation_id}/messages"))).map_err(|_| Thrown)?;
            if !reply.ok() {
                return Ok(None);
            }
            let json = reply.json()?;
            let user_id = self.user_id();
            let mut messages = Vec::new();
            if let Some(arr) = host::try_prop(&json, "messages")? {
                for m in host::array(arr)? {
                    let mut dict = Map::new();
                    for name in ["sender_name", "body", "created_at"] {
                        if let Some(v) = host::try_prop(m, name)? {
                            dict.insert(name.to_string(), host::string(v)?.unwrap_or_default().into());
                        }
                    }
                    // Determine is_mine by comparing sender_id with the current user
                    let mut is_mine = false;
                    if let (Some(sender), Some(user_id)) = (host::try_prop(m, "sender_id")?, user_id) {
                        is_mine = host::int32(sender)? == user_id;
                    }
                    dict.insert("is_mine".to_string(), is_mine.into());
                    messages.push(dict);
                }
            }
            Ok(Some(messages))
        };
        read().unwrap_or_else(|Thrown| {
            self.debug("[API] GetMessages error");
            None
        })
    }

    /// Send a message to a conversation.
    pub fn send_message(&self, conversation_id: i32, body: &str) -> bool {
        let json = Obj::new().put("body", body).finish();
        self.post_json(&self.at(&format!("/api/conversations/{conversation_id}/messages")), &json).is_ok_and(|r| r.ok())
    }

    /// Mark a conversation as read.
    pub fn mark_conversation_read(&self, conversation_id: i32) {
        if let Err(message) = self.post_json(&self.at(&format!("/api/conversations/{conversation_id}/read")), "{}") {
            self.debug(&format!("[API] MarkRead error: {message}"));
        }
    }

    // ── User relationships ──

    /// Get all relationships (friends, muted, blocked) of the current user. A number is a whole number; anything
    /// else is its text as the C#'s `JsonElement.ToString()` gives it ("True", "False", "" for null).
    pub fn get_relationships(&self) -> Option<Vec<Map<String, Value>>> {
        let read = || -> Read<Option<Vec<Map<String, Value>>>> {
            let reply = self.get(&self.at("/api/users/relationships")).map_err(|_| Thrown)?;
            if !reply.ok() {
                return Ok(None);
            }
            let json = reply.json()?;
            let mut list = Vec::new();
            if let Some(arr) = host::try_prop(&json, "relationships")? {
                for item in host::array(arr)? {
                    let mut dict = Map::new();
                    for (name, value) in item.as_object().ok_or(Thrown)? {
                        let value: Value = match value {
                            Value::Number(_) => host::int32(value)?.into(),
                            Value::String(text) => text.clone().into(),
                            Value::Bool(true) => "True".into(),
                            Value::Bool(false) => "False".into(),
                            Value::Null => "".into(),
                            other => other.to_string().into(),
                        };
                        dict.insert(name.clone(), value);
                    }
                    list.push(dict);
                }
            }
            Ok(Some(list))
        };
        read().unwrap_or_else(|Thrown| {
            self.debug("[API] GetRelationships error");
            None
        })
    }

    /// Add or update a relationship (friend/muted/blocked).
    pub fn add_relationship(&self, target_user_id: i32, relation: &str) -> bool {
        let json = Obj::new().put("target_user_id", &target_user_id).put("type", relation).finish();
        self.post_json(&self.at("/api/users/relationships"), &json).is_ok_and(|r| r.ok())
    }

    /// Remove a relationship with a user.
    pub fn remove_relationship(&self, target_user_id: i32) -> bool {
        self.send("DELETE", &self.at(&format!("/api/users/relationships/{target_user_id}")), Body::None).is_ok_and(|r| r.ok())
    }

    // ── Setup capabilities (PitCrewApiClient.SetupCapabilities.cs) ──

    /// What players reported about this car's garage menu (no `edit`), or this player's own report (`edit`), for
    /// the account the cache works for: its server and its token, not whoever is logged in by now. Eight seconds at
    /// most. `None`: no answer, to try again later; `rejected`: the server will never take this report.
    pub fn setup_capabilities(
        &self, base_url: &str, token: &str, car: &SetupCapabilityCar, edit: Option<&SetupCapabilityEdit>, cancel: Cancel,
    ) -> Option<SetupCapabilityResponse> {
        let mut url = format!("{base_url}/api/setup-capabilities");
        let body = match edit {
            None => {
                url.push_str(&format!("?game={}&car={}&car_class={}", esc(&car.game), esc(&car.car), esc(&car.car_class)));
                None
            }
            Some(edit) => Some(
                Obj::new()
                    .put("game", &car.game)
                    .put("car", &car.car)
                    .put("car_class", &car.car_class)
                    .put("parameter", edit.parameter.name())
                    .put("axle", edit.axle.name())
                    .put("state", &edit.state.name().to_lowercase())
                    .finish(),
            ),
        };
        if is_cancelled(cancel) {
            return None;
        }
        let timeout = Some(Duration::from_secs(8));
        let reply = match &body {
            None => self.send_as(Some(token), "GET", &url, &[], Body::None, timeout),
            Some(json) => self.send_as(Some(token), "PUT", &url, &[], Body::Json(json), timeout),
        }
        .ok()?;
        if is_cancelled(cancel) {
            return None;
        }
        if matches!(reply.status, 400 | 413 | 422) {
            return Some(SetupCapabilityResponse { options: Vec::new(), rejected: true });
        }
        if !reply.ok() {
            return None;
        }
        serde_json::from_slice::<Option<SetupCapabilityResponse>>(&reply.body).ok()?
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn ice_servers_one_per_url() {
        let servers = PitCrewApiClient::parse_ice_servers(&json!([
            { "urls": "stun:stun.example.org:3478" },
            { "urls": ["turn:turn.example.org:3478?transport=udp", " TURNS:turn.example.org:5349 ", 5, "http://x", "turn:a b", ""],
              "username": "u", "credential": "c" },
            { "urls": 7 },
            "text",
            { "username": "nobody" }
        ]));
        assert_eq!(
            servers,
            [
                IceServer { urls: "stun:stun.example.org:3478".into(), username: None, credential: None },
                IceServer { urls: "turn:turn.example.org:3478?transport=udp".into(), username: Some("u".into()), credential: Some("c".into()) },
                IceServer { urls: "TURNS:turn.example.org:5349".into(), username: Some("u".into()), credential: Some("c".into()) },
            ]
        );
        assert!(PitCrewApiClient::parse_ice_servers(&json!({ "urls": "stun:x" })).is_empty());
    }
}
