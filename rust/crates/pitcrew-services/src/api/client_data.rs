//! Port of `PitCrewApiClient.cs`, the regions Update Check, Ratings & Analysis, Dashboard Data, Benchmarks, Coaching
//! Translations, Leaderboard and Quiz: what the app reads from the server to show.

use std::io::{Read as _, Write as _};
use std::path::Path;

use serde::Serialize;
use serde_json::Value;

use pitcrew_core::coaching::ReferenceFiles;

use super::client::{Body, PitCrewApiClient};
use super::dto::*;
use super::host::{self, check, Cancel, Cancelled, Obj, Read, Thrown};
use super::update_download::{self, UpdateDownloadPolicy};
use super::wire::{self, escape_data_string as esc};
use super::zip;

impl PitCrewApiClient {
    fn url(&self, rest: &str) -> String {
        format!("{}{rest}", self.base_url())
    }

    /// `?a&b` behind an address when there is anything to ask.
    fn with_query(url: String, query: &[String]) -> String {
        if query.is_empty() {
            url
        } else {
            format!("{url}?{}", query.join("&"))
        }
    }

    // ── Update check ──

    /// Check the server for available updates.
    pub fn check_for_update(&self) -> Option<UpdateInfo> {
        // The version of the program that runs, not of this library
        let version_str = match self.host.app_version() {
            Some((major, minor, build)) => format!("{major}.{minor}.{build}"),
            None => "0.0.0".to_string(),
        };
        let token = self.auth_token();
        let url = self.url(&format!("/api/update/check?version={version_str}"));
        let reply = self.send_as(token.as_deref(), "GET", &url, &[("X-Client-Version", &version_str)], Body::None, None);
        let read = || -> Read<Option<UpdateInfo>> {
            let reply = reply.map_err(|_| Thrown)?;
            if !reply.ok() {
                return Ok(None);
            }
            let root = reply.json()?;
            if !host::boolean(host::prop(&root, "success")?)? {
                return Ok(None);
            }
            let text_or_version = |name: &str| -> Read<String> {
                Ok(match host::try_prop(&root, name)? {
                    Some(v) => host::string(v)?.unwrap_or_else(|| version_str.clone()),
                    None => version_str.clone(),
                })
            };
            let text_or_none = |name: &str| -> Read<Option<String>> {
                match host::try_prop(&root, name)? {
                    Some(v) if !v.is_null() => host::string(v),
                    _ => Ok(None),
                }
            };
            Ok(Some(UpdateInfo {
                update_available: host::boolean(host::prop(&root, "update_available")?)?,
                client_version: text_or_version("client_version")?,
                latest_version: text_or_version("latest_version")?,
                download_url: text_or_none("download_url")?,
                release_notes: text_or_none("release_notes")?,
                mandatory: match host::try_prop(&root, "mandatory")? {
                    Some(m) => host::boolean(m)?,
                    None => false,
                },
                sha256: host::str_member(&root, "sha256"),
                filename: text_or_none("filename")?,
            }))
        };
        read().unwrap_or_else(|Thrown| {
            self.debug("[API] CheckForUpdate error");
            None
        })
    }

    /// Download the installer to the temp folder. (The C# takes a file name too and does not use it: the policy
    /// names the file itself.)
    pub fn download_update(
        &self, download_url: &str, _filename: &str, on_progress: Option<&dyn Fn(i32)>, expected_sha256: Option<&str>,
    ) -> Option<std::path::PathBuf> {
        // No credentials ever go to a download host; redirects are checked individually by the policy.
        let fetcher = update_download::HttpFetcher::new();
        UpdateDownloadPolicy::download_verified(
            &fetcher, download_url, expected_sha256, &std::env::temp_dir().join("PitCrew"), on_progress, None, None,
        )
        .unwrap_or_else(|message| {
            self.debug(&format!("[API] DownloadUpdate error: {message}"));
            None
        })
    }

    // ── Ratings & analysis ──

    /// Get driver ratings from the server.
    pub fn get_ratings(&self) -> Option<DriverRatings> {
        self.read_ratings(self.get_json_or_none(&self.url("/api/ratings"))?)
    }

    fn read_ratings(&self, root: Value) -> Option<DriverRatings> {
        let read = || -> Read<Option<DriverRatings>> {
            if !host::boolean(host::prop(&root, "success")?)? {
                return Ok(None);
            }
            let r = host::prop(&root, "ratings")?;
            let number = |name: &str, default: f64| -> Read<f64> {
                host::try_prop(r, name)?.map_or(Ok(default), host::number)
            };
            let int = |name: &str| -> Read<i32> { host::try_prop(r, name)?.map_or(Ok(0), host::int32) };
            let text = |name: &str, default: &str| -> Read<String> {
                Ok(match host::try_prop(r, name)? {
                    Some(v) => host::string(v)?.unwrap_or_else(|| default.to_string()),
                    None => default.to_string(),
                })
            };
            Ok(Some(DriverRatings {
                safety_rating: number("safety_rating", 3.00)?,
                safety_class: text("safety_class", "B")?,
                total_xp: int("total_xp")?,
                xp_level: text("xp_level", "Rookie")?,
                sessions_completed: int("sessions_completed")?,
                total_laps: int("total_laps")?,
                total_distance_km: number("total_distance_km", 0.0)?,
                total_drive_time_hours: number("total_drive_time_hours", 0.0)?,
                tracks_driven: int("tracks_driven")?,
                cars_driven: int("cars_driven")?,
            }))
        };
        read().unwrap_or_else(|Thrown| {
            self.debug("[API] GetRatings error");
            None
        })
    }

    /// Trigger analysis for all unanalyzed sessions.
    pub fn run_analysis_all(&self) -> Option<AnalysisRunResult> {
        let read = || -> Read<Option<AnalysisRunResult>> {
            let reply = self.send("POST", &self.url("/api/analysis/run-all"), Body::Empty).map_err(|_| Thrown)?;
            if !reply.ok() {
                return Ok(None);
            }
            let root = reply.json()?;
            let int = |name: &str| -> Read<i32> { host::try_prop(&root, name)?.map_or(Ok(0), host::int32) };
            Ok(Some(AnalysisRunResult { analyzed: int("analyzed")?, skipped: int("skipped")?, errors: int("errors")? }))
        };
        read().unwrap_or_else(|Thrown| {
            self.debug("[API] RunAnalysisAll error");
            None
        })
    }

    // ── Dashboard data ──

    /// Get user stats (total sessions, telemetry records, etc.).
    pub fn get_stats(&self) -> Option<Value> {
        self.get_json_or_none(&self.url("/api/stats"))
    }

    /// Get user profile (created_at, email, etc.).
    pub fn get_profile(&self) -> Option<Value> {
        self.get_json_or_none(&self.url("/api/profile"))
    }

    /// Get unique track+car+game combinations for the user.
    pub fn get_track_car_combos(&self) -> Option<Value> {
        self.get_json_or_none(&self.url("/api/track-car-combos"))
    }

    /// Get list of user sessions from the server.
    pub fn get_sessions_list(&self) -> Option<Value> {
        self.get_json_or_none(&self.url("/api/sessions"))
    }

    /// Get analysis results for a session.
    pub fn get_analysis(&self, session_id: i32) -> Option<Value> {
        self.get_json_or_none(&self.url(&format!("/api/analysis/{session_id}")))
    }

    /// Trigger analysis for a single session.
    pub fn run_analysis(&self, session_id: i32) -> bool {
        self.send("POST", &self.url(&format!("/api/analysis/run/{session_id}")), Body::Empty).is_ok_and(|r| r.ok())
    }

    /// Get coach advice for a session.
    pub fn get_coach_advice(&self, persona: &str, session_id: i32) -> Option<Value> {
        // Fred & Ed's report in the app's language (the server wrote it in Dutch only, and still does without ?lang).
        let lang = self.language_query();
        self.get_json_or_none(&self.url(&format!("/api/coach/{persona}/{session_id}?lang={lang}")))
    }

    /// Get per-corner analysis with optional screenshots.
    pub fn get_corner_analysis(&self, session_id: i32, include_screenshots: bool) -> Option<Value> {
        let mut url = self.url(&format!("/api/analysis/{session_id}/corners"));
        if include_screenshots {
            url.push_str("?screenshots=true");
        }
        self.get_json_or_none(&url)
    }

    /// Get input traces (throttle/brake/steering/speed) for a specific corner (the C#'s default for `laps`: "best").
    pub fn get_corner_traces(&self, session_id: i32, corner_number: i32, laps: &str) -> Option<Value> {
        self.get_json_or_none(&self.url(&format!("/api/analysis/{session_id}/corner/{corner_number}/traces?laps={laps}")))
    }

    // ============ Coach management ============

    /// Get the system prompt for a coach persona.
    pub fn get_coach_prompt(&self, persona: &str) -> Option<Value> {
        self.get_json_or_none(&self.url(&format!("/api/coach/{}/prompt", persona.to_lowercase())))
    }

    /// Save the system prompt for a coach persona.
    pub fn save_coach_prompt(&self, persona: &str, prompt: &str) -> bool {
        let json = Obj::new().put("prompt", prompt).finish();
        self.post_json(&self.url(&format!("/api/coach/{}/prompt", persona.to_lowercase())), &json).is_ok_and(|r| r.ok())
    }

    /// Get response templates for a coach persona (all languages).
    pub fn get_coach_responses(&self, persona: &str) -> Option<Value> {
        self.get_json_or_none(&self.url(&format!("/api/coach/{}/responses", persona.to_lowercase())))
    }

    /// Save response templates for a coach persona. The templates are written as they serialize.
    pub fn save_coach_responses<T: Serialize + ?Sized>(&self, persona: &str, responses: &T) -> bool {
        let json = Obj::new().put("responses", responses).finish();
        self.post_json(&self.url(&format!("/api/coach/{}/responses", persona.to_lowercase())), &json).is_ok_and(|r| r.ok())
    }

    /// Get Carlo's setup advice for a session.
    pub fn get_setup_advice(&self, session_id: i32) -> Option<Value> {
        // In the app's language: the server wrote this advice in Dutch only (review of 0.8.2), and still does
        // without ?lang.
        let lang = self.language_query();
        self.get_json_or_none(&self.url(&format!("/api/setup-advice/{session_id}?lang={lang}")))
    }

    /// Get lap positions for circuit visualization.
    pub fn get_lap_positions(&self, session_id: i32, lap_spec: &str) -> Option<Value> {
        self.get_json_or_none(&self.url(&format!("/api/telemetry/{session_id}/lap/{lap_spec}/positions")))
    }

    /// Get the global fastest lap for a track (optionally filtered by car/game).
    pub fn get_global_fastest_lap(
        &self, track_name: &str, car: Option<&str>, game: Option<&str>, variation: Option<&str>, others_only: bool, wet: Option<bool>,
    ) -> Option<Value> {
        let mut query = Vec::new();
        if let Some(variation) = variation.filter(|v| !v.is_empty()) {
            query.push(format!("variation={}", esc(variation)));
        }
        if let Some(car) = car.filter(|v| !v.is_empty()) {
            query.push(format!("car={}", esc(car)));
        }
        if let Some(game) = game.filter(|v| !v.is_empty()) {
            query.push(format!("game={}", esc(game)));
        }
        if others_only {
            query.push("others=1".to_string()); // not your own lap (servers before 8 October 2026 ignore it)
        }
        if let Some(wet) = wet {
            // a lap in the same conditions (servers before 9 October 2026 ignore it)
            query.push(if wet { "wet=1" } else { "wet=0" }.to_string());
        }
        self.get_json_or_none(&Self::with_query(self.url(&format!("/api/track/{}/fastest-lap", esc(track_name))), &query))
    }

    /// The night's reference lap for this car and track with the lap the car's limits allow on it
    /// (/api/reference/lap, 12 November 2026), as the server sends it: {entry, lap, ideal}. `None` when the server
    /// has none for the combination, does not know the route yet (servers before 12 November 2026), or could not be
    /// reached.
    pub fn get_reference_lap(&self, game: &str, track: &str, variation: &str, car: &str) -> Option<Value> {
        if !self.is_logged_in() {
            return None;
        }
        let url = self.url(&format!(
            "/api/reference/lap?game={}&track={}&variation={}&car={}",
            esc(game),
            esc(track),
            esc(variation),
            esc(car)
        ));
        let json = self.get_json_or_none(&url)?;
        json.get("lap").is_some_and(Value::is_object).then_some(json)
    }

    /// What every car holds, as the night measured it (/api/reference/car-limits): the JSON text, or `None`.
    pub fn get_car_limits_json(&self) -> Option<String> {
        self.get_reference_limits("/api/reference/car-limits")
    }

    pub fn get_track_limits_json(&self) -> Option<String> {
        self.get_reference_limits("/api/reference/track-limits")
    }

    fn get_reference_limits(&self, route: &str) -> Option<String> {
        let reply = self.get(&self.url(route)).ok()?;
        if !reply.ok() || reply.content_length.is_some_and(|length| length > ReferenceFiles::MAX_LIMITS_BYTES as u64) {
            return None;
        }
        Some(reply.text())
    }

    /// What the other PitCrew drivers' corner tables say for these sources (game, track, layout): per source and
    /// corner, each driver's typical time left and brake point spread, the drivers numbered (servers before
    /// 28 October 2026: `None`).
    pub fn get_track_insights(&self, sources: &[(&str, &str, &str)]) -> Option<Value> {
        let query: Vec<String> =
            sources.iter().take(12).map(|(game, track, variation)| format!("src={}", esc(&format!("{game}|{track}|{variation}")))).collect();
        if query.is_empty() {
            return None;
        }
        self.get_json_or_none(&self.url(&format!("/api/track-insights?{}", query.join("&"))))
    }

    /// Get all unique track+variation+game combos from ALL users, for the track selector.
    pub fn get_all_tracks(&self) -> Option<Value> {
        self.get_json_or_none(&self.url("/api/all-tracks"))
    }

    /// Get all laps for a track from ALL users, for the lap selector. Optionally filter by track variation.
    pub fn get_track_laps(&self, track: &str, track_variation: Option<&str>, car: Option<&str>) -> Option<Value> {
        let mut url = self.url(&format!("/api/track-laps?track={}", esc(track)));
        if let Some(variation) = track_variation.filter(|v| !v.is_empty()) {
            url.push_str(&format!("&variation={}", esc(variation)));
        }
        // That car's laps always in the list (a server that does not know the parameter ignores it)
        if let Some(car) = car.filter(|v| !v.is_empty()) {
            url.push_str(&format!("&car={}", esc(car)));
        }
        self.debug(&format!("[API] GetTrackLaps: {url}"));
        let reply = match self.get(&url) {
            Ok(reply) => reply,
            Err(message) => {
                self.debug(&format!("[API] GetTrackLaps exception: {message}"));
                return None;
            }
        };
        self.debug(&format!("[API] GetTrackLaps response: {}", reply.status));
        if !reply.ok() {
            self.debug(&format!("[API] GetTrackLaps error body: {}", reply.text()));
            return None;
        }
        let result = reply.json().ok()?;
        // The C# counts the laps for its debug line here, and that look into the answer throws when the answer is
        // no object or its "laps" no list: then there is no answer
        match host::try_prop(&result, "laps") {
            Ok(Some(laps)) => self.debug(&format!("[API] GetTrackLaps: got {} laps", laps.as_array()?.len())),
            Ok(None) => {}
            Err(Thrown) => return None,
        }
        Some(result)
    }

    pub fn get_combo_laps(&self, track: &str, car: &str, game: &str) -> Option<Value> {
        self.get_json_or_none(&self.url(&format!("/api/combo-laps?track={}&car={}&game={}", esc(track), esc(car), esc(game))))
    }

    /// Get track corridor data for a session.
    pub fn get_track_corridor(&self, session_id: i32) -> Option<Value> {
        self.get_json_or_none(&self.url(&format!("/api/session/{session_id}/track-corridor")))
    }

    /// Get available laps for a session.
    pub fn get_session_laps(&self, session_id: i32) -> Option<Value> {
        self.get_json_or_none(&self.url(&format!("/api/session/{session_id}/laps")))
    }

    /// Get list of all tracks with sessions.
    pub fn get_tracks_list(&self) -> Option<Value> {
        self.get_json_or_none(&self.url("/api/tracks/list"))
    }

    /// Get the pre-stored track shape (centerline, corners, raceline) for the circuit top view.
    pub fn get_track_shape(&self, track_name: &str, variation: Option<&str>, game: Option<&str>) -> Option<Value> {
        let mut query = Vec::new();
        if let Some(variation) = variation.filter(|v| !v.is_empty()) {
            query.push(format!("variation={}", esc(variation)));
        }
        if let Some(game) = game.filter(|v| !v.is_empty()) {
            query.push(format!("game={}", esc(game)));
        }
        self.get_json_or_none(&Self::with_query(self.url(&format!("/api/tracks/{}/shape", esc(track_name))), &query))
    }

    /// Get the fastest laps leaderboard for a specific track (optionally one car, one class; `classes` lists the
    /// classes).
    pub fn get_track_leaderboard(
        &self, track_name: &str, variation: Option<&str>, car: Option<&str>, car_class: Option<&str>,
    ) -> Option<Value> {
        let mut query = Vec::new();
        if let Some(variation) = variation.filter(|v| !v.is_empty()) {
            query.push(format!("variation={}", esc(variation)));
        }
        if let Some(car) = car.filter(|v| !v.is_empty()) {
            query.push(format!("car={}", esc(car)));
        }
        if let Some(car_class) = car_class.filter(|v| !v.is_empty()) {
            query.push(format!("class={}", esc(car_class)));
        }
        self.get_json_or_none(&Self::with_query(self.url(&format!("/api/leaderboard/track/{}", esc(track_name))), &query))
    }

    // ── PaintBooth's community gallery (Server/routes/livery_routes.py) ──

    /// A page of the gallery: the public liveries (optionally of one game), or with `mine` your own, the private
    /// ones too. The JSON of the server ({liveries, page, total, has_more}), or `None` when it could not be loaded.
    pub fn get_liveries(&self, page: i32, limit: i32, game: Option<&str>, mine: bool) -> Option<Value> {
        let mut url = self.url(&format!("/api/liveries{}?page={page}&limit={limit}", if mine { "/mine" } else { "" }));
        if let (false, Some(game)) = (mine, game.filter(|g| !g.is_empty())) {
            url.push_str(&format!("&game={}", esc(game)));
        }
        self.get_json_or_none(&url)
    }

    /// A livery's picture, through this client: your own private ones need the login. ?w=640 = the server's small
    /// JPEG copy (about 20 KB instead of the 350 KB PNG; the tab shows it 472 px wide); an older server ignores it.
    pub fn get_livery_thumb(&self, id: i32) -> Option<Vec<u8>> {
        let reply = self.get(&self.url(&format!("/api/liveries/{id}/thumb?w=640"))).ok()?;
        reply.ok().then_some(reply.body)
    }

    /// Deletes one of your own liveries from the gallery (the server only lets the owner).
    pub fn delete_livery(&self, id: i32) -> bool {
        self.send("DELETE", &self.url(&format!("/api/liveries/{id}")), Body::None).is_ok_and(|r| r.ok())
    }

    /// Get rating history for the chart (SR + XP over time).
    pub fn get_rating_history(&self) -> Option<Value> {
        self.get_json_or_none(&self.url("/api/ratings/history"))
    }

    /// Get all public community profiles.
    pub fn get_community_profiles(&self) -> Option<Value> {
        self.get_json_or_none(&self.url("/api/community/profiles"))
    }

    /// Get a single community user's profile.
    pub fn get_community_user_profile(&self, user_id: i32) -> Option<Value> {
        self.get_json_or_none(&self.url(&format!("/api/community/profile/{user_id}")))
    }

    /// Get a community user's sessions (max 30).
    pub fn get_community_user_sessions(&self, user_id: i32) -> Option<Value> {
        self.get_json_or_none(&self.url(&format!("/api/community/profile/{user_id}/sessions")))
    }

    // Keep each step of the report on the profile which opened it, even
    // when the user has since changed the active account or the server.
    fn report_as(&self, auth: &super::SetupCapabilityAuth, path: &str) -> Option<Value> {
        let url = format!("{}/api/{path}", auth.base_url);
        let reply = self.send_as(Some(&auth.token), "GET", &url, &[], Body::None, None).ok()?;
        reply.ok().then(|| reply.json().ok()).flatten()
    }

    pub fn ratings_as(&self, auth: &super::SetupCapabilityAuth) -> Option<DriverRatings> {
        self.read_ratings(self.report_as(auth, "ratings")?)
    }

    pub fn fred_advice_as(&self, auth: &super::SetupCapabilityAuth, session: i32, lang: &str) -> Option<Value> {
        self.report_as(auth, &format!("coach/Fred/{session}?lang={}", esc(lang)))
    }

    pub fn session_analysis_as(&self, auth: &super::SetupCapabilityAuth, session: i32) -> Option<Value> {
        self.report_as(auth, &format!("analysis/{session}"))
    }

    fn community_as(&self, auth: &super::SetupCapabilityAuth, suffix: &str) -> Option<Value> {
        self.report_as(auth, &format!("community/{suffix}"))
    }

    pub fn community_profiles_as(&self, auth: &super::SetupCapabilityAuth) -> Option<Value> {
        self.community_as(auth, "profiles")
    }

    pub fn community_profile_as(&self, user: i32, auth: &super::SetupCapabilityAuth) -> Option<Value> {
        self.community_as(auth, &format!("profile/{user}"))
    }

    pub fn get_community_user_sessions_for_profile(&self, user_id: i32, auth: &super::SetupCapabilityAuth) -> Option<Value> {
        self.community_as(auth, &format!("profile/{user_id}/sessions"))
    }

    pub fn community_report_as(&self, user: i32, session: i32, auth: &super::SetupCapabilityAuth) -> Option<Value> {
        self.community_as(auth, &format!("profile/{user}/session/{session}/report"))
    }

    pub fn community_best_trace_as(&self, user: i32, session: i32, auth: &super::SetupCapabilityAuth) -> Option<Value> {
        self.community_as(auth, &format!("profile/{user}/session/{session}/lap-trace?lap=best"))
    }

    /// Get a community session report (analysis + laps + advice).
    pub fn get_community_session_report(&self, user_id: i32, session_id: i32) -> Option<Value> {
        self.get_json_or_none(&self.url(&format!("/api/community/profile/{user_id}/session/{session_id}/report")))
    }

    /// A lap of another driver's session as distance and lap time ("trace": [[metres, seconds], ...] in the order
    /// driven), for the delta against that driver. `lap`: a lap_times number or "best" (the C#'s default). `None`
    /// when the server does not have the route yet (before 2 October 2026) or the session is gone.
    pub fn get_community_lap_trace(&self, user_id: i32, session_id: i32, lap: &str) -> Option<Value> {
        self.get_json_or_none(&self.url(&format!("/api/community/profile/{user_id}/session/{session_id}/lap-trace?lap={}", esc(lap))))
    }

    // Real races also work without an account. A guest request must stay anonymous
    // even if the driver signs in before the worker gets to send it.
    fn race_as(&self, auth: Option<&super::SetupCapabilityAuth>, path: &str) -> Option<Value> {
        if let Some(auth) = auth {
            return self.report_as(auth, path);
        }
        let url = self.url(&format!("/api/{path}"));
        let reply = self.send_as(None, "GET", &url, &[], Body::None, None).ok()?;
        reply.ok().then(|| reply.json().ok()).flatten()
    }

    pub fn real_races_as(&self, auth: Option<&super::SetupCapabilityAuth>, series: &str, season: i32) -> Option<Value> {
        self.race_as(auth, &format!("real-races?series={}&season={season}", esc(series)))
    }

    pub fn real_race_report_as(&self, auth: Option<&super::SetupCapabilityAuth>, id: &str, lang: &str) -> Option<Value> {
        self.race_as(auth, &format!("real-races/{}?lang={}", esc(id), esc(lang)))
    }

    /// Get the real race list for a series + season.
    pub fn get_real_races(&self, series: &str, season: i32, cancel: Cancel) -> Result<Option<Value>, Cancelled> {
        check(cancel)?;
        let json = self.get_json_or_none(&self.url(&format!("/api/real-races?series={}&season={season}", esc(series))));
        check(cancel)?;
        Ok(json)
    }

    /// Get a real race report with results + Fred & Ed commentary.
    pub fn get_real_race_report(&self, race_id: &str, language: Option<&str>, cancel: Cancel) -> Result<Option<Value>, Cancelled> {
        let lang = language.filter(|l| !l.is_empty()).map(|l| format!("?lang={}", esc(l))).unwrap_or_default();
        check(cancel)?;
        let json = self.get_json_or_none(&self.url(&format!("/api/real-races/{}{lang}", esc(race_id))));
        check(cancel)?;
        Ok(json)
    }

    // ── Benchmarks ──

    /// A member of a benchmark answer; reading it of an answer that is no object throws in the C#, so: nothing.
    fn member_of(&self, url: &str, member: &str) -> Option<Value> {
        let json = self.get_json_or_none(url)?;
        host::try_prop(&json, member).ok()?.cloned()
    }

    /// Get the community track benchmark for a track+car combo.
    pub fn get_track_benchmark(&self, track: &str, car: &str, game_name: &str) -> Option<Value> {
        let mut url = self.url(&format!("/api/benchmarks/track/{}/{}", esc(track), esc(car)));
        if !game_name.is_empty() {
            url.push_str(&format!("?game={}", esc(game_name)));
        }
        self.member_of(&url, "benchmark")
    }

    /// Get the community corner benchmarks for a track+car combo.
    pub fn get_corner_benchmarks(&self, track: &str, car: &str, game_name: &str) -> Option<Value> {
        let mut url = self.url(&format!("/api/benchmarks/corners/{}/{}", esc(track), esc(car)));
        if !game_name.is_empty() {
            url.push_str(&format!("?game={}", esc(game_name)));
        }
        self.member_of(&url, "corners")
    }

    /// Get the community setup benchmark for a track+car combo (the C#'s default for `weather`: "dry").
    pub fn get_setup_benchmark(&self, track: &str, car: &str, game_name: &str, weather: &str) -> Option<Value> {
        let url = self.url(&format!(
            "/api/benchmarks/setup/{}/{}?game={}&weather={}",
            esc(track),
            esc(car),
            esc(game_name),
            esc(weather)
        ));
        self.member_of(&url, "benchmark")
    }

    /// Get the player's percentile ranking for a lap time on a track+car combo.
    ///
    /// The lap time goes with three decimals and a point. The C# formats it in the language of Windows, so on a
    /// Dutch PC it asks `lap_time=83,457` (see the list of suspected C# bugs in `mod.rs`).
    pub fn get_player_percentile(&self, track: &str, car: &str, lap_time: f32, game_name: &str) -> Option<Value> {
        self.get_json_or_none(&self.url(&format!(
            "/api/benchmarks/track/{}/{}/percentile?lap_time={}&game={}",
            esc(track),
            esc(car),
            fixed3(lap_time),
            esc(game_name)
        )))
    }

    // ── Coaching translations (multi-language TTS) ──

    /// Get available coaching languages with translation/audio status.
    pub fn get_available_languages(&self) -> Option<Value> {
        self.get_json_or_none(&self.url("/api/coaching/available-languages"))
    }

    /// Get language pack info (version, file count, size).
    pub fn get_language_pack_info(&self, lang: &str) -> Option<Value> {
        self.get_json_or_none(&self.url(&format!("/api/coaching/lang-pack-info?lang={lang}")))
    }

    /// Get all coaching translations for a language.
    pub fn get_translations(&self, lang: &str) -> Option<Value> {
        self.get_json_or_none(&self.url(&format!("/api/coaching/translations?lang={lang}")))
    }

    /// Pull the coach lines of a language from the server. With `since_unix` a server that knows it sends only the
    /// triggers changed after that moment (every variant of them), each row with its updated_unix.
    pub fn sync_responses(&self, lang: &str, since_unix: Option<i64>) -> Option<Value> {
        let since = since_unix.map(|s| format!("&since={s}")).unwrap_or_default();
        self.get_json_or_none(&self.url(&format!("/api/coaching/responses/sync?lang={}{since}", esc(lang))))
    }

    /// Submit user-created responses to the server for review: (coach, trigger type, language, text).
    pub fn submit_responses(&self, responses: &[(&str, &str, &str, &str)]) -> bool {
        let rows: Vec<String> = responses
            .iter()
            .map(|(coach, trigger_type, lang, text)| {
                Obj::new().put("coach", coach).put("trigger_type", trigger_type).put("lang", lang).put("response_text", text).finish()
            })
            .collect();
        let payload = Obj::new().put_raw("responses", &host::raw_array(&rows)).finish();
        self.post_json(&self.url("/api/coaching/responses/submit"), &payload).is_ok_and(|r| r.ok())
    }

    /// Download the audio pack ZIP for a language and extract it to the destination folder.
    /// Returns true if successful, false if no audio pack is available or the download failed.
    pub fn download_audio_pack(&self, lang: &str, dest_folder: &Path, progress: Option<&dyn Fn(i32)>, cancel: Cancel) -> bool {
        let run = || -> Result<bool, String> {
            if host::is_cancelled(cancel) {
                return Ok(false);
            }
            let (status, length, body) = self.get_stream(&self.url(&format!("/api/coaching/audio-batch/{lang}")))?;
            let Some(mut stream) = body else {
                self.debug(&format!("[API] DownloadAudioPack: no pack for {lang} (HTTP {status})"));
                return Ok(false);
            };
            let total_bytes = length.unwrap_or(0);
            let temp_zip = tempfile::NamedTempFile::new().map_err(|e|e.to_string())?.into_temp_path();

            // Download to a temp file with progress
            {
                let mut file = std::fs::File::create(&temp_zip).map_err(|e| e.to_string())?;
                let mut buffer = vec![0u8; 81920];
                let mut downloaded: u64 = 0;
                loop {
                    if host::is_cancelled(cancel) {
                        self.debug(&format!("[API] DownloadAudioPack: cancelled for {lang}"));
                        return Ok(false);
                    }
                    let bytes_read = stream.read(&mut buffer).map_err(|e| e.to_string())?;
                    if bytes_read == 0 {
                        break;
                    }
                    file.write_all(&buffer[..bytes_read]).map_err(|e| e.to_string())?;
                    downloaded += bytes_read as u64;
                    if let (true, Some(progress)) = (total_bytes > 0, progress) {
                        progress((downloaded * 100 / total_bytes) as i32);
                    }
                }
            }

            // Extract the ZIP to the destination
            std::fs::create_dir_all(dest_folder).map_err(|e| e.to_string())?;
            zip::extract_to_directory(&temp_zip, dest_folder).map_err(|e| e.to_string())?;


            self.debug(&format!("[API] DownloadAudioPack: extracted to {}", dest_folder.display()));
            Ok(true)
        };
        run().unwrap_or_else(|message| {
            self.debug(&format!("[API] DownloadAudioPack error: {message}"));
            false
        })
    }

    // ── Leaderboard ──

    pub fn get_leaderboard_xp(&self) -> Option<Value> {
        self.get_json_or_none(&self.url("/api/leaderboard/xp"))
    }

    pub fn get_leaderboard_safety(&self) -> Option<Value> {
        self.get_json_or_none(&self.url("/api/leaderboard/safety"))
    }

    pub fn get_other_players_best_lap(&self, track: &str, car: &str) -> Option<f32> {
        let doc = self.get_json_or_none(&self.url(&format!("/api/combo-best-lap?track={}&car={}", esc(track), esc(car))))?;
        let best_lap = host::try_prop(&doc, "best_lap").ok()??;
        if best_lap.is_null() {
            return None;
        }
        let lap_time = host::try_prop(best_lap, "lap_time").ok()??;
        host::number(lap_time).ok().map(|n| n as f32)
    }

    // ── Quiz ──

    pub fn get_quiz_countries(&self) -> Option<Value> {
        self.get_json_or_none(&self.url("/api/quiz/countries"))
    }

    pub fn get_quiz_categories(&self, country_code: &str) -> Option<Value> {
        self.get_json_or_none(&self.url(&format!("/api/quiz/categories/{country_code}")))
    }

    /// A quiz about the rules of `country_code`, with the questions in `language` (`None`: the country's own
    /// language), from one `category` (its name, as /api/quiz/categories lists it; `None`: all). `None` when that
    /// language has no questions for this country (or on an error).
    pub fn start_quiz(&self, country_code: &str, category: Option<&str>, language: Option<&str>) -> Option<Value> {
        // The server filters on the category's name ("category"); the "category_id" sent before was never read.
        let body = Obj::new()
            .put("country_code", country_code)
            .put_some("category", &category.filter(|c| !c.is_empty()))
            .put_some("language", &language.filter(|l| !l.is_empty()))
            .finish();
        self.post_json_or_none(&self.url("/api/quiz/start"), &body)
    }

    pub fn get_quiz_question(&self, question_id: i32, language: Option<&str>) -> Option<Value> {
        let query = language.filter(|l| !l.is_empty()).map(|l| format!("?lang={}", esc(l))).unwrap_or_default();
        self.get_json_or_none(&self.url(&format!("/api/quiz/question/{question_id}{query}")))
    }

    pub fn answer_quiz(&self, session_id: i32, question_id: i32, answer_key: &str) -> Option<Value> {
        let body = Obj::new().put("session_id", &session_id).put("question_id", &question_id).put("answer", answer_key).finish();
        self.post_json_or_none(&self.url("/api/quiz/answer"), &body)
    }

    /// Ends the quiz `session_id` (the "session_id" /api/quiz/start returned): score, stats, leaderboard.
    pub fn complete_quiz(&self, session_id: i32) -> Option<Value> {
        // "session_id", what the server reads: "quiz_id" found no session (404), so no quiz from the app ever
        // completed.
        let body = Obj::new().put("session_id", &session_id).finish();
        self.post_json_or_none(&self.url("/api/quiz/complete"), &body)
    }

    pub fn get_quiz_stats(&self) -> Option<Value> {
        self.get_json_or_none(&self.url("/api/quiz/stats"))
    }

    pub fn get_quiz_leaderboard(&self) -> Option<Value> {
        self.get_json_or_none(&self.url("/api/quiz/leaderboard/all"))
    }

    /// A problem with question `question_id`. `language` is the language the question is in (one of the app's
    /// codes, "nl", "en", ...): the server keeps only those, so a country code ("NL") was stored as none.
    pub fn report_quiz_question(&self, question_id: i32, report_type: &str, description: &str, language: Option<&str>) -> Option<Value> {
        let body = Obj::new()
            .put("question_id", &question_id)
            .put("report_type", report_type)
            .put("description", description)
            .put("language", &language)
            .finish();
        self.post_json_or_none(&self.url("/api/quiz/report"), &body)
    }
}

/// `{value:F3}` of a float with a point: three decimals, halves away from zero as .NET rounds a number it prints.
fn fixed3(value: f32) -> String {
    // The float's own shortest digits, rounded as decimal text (not the binary value behind them)
    let text = wire::to_json(&value).unwrap_or_default();
    if text.contains('E') || !value.is_finite() {
        return format!("{:.3}", value as f64);
    }
    let (negative, digits) = match text.strip_prefix('-') {
        Some(rest) => (true, rest),
        None => (false, text.as_str()),
    };
    let (whole, fraction) = digits.split_once('.').unwrap_or((digits, ""));
    let mut thousandths: u128 = format!("{whole}{:0<3}", &fraction[..fraction.len().min(3)]).parse().unwrap_or(0);
    if fraction.as_bytes().get(3).is_some_and(|d| *d >= b'5') {
        thousandths += 1;
    }
    let sign = if negative && thousandths > 0 { "-" } else { "" };
    format!("{sign}{}.{:03}", thousandths / 1000, thousandths % 1000)
}

#[cfg(test)]
mod tests {
    use super::fixed3;

    #[test]
    fn three_decimals() {
        assert_eq!(fixed3(83.457), "83.457");
        assert_eq!(fixed3(83.4575), "83.458");
        assert_eq!(fixed3(83.0), "83.000");
        assert_eq!(fixed3(0.0005), "0.001");
        assert_eq!(fixed3(-1.2), "-1.200");
        assert_eq!(fixed3(99.9996), "100.000");
    }
}
