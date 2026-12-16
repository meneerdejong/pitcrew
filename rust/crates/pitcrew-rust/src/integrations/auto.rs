//! LinuxDesktopHost.CheckGameLinks and GameLinkAutoUpdate. One attempt per
//! process and game, with another check later if the game is still running.
use super::{chosen, discovery, links, Game, State, L};
use std::{
    path::Path,
    sync::{
        atomic::{AtomicBool, Ordering},
        mpsc, Arc,
    },
    time::{Duration, Instant},
};

const GAMES: [Game; 2] = [Game::Beam, Game::Ac];

#[derive(Default)]
pub(super) struct Checks {
    pending: Option<mpsc::Receiver<([bool; 2], Vec<String>)>>,
    tried: [bool; 2],
    next: Option<Instant>,
    allowed: Arc<AtomicBool>,
}

impl Drop for Checks {
    fn drop(&mut self) {
        self.allowed.store(false, Ordering::Release);
    }
}

impl Checks {
    pub fn busy(&self) -> bool {
        self.pending.is_some()
    }

    pub fn tick(&mut self, root: &Path, idle: bool) -> Vec<String> {
        self.allowed.store(idle, Ordering::Release);
        if let Some(rx) = &self.pending {
            match rx.try_recv() {
                Ok((tried, messages)) => {
                    self.tried = tried;
                    self.pending = None;
                    return messages;
                }
                Err(mpsc::TryRecvError::Disconnected) => self.pending = None,
                Err(mpsc::TryRecvError::Empty) => return Vec::new(),
            }
        }
        let now = Instant::now();
        if !idle || self.tried == [true; 2] || self.next.is_some_and(|t| t > now) {
            return Vec::new();
        }
        self.next = Some(now + Duration::from_secs(30));
        let root = root.to_path_buf();
        let (send, receive) = mpsc::sync_channel(1);
        self.pending = Some(receive);
        let mut tried = self.tried;
        let allowed = self.allowed.clone();
        std::thread::spawn(move || {
            let mut messages = Vec::new();
            for (i, game) in GAMES.into_iter().enumerate() {
                if tried[i] || !allowed.load(Ordering::Acquire) {
                    continue;
                }
                let info = discovery::detect(game, chosen(&root, game).as_deref());
                if info.state != State::Outdated {
                    continue;
                }
                let may_update = || allowed.load(Ordering::Acquire) && !game.running();
                if let Some(result) = links::upgrade(game, &info.paths, may_update) {
                    tried[i] = true;
                    let beam = game == Game::Beam;
                    messages.push(match result {
                        Ok(()) => L::get(if beam {
                            "ui.beamng.auto_updated"
                        } else {
                            "ui.ac.auto_updated"
                        }),
                        Err(e) => L::get_args(
                            if beam {
                                "ui.beamng.install_failed"
                            } else {
                                "ui.ac.install_failed"
                            },
                            &[e.to_string().into()],
                        ),
                    });
                }
            }
            let _ = send.send((tried, messages));
        });
        Vec::new()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn idle_checks_defer_when_busy_and_finish_once_per_game_without_open_settings() {
        let temp = tempfile::tempdir().unwrap();
        let mut checks = Checks::default();
        assert!(checks.tick(temp.path(), false).is_empty());
        assert!(!checks.busy() && checks.next.is_none());
        let (send, receive) = mpsc::sync_channel(1);
        checks.pending = Some(receive);
        send.send(([true, true], vec!["updated".into()])).unwrap();
        assert_eq!(checks.tick(temp.path(), true), ["updated"]);
        assert!(checks.tick(temp.path(), true).is_empty());
        assert!(!checks.busy() && checks.next.is_none());
    }
}
