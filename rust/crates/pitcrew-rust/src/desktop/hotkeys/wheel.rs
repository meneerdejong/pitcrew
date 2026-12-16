use eframe::egui;
use pitcrew_services::phrases::L;
use serde::{Deserialize, Serialize};
use std::{
    collections::{BTreeMap, BTreeSet},
    time::{Duration, Instant},
};
#[cfg(target_os = "linux")]
#[path = "wheel/linux.rs"]
mod platform;
#[cfg(windows)]
#[path = "wheel/windows.rs"]
mod platform;

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq, Eq, PartialOrd, Ord)]
pub(super) struct Device {
    pub id: String,
    pub name: String,
}
#[derive(Clone, Serialize, Deserialize)]
pub(super) struct Binding {
    device: Device,
    button: u16,
}
impl Binding {
    fn label(&self) -> String {
        let code = platform::label(&self.device, self.button);
        format!(
            "{} · {}",
            self.device.name,
            L::get("ui.ptt.button").replace("{0}", &code.to_string())
        )
    }
}
struct Source {
    reader: Option<platform::Reader>,
    retry: Instant,
    down: BTreeSet<u16>,
    blocked: BTreeSet<u16>,
    pulse: BTreeSet<u16>,
}
impl Source {
    fn new() -> Self {
        Self {
            reader: None,
            retry: Instant::now(),
            down: BTreeSet::new(),
            blocked: BTreeSet::new(),
            pulse: BTreeSet::new(),
        }
    }
    fn read(&mut self, device: &Device) {
        self.pulse.clear();
        if self.reader.is_none() {
            if Instant::now() < self.retry {
                return;
            }
            self.retry = Instant::now() + Duration::from_secs(2);
            if let Some((r, already)) = platform::Reader::open(device) {
                self.reader = Some(r);
                self.down = already.clone();
                self.blocked = already;
            }
        }
        if let Some(r) = &mut self.reader {
            if r.read(&mut self.down, &mut self.pulse).is_err() {
                self.reader = None;
                self.down.clear();
                self.blocked.clear();
                return;
            }
            self.blocked.retain(|b| self.down.contains(b));
        }
    }
    fn held(&self, b: u16) -> bool {
        (self.down.contains(&b) || self.pulse.contains(&b)) && !self.blocked.contains(&b)
    }
}
struct Capture {
    index: usize,
    device: Device,
    before: BTreeSet<u16>,
    started: Instant,
}
#[derive(Default)]
pub(super) struct Wheel {
    selected: platform::Chooser,
    sources: BTreeMap<Device, Source>,
    capture: Option<Capture>,
    status: Option<String>,
}
impl Wheel {
    pub fn capturing(&self) -> bool {
        self.capture.is_some()
    }
    pub fn cancel(&mut self) {
        self.capture = None;
    }
    pub fn read(&mut self, bindings: &mut [Option<Binding>; 3], active: bool) -> ([bool; 3], bool) {
        let inputs: BTreeSet<_> = bindings
            .iter()
            .filter(|_| active)
            .flatten()
            .map(|b| b.device.clone())
            .chain(self.capture.as_ref().map(|c| c.device.clone()))
            .collect();
        self.sources.retain(|k, _| inputs.contains(k));
        for dev in inputs {
            self.sources
                .entry(dev.clone())
                .or_insert_with(Source::new)
                .read(&dev);
        }
        if let Some(c) = &self.capture {
            if c.started.elapsed() > Duration::from_secs(15) {
                self.capture = None;
                self.status = Some(L::get("ui.ptt.no_button_pressed"));
            } else if let Some(src) = self.sources.get(&c.device) {
                if let Some(button) = src
                    .down
                    .union(&src.pulse)
                    .filter(|b| !c.before.contains(b))
                    .copied()
                    .find(|b| src.held(*b))
                {
                    let b = Binding {
                        device: c.device.clone(),
                        button,
                    };
                    self.status = Some(b.label());
                    bindings[c.index] = Some(b);
                    if let Some(s) = self.sources.get_mut(&c.device) {
                        s.blocked.insert(button);
                    }
                    self.capture = None;
                    return ([false; 3], true);
                } else if let Some(c) = &mut self.capture {
                    c.before.retain(|b| src.down.contains(b));
                }
            }
        }
        (
            std::array::from_fn(|i| {
                bindings[i].as_ref().is_some_and(|b| {
                    self.sources
                        .get(&b.device)
                        .is_some_and(|s| s.held(b.button))
                })
            }),
            false,
        )
    }
    /// The text in the controller box of row `i` (C# PttJoystickText and the route rows): the button, or "Not set".
    pub fn caption(&self, bindings: &[Option<Binding>; 3], i: usize) -> Option<String> {
        if self.capture.as_ref().is_some_and(|c| c.index == i) {
            return Some(L::get("ui.ptt.no_button_pressed"));
        }
        bindings[i].as_ref().map(Binding::label)
    }
    /// The controller Bind button of row `i`: a click waits for a button on the chosen controller (a second click stops
    /// waiting), a right-click clears the row (ui.talk_route.bind_tip). True when a binding was removed.
    pub fn bind(&mut self, bindings: &mut [Option<Binding>; 3], i: usize, button: &egui::Response) -> bool {
        if button.secondary_clicked() {
            let had = bindings[i].take().is_some();
            if self.capture.as_ref().is_some_and(|c| c.index == i) {
                self.capture = None;
            }
            return had;
        }
        if !button.clicked() {
            return false;
        }
        if self.capture.as_ref().is_some_and(|c| c.index == i) {
            self.capture = None;
        } else if let Some(device) = self.selected.resolve() {
            let s = self.sources.entry(device.clone()).or_insert_with(Source::new);
            s.read(&device);
            if s.reader.is_some() {
                self.capture = Some(Capture { index: i, device, before: s.down.clone(), started: Instant::now() });
                self.status = None;
            } else {
                self.status = Some(L::get("ui.ptt.no_joystick"));
            }
        } else {
            self.status = Some(L::get("ui.ptt.no_joystick"));
        }
        false
    }
    /// Under the button grid: which controller the Bind buttons listen to, and what the last capture said.
    pub fn footer(&mut self, ui: &mut egui::Ui) {
        self.selected.ui(ui);
        if let Some(s) = &self.status {
            ui.label(egui::RichText::new(s).size(9.).color(egui::Color32::from_white_alpha(0x80)));
        }
    }
}
