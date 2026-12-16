//! MainWindow.Games.cs. A running game with no data should explain how to
//! get connected. Do the filesystem inspection outside the telemetry loop.
use super::{Game, State, L};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

type Problem = Option<(u16, bool)>;

#[derive(Default)]
pub(crate) struct Hints {
    waiting: Option<(&'static str, Instant)>,
    shown: Vec<&'static str>,
    checking: Option<JoinHandle<State>>,
}

fn hint(game: &str, status: State, problem: Problem) -> (&'static str, Option<u16>) {
    if game == "Le Mans Ultimate" {
        return ("ui.game.lmu_no_telemetry", None);
    }
    if let Some((port, format)) = problem {
        if format {
            return ("ui.rally.hint_extradata", None);
        }
        return (
            if game == "BeamNG.drive" {
                "ui.beamng.hint_port"
            } else {
                "ui.rally.hint_port"
            },
            Some(port),
        );
    }
    let key = match (game, status) {
        ("BeamNG.drive", State::Ready) => "ui.beamng.hint_protocols",
        ("BeamNG.drive", _) => "ui.beamng.hint_install",
        ("DiRT Rally 2.0", State::WrongFormat) => "ui.rally.hint_extradata",
        (_, State::Ready) => "ui.rally.hint_restart",
        ("DiRT Rally 2.0", _) => "ui.rally.hint_dr2_off",
        _ => "ui.rally.hint_rbr_off",
    };
    (key, None)
}

impl Hints {
    pub fn tick(
        &mut self,
        now: Instant,
        game: Option<&'static str>,
        replay: bool,
        error: impl FnOnce() -> Problem,
    ) -> Option<String> {
        if self.waiting.map(|w| w.0) != game {
            self.checking = None;
            self.waiting = game.map(|name| (name, now));
        }
        let (game, since) = self.waiting?;
        let (delay, link) = match game {
            "Le Mans Ultimate" => (20, None),
            "Richard Burns Rally" => (30, Some(Game::Rbr)),
            "DiRT Rally 2.0" => (30, Some(Game::Dirt)),
            "BeamNG.drive" => (30, Some(Game::Beam)),
            _ => return None,
        };
        if self.shown.contains(&game) {
            return None;
        }
        let problem = error();
        if game == "Richard Burns Rally" && replay && problem.is_none() {
            self.waiting = None;
            self.checking = None;
            return None;
        }
        if now.duration_since(since) < Duration::from_secs(delay) {
            return None;
        }
        let state = if let Some(g) = link.filter(|_| problem.is_none()) {
            let check = self.checking.get_or_insert_with(|| {
                std::thread::spawn(move || {
                    let folder = crate::resources::data_root()
                        .ok()
                        .and_then(|root| super::chosen(&root, g));
                    super::discovery::detect(g, folder.as_deref()).state
                })
            });
            if !check.is_finished() {
                return None;
            }
            self.checking.take()?.join().ok()?
        } else {
            State::Missing
        };
        self.checking = None;
        self.shown.push(game);
        let (key, port) = hint(game, state, problem);
        Some(match port {
            Some(port) => L::get_args(key, &[i32::from(port).into()]),
            None => L::get(key),
        })
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn hints_wait_for_uninterrupted_silence_and_do_not_repeat() {
        let mut h = Hints::default();
        let start = Instant::now();
        let t = |n| start + Duration::from_secs(n);
        let lmu = Some("Le Mans Ultimate");
        assert!(h.tick(t(0), lmu, false, || None).is_none());
        assert!(h.tick(t(19), lmu, false, || None).is_none());
        h.tick(t(20), None, false, || None);
        h.tick(t(21), lmu, false, || None);
        assert!(h.tick(t(40), lmu, false, || None).is_none());
        assert!(h.tick(t(41), lmu, false, || None).is_some());
        assert!(h.tick(t(90), lmu, false, || None).is_none());
        let rbr = Some("Richard Burns Rally");
        h.tick(t(91), rbr, true, || None);
        assert!(h.tick(t(130), rbr, true, || None).is_none());
        assert!(h.tick(t(131), rbr, false, || Some((6777, false))).is_none());
        assert!(h.tick(t(161), rbr, false, || Some((6777, false))).is_some());
    }
    #[test]
    fn distinguishes_installation_packet_format_and_a_busy_port() {
        assert_eq!(
            hint(Game::Dirt.name(), State::Ready, Some((22000, false))),
            ("ui.rally.hint_port", Some(22000))
        );
        assert_eq!(
            hint(Game::Dirt.name(), State::Ready, Some((20777, true))).0,
            "ui.rally.hint_extradata"
        );
        assert_eq!(
            hint(Game::Beam.name(), State::Outdated, None).0,
            "ui.beamng.hint_install"
        );
        assert_eq!(
            hint(Game::Beam.name(), State::Ready, None).0,
            "ui.beamng.hint_protocols"
        );
        assert_eq!(
            hint(Game::Rbr.name(), State::Off, None).0,
            "ui.rally.hint_rbr_off"
        );
    }
}
