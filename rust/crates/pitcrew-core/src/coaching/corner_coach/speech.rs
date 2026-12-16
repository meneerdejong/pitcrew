//! `CornerCoach.cs`, the sections "Speaking: not through the count-down" and "Room to speak".

use super::CornerCoach;
use crate::coaching::coach_messages::{CoachArg, CoachMessage, CoachMode, CornerCoachOutput};
use crate::coaching::session_trace::CoachSample;
use crate::coaching::track_corner_map::TrackTurn;

/// Lines of this priority and up are said when they come (the instruction before a count-down, a race call).
const SPEECH_ROOM_EXEMPT: i32 = 7;
/// While it has patience, a line does not start closer than this (s) before the next braking or turn-in point.
const SPEECH_ROOM_LEAST: f32 = 2.0;
/// A stretch this share of the best one still to come is good enough: no need to wait for the best.
const SPEECH_ROOM_BEST_SHARE: f32 = 0.85;
/// After this share of its life in the queue a line no longer waits for a good place.
const SPEECH_ROOM_PATIENCE: f32 = 0.6;
/// What Jack is going to work on has to be heard before the count-down for it starts: it waits a quarter of its life
/// for a good place, not most of it.
const SPEECH_ROOM_FOCUS_PATIENCE: f32 = 0.25;

/// How long a line may wait in the queue before it is no longer worth saying (s). Feedback on a corner 45 seconds (it
/// was 30, and said at once; now it may wait for the straight after a run of corners, and when it waited Jack names
/// the corner first); other lines a minute, or what they ask for themselves (the lap's overview, the car's limit and
/// what other drivers find hard are as true two minutes later, and can wait for the long straight).
fn speech_life(message: &CoachMessage) -> f32 {
    if message.topic == super::brake_talk::TOPIC {
        super::brake_talk::LIFE
    } else if message.topic == "tech-feedback" {
        45.0
    } else {
        60.0f32.max(message.max_delay)
    }
}

fn names_a_turn(message: &CoachMessage) -> bool {
    message.phrases.iter().any(|p| p.args.iter().any(|a| matches!(a, CoachArg::Turn(_))))
}

impl<O: CornerCoachOutput> CornerCoach<O> {
    pub(super) fn flush_speech(&mut self, s: &CoachSample) {
        let now = self.clock;
        let since = |coach: &Self, message: &CoachMessage| coach.pending_since.get(&message.id()).copied().unwrap_or(now);

        // Lapsed messages away: after a minute it is no news any more, feedback on a corner after half a one.
        let lapsed: Vec<i32> = self.pending.iter().filter(|m| now - since(self, m) > speech_life(m)).map(|m| m.id()).collect();
        for id in lapsed {
            let Some(at) = self.pending.iter().position(|m| m.id() == id) else {
                continue;
            };
            let m = self.pending.remove(at);
            self.out.log(&format!(
                "niet gezegd (te lang gewacht): {} {}",
                m.topic,
                m.phrases.iter().map(|p| p.key.as_str()).collect::<Vec<_>>().join(" ")
            ));
            if let Some(focus) = self.focus.as_mut().filter(|focus| focus.intro_id == m.id()) {
                focus.announced = true;
            }
        }
        if self.pending.is_empty() || self.cue_window || now < self.speech_busy_until {
            return;
        }

        // Another coach is talking (or stands in the queue): wait until it is quiet, then at once. At the back of the
        // queue Jack came 7 to 23 seconds late with "Same again. You braked 20 metres late", already at the next
        // corner (Spa, 1 October). Eight seconds at most: after that he joins the queue all the same (with the corner
        // to it), otherwise he is silent when the queue is stuck.
        let oldest = self.pending.iter().map(|m| since(self, m)).fold(f32::INFINITY, f32::min);
        if self.out.busy() && now - oldest < 8.0 {
            return;
        }

        // Do not start talking in the middle of a braking zone or a corner; that can wait for the next straight.
        if s.speed > 10.0 && (s.brake >= 0.30 || s.steering.abs() >= 0.20) {
            return;
        }

        let latest_u = self.trace.as_ref().map_or(f32::NAN, |trace| trace.latest_u());
        // After the count-down first the feedback on that corner, nothing in between.
        if self.plan.as_ref().is_some_and(|plan| plan.started && latest_u < plan.placement.seg_end + 10.0) {
            return;
        }

        // Highest priority first, of the same the one made first
        let mut ready: Vec<usize> = (0..self.pending.len()).filter(|&i| now - since(self, &self.pending[i]) >= self.pending[i].delay).collect();
        ready.sort_by(|&a, &b| {
            let (a, b) = (&self.pending[a], &self.pending[b]);
            b.priority.cmp(&a.priority).then(a.id().cmp(&b.id()))
        });
        if ready.is_empty() {
            return;
        }

        // Is the count-down coming? Then a sentence has to be said before it begins.
        let mut countdown_in = f32::INFINITY;
        if self.mode == CoachMode::Technique {
            if let (Some(plan), Some(_), Some(map)) = (self.plan.as_ref().filter(|plan| !plan.started), self.focus.as_ref(), self.map.as_ref()) {
                if let Some(first) = plan.items.iter().find(|i| !i.done).copied() {
                    let speed = s.speed.max(1.0);
                    let time_to = self.time_to(first.event_distance, map.normalize(latest_u), speed, latest_u, Some(&plan.placement));
                    let estimate = match self.focus.as_ref() {
                        Some(focus) => self.out.estimate(&focus.instruction),
                        None => 0.0,
                    };
                    countdown_in = time_to - first.lead - estimate - 0.5;
                }
            }
        }
        let before_countdown = |seconds: f32| !(countdown_in < seconds + 1.0 && countdown_in > -2.0);

        // The line to say: the one first in the queue when there is room for it (SpeechRoom). When there is not, a
        // line further back that has room goes first: a word of praise fits a short straight that the long line ahead
        // of it is waiting to outgrow, and waiting behind it, it would die in the queue.
        let mut next: Option<(usize, f32, f32)> = None;
        for (i, &index) in ready.iter().enumerate() {
            let candidate_waited = now - since(self, &self.pending[index]);
            // Has it taken a while, and does the text not name the corner? Then the corner comes in front ("Turn 17:
            // ..."): count that in.
            let named = self.pending[index].about.is_some() && candidate_waited > 4.0 && !names_a_turn(&self.pending[index]);
            let seconds = self.out.estimate(&self.pending[index]) + if named { 1.2 } else { 0.0 };
            if i == 0 && !before_countdown(seconds) {
                return; // the head of the queue waits for the count-down, and the rest with it
            }
            if !before_countdown(seconds) {
                continue;
            }
            if self.speech_room(&self.pending[index], seconds, candidate_waited, s) {
                next = Some((index, seconds, candidate_waited));
                break;
            }
        }
        let Some((index, mut duration, waited)) = next else {
            return;
        };

        let mut message = self.pending.remove(index);
        self.pending_since.remove(&message.id());
        if let Some(about) = message.about.clone().filter(|_| waited > 4.0 && !names_a_turn(&message)) {
            // A new message (the text of the old one is fixed already), in the same place in the queue.
            let mut named = CoachMessage::with(message.priority, message.topic.clone());
            named.max_delay = message.max_delay;
            named.push("cc_fb_about", vec![about.into()]);
            named.phrases.extend(message.phrases);
            message = named;
            duration = self.out.estimate(&message);
        }

        self.speech_busy_until = now + duration + 0.4;
        if let Some(focus) = self.focus.as_mut().filter(|focus| focus.intro_id == message.id()) {
            focus.announced = true;
        }
        self.out.say(&message);
    }

    // ═══════════════════════════════════════════════════════════════
    // Room to speak: a line on the straight it fits on (10 November 2026)
    // ═══════════════════════════════════════════════════════════════

    /// May this line start now? While it has patience: when it is over before the driver next has to work (brake, lift
    /// or turn in, from his best passes on the corner map), or when no better stretch is coming while it can still be
    /// said (a line too long for any straight starts where the most of it is heard in peace), and then not within two
    /// seconds of the next braking or turn-in point. After its patience it starts as it always did: whenever the
    /// driver is not on the brakes or turning at that moment (FlushSpeech), so a lap without a straight to speak of
    /// (Zandvoort: one run of corners from turn 1 to turn 11) loses no line it used to get.
    ///
    /// Before this Jack only held his tongue while the driver was on the brakes or turning at that moment. Replayed on
    /// eight of the owner's practices (10 November 2026): his lines take 11 seconds on average, 65 to 89% of them ran
    /// into a braking zone, and 23 to 54% of his speaking time was heard while the driver braked or turned.
    fn speech_room(&self, message: &CoachMessage, duration: f32, waited: f32, s: &CoachSample) -> bool {
        let (Some(map), Some(trace)) = (self.map.as_ref(), self.trace.as_ref()) else {
            return true;
        };
        if message.timed || message.priority >= SPEECH_ROOM_EXEMPT || map.provisional {
            return true;
        }
        let life = speech_life(message);
        let patience = (if message.topic == "tech-focus" { SPEECH_ROOM_FOCUS_PATIENCE } else { SPEECH_ROOM_PATIENCE }) * life;
        if waited >= patience {
            return true; // waited long enough: as before
        }
        let speed = s.speed.max(5.0);
        let here = map.normalize(trace.latest_u());
        // How far the line can still travel while it has patience, at the pace of the lap
        let pace = if self.lap_estimate > 0.0 { self.track_length / self.lap_estimate } else { speed };
        let (ahead, best_to_come) = self.metres_to_next_work(here, (patience - waited) * pace);
        if ahead == f32::INFINITY {
            return true;
        }
        if ahead < SPEECH_ROOM_LEAST * speed {
            return false;
        }
        if ahead >= (duration + 0.5) * speed {
            return true; // it fits
        }
        ahead >= SPEECH_ROOM_BEST_SHARE * best_to_come // nothing better comes in time
    }

    /// Metres from `lap_distance` to where the driver next has to work: the brake, lift or turn-in point of his best
    /// pass of the next corner (the corner's start without one); 0 inside a corner; infinity without corners. The
    /// second value: the longest stretch without such work that begins within `reach` metres from here (from a
    /// corner's end to the next point of work), 0 when none does.
    fn metres_to_next_work(&self, lap_distance: f32, reach: f32) -> (f32, f32) {
        let mut best_to_come = 0.0f32;
        let Some(map) = self.map.as_ref().filter(|map| !map.turns.is_empty()) else {
            return (f32::INFINITY, best_to_come);
        };
        let mut nearest = f32::INFINITY;
        let mut inside = false;
        let mut starts = vec![0.0f32; map.turns.len()];
        for (i, turn) in map.turns.iter().enumerate() {
            starts[i] = self.work_start(turn);
            if map.forward(starts[i], lap_distance) <= map.forward(starts[i], turn.end) {
                inside = true;
            }
            nearest = nearest.min(map.forward(lap_distance, starts[i]));
        }
        for (i, turn) in map.turns.iter().enumerate() {
            if map.forward(lap_distance, turn.end) > reach {
                continue; // this corner's end is not reached in time
            }
            // from this corner's end to the nearest point of work after it
            let mut quiet = f32::INFINITY;
            for (j, &start) in starts.iter().enumerate() {
                if j != i || map.turns.len() == 1 {
                    quiet = quiet.min(map.forward(turn.end, start));
                }
            }
            if quiet != f32::INFINITY {
                best_to_come = best_to_come.max(quiet);
            }
        }
        (if inside { 0.0 } else { nearest }, best_to_come)
    }

    /// Where the work for a corner begins: the earliest of the best pass's brake, lift and turn-in points, else the
    /// corner's start.
    fn work_start(&self, turn: &TrackTurn) -> f32 {
        let Some(map) = self.map.as_ref() else {
            return turn.start;
        };
        let (mut start, mut back) = (turn.start, map.forward(turn.start, turn.apex));
        let Some(best) = self.best.get(&turn.number) else {
            return start;
        };
        for point in [best.brake_point, best.lift_point, best.turn_in].into_iter().flatten() {
            let before = map.forward(point, turn.apex);
            if before > back && before < 600.0 {
                // further before the apex, within reason
                back = before;
                start = point;
            }
        }
        start
    }
}
