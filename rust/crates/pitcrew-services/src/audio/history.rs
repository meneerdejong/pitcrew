//! Context for voice notes, including timed clips mixed outside the speech queue.
use super::{Content, Line, Speech};
use crate::phrases::corner_coach_voice::CueStart;
use crate::storage::dotnet::DateTime;
use std::collections::VecDeque;
use std::sync::Arc;
use std::time::{Duration, Instant};

#[derive(Clone, Debug)]
pub struct SpokenLine {
    pub coach: String,
    pub text: String,
    pub at: String,
    pub seconds_before: f64,
}

struct Entry {
    queued: Instant,
    played: Instant,
    at: String,
    text: String,
    coach: String,
}

pub(super) const LIMIT: usize = 12;

struct Pending {
    start: Arc<CueStart>,
    coach: String,
    text: String,
}

#[derive(Default)]
pub(super) struct History {
    lines: VecDeque<Entry>,
    cues: VecDeque<Pending>,
}

impl History {
    pub(super) fn watch_cue(&mut self, coach: &str, text: &str) -> Option<Arc<CueStart>> {
        if text.trim().is_empty() || !matches!(coach, "Jack" | "Carlo" | "Fred") {
            return None;
        }
        self.collect_cues();
        if self.cues.len() >= LIMIT {
            return None;
        }
        let start = Arc::new(CueStart::new());
        self.cues.push_back(Pending {
            start: start.clone(),
            coach: coach.to_owned(),
            text: text.to_owned(),
        });
        Some(start)
    }

    /// The audio callback only writes an atomic offset. Collect here when
    /// reading history or queuing the next cue. A cancelled clip drops its
    /// reference without setting a start time.
    fn collect_cues(&mut self) {
        for _ in 0..self.cues.len() {
            let cue = self.cues.pop_front().unwrap();
            let active = Arc::strong_count(&cue.start) > 1;
            if let Some(played) = cue.start.played() {
                let at = DateTime::utc_now()
                    .add_seconds(-played.elapsed().as_secs_f64())
                    .to_o();
                self.insert(Entry {
                    queued: cue.start.queued,
                    played,
                    at,
                    text: cue.text,
                    coach: cue.coach,
                });
            } else if active {
                self.cues.push_back(cue);
            }
        }
    }

    pub(super) fn started(&mut self, line: &Line, now: Instant) {
        let text = match &line.content {
            Content::Text(text) | Content::Recording(_, text) => text,
            Content::Preview(..) | Content::Audio(_) => return,
        };
        if text.trim().is_empty() || !matches!(line.voice.as_str(), "Jack" | "Carlo" | "Fred") {
            return;
        }
        self.insert(Entry {
            queued: line.queued,
            played: now,
            at: pitcrew_core::championship::dotnet::utc_now_iso(),
            text: text.clone(),
            coach: line.voice.clone(),
        });
    }

    // Clips may be collected after later speech. Keep playback order and
    // retain only the last occurrence of a repeated line within one minute.
    fn insert(&mut self, line: Entry) {
        let minute = Duration::from_secs(60);
        if self.lines.iter().any(|e| {
            e.text == line.text
                && e.played > line.played
                && e.played.duration_since(line.played) < minute
        }) {
            return;
        }
        let newest = self
            .lines
            .back()
            .map_or(line.played, |e| e.played.max(line.played));
        self.lines.retain(|e| {
            newest.duration_since(e.played) < Duration::from_secs(90)
                && (e.text != line.text
                    || e.played > line.played
                    || line.played.duration_since(e.played) >= minute)
        });
        let i = self
            .lines
            .partition_point(|entry| entry.played <= line.played);
        self.lines.insert(i, line);
        if self.lines.len() > LIMIT {
            self.lines.pop_front();
        }
    }

    fn recent(&mut self, since: Instant, now: Instant) -> Vec<SpokenLine> {
        self.collect_cues();
        let mut result: Vec<_> = self
            .lines
            .iter()
            .rev()
            .filter(|e| {
                e.queued >= since
                    && now.saturating_duration_since(e.played) < Duration::from_secs(90)
            })
            .take(6)
            .map(|e| SpokenLine {
                coach: e.coach.clone(),
                text: e.text.clone(),
                at: e.at.clone(),
                seconds_before: (now.saturating_duration_since(e.played).as_secs_f64() * 10.)
                    .round()
                    / 10.,
            })
            .collect();
        result.reverse();
        result
    }
}

impl Speech {
    /// Use the start of the active session as the cutoff. This also excludes
    /// speech still in the queue when the driver or simulator changed.
    pub fn recent_lines(&self, since: Instant) -> Vec<SpokenLine> {
        self.history.lock().unwrap().recent(since, Instant::now())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        audio::{playback::Playback, Priority},
        engine::stand_ins::TtsService,
    };
    use std::{path::Path, sync::atomic::AtomicBool};

    #[test]
    fn bounded_cues_are_merged_with_speech_in_playback_order() {
        let mut history = History::default();
        let start = Instant::now();
        let markers = (0..LIMIT)
            .map(|i| history.watch_cue("Jack", &format!("Turn {i}")).unwrap())
            .collect::<Vec<_>>();
        assert!(history.watch_cue("Jack", "overflow").is_none());
        assert!(history.recent(start, Instant::now()).is_empty());
        let now = Instant::now();
        markers[1].mark(now);
        markers[2].mark(now + Duration::from_secs(2));
        markers[3].mark(now + Duration::from_secs(3));
        drop(markers);
        let line = Line {
            voice: "Carlo".into(),
            content: Content::Text("Turn 1".into()),
            priority: Priority::Ordinary,
            queued: now,
            max_wait: Duration::from_secs(2),
            speed: 1.,
        };
        history.started(&line, now + Duration::from_secs(1));
        let recent = history.recent(start, now + Duration::from_secs(4));
        assert_eq!(
            recent
                .iter()
                .map(|l| (l.coach.as_str(), l.text.as_str(), l.seconds_before))
                .collect::<Vec<_>>(),
            [
                ("Carlo", "Turn 1", 3.),
                ("Jack", "Turn 2", 2.),
                ("Jack", "Turn 3", 1.)
            ]
        );
        assert!(history.cues.is_empty());
        assert!(history.watch_cue("Jack", "").is_none());
        assert!(history.watch_cue("Community", "secret").is_none());
        assert!(history.watch_cue("Jack", "new").is_some());
    }

    #[test]
    fn history_expires_and_moves_resumed_lines_to_the_end() {
        let mut history = History::default();
        let start = Instant::now();
        let mut line = Line {
            voice: "Jack".into(),
            content: Content::Text(String::new()),
            priority: Priority::Ordinary,
            queued: start,
            max_wait: Duration::from_secs(2),
            speed: 1.,
        };
        for n in 1..=8 {
            line.content = Content::Text(format!("Turn {n}"));
            history.started(&line, start + Duration::from_secs(n));
        }
        line.content = Content::Text("Turn 4".into());
        history.started(&line, start + Duration::from_secs(9));
        let recent = history.recent(start, start + Duration::from_millis(10555));
        assert_eq!(recent.len(), 6);
        assert_eq!(recent[0].text, "Turn 3");
        assert_eq!(recent[1].text, "Turn 5");
        assert_eq!(recent[5].text, "Turn 4");
        assert_eq!(recent[5].seconds_before, 1.6);
        assert!(history
            .recent(
                start + Duration::from_secs(1),
                start + Duration::from_secs(10)
            )
            .is_empty());
        assert!(history
            .recent(start, start + Duration::from_secs(99))
            .is_empty());
    }

    struct Output;
    impl Playback for Output {
        fn play(
            &self,
            wav: &[u8],
            _: f32,
            _: &AtomicBool,
            started: &mut dyn FnMut(),
        ) -> Result<(), String> {
            if wav == b"error" {
                return Err("unavailable".into());
            }
            if wav == b"signal" {
                started();
            }
            Ok(())
        }
    }

    #[test]
    fn only_a_pack_recording_that_reached_the_output_supplies_note_context() {
        let dir = tempfile::tempdir().unwrap();
        let audio = dir.path().join("pack.wav");
        let silent = dir.path().join("silent.wav");
        let error = dir.path().join("error.wav");
        std::fs::write(&audio, b"signal").unwrap();
        std::fs::write(&silent, b"silent").unwrap();
        std::fs::write(&error, b"error").unwrap();
        let speech = Speech::with_output(Path::new(""), "en", false, Box::new(Output)).unwrap();
        let since = Instant::now();
        speech.preview("test", "Carlo", "en", Some(&audio));
        speech.speak_pack_line(&silent, "Jack", "silent");
        speech.speak_pack_line(&error, "Fred", "failed");
        speech.speak_pack_line(&audio, "Community", "private");
        speech.speak_pack_line(&audio, "Jack", "Brake now");
        let (q, timeout) = speech
            .queue
            .1
            .wait_timeout_while(
                speech.queue.0.lock().unwrap(),
                Duration::from_secs(2),
                |q| q.current.is_some() || !q.lines.is_empty(),
            )
            .unwrap();
        assert!(!timeout.timed_out());
        drop(q);
        let recent = speech.recent_lines(since);
        assert_eq!(recent.len(), 1);
        assert_eq!(recent[0].text, "Brake now");
        assert_eq!(recent[0].coach, "Jack");
        assert!(!recent[0].at.is_empty());
    }
}
