use crate::audio::{decode_voice, Mixer};
use pitcrew_services::api::IceServer;
use serde_json::{json, Value};
use std::collections::BTreeMap;
use std::sync::Arc;
use std::time::Duration;
use tokio::sync::mpsc;
use webrtc::api::media_engine::{MediaEngine, MIME_TYPE_OPUS};
use webrtc::api::setting_engine::SettingEngine;
use webrtc::api::{APIBuilder, API};
use webrtc::ice_transport::ice_candidate::RTCIceCandidateInit;
use webrtc::ice_transport::ice_server::RTCIceServer;
use webrtc::media::Sample;
use webrtc::peer_connection::configuration::RTCConfiguration;
use webrtc::peer_connection::sdp::session_description::RTCSessionDescription;
use webrtc::peer_connection::RTCPeerConnection;
use webrtc::rtp_transceiver::rtp_codec::{
    RTCRtpCodecCapability, RTCRtpCodecParameters, RTPCodecType,
};
use webrtc::track::track_local::track_local_static_sample::TrackLocalStaticSample;

pub(crate) type Signal = (&'static str, Value);

struct Peer {
    local: Arc<TrackLocalStaticSample>,
    pc: Arc<RTCPeerConnection>,
    waiting: Vec<RTCIceCandidateInit>,
}

pub(crate) struct Media {
    api: API,
    config: RTCConfiguration,
    capability: RTCRtpCodecCapability,
    peers: BTreeMap<i32, Peer>,
    signals: mpsc::Sender<Signal>,
    pub mixer: Mixer,
}

impl Media {
    pub fn new(
        servers: Vec<IceServer>,
        signals: mpsc::Sender<Signal>,
        settings: SettingEngine,
    ) -> Result<Self, ()> {
        let capability = RTCRtpCodecCapability {
            mime_type: MIME_TYPE_OPUS.into(),
            clock_rate: 48_000,
            channels: 2,
            sdp_fmtp_line: "minptime=10;useinbandfec=1".into(),
            ..Default::default()
        };
        let mut engine = MediaEngine::default();
        engine
            .register_codec(
                RTCRtpCodecParameters {
                    capability: capability.clone(),
                    payload_type: 111,
                    ..Default::default()
                },
                RTPCodecType::Audio,
            )
            .map_err(|_| ())?;
        let api = APIBuilder::new()
            .with_setting_engine(settings)
            .with_media_engine(engine)
            .build();
        let config = RTCConfiguration {
            ice_servers: servers
                .into_iter()
                .map(|s| RTCIceServer {
                    urls: vec![s.urls],
                    username: s.username.unwrap_or_default(),
                    credential: s.credential.unwrap_or_default(),
                })
                .collect(),
            ..Default::default()
        };
        Ok(Self {
            api,
            config,
            capability,
            peers: BTreeMap::new(),
            signals,
            mixer: Mixer::default(),
        })
    }

    pub async fn add(&mut self, user: i32, offer: bool) -> Result<(), ()> {
        if self.peers.contains_key(&user) {
            return Ok(());
        }
        let pc = Arc::new(
            self.api
                .new_peer_connection(self.config.clone())
                .await
                .map_err(|_| ())?,
        );
        // Each peer needs a separate sender. A shared track would broadcast private team
        // samples to everyone listening to the race channel as well.
        let local = Arc::new(TrackLocalStaticSample::new(
            self.capability.clone(),
            "audio".into(),
            "pitcrew".into(),
        ));
        self.peers.insert(
            user,
            Peer {
                local: local.clone(),
                pc: pc.clone(),
                waiting: Vec::new(),
            },
        );
        self.mixer.add(user);
        let outgoing = self.signals.clone();
        pc.on_ice_candidate(Box::new(move |candidate| {
            let tx = outgoing.clone();
            Box::pin(async move {
                if let Some(ice) = candidate.and_then(|c| c.to_json().ok()) {
                    let _ = tx
                        .send((
                            "webrtc_ice_candidate",
                            json!({"target_user_id":user, "candidate":ice}),
                        ))
                        .await;
                }
            })
        }));
        let mixer = self.mixer.clone();
        pc.on_track(Box::new(move |track, _, _| {
            let mixer = mixer.clone();
            Box::pin(async move {
                tokio::spawn(async move {
                    let Ok(mut decoder) = decode_voice() else {
                        return;
                    };
                    let mut pcm = vec![0i16; 5760]; // 120 ms, the longest Opus packet
                    let mut previous: Option<u16> = None;
                    while let Ok((packet, _)) = track.read_rtp().await {
                        let sequence = packet.header.sequence_number;
                        if let Some(last) = previous {
                            let step = sequence.wrapping_sub(last);
                            if step == 0 || step > i16::MAX as u16 {
                                continue;
                            }
                        }
                        previous = Some(sequence);
                        if let Ok(n) = decoder.decode_i16(&packet.payload, 5760, &mut pcm) {
                            mixer.push(user, &pcm[..n]);
                        }
                    }
                });
            })
        }));
        let sender = pc.add_track(local).await.map_err(|_| ())?;
        tokio::spawn(async move { while sender.read_rtcp().await.is_ok() {} });
        if offer {
            let sdp = pc.create_offer(None).await.map_err(|_| ())?;
            self.describe(&pc, user, "webrtc_offer", sdp).await?;
        }
        Ok(())
    }

    async fn describe(
        &self,
        pc: &RTCPeerConnection,
        user: i32,
        kind: &'static str,
        sdp: RTCSessionDescription,
    ) -> Result<(), ()> {
        pc.set_local_description(sdp.clone())
            .await
            .map_err(|_| ())?;
        self.signals
            .send((kind, json!({"target_user_id":user, "sdp":sdp})))
            .await
            .map_err(|_| ())
    }

    pub async fn receive(&mut self, name: &str, data: &Value) -> Result<(), ()> {
        let user = super::id(data, "from_user_id").ok_or(())?;
        let Some(peer) = self.peers.get_mut(&user) else {
            return Ok(());
        };
        if name == "webrtc_ice_candidate" {
            let ice: RTCIceCandidateInit =
                serde_json::from_value(data["candidate"].clone()).map_err(|_| ())?;
            if peer.pc.remote_description().await.is_some() {
                peer.pc.add_ice_candidate(ice).await.map_err(|_| ())?;
            } else if peer.waiting.len() < 128 {
                peer.waiting.push(ice);
            }
            return Ok(());
        }
        let sdp: RTCSessionDescription =
            serde_json::from_value(data["sdp"].clone()).map_err(|_| ())?;
        if !matches!(
            (name, sdp.sdp_type.to_string().as_str()),
            ("webrtc_offer", "offer") | ("webrtc_answer", "answer")
        ) {
            return Err(());
        }
        let pc = peer.pc.clone();
        pc.set_remote_description(sdp).await.map_err(|_| ())?;
        for ice in peer.waiting.drain(..) {
            let _ = pc.add_ice_candidate(ice).await;
        }
        if name == "webrtc_offer" {
            let answer = pc.create_answer(None).await.map_err(|_| ())?;
            self.describe(&pc, user, "webrtc_answer", answer).await?;
        }
        Ok(())
    }

    pub async fn send_to(&self, packet: &[u8], recipients: &[i32]) {
        let sample = Sample {
            data: packet.to_vec().into(),
            duration: Duration::from_millis(20),
            ..Default::default()
        };
        for user in recipients {
            if let Some(peer) = self.peers.get(user) {
                let _ = peer.local.write_sample(&sample).await;
            }
        }
    }

    pub async fn remove(&mut self, user: i32) {
        self.mixer.remove(user);
        if let Some(peer) = self.peers.remove(&user) {
            let _ = peer.pc.close().await;
        }
    }

    pub async fn close(&mut self) {
        for user in self.peers.keys().copied().collect::<Vec<_>>() {
            self.remove(user).await;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::audio::{encode_voice, FRAME};

    fn localhost() -> SettingEngine {
        let mut settings = SettingEngine::default();
        settings.set_include_loopback_candidate(true);
        settings.set_ip_filter(Box::new(|ip| ip.is_loopback()));
        settings.set_ice_multicast_dns_mode(webrtc::ice::mdns::MulticastDnsMode::Disabled);
        settings
    }

    async fn relay((event, mut payload): Signal, from: i32, to: &mut Media) {
        payload.as_object_mut().unwrap().remove("target_user_id");
        payload["from_user_id"] = from.into();
        if event == "webrtc_ice_candidate" {
            let candidate = payload["candidate"]["candidate"].as_str().unwrap();
            assert!(candidate.contains("127.0.0.1") || candidate.contains("::1"));
        }
        to.receive(event, &payload).await.unwrap();
    }

    #[tokio::test]
    async fn two_drivers_negotiate_and_receive_encrypted_opus_over_loopback() {
        let (tx1, mut tx1_events) = mpsc::channel(128);
        let (tx2, mut tx2_events) = mpsc::channel(128);
        let mut low = Media::new(vec![], tx1, localhost()).unwrap();
        let mut high = Media::new(vec![], tx2, localhost()).unwrap();
        low.add(8, false).await.unwrap();
        high.add(2, true).await.unwrap();
        let mut encoder = encode_voice().unwrap();
        let mut tone = [0; FRAME];
        for (i, s) in tone.iter_mut().enumerate() {
            *s = ((i as f32 * std::f32::consts::TAU * 300. / 48_000.).sin() * 8192.) as i16;
        }
        let mut buffer = [0u8; 1500];
        let mut pcm = [0; FRAME];
        let mut tick = tokio::time::interval(Duration::from_millis(20));
        tokio::time::timeout(Duration::from_secs(8), async {
            loop {
                tokio::select! {
                    Some(signal) = tx1_events.recv() => relay(signal,2,&mut high).await,
                    Some(signal) = tx2_events.recv() => relay(signal,8,&mut low).await,
                    _ = tick.tick() => {
                        let bytes = encoder.encode_i16(&tone,FRAME,&mut buffer).unwrap();
                        high.send_to(&buffer[..bytes], &[2]).await;
                        low.mixer.render(&mut pcm);
                        if pcm.iter().filter(|n| n.unsigned_abs()>1000).count()>100 {break}
                    }
                }
            }
        })
        .await
        .expect("no decoded RTP audio on loopback");
        low.close().await;
        high.close().await;
    }

    #[tokio::test]
    async fn private_audio_reaches_only_the_team_peer_with_both_connections_live() {
        use webrtc::peer_connection::peer_connection_state::RTCPeerConnectionState;
        let (tx, mut outgoing) = mpsc::channel(128);
        let (tx2, mut team_signals) = mpsc::channel(128);
        let (tx3, mut race_signals) = mpsc::channel(128);
        let mut driver = Media::new(vec![], tx, localhost()).unwrap();
        let mut team = Media::new(vec![], tx2, localhost()).unwrap();
        let mut race = Media::new(vec![], tx3, localhost()).unwrap();
        team.add(8, false).await.unwrap();
        race.add(8, false).await.unwrap();
        driver.add(2, true).await.unwrap();
        driver.add(3, true).await.unwrap();
        let mut tick = tokio::time::interval(Duration::from_millis(20));
        let mut tone = [0; FRAME];
        for (i, s) in tone.iter_mut().enumerate() {
            *s = ((i as f32 * std::f32::consts::TAU * 300. / 48000.).sin() * 8192.) as i16;
        }
        let mut encoder = encode_voice().unwrap();
        let mut buffer = [0; 1500];
        let mut out = [0; FRAME];
        let mut heard = 0;
        tokio::time::timeout(Duration::from_secs(8),async{
            while heard<6 {
                tokio::select!{
                    Some(s)=team_signals.recv()=>relay(s,2,&mut driver).await,
                    Some(s)=race_signals.recv()=>relay(s,3,&mut driver).await,
                    Some(s)=outgoing.recv()=>{
                        if s.1["target_user_id"]==2 {relay(s,8,&mut team).await;} else {relay(s,8,&mut race).await;}
                    }
                    _=tick.tick()=>{
                        if driver.peers.values().any(|p|p.pc.connection_state()!=RTCPeerConnectionState::Connected){continue;}
                        let n=encoder.encode_i16(&tone,FRAME,&mut buffer).unwrap();
                        driver.send_to(&buffer[..n],&[2]).await;
                        team.mixer.render(&mut out);
                        if out.iter().any(|s|s.unsigned_abs()>1000){heard+=1;}
                        race.mixer.render(&mut out);
                        assert!(out.iter().all(|&s|s==0));
                    }
                }
            }
        }).await.expect("loopback negotiation or delivery failed");
        driver.close().await;
        team.close().await;
        race.close().await;
    }
}
