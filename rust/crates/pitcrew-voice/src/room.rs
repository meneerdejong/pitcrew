use crate::{
    audio::{self, Frame},
    id,
    media::Media,
    socket::Socket,
    Change, Channel, Participant, Shared,
};
use pitcrew_services::api::{IceServer, SetupCapabilityAuth};
use serde_json::{json, Value};
use std::{collections::BTreeMap, time::Duration};
use tokio::{
    sync::{mpsc, watch},
    time::{sleep_until, Instant},
};
use url::Url;
use webrtc::api::setting_engine::SettingEngine;

#[derive(Debug, PartialEq)]
pub(crate) enum End {
    Stop,
    Lost,
    Revoked,
    Refused(&'static str),
}

pub(crate) async fn run(
    url: &Url,
    api: &pitcrew_services::api::PitCrewApiClient,
    auth: &std::sync::Arc<SetupCapabilityAuth>,
    desired: &mut BTreeMap<i32, Channel>,
    commands: &mut mpsc::Receiver<Change>,
    ice: &[IceServer],
    state: &Shared,
    pcm: &mut mpsc::Receiver<(u64, Frame)>,
    switches: &mut watch::Receiver<u64>,
    stop: &mut watch::Receiver<bool>,
) -> End {
    let mut socket = tokio::select! {
        biased;
        _ = stop.changed() => return End::Stop,
        connection = Socket::connect(url, &auth.token) => match connection { Ok(socket) => socket, Err(_) => return End::Lost },
    };
    if socket.send("40".into()).await.is_err() {
        return End::Lost;
    }
    let (outgoing, mut signals) = mpsc::channel(256);
    let Ok(mut media) = Media::new(ice.to_vec(), outgoing, SettingEngine::default()) else {
        return End::Lost;
    };
    media.mixer = state.mixer.clone();
    let mut output: Option<pitcrew_services::audio::device::Device> = None;
    let mut encoder = None;
    let mut encoder_generation = None;
    let mut encoded = [0; 1500];
    let mut joined = false;
    let mut connected = false;
    let mut pending = BTreeMap::<i32, Instant>::new();
    let mut deadline = Instant::now() + Duration::from_secs(12);
    let mut timer = tokio::time::interval(Duration::from_millis(100));
    let end = loop {
        tokio::select! {
            biased;
            _ = stop.changed() => break End::Stop,
            _ = sleep_until(deadline) => break End::Lost,
            _ = timer.tick() => {
                if !api.capability_auth().is_some_and(|current| std::sync::Arc::ptr_eq(&current, auth)) { break End::Stop }
                // Pings from the first room cannot confirm or keep a second
                // invitation pending forever (for instance a deleted channel).
                if let Some((&room,_)) = pending.iter().find(|(_,until)| **until<=Instant::now()) {
                    pending.remove(&room);
                    desired.remove(&room);
                    let _ = socket.emit("leave_voice_channel", json!({"channel_id":room})).await;
                    if desired.is_empty() { break End::Refused("ui.voice.room_failed"); }
                    state.status.lock().unwrap().message = "ui.voice.room_failed";
                }
                let expired = {
                    let mut mic = state.mic.lock().unwrap();
                    let expired = mic.device.is_some() && mic.ptt && mic.held_at.is_some_and(|t| t.elapsed() > Duration::from_millis(400));
                    if expired { mic.device = None; mic.generation = mic.generation.wrapping_add(1); }
                    expired
                };
                if expired && announce(state, &mut socket).await.is_err() { break End::Lost }
            }
            Some(change) = commands.recv(), if connected => {
                match change {
                    Change::Join(next) => {
                        if desired.get(&next.id).is_some_and(|room| room.team == next.team) { continue; }
                        let previous: Vec<_> = desired.values()
                            .filter(|room| room.team == next.team || room.id == next.id)
                            .map(|r| r.id).collect();
                        for room in previous {
                            pending.remove(&room);
                            desired.remove(&room);
                            detach(state, &mut media, room).await;
                            let _ = socket.emit("leave_voice_channel", json!({"channel_id": room})).await;
                        }
                        let id = next.id;
                        desired.insert(id, next);
                        pending.insert(id,Instant::now()+Duration::from_secs(12));
                        state.status.lock().unwrap().message = "ui.voice.joining_channel";
                        if socket.emit("join_voice_channel", json!({"channel_id": id})).await.is_err() { break End::Lost }
                    }
                    Change::Leave(room) => {
                        pending.remove(&room);
                        if desired.remove(&room).is_none() { continue; }
                        detach(state, &mut media, room).await;
                        if socket.emit("leave_voice_channel", json!({"channel_id":room})).await.is_err() { break End::Lost }
                        if desired.is_empty() { break End::Stop }
                    }
                }
                joined = state.status.lock().unwrap().joined;
                if !joined { deadline = Instant::now() + Duration::from_secs(12); }
            }
            packet = socket.incoming.recv() => {
                let Some(packet) = packet else { break End::Lost };
                if joined { deadline = Instant::now() + Duration::from_secs(60); }
                if let Some(ping) = packet.strip_prefix('2') {
                    if socket.send(format!("3{ping}")).await.is_err() { break End::Lost }
                    continue
                }
                if packet == "1" || packet == "41" { break End::Lost }
                if packet.starts_with("44") { break End::Refused("ui.voice.rejected") }
                if packet.starts_with("40") {
                    if let Some(bus)=&state.notices { if bus.join(&mut socket).await.is_err(){break End::Lost} }
                    state.status.lock().unwrap().message = "ui.voice.joining_channel";
                    connected = true;
                    for room in desired.keys() {
                        pending.insert(*room,Instant::now()+Duration::from_secs(12));
                        if socket.emit("join_voice_channel", json!({"channel_id":room})).await.is_err() {return End::Lost}
                    }
                    continue
                }
                let Some(payload) = packet.strip_prefix("42") else { continue };
                let Ok((name, data)) = serde_json::from_str::<(String, Value)>(payload) else { continue };
                if let Some(bus)=&state.notices {bus.receive(&name,&data);}
                let channel = id(&data,"channel_id");
                match name.as_str() {
                    "session_revoked" => break End::Revoked,
                    "voice_channel_locked" | "voice_channel_full" => {
                        let Some(room) = channel.filter(|key| desired.contains_key(key)) else {continue};
                        pending.remove(&room);
                        let reason = if name == "voice_channel_locked" { "ui.voice.room_locked" } else { "ui.voice.room_full" };
                        desired.remove(&room);
                        detach(state, &mut media, room).await;
                        if desired.is_empty() { break End::Refused(reason); }
                        state.status.lock().unwrap().message = reason;
                    }
                    "user_joined" => {
                        let Some(room) = channel.filter(|key| desired.contains_key(key)) else {continue};
                        let Some(user) = id(&data,"user_id") else { continue };
                        if user == auth.user {
                            pending.remove(&room);
                            if !joined && url.scheme() == "https" && output.is_none() { output = media.mixer.open().ok(); }
                            joined = true;
                            state.mic.lock().unwrap().permitted = true;
                            {
                                let mut status = state.status.lock().unwrap();
                                status.message = "ui.voice.connected";
                                status.joined = true;
                                status.output_failed = output.is_none() && url.scheme()=="https";
                                status.rooms.insert(room, desired[&room].clone());
                            }
                            deadline = Instant::now() + Duration::from_secs(60);
                            for member in data["participants"].as_array().into_iter().flatten() {
                                add(state,&mut media,auth.user,room,member).await;
                            }
                            if announce(state, &mut socket).await.is_err() { break End::Lost }
                        } else if state.status.lock().unwrap().rooms.contains_key(&room) {
                            add(state,&mut media,auth.user,room,&data).await;
                        }
                    }
                    "user_left" if joined => {
                        let Some(room) = channel.filter(|key| desired.contains_key(key)) else {continue};
                        if let Some(user) = id(&data,"user_id") {
                            if user == auth.user {
                                desired.remove(&room);
                                detach(state, &mut media, room).await;
                                if desired.is_empty(){break End::Stop;}
                            } else if state.status.lock().unwrap().remove_peer(user,room) {
                                media.remove(user).await;
                            }
                        }
                    }
                    "audio_state_changed" if joined => {
                        if let Some(user) = id(&data,"user_id") {
                            if let Some(p) = state.status.lock().unwrap().users.get_mut(&user) {
                                audio_state(p,channel,&data);
                            }
                        }
                    }
                    "webrtc_offer" | "webrtc_answer" | "webrtc_ice_candidate" if joined => {
                        let _ = media.receive(&name,&data).await;
                    }
                    _ => {}
                }
            }
            Some((name, data)) = signals.recv(), if joined => {
                if socket.emit(name,data).await.is_err() { break End::Lost }
            }
            Ok(()) = switches.changed(), if joined => {
                if announce(state, &mut socket).await.is_err() { break End::Lost }
            }
            Some((generation, audio)) = pcm.recv(), if joined => {
                let target = {
                    let mic = state.mic.lock().unwrap();
                    mic.target.filter(|_| mic.device.is_some() && mic.generation == generation)
                };
                if let Some(target) = target {
                    if !api.capability_auth().is_some_and(|current| std::sync::Arc::ptr_eq(&current, auth)) { break End::Stop }
                    let recipients = state.status.lock().unwrap().recipients(target);
                    if recipients.is_empty() { continue; }
                    if encoder_generation != Some(generation) {
                        encoder = audio::encode_voice().ok();
                        encoder_generation = Some(generation);
                    }
                    if let Some(Ok(size)) = encoder.as_mut().map(|enc| enc.encode_i16(&audio,audio::FRAME,&mut encoded)) {
                        media.send_to(&encoded[..size],&recipients).await;
                    }
                }
            }
        }
    };
    state.mic.lock().unwrap().stop();
    drop(output);
    media.close().await;
    if end == End::Stop && connected {
        for room in desired.keys() {
            let _ = socket
                .emit("leave_voice_channel", json!({"channel_id":room}))
                .await;
        }
    }
    let _ = socket.send("41".into()).await;
    end
}

async fn detach(state: &Shared, media: &mut Media, room: i32) {
    let removed = {
        let mut mic = state.mic.lock().unwrap();
        let mut status = state.status.lock().unwrap();
        let users = status.recipients(room);
        status.rooms.remove(&room);
        status.joined = !status.rooms.is_empty();
        if mic.target == Some(room) {
            mic.stop();
        }
        mic.permitted = status.joined;
        users
            .into_iter()
            .filter(|&user| status.remove_peer(user, room))
            .collect::<Vec<_>>()
    };
    for user in removed {
        media.remove(user).await;
    }
}

async fn announce(state: &Shared, socket: &mut Socket) -> Result<(), ()> {
    let (active, ptt, mut rooms) = {
        let gate = state.mic.lock().unwrap();
        let rooms = state
            .status
            .lock()
            .unwrap()
            .rooms
            .keys()
            .copied()
            .collect::<Vec<_>>();
        (
            gate.target.filter(|_| gate.device.is_some()),
            gate.ptt,
            rooms,
        )
    };
    // Current Flask relays omit channel_id. Send the talking room last so a
    // participant sharing both rooms sees one consistent indicator.
    rooms.sort_by_key(|&id| active == Some(id));
    for room in rooms {
        let talking = active == Some(room);
        socket.emit("audio_state_changed", json!({"channel_id":room,"is_muted":!talking,"is_talking":talking,"audio_mode":if ptt || !talking {"ptt"} else {"openmic"}})).await.map_err(|_|())?;
    }
    Ok(())
}

fn audio_state(peer: &mut Participant, channel: Option<i32>, data: &Value) {
    let muted = flag(&data["is_muted"]);
    let talking = flag(&data["is_talking"]);
    if let Some(room) = channel {
        if peer.in_room(room) {
            peer.update(room, muted, talking);
        }
    } else {
        peer.muted = muted;
        peer.talking = talking && !muted;
    }
}

fn flag(value: &Value) -> bool {
    value.as_bool() == Some(true) || value.as_i64() == Some(1)
}

async fn add(state: &Shared, media: &mut Media, own: i32, room: i32, member: &Value) {
    let Some(user) = id(member, "user_id") else {
        return;
    };
    if user == own {
        return;
    }
    {
        let mut status = state.status.lock().unwrap();
        if !status.rooms.contains_key(&room) {
            return;
        }
        let person = status
            .users
            .entry(user)
            .or_insert_with(Participant::default);
        if let Some(name) = member["username"].as_str() {
            person.name = name.to_string();
        }
        person.update(room, flag(&member["is_muted"]), flag(&member["is_talking"]));
    }
    let _ = media.add(user, own > user).await;
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn current_server_without_channel_id_updates_the_indicator_but_never_grants_membership() {
        let mut p = Participant::default();
        p.update(4, true, false);
        audio_state(&mut p, None, &json!({"is_muted":false,"is_talking":true}));
        assert!(p.talking && !p.muted);
        audio_state(&mut p, Some(8), &json!({"is_muted":true}));
        assert!(p.talking && !p.in_room(8));
        audio_state(&mut p, Some(4), &json!({"is_muted":1}));
        assert!(p.muted && !p.talking);
    }
}
