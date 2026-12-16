//! Port of `CornerPassUpload.cs`: the corner detection's passes to the server, as part of the sync. Saved since
//! March, never sent until 17 October 2026: the server's corner benchmarks and the per-corner summary of its
//! analysis read them. Only sessions already on the server; per session in the order driven, in batches, at most
//! `max_batches` a round (the first sync brings the whole backlog: 7,716 passes on the game PC). A batch the server
//! refuses (the session is gone there) is marked too, or it would be offered every sync; one that failed waits for
//! the next sync.

use super::client::PitCrewApiClient;
use super::client_sync::CornerUpload;
use super::dto::CornerPassData;
use super::host::{check, Cancel, Cancelled};

/// What this upload uses of `LocalTelemetryStore` (ported elsewhere, in `storage`).
pub trait CornerPassStore {
    /// `GetSessionsWithUnsyncedCornerPasses`: (local id, server id, track).
    fn get_sessions_with_unsynced_corner_passes(&mut self) -> Vec<(i32, i32, String)>;
    /// `GetUnsyncedCornerPasses`: at most `max` passes of a session with their local ids, in the order driven.
    fn get_unsynced_corner_passes(&mut self, session_id: i32, max: usize) -> Vec<(i32, CornerPassData)>;
    /// `MarkCornerPassesSynced`.
    fn mark_corner_passes_synced(&mut self, local_ids: &[i32]);
    /// `MarkAllCornerPassesSynced`.
    fn mark_all_corner_passes_synced(&mut self, session_id: i32);
}

pub struct CornerPassUpload;

impl CornerPassUpload {
    /// Sends what waits with `send` (the client's `send_corner_passes`); gives (passes, batches).
    pub fn run(
        store: &mut dyn CornerPassStore, mut send: impl FnMut(i32, &[CornerPassData]) -> CornerUpload, max_batches: i32,
        mut log: impl FnMut(&str), cancel: Cancel,
    ) -> Result<(i32, i32), Cancelled> {
        let (mut batches, mut passes) = (0, 0);
        for (local_id, server_id, track) in store.get_sessions_with_unsynced_corner_passes() {
            while batches < max_batches {
                let batch = store.get_unsynced_corner_passes(local_id, PitCrewApiClient::CORNER_BATCH_SIZE);
                if batch.is_empty() {
                    break;
                }
                batches += 1;
                check(cancel)?;
                let rows: Vec<CornerPassData> = batch.iter().map(|(_, pass)| pass.clone()).collect();
                let result = send(server_id, &rows);
                check(cancel)?;
                if result == CornerUpload::Failed {
                    log(&format!("  Corner passes of session {local_id} ({track}) not sent, next sync"));
                    return Ok((passes, batches));
                }
                let ids: Vec<i32> = batch.iter().map(|(id, _)| *id).collect();
                store.mark_corner_passes_synced(&ids);
                if result == CornerUpload::Refused {
                    log(&format!(
                        "  Corner passes of session {local_id} ({track}) refused by the server (server session {server_id}): not sent again"
                    ));
                    store.mark_all_corner_passes_synced(local_id);
                    break;
                }
                passes += batch.len() as i32;
            }
            if batches >= max_batches {
                break;
            }
        }
        if passes > 0 {
            log(&format!("Corner passes sent: {passes} in {batches} batches"));
        }
        Ok((passes, batches))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::AtomicBool;

    /// Sessions with their waiting passes.
    struct Store {
        sessions: Vec<(i32, i32, String, Vec<i32>)>,
        marked_all: Vec<i32>,
    }

    impl CornerPassStore for Store {
        fn get_sessions_with_unsynced_corner_passes(&mut self) -> Vec<(i32, i32, String)> {
            self.sessions.iter().filter(|s| !s.3.is_empty()).map(|s| (s.0, s.1, s.2.clone())).collect()
        }

        fn get_unsynced_corner_passes(&mut self, session_id: i32, max: usize) -> Vec<(i32, CornerPassData)> {
            let session = self.sessions.iter().find(|s| s.0 == session_id).unwrap();
            session.3.iter().take(max).map(|id| (*id, CornerPassData { corner_number: *id, ..Default::default() })).collect()
        }

        fn mark_corner_passes_synced(&mut self, local_ids: &[i32]) {
            for session in &mut self.sessions {
                session.3.retain(|id| !local_ids.contains(id));
            }
        }

        fn mark_all_corner_passes_synced(&mut self, session_id: i32) {
            self.marked_all.push(session_id);
            self.sessions.iter_mut().find(|s| s.0 == session_id).unwrap().3.clear();
        }
    }

    fn store() -> Store {
        Store {
            sessions: vec![
                (1, 101, "Spa".to_string(), (1..=1200).collect()),
                (2, 102, "Monza".to_string(), (2001..=2003).collect()),
                (3, 103, "Imola".to_string(), (3001..=3002).collect()),
            ],
            marked_all: Vec::new(),
        }
    }

    #[test]
    fn batches_of_500_in_the_order_driven() {
        let mut s = store();
        let mut sent: Vec<(i32, usize, i32)> = Vec::new();
        let mut lines = Vec::new();
        let result = CornerPassUpload::run(
            &mut s,
            |server, passes| {
                sent.push((server, passes.len(), passes[0].corner_number));
                CornerUpload::Sent
            },
            10,
            |line| lines.push(line.to_string()),
            None,
        );
        assert_eq!(result, Ok((1205, 5)));
        assert_eq!(sent, [(101, 500, 1), (101, 500, 501), (101, 200, 1001), (102, 3, 2001), (103, 2, 3001)]);
        assert_eq!(lines, ["Corner passes sent: 1205 in 5 batches"]);
    }

    #[test]
    fn the_round_stops_at_its_limit_a_refusal_marks_all_and_a_failure_waits() {
        let mut s = store();
        let result = CornerPassUpload::run(&mut s, |_, _| CornerUpload::Sent, 2, |_| {}, None);
        assert_eq!(result, Ok((1000, 2)));
        assert_eq!(s.sessions[0].3.len(), 200);
        assert_eq!(s.sessions[1].3.len(), 3);

        let mut s = store();
        let mut lines = Vec::new();
        let result = CornerPassUpload::run(
            &mut s,
            |server, _| if server == 101 { CornerUpload::Refused } else { CornerUpload::Failed },
            10,
            |line| lines.push(line.to_string()),
            None,
        );
        assert_eq!(result, Ok((0, 2)));
        assert_eq!(s.marked_all, [1]);
        assert!(s.sessions[0].3.is_empty());
        assert_eq!(s.sessions[1].3.len(), 3, "a failed batch stays");
        assert_eq!(
            lines,
            [
                "  Corner passes of session 1 (Spa) refused by the server (server session 101): not sent again",
                "  Corner passes of session 2 (Monza) not sent, next sync",
            ]
        );

        let mut s = store();
        let cancel = AtomicBool::new(true);
        assert_eq!(CornerPassUpload::run(&mut s, |_, _| CornerUpload::Sent, 10, |_| {}, Some(&cancel)), Err(Cancelled));
        assert_eq!(s.sessions[0].3.len(), 1200);
    }
}
