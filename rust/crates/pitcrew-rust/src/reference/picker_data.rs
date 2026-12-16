use super::*;
use pitcrew_services::api::SetupCapabilityAuth;
use serde_json::Value;

pub(super) enum ResultPage {
    Drivers(Vec<(i32, String)>),
    Profile(Profile),
    Report(Report),
    Selected(Rival, Option<Arc<LapTrace>>),
}
fn positive(v: &Value) -> Option<f32> {
    let n = v
        .as_f64()
        .map(|n| n as f32)
        .or_else(|| v.as_str()?.parse().ok())?;
    (n.is_finite() && n > 0.).then_some(n)
}
fn number(v: &Value) -> Option<i32> {
    v.as_i64()
        .and_then(|n| n.try_into().ok())
        .or_else(|| v.as_str()?.parse().ok())
}

pub(super) fn drivers(profiles: &Value, me: i32, name: String) -> Vec<(i32, String)> {
    let mut list = vec![(me, name)];
    for row in profiles["profiles"].as_array().into_iter().flatten() {
        if let (Some(id), Some(label)) = (number(&row["id"]), row["username"].as_str()) {
            if id > 0 && id != me && !label.trim().is_empty() {
                list.push((id, label.into()));
            }
        }
    }
    list
}

pub(super) struct Stats {
    pub level: String,
    pub class: String,
    pub rating: String,
    pub completed: i32,
    pub xp: i32,
    pub laps: i32,
}

pub(super) struct Profile {
    pub name: String,
    pub stats: Option<Stats>,
    pub hidden: bool,
    pub sessions: Vec<(Rival, i32)>,
}

pub(super) struct Report {
    pub rival: Rival,
    pub advice: String,
}

fn current(api: &PitCrewApiClient, viewer: &Arc<SetupCapabilityAuth>) -> bool {
    api.capability_auth()
        .is_some_and(|auth| Arc::ptr_eq(&auth, viewer))
        && api.base_url().trim_end_matches('/') == viewer.base_url
}

// The directory does not filter statistics by visibility. Use only the detail
// endpoint for the selected driver, and respect session visibility separately.
pub(super) fn profile(
    api: &PitCrewApiClient,
    viewer: &Arc<SetupCapabilityAuth>,
    user: i32,
    name: &str,
) -> Option<ResultPage> {
    if !current(api, viewer) {
        return None;
    }
    let profile = api.community_profile_as(user, viewer);
    let mut stats = None;
    if let Some(card) = profile.as_ref().and_then(|v| v.get("profile")) {
        if card.get("id").is_some_and(|id| number(id) != Some(user)) {
            return None;
        }
        let text = |key: &str| match &card[key] {
            Value::String(s) => s.clone(),
            Value::Number(n) => n.to_string(),
            _ => String::new(),
        };
        let level = text("xp_level");
        if !level.is_empty() {
            stats = Some(Stats {
                level,
                class: text("safety_class"),
                rating: text("safety_rating")
                    .parse::<f64>()
                    .ok()
                    .filter(|n| n.is_finite())
                    .map(|n| format!("{n:.2}"))
                    .unwrap_or_else(|| "—".into()),
                completed: number(&card["sessions_completed"]).unwrap_or_default(),
                xp: number(&card["total_xp"]).unwrap_or_default(),
                laps: number(&card["total_laps"]).unwrap_or_default(),
            });
        }
    }
    if !current(api, viewer) {
        return None;
    }
    let json = api.get_community_user_sessions_for_profile(user, viewer)?;
    let hidden = json["hidden"] == true;
    let rows = if hidden {
        Vec::new()
    } else {
        sessions(&json, user, name)?
    };
    current(api, viewer).then_some(ResultPage::Profile(Profile {
        name: name.into(),
        stats,
        hidden,
        sessions: rows,
    }))
}

fn sessions(json: &Value, user: i32, name: &str) -> Option<Vec<(Rival, i32)>> {
    let rows = json["sessions"]
        .as_array()?
        .iter()
        .filter_map(|row| {
            let session = number(&row["id"]).filter(|n| *n > 0)?;
            let text = |key: &str| row[key].as_str().unwrap_or_default().to_owned();
            Some((
                Rival {
                    name: name.into(),
                    user,
                    session,
                    track: text("track_name"),
                    car: text("car_name"),
                    best: positive(&row["best_lap_time"]).unwrap_or_default(),
                },
                number(&row["total_laps"]).unwrap_or_default(),
            ))
        })
        .collect();
    Some(rows)
}

fn best(report: &Value) -> Option<f32> {
    report["laps"]
        .as_array()
        .into_iter()
        .flatten()
        .filter(|row| {
            !matches!(row.get("valid"), Some(Value::Bool(false)))
                && number(&row["valid"]) != Some(0)
        })
        .filter_map(|row| positive(&row["lap_time"]))
        .min_by(f32::total_cmp)
        .or_else(|| positive(&report["session"]["best_lap_time"]))
}

pub(super) fn report(
    api: &PitCrewApiClient,
    viewer: &Arc<SetupCapabilityAuth>,
    mut rival: Rival,
) -> Option<ResultPage> {
    if !current(api, viewer) {
        return None;
    }
    let report = api.community_report_as(rival.user, rival.session, viewer)?;
    let meta = &report["session"];
    if !current(api, viewer)
        || report["hidden"] == true
        || meta
            .get("user_id")
            .is_some_and(|n| number(n) != Some(rival.user))
        || meta
            .get("id")
            .is_some_and(|n| number(n) != Some(rival.session))
    {
        return None;
    }
    // The session summary is MIN(lap_time), which may include invalid laps.
    if report["laps"].as_array().is_some_and(|v| !v.is_empty()) || rival.best <= 0. {
        rival.best = best(&report).unwrap_or_default();
    }
    let advice = report["advice"]
        .as_str()
        .unwrap_or_default()
        .trim()
        .replace("\r\n", "\n");
    Some(ResultPage::Report(Report { rival, advice }))
}

pub(super) fn select(
    api: &PitCrewApiClient,
    viewer: &Arc<SetupCapabilityAuth>,
    mut r: Rival,
    from_report: bool,
) -> Option<ResultPage> {
    if r.best <= 0. && !from_report {
        if let Some(ResultPage::Report(page)) = report(api, viewer, r.clone()) {
            r = page.rival;
        }
    }
    if !current(api, viewer) {
        return None;
    }
    let trace = api
        .community_best_trace_as(r.user, r.session, viewer)
        .and_then(|json| parse_trace(&json, 0.))
        .map(Arc::new);
    if let Some(t) = &trace {
        r.best = t.lap_time();
    }
    current(api, viewer).then_some(ResultPage::Selected(r, trace))
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn own_sessions_stay_first_even_when_not_listed() {
        for profiles in [
            json!({"profiles":[{"id":2,"username":"peer"},{"id":1,"username":"old"}]}),
            json!({"profiles":[{"id":2,"username":"peer"}]}),
        ] {
            assert_eq!(
                drivers(&profiles, 1, "user".into()),
                vec![(1, "user".into()), (2, "peer".into())]
            );
        }
    }
    #[test]
    fn public_profile_report_and_selection_keep_only_permitted_details() {
        let api = PitCrewApiClient::new();
        let server = crate::profile_sync::test_server::TestServer::start();
        api.set_base_url(&server.url());
        server.push(
            200,
            r#"{"user_id":42,"username":"viewer","token":"test-only"}"#,
        );
        assert!(api.login("viewer", "test", None).success);
        let auth = api.capability_auth().unwrap();
        server.take();

        server.push(200, r#"{"profile":{"id":5,"username":"Rival","xp_level":"Pro","safety_class":"A","safety_rating":4.2,"sessions_completed":3,"total_laps":40,"total_xp":900}}"#);
        server.push(200, r#"{"sessions":[{"id":77,"track_name":"Spa","car_name":"GT3","total_laps":9,"best_lap_time":95}]}"#);
        let ResultPage::Profile(page) = profile(&api, &auth, 5, "Rival").unwrap() else {
            panic!()
        };
        let stats = page.stats.unwrap();
        assert_eq!(stats.level, "Pro");
        assert_eq!(stats.rating, "4.20");
        assert_eq!((stats.completed, stats.laps, stats.xp), (3, 40, 900));
        let rival = page.sessions[0].0.clone();
        server.push(200,r#"{"session":{"id":77,"user_id":5},"laps":[{"lap_time":95,"valid":false},{"lap_time":121.5},{"lap_time":120.25}],"advice":"Fred: Good.\r\n\r\nEd: Better."}"#);
        let ResultPage::Report(view) = report(&api, &auth, rival.clone()).unwrap() else {
            panic!()
        };
        assert_eq!(view.rival.best, 120.25);
        assert_eq!(view.advice, "Fred: Good.\n\nEd: Better.");
        server.push(404, "{}");
        let ResultPage::Selected(chosen, None) = select(&api, &auth, view.rival, true).unwrap()
        else {
            panic!()
        };
        assert_eq!(chosen.best, 120.25);
        assert_eq!(chosen.track, "Spa");
        let calls = server.take();
        assert_eq!(calls.len(), 4);
        assert_eq!(calls[0].target, "/api/community/profile/5");
        assert_eq!(calls[1].target, "/api/community/profile/5/sessions");
        assert_eq!(
            calls[2].target,
            "/api/community/profile/5/session/77/report"
        );
        assert_eq!(
            calls[3].target,
            "/api/community/profile/5/session/77/lap-trace?lap=best"
        );

        server.push(200, r#"{"profile":{"id":5,"username":"Rival"}}"#);
        server.push(200, r#"{"hidden":true,"sessions":[{"id":55}]}"#);
        let ResultPage::Profile(hidden) = profile(&api, &auth, 5, "Rival").unwrap() else {
            panic!()
        };
        assert!(hidden.stats.is_none() && hidden.hidden && hidden.sessions.is_empty());
        server.push(
            200,
            r#"{"session":{"id":78,"user_id":5},"advice":"wrong report"}"#,
        );
        assert!(report(&api, &auth, rival).is_none());
        server.take();
        api.set_base_url("http://127.0.0.1:1");
        assert!(profile(&api, &auth, 5, "Rival").is_none());
        assert!(server.take().is_empty());
    }
    #[test]
    fn session_without_cached_time_uses_report_or_trace() {
        let api = PitCrewApiClient::new();
        let server = crate::profile_sync::test_server::TestServer::start();
        api.set_base_url(&server.url());
        server.push(
            200,
            r#"{"user_id":42,"username":"test","token":"test-only"}"#,
        );
        assert!(api.login("test", "test", None).success);
        server.take();
        let list = sessions(
            &json!({"sessions":[{"id":77,"total_laps":3,"track_name":"Ring"}]}),
            42,
            "test",
        )
        .unwrap();
        assert_eq!(list[0].1, 3);
        server.push(200,r#"{"laps":[{"lap_time":20,"valid":false},{"lap_time":"34.4"},{"lap_time":33,"valid":1}]}"#);
        server.push(404, "{}");
        let ResultPage::Selected(r, trace) = select(
            &api,
            &api.capability_auth().unwrap(),
            list[0].0.clone(),
            false,
        )
        .unwrap() else {
            panic!()
        };
        assert_eq!(r.best, 33.);
        assert!(trace.is_none());
        let requests = server.take();
        assert_eq!(
            requests[0].target,
            "/api/community/profile/42/session/77/report"
        );
        assert_eq!(
            requests[1].target,
            "/api/community/profile/42/session/77/lap-trace?lap=best"
        );
        assert!(best(&json!({"laps":[{"lap_time":-1}]})).is_none());
    }
}
