//! Cloud coach voices share the profile's AI settings and the native output queue.
mod form;
use base64::{engine::general_purpose::STANDARD, Engine};
pub use form::Form;
use pitcrew_services::{
    ai::AiChatService,
    audio::{cloud_audio, ExternalVoice},
    phrases::L,
};
use reqwest::{redirect::Policy, Client, RequestBuilder, StatusCode};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::{
    fs,
    io::Write,
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, LazyLock,
    },
    time::Duration,
};
use url::Url;
const COACHES: [&str; 3] = ["Jack", "Carlo", "Fred"];
const LIMIT: usize = 16 * 1024 * 1024;
const HF_BASE: &str = "https://router.huggingface.co/hf-inference/models/";

fn eleven_base() -> Url {
    Url::parse("https://api.elevenlabs.io/").unwrap()
}

static RT: LazyLock<Result<tokio::runtime::Runtime, String>> = LazyLock::new(|| {
    tokio::runtime::Builder::new_multi_thread()
        .worker_threads(2)
        .enable_all()
        .build()
        .map_err(|e| e.to_string())
});
type Voices = Vec<(String, String)>;
#[derive(Clone, PartialEq)]
struct Config {
    provider: String,
    preset: String,
    endpoint: String,
    model: String,
    eleven_key: String,
    custom_key: String,
    eleven: [String; 3],
    custom: [String; 3],
}
impl Config {
    fn load(s: &AiChatService) -> Self {
        let voices = |rows: Vec<(String, String)>| {
            COACHES.map(|name| {
                rows.iter()
                    .find(|(k, _)| k == name)
                    .map(|p| p.1.clone())
                    .unwrap_or_default()
            })
        };
        Self {
            provider: s.tts_provider(),
            preset: s.custom_tts_preset(),
            endpoint: s.custom_tts_api_url(),
            model: s.custom_tts_model(),
            eleven_key: s.eleven_labs_api_key(),
            custom_key: s.custom_tts_api_key(),
            eleven: voices(s.eleven_labs_voices()),
            custom: voices(s.custom_tts_voices()),
        }
    }
    fn save(&self, s: &AiChatService, path: &Path) -> Result<(), String> {
        let rows = |voices: &[String; 3]| {
            COACHES
                .into_iter()
                .zip(voices)
                .filter(|(_, v)| !v.is_empty())
                .map(|(k, v)| (k.to_owned(), v.clone()))
                .collect()
        };
        s.set_tts_provider(&self.provider);
        s.set_custom_tts_preset(&self.preset);
        s.set_custom_tts_api_url(&self.endpoint);
        s.set_custom_tts_model(&self.model);
        s.set_custom_tts_api_key(&self.custom_key);
        s.set_eleven_labs_api_key(&self.eleven_key);
        s.set_eleven_labs_voices(rows(&self.eleven));
        s.set_custom_tts_voices(rows(&self.custom));
        s.save_settings(&path.to_string_lossy(), s.loaded_coach_voices().as_ref())
    }
    fn preset_changed(&mut self) {
        match self.preset.as_str() {
            "huggingface" => self.endpoint = HF_BASE.to_owned(),
            "openai" if self.endpoint.trim().is_empty() || self.endpoint.starts_with(HF_BASE) => {
                self.endpoint = "http://localhost:8000".into();
            }
            _ => {}
        }
    }

    fn discovery_url(&self, eleven_base: &Url) -> Option<Url> {
        match self.provider.as_str() {
            "elevenlabs" if !self.eleven_key.trim().is_empty() => {
                eleven_base.join("v1/voices").ok()
            }
            "customapi" if self.preset == "openai" => {
                let speech = self.custom_url()?;
                // Never reinterpret a signed or fragment-bearing URL as a voice catalogue.
                if speech.query().is_some() || speech.fragment().is_some() {
                    return None;
                }
                speech.join("voices").ok()
            }
            _ => None,
        }
    }

    fn discovery_changed(&self, old: &Self) -> bool {
        self.provider != old.provider
            || self.preset != old.preset
            || self.endpoint != old.endpoint
            || self.custom_key != old.custom_key
            || self.eleven_key != old.eleven_key
    }

    fn normalize(&mut self) {
        self.model = self.model.trim().to_owned();
        self.endpoint = self.endpoint.trim().to_owned();
        for voice in self.custom.iter_mut().chain(self.eleven.iter_mut()) {
            *voice = voice.trim().to_owned();
        }
    }

    fn custom_url(&self) -> Option<Url> {
        let address = self.endpoint.trim();
        let mut url = if self.preset == "huggingface" && !self.model.trim().is_empty() {
            let mut u = Url::parse(HF_BASE).ok()?;
            u.path_segments_mut()
                .ok()?
                .pop_if_empty()
                .extend(self.model.trim().split('/'));
            u
        } else if self.preset == "openai" {
            Url::parse(address.trim_end_matches('/')).ok()?
        } else if address.contains("{model}") {
            let model = url::form_urlencoded::byte_serialize(self.model.trim().as_bytes())
                .collect::<String>()
                .replace('+', "%20");
            Url::parse(&address.replace("{model}", &model)).ok()?
        } else {
            Url::parse(address).ok()?
        };
        if !matches!(url.scheme(), "http" | "https")
            || !url.username().is_empty()
            || url.password().is_some()
        {
            return None;
        }
        if self.preset == "openai" && !url.path().ends_with("/v1/audio/speech") {
            let base = url.path().trim_end_matches('/');
            let path = if base.ends_with("/v1") {
                format!("{base}/audio/speech")
            } else {
                format!("{base}/v1/audio/speech")
            };
            url.set_path(&path);
        }
        Some(url)
    }
    fn voice(&self, coach: &str) -> &str {
        let list = if self.provider == "elevenlabs" {
            &self.eleven
        } else {
            &self.custom
        };
        let index = COACHES.iter().position(|c| *c == coach).unwrap_or(0);
        std::iter::once(&list[index])
            .chain(list)
            .find(|v| !v.is_empty())
            .map(String::as_str)
            .unwrap_or("")
    }
}
struct Reply {
    status: StatusCode,
    media: String,
    body: Vec<u8>,
}
struct Provider {
    cfg: Config,
    cache: PathBuf,
    eleven_base: Url,
    closed: AtomicBool,
    retry: std::sync::Mutex<Option<std::time::Instant>>,
    client: Client,
}
impl Provider {
    fn new(cfg: Config, dir: &Path) -> Result<Arc<Self>, String> {
        Self::at(cfg, dir, eleven_base())
    }
    fn at(cfg: Config, dir: &Path, eleven_base: Url) -> Result<Arc<Self>, String> {
        let client = Client::builder()
            .timeout(Duration::from_secs(8))
            .redirect(Policy::none())
            .build()
            .map_err(|e| e.to_string())?;
        Ok(Arc::new(Self {
            cfg,
            cache: dir.join("CloudVoiceCache"),
            eleven_base,
            closed: AtomicBool::new(false),
            retry: Default::default(),
            client,
        }))
    }
    fn eleven(&self) -> bool {
        self.cfg.provider == "elevenlabs"
    }
    fn authorized(&self, r: RequestBuilder) -> RequestBuilder {
        if self.eleven() {
            r.header("xi-api-key", &self.cfg.eleven_key)
        } else if self.cfg.custom_key.is_empty() {
            r
        } else {
            r.bearer_auth(&self.cfg.custom_key)
        }
    }
    fn stopped(&self, flag: &AtomicBool) -> bool {
        self.closed.load(Ordering::Acquire) || flag.load(Ordering::Acquire)
    }
    fn request(
        &self,
        req: RequestBuilder,
        flag: &AtomicBool,
        probe: bool,
    ) -> Result<Reply, String> {
        let failure = || L::get("ui.voicelab.community_offline");
        if self.stopped(flag) {
            return Err(failure());
        }
        let rt = RT.as_ref().map_err(|s| s.clone())?;
        rt.block_on(async {
            let fetch = async {
                let mut response = self.authorized(req).send().await.map_err(|e| {
                    L::get_args("tts.connection_error", &[e.without_url().to_string().into()])
                })?;
                let status = response.status();
                if !status.is_success() {
                    // Show a bounded diagnostic for an explicit connection test only.
                    // A provider can reflect the submitted key in its error message.
                    let mut reason = status.canonical_reason().unwrap_or("").to_owned();
                    if probe {
                        let mut bytes = vec![];
                        while bytes.len() < 4096 {
                            let Ok(Some(chunk)) = response.chunk().await else { break };
                            bytes.extend_from_slice(&chunk[..chunk.len().min(4096 - bytes.len())]);
                        }
                        if let Ok(msg) = std::str::from_utf8(&bytes) {
                            if !msg.trim().is_empty() {
                                reason = msg.split_whitespace().collect::<Vec<_>>().join(" ");
                                for key in [&self.cfg.custom_key, &self.cfg.eleven_key] {
                                    if !key.is_empty() { reason = reason.replace(key, "•••"); }
                                }
                                reason = reason.chars().take(150).collect();
                            }
                        }
                    }
                    return Err(L::get_args("tts.error_status", &[i32::from(status.as_u16()).into(), reason.into()]));
                }
                let media = response.headers().get("content-type").and_then(|v| v.to_str().ok())
                    .and_then(|s| s.split(';').next()).unwrap_or("").trim().to_ascii_lowercase();
                let mut body = Vec::new();
                if !probe {
                    if response.content_length().is_some_and(|n| n > LIMIT as u64) {
                        return Err(L::get("tts.no_audio_received"));
                    }
                    while let Some(chunk) = response.chunk().await.map_err(|_| failure())? {
                        if chunk.len() > LIMIT - body.len() { return Err(L::get("tts.no_audio_received")); }
                        body.extend_from_slice(&chunk);
                    }
                }
                Ok(Reply { status, media, body })
            };
            tokio::pin!(fetch);
            loop {
                tokio::select! {
                    r = &mut fetch => return r,
                    _ = tokio::time::sleep(Duration::from_millis(25)) => if self.stopped(flag) { return Err(failure()); }
                }
            }
        })
    }

    /// Probe the actual speech URL but leave decoding and playback to the voice test.
    fn test_connection(&self, cancel: &AtomicBool) -> Result<String, String> {
        if self.eleven() && self.key("Jack").is_none() {
            return Err(L::get("ui.coach.elevenlabs_no_voices"));
        }
        let req = self.speech_request("Test.", "Jack", 1.)?;
        let reply = self.request(req, cancel, true)?;
        Ok(L::get_args(
            "tts.connection_ok",
            &[reply.status.to_string().into(), reply.media.into()],
        ))
    }

    fn voices(&self, cancel: &AtomicBool) -> Result<Voices, String> {
        let Some(url) = self.cfg.discovery_url(&self.eleven_base) else {
            return Ok(vec![]);
        };
        let request = self.client.get(url).timeout(Duration::from_secs(5));
        let body = self.request(request, cancel, false)?.body;
        let Ok(doc) = serde_json::from_slice::<Value>(&body) else {
            return Ok(vec![]);
        };
        let Some(list) = doc
            .get("voices")
            .or_else(|| doc.get("data"))
            .unwrap_or(&doc)
            .as_array()
        else {
            return Ok(vec![]);
        };
        let mut choices = Vec::new();
        for row in list {
            let id = row
                .as_str()
                .or_else(|| row["voice_id"].as_str())
                .or_else(|| row["id"].as_str())
                .unwrap_or("")
                .trim();
            if id.is_empty() {
                continue;
            }
            let name = row["name"].as_str().unwrap_or(id);
            let label = row["category"]
                .as_str()
                .filter(|v| !v.is_empty())
                .map(|c| format!("{name} ({c})"))
                .unwrap_or_else(|| name.into());
            choices.push((id.to_string(), label));
        }
        choices.sort_by(|a, b| a.0.cmp(&b.0));
        choices.dedup_by(|a, b| a.0 == b.0);
        choices.sort_by_cached_key(|row| row.1.to_lowercase());
        Ok(choices)
    }
    fn speech_request(
        &self,
        text: &str,
        coach: &str,
        speed: f32,
    ) -> Result<RequestBuilder, String> {
        let voice = self.cfg.voice(coach);
        let req = if self.eleven() {
            let mut url = self.eleven_base.join("v1/text-to-speech/").unwrap();
            url.path_segments_mut().unwrap().pop_if_empty().push(voice);
            url.query_pairs_mut()
                .append_pair("output_format", "pcm_24000");
            let speed = ((speed * 100.).round() / 100.).clamp(0.7, 1.2);
            self.client.post(url).json(&json!({"text":text,"model_id":"eleven_multilingual_v2","voice_settings":{"stability":0.5,"similarity_boost":0.75,"speed":speed}}))
        } else {
            let body = match self.cfg.preset.as_str() {
                "huggingface" => json!({"inputs":text}),
                "openai" => {
                    json!({"input":text,"model":if self.cfg.model.is_empty(){"tts-1"}else{&self.cfg.model},"voice":if voice.is_empty(){"alloy"}else{voice},"response_format":"wav","speed":((speed*100.).round()/100.).clamp(0.25,4.)})
                }
                _ => json!({"text":text,"model":self.cfg.model,"voice":voice}),
            };
            self.client
                .post(
                    self.cfg
                        .custom_url()
                        .ok_or_else(|| L::get("tts.api_url_not_configured"))?,
                )
                .json(&body)
        };
        Ok(req)
    }

    fn synth(
        &self,
        text: &str,
        coach: &str,
        speed: f32,
        cancel: &AtomicBool,
        cached: bool,
    ) -> Result<Vec<u8>, String> {
        if self.stopped(cancel) {
            return Err(L::get("tts.no_audio_received"));
        }
        let key = self.key(coach).ok_or_else(|| {
            L::get(if self.eleven() {
                "ui.coach.elevenlabs_no_voices"
            } else {
                "tts.api_url_not_configured"
            })
        })?;
        let name = format!(
            "{:x}.wav",
            Sha256::digest(serde_json::to_vec(&(key, &self.cfg.preset, speed, text)).unwrap())
        );
        let path = self.cache.join(name);
        if cached && fs::metadata(&path).is_ok_and(|m| m.len() <= LIMIT as u64) {
            if let Ok(bytes) = fs::read(&path) {
                if let Ok(wav) = cloud_audio::wav(bytes) {
                    return Ok(wav);
                }
            }
        }
        let req = self.speech_request(text, coach, speed)?;
        let Reply {
            media: kind,
            body: bytes,
            ..
        } = self.request(req, cancel, false)?;
        let wav = if self.eleven() {
            if bytes.len() < 2 {
                return Err(L::get("tts.no_audio_received"));
            }
            cloud_audio::pcm(
                24_000,
                bytes
                    .chunks_exact(2)
                    .map(|p| i16::from_le_bytes([p[0], p[1]])),
            )?
        } else if kind.contains("json") {
            let doc: Value =
                serde_json::from_slice(&bytes).map_err(|_| L::get("tts.no_audio_received"))?;
            let value = ["audio", "audio_data", "data", "output", "result"]
                .into_iter()
                .find_map(|k| doc.get(k))
                .unwrap_or(&doc);
            if let Some(list) = value.as_array() {
                if !list.iter().any(|n| n.is_number()) {
                    return Err(L::get("tts.no_audio_received"));
                }
                cloud_audio::pcm(
                    22050,
                    list.iter()
                        .filter_map(Value::as_f64)
                        .map(|x| (x.clamp(-1., 1.) * 32767.).round() as i16),
                )?
            } else {
                let audio = STANDARD
                    .decode(
                        value
                            .as_str()
                            .ok_or_else(|| L::get("tts.no_audio_received"))?,
                    )
                    .map_err(|_| L::get("tts.no_audio_received"))?;
                cloud_audio::wav(audio)?
            }
        } else {
            cloud_audio::wav(bytes)?
        };
        if self.stopped(cancel) {
            return Err(L::get("tts.no_audio_received"));
        }
        if cached && fs::create_dir_all(&self.cache).is_ok() {
            if let Ok(mut f) = tempfile::NamedTempFile::new_in(&self.cache) {
                if f.write_all(&wav).is_ok() {
                    let _ = f.persist(path);
                }
            }
        }
        Ok(wav)
    }
}
impl ExternalVoice for Provider {
    fn key(&self, coach: &str) -> Option<String> {
        let voice = self.cfg.voice(coach);
        match self.cfg.provider.as_str() {
            "elevenlabs" if !voice.is_empty() && !self.cfg.eleven_key.trim().is_empty() => {
                Some(format!("elevenlabs:{voice}"))
            }
            "customapi" => self.cfg.custom_url().map(|u| {
                format!(
                    "custom:{:x}",
                    Sha256::digest(
                        serde_json::to_vec(&(u.as_str(), &self.cfg.preset, &self.cfg.model, voice))
                            .unwrap()
                    )
                )
            }),
            _ => None,
        }
    }
    fn render(
        &self,
        text: &str,
        coach: &str,
        speed: f32,
        cancel: &AtomicBool,
    ) -> Result<Vec<u8>, String> {
        if self
            .retry
            .lock()
            .unwrap()
            .is_some_and(|t| t > std::time::Instant::now())
        {
            return Err(L::get("ui.voicelab.community_offline"));
        }
        let result = self.synth(text, coach, speed, cancel, true);
        if result.is_err() && !self.stopped(cancel) {
            *self.retry.lock().unwrap() = Some(std::time::Instant::now() + Duration::from_secs(30));
        }
        result
    }
    fn cancel(&self) {
        self.closed.store(true, Ordering::Release);
    }
}
#[cfg(test)]
mod tests;
