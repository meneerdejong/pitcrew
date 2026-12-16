use eframe::egui;
use pitcrew_services::phrases::L;
use std::{
    io,
    thread::{self, JoinHandle},
};

/// Only the two official games offered here can be sent to Steam. A launch opens the game menu.
#[derive(Clone, Copy)]
pub(super) enum Game {
    Ac,
    Ams2,
}
impl Game {
    fn name(self) -> &'static str {
        match self {
            Self::Ac => "Assetto Corsa",
            Self::Ams2 => "Automobilista 2",
        }
    }
    fn uri(self) -> &'static str {
        match self {
            Self::Ac => "steam://run/244210",
            Self::Ams2 => "steam://run/1066890",
        }
    }
}
#[derive(Default)]
pub(super) struct Launcher(Option<JoinHandle<io::Result<()>>>);
impl Launcher {
    pub fn ui(&mut self, ui: &mut egui::Ui, game: Game, recording: bool) {
        if ui
            .add_enabled(
                !recording && self.0.is_none(),
                egui::Button::new(L::get_args("ui.champ.launch_steam", &[game.name().into()])),
            )
            .clicked()
        {
            self.start(game, recording, open);
        }
    }
    fn start(
        &mut self,
        game: Game,
        recording: bool,
        open: impl FnOnce(&'static str) -> io::Result<()> + Send + 'static,
    ) {
        if !recording && self.0.is_none() {
            self.0 = Some(thread::spawn(move || open(game.uri())));
        }
    }
    pub fn poll(&mut self) -> Option<String> {
        if self.0.as_ref().is_some_and(|j| j.is_finished()) {
            return self
                .0
                .take()?
                .join()
                .unwrap_or_else(|_| Err(io::Error::other(L::get("ui.sync.cancelled"))))
                .err()
                .map(|e| e.to_string());
        }
        None
    }
}
#[cfg(not(windows))]
fn open(uri: &str) -> io::Result<()> {
    let status = std::process::Command::new("xdg-open").arg(uri).status()?;
    if status.success() {
        Ok(())
    } else {
        Err(io::Error::other(format!("Steam · {status}")))
    }
}
#[cfg(windows)]
fn open(uri: &str) -> io::Result<()> {
    // Use the registered Steam protocol handler, also for installations outside the default Steam folder.
    #[link(name = "shell32")]
    unsafe extern "system" {
        fn ShellExecuteW(
            parent: isize,
            verb: *const u16,
            file: *const u16,
            args: *const u16,
            dir: *const u16,
            show: i32,
        ) -> isize;
    }
    let file: Vec<_> = uri.encode_utf16().chain([0]).collect();
    let result = unsafe {
        ShellExecuteW(
            0,
            std::ptr::null(),
            file.as_ptr(),
            std::ptr::null(),
            std::ptr::null(),
            1,
        )
    };
    if result > 32 {
        Ok(())
    } else {
        Err(io::Error::from_raw_os_error(result as i32))
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn steam_buttons_dispatch_the_two_official_handlers_only_after_the_drive() {
        for (game, uri) in [
            (Game::Ac, "steam://run/244210"),
            (Game::Ams2, "steam://run/1066890"),
        ] {
            let mut l = Launcher::default();
            l.start(game, true, |_| panic!("while recording"));
            assert!(l.0.is_none());
            l.start(game, false, move |actual| {
                assert_eq!(actual, uri);
                Ok(())
            });
            l.0.take().unwrap().join().unwrap().unwrap();
        }
    }
}
