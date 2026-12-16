//! Native PaintBooth renderer. The same executable hosts either WebView2 or
//! WebKitGTK in a separate process with its own UI loop. The editor URL (including
//! its per-opening install capability) travels only down an inherited pipe.
use eframe::egui;
use pitcrew_services::phrases::L;
use raw_window_handle::{HasWindowHandle, RawWindowHandle};
use serde::{Deserialize, Serialize};
use std::{
    io::{self, BufRead, Write},
    path::PathBuf,
    process::{Child, Stdio},
    sync::mpsc,
    thread,
    time::{Duration, Instant},
};

#[cfg(target_os = "linux")]
mod linux;
#[cfg(windows)]
mod windows;

const RELOAD: &str = "window.__pitcrewSave ? window.__pitcrewSave(true) : location.reload()";
const FLUSH: &str =
    "window.__pitcrewSave ? window.__pitcrewSave(false) : document.title='PitCrew:Flushed'";
const FAILED: &str = "ui.paintbooth.renderer_error";

#[derive(Clone, Copy, PartialEq, Eq, Debug, Serialize, Deserialize)]
enum Placement {
    Hidden,
    Dock {
        x: i32,
        y: i32,
        width: i32,
        height: i32,
    },
    Window,
}

#[derive(Clone, Serialize, Deserialize)]
struct Boot {
    url: String,
    title: String,
    data: PathBuf,
    parent: u64,
    placement: Placement,
}

fn local_url(s: &str) -> Option<url::Url> {
    let url = url::Url::parse(s).ok()?;
    (url.scheme() == "http"
        && url.host_str() == Some("127.0.0.1")
        && url.port().is_some_and(|p| p >= 1024)
        && url.username().is_empty()
        && url.password().is_none())
    .then_some(url)
}

fn own_blob(boot: &Boot, url: &str) -> bool {
    url.strip_prefix("blob:")
        .is_some_and(|origin| boot.allows(origin))
}

impl Boot {
    fn allows(&self, destination: &str) -> bool {
        matches!((local_url(&self.url), local_url(destination)),(Some(a), Some(b)) if a.origin()==b.origin())
    }

    fn valid(&self) -> bool {
        self.data.is_absolute()
            && local_url(&self.url).is_some_and(|u| {
                u.path() == "/" && u.query_pairs().any(|(k, v)| k == "embedded" && v == "1")
            })
    }
}

#[derive(Serialize, Deserialize)]
enum Command {
    Place(Placement),
    Reload,
    Quit,
}

#[derive(Serialize, Deserialize)]
enum Event {
    Ready,
    Dock,
    Failed(String),
}

fn send<W: Write>(mut writer: W, value: &impl Serialize) -> io::Result<()> {
    let message = serde_json::to_vec(value)?;
    writer.write_all(&message)?;
    writer.write_all(b"\n")?;
    writer.flush()
}

fn emit(event: Event) {
    let _ = send(io::stdout().lock(), &event);
}

fn receive<T: serde::de::DeserializeOwned>(reader: &mut impl BufRead) -> Option<T> {
    use std::io::Read;
    let mut line = Vec::new();
    if reader.take(64 * 1024).read_until(b'\n', &mut line).ok()? == 0 || !line.ends_with(b"\n") {
        return None;
    }
    serde_json::from_slice(&line).ok()
}

pub(crate) fn helper() {
    let Some(boot) = receive::<Boot>(&mut io::stdin().lock()).filter(Boot::valid) else {
        return;
    };
    let (tx, rx) = mpsc::sync_channel(8);
    thread::spawn(move || {
        let mut input = io::stdin().lock();
        while let Some(cmd) = receive::<Command>(&mut input) {
            let quit = matches!(cmd, Command::Quit);
            if tx.send(cmd).is_err() || quit {
                return;
            }
        }
        // The parent closed its pipe. A hung native UI must not keep an old
        // profile open indefinitely if the dashboard itself crashed.
        drop(tx);
        thread::sleep(Duration::from_secs(8));
        std::process::exit(0);
    });
    #[cfg(target_os = "linux")]
    let result = linux::run(boot, rx);
    #[cfg(windows)]
    let result = windows::run(boot, rx);
    if let Err(key) = result {
        emit(Event::Failed(key));
    }
}

fn dock(rect: egui::Rect, ppp: f32) -> Placement {
    let r = rect * ppp;
    if !r.is_finite() || r.width() < 40. || r.height() < 40. {
        return Placement::Hidden;
    }
    let x = r.left().ceil() as i32;
    let y = r.top().ceil() as i32;
    Placement::Dock {
        x,
        y,
        width: r.right().floor() as i32 - x,
        height: r.bottom().floor() as i32 - y,
    }
}

pub(super) fn screen_rect(ui: &egui::Ui) -> egui::Rect {
    let to_screen = ui
        .ctx()
        .layer_transform_to_global(ui.layer_id())
        .unwrap_or_default();
    to_screen * ui.available_rect_before_wrap().intersect(ui.clip_rect())
}

pub(super) fn parent(frame: &eframe::Frame) -> u64 {
    match frame.window_handle().map(|h| h.as_raw()) {
        Ok(RawWindowHandle::Win32(w)) => w.hwnd.get() as u64,
        // Xlib uses C unsigned long, which is 32 bits on Windows.
        #[cfg(all(unix, target_pointer_width = "64"))]
        Ok(RawWindowHandle::Xlib(w)) => w.window,
        #[cfg(not(all(unix, target_pointer_width = "64")))]
        Ok(RawWindowHandle::Xlib(w)) => u64::from(w.window),
        Ok(RawWindowHandle::Xcb(w)) => u64::from(w.window.get()),
        _ => 0,
    }
}

struct Process {
    child: Option<Child>,
    tx: mpsc::SyncSender<Command>,
    rx: mpsc::Receiver<Event>,
    last: Placement,
    starting: Option<Instant>,
}

impl Process {
    fn spawn(boot: Boot, ctx: &egui::Context) -> io::Result<Self> {
        let mut cmd = std::process::Command::new(std::env::current_exe()?);
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            cmd.env_remove("WEBVIEW2_USER_DATA_FOLDER");
            cmd.creation_flags(0x08000000);
        }
        #[cfg(target_os = "linux")]
        {
            cmd.env("XDG_DATA_HOME", boot.data.join("Data"))
                .env("XDG_CACHE_HOME", boot.data.join("Cache"));
        }
        #[cfg(target_os = "linux")]
        if boot.parent != 0 {
            cmd.env("GDK_BACKEND", "x11").env("GDK_SCALE", "1");
        }
        let mut child = cmd
            .arg("--paint-host")
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .spawn()?;
        let mut out = child.stdin.take().unwrap();
        let mut input = io::BufReader::new(child.stdout.take().unwrap());
        let (tx, commands) = mpsc::sync_channel(4);
        let (events, rx) = mpsc::sync_channel(8);
        let last = boot.placement;
        thread::spawn(move || {
            if send(&mut out, &boot).is_err() {
                return;
            }
            while let Ok(command) = commands.recv() {
                if send(&mut out, &command).is_err() || matches!(command, Command::Quit) {
                    return;
                }
            }
            let _ = send(&mut out, &Command::Quit);
        });
        let ctx = ctx.clone();
        thread::spawn(move || {
            while let Some(event) = receive::<Event>(&mut input) {
                if events.send(event).is_err() {
                    return;
                }
                ctx.request_repaint();
            }
            drop(events);
            ctx.request_repaint();
        });
        Ok(Self {
            child: Some(child),
            tx,
            rx,
            last,
            starting: Some(Instant::now()),
        })
    }
}

impl Drop for Process {
    fn drop(&mut self) {
        if let Some(mut child) = self.child.take() {
            // The sender is dropped with the struct. Never wait for a browser
            // process, driver or renderer on the desktop or recording threads.
            thread::spawn(move || {
                for _ in 0..200 {
                    if matches!(child.try_wait(), Ok(Some(_))) {
                        return;
                    }
                    thread::sleep(Duration::from_millis(40));
                }
                let _ = child.kill();
                let _ = child.wait();
            });
        }
    }
}

#[derive(Default)]
pub(super) struct Surface {
    process: Option<Process>,
    pub rect: Option<egui::Rect>,
    pub error: Option<String>,
    pub separate: bool,
    pub window_only: bool,
    closing: Option<Instant>,
}

impl Surface {
    /// A docked native child loses its graphics context as soon as the root
    /// window is destroyed. Keep that parent alive during the final commit.
    pub fn finishing(&mut self, ctx: &egui::Context) -> bool {
        let requested = ctx.input(|i| i.viewport().close_requested());
        if !requested && self.closing.is_none() {
            return false;
        }
        let started = *self.closing.get_or_insert_with(Instant::now);
        if let Some(p) = &mut self.process {
            // The sender exits after forwarding Quit. A full command queue
            // gets another chance on the next frame, without blocking the HUD.
            let _ = p.tx.try_send(Command::Quit);
            if started.elapsed() < Duration::from_secs(7)
                && p.child
                    .as_mut()
                    .is_some_and(|c| matches!(c.try_wait(), Ok(None)))
            {
                if requested {
                    ctx.send_viewport_cmd(egui::ViewportCommand::CancelClose);
                }
                ctx.request_repaint_after(Duration::from_millis(40));
                return true;
            }
        }
        self.process = None;
        // A Close command arrives as a viewport event on a later frame.
        // Never start a new renderer in the intervening frames.
        if !requested {
            ctx.send_viewport_cmd(egui::ViewportCommand::Close);
        }
        true
    }

    pub fn loading(&self) -> bool {
        self.process.as_ref().is_none_or(|p| p.starting.is_some()) && self.error.is_none()
    }
    pub fn reload(&mut self) {
        self.error = None;
        if let Some(p) = &mut self.process {
            if p.tx.try_send(Command::Reload).is_ok() {
                p.starting = Some(Instant::now());
            } else {
                self.process = None;
            }
        }
    }

    pub fn update(&mut self, ctx: &egui::Context, parent: u64, url: &str, data: PathBuf) {
        if parent == 0 && !self.window_only && self.rect.is_some() {
            self.separate = true;
        }
        self.window_only = parent == 0;
        if self.error.is_some() {
            self.rect = None;
            return;
        }
        let result = self.tick(ctx, parent, url, data);
        if let Err(key) = result {
            self.process = None;
            self.error = Some(key);
            self.separate = false;
            ctx.request_repaint();
        }
    }

    fn tick(
        &mut self,
        ctx: &egui::Context,
        parent: u64,
        url: &str,
        data: PathBuf,
    ) -> Result<(), String> {
        let rect = self.rect.take();
        if let Some(p) = &mut self.process {
            for _ in 0..8 {
                match p.rx.try_recv() {
                    Ok(Event::Ready) => {
                        p.starting = None;
                    }
                    Ok(Event::Dock) => {
                        self.separate = false;
                        p.last = Placement::Hidden;
                        ctx.request_repaint();
                    }
                    Ok(Event::Failed(key)) => return Err(key),
                    Err(mpsc::TryRecvError::Disconnected) => return Err(FAILED.into()),
                    Err(mpsc::TryRecvError::Empty) => break,
                }
            }
        }
        let next = if self.separate {
            Placement::Window
        } else if parent == 0 || ctx.input(|i| i.viewport().minimized == Some(true)) {
            Placement::Hidden
        } else {
            rect.map_or(Placement::Hidden, |r| dock(r, ctx.pixels_per_point()))
        };
        if let Some(p) = &mut self.process {
            if p.last != next {
                match p.tx.try_send(Command::Place(next)) {
                    Ok(()) => {
                        // A hidden webview can defer loading until it is visible again.
                        if p.last == Placement::Hidden && p.starting.is_some() {
                            p.starting = Some(Instant::now());
                        }
                        p.last = next;
                    }
                    Err(mpsc::TrySendError::Full(_)) => {
                        ctx.request_repaint_after(Duration::from_millis(25))
                    }
                    Err(_) => return Err(FAILED.into()),
                }
            }
            if let Some(start) = p.starting.filter(|_| next != Placement::Hidden) {
                if start.elapsed() > Duration::from_secs(75) {
                    return Err(FAILED.into());
                }
                ctx.request_repaint_after(Duration::from_millis(250));
            }
        } else if next != Placement::Hidden {
            let mut url = local_url(url).ok_or(FAILED)?;
            url.query_pairs_mut().append_pair("embedded", "1");
            let boot = Boot {
                url: url.into(),
                title: L::get("x.paintbooth"),
                data,
                parent,
                placement: next,
            };
            self.process = Some(Process::spawn(boot, ctx).map_err(|_| FAILED)?);
            ctx.request_repaint_after(Duration::from_millis(250));
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_a_blob_from_this_editor_can_be_downloaded() {
        let boot = Boot {
            url: "http://127.0.0.1:3167/?embedded=1".into(),
            data: std::env::temp_dir(),
            title: String::new(),
            parent: 0,
            placement: Placement::Hidden,
        };
        assert!(own_blob(
            &boot,
            "blob:http://127.0.0.1:3167/2b4495a9-a814-477a-a6c1-3a77f37f8a09"
        ));
        for other in [
            "http://127.0.0.1:3167/report",
            "blob:http://127.0.0.1:3168/image",
            "blob:https://example.org/file",
            "blob:null/image",
            "data:text/plain,test",
            "file:///tmp/test",
        ] {
            assert!(!own_blob(&boot, other));
        }
    }

    #[test]
    fn only_the_pinned_loopback_origin_can_navigate() {
        let b = Boot {
            url: "http://127.0.0.1:3495/?nolib&embedded=1".into(),
            title: String::new(),
            data: std::env::temp_dir(),
            parent: 0,
            placement: Placement::Window,
        };
        assert!(b.valid());
        assert!(b.allows("http://127.0.0.1:3495/index.html"));
        for other in [
            "http://localhost:3495/",
            "https://127.0.0.1:3495/",
            "http://127.0.0.1:3496/",
            "http://name@127.0.0.1:3495/",
            "http://127.0.0.1:3495.host/",
            "data:text/html,test",
            "file:///tmp/test",
            "http://127.0.0.1:3495.example.org/",
        ] {
            assert!(!b.allows(other));
        }
    }
    #[test]
    fn clipped_scaled_coordinates_stay_inside_the_dashboard_and_hide_empty_views() {
        assert_eq!(
            dock(
                egui::Rect::from_min_max(egui::pos2(10.2, 21.5), egui::pos2(310.8, 201.1)),
                1.5
            ),
            Placement::Dock {
                x: 16,
                y: 33,
                width: 450,
                height: 268
            }
        );
        assert_eq!(dock(egui::Rect::NOTHING, 1.), Placement::Hidden);
    }
    #[test]
    fn frame_messages_are_bounded_and_do_not_mix() {
        let mut wire = Vec::new();
        send(&mut wire, &Command::Place(Placement::Window)).unwrap();
        send(&mut wire, &Command::Quit).unwrap();
        let mut input = wire.as_slice();
        assert!(matches!(
            receive::<Command>(&mut input),
            Some(Command::Place(Placement::Window))
        ));
        assert!(matches!(
            receive::<Command>(&mut input),
            Some(Command::Quit)
        ));
        assert!(receive::<Command>(&mut &b"\"Quit\""[..]).is_none());
    }
}
