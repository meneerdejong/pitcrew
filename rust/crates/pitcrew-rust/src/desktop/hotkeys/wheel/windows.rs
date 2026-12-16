use super::*;
use std::{
    ffi::{c_char, CStr, CString},
    io,
};
unsafe extern "C" {
    fn pitcrew_wheel_name(slot: u32, name: *mut c_char, size: u32) -> i32;
    fn pitcrew_wheel_buttons(slot: u32, name: *const c_char, buttons: *mut u32) -> i32;
}
fn name(slot: u32) -> Option<String> {
    if slot >= 16 {
        return None;
    }
    let mut buffer = [0 as c_char; 1024];
    if unsafe { pitcrew_wheel_name(slot, buffer.as_mut_ptr(), buffer.len() as u32) } == 0 {
        return None;
    }
    unsafe { CStr::from_ptr(buffer.as_ptr()) }
        .to_str()
        .ok()
        .map(str::to_owned)
}
pub(super) struct Chooser {
    slot: u32,
}
impl Default for Chooser {
    fn default() -> Self {
        Self { slot: 1 }
    }
}
impl Chooser {
    pub fn ui(&mut self, ui: &mut egui::Ui) {
        ui.horizontal(|ui| {
            ui.label(L::get("ui.talk_route.slot"));
            ui.add(egui::DragValue::new(&mut self.slot).range(1..=16));
        });
    }
    pub fn resolve(&self) -> Option<Device> {
        let n = self.slot.checked_sub(1)?;
        Some(Device {
            id: n.to_string(),
            name: name(n)?,
        })
    }
}
pub(super) struct Reader {
    slot: u32,
    label: CString,
}
impl Reader {
    pub fn open(d: &Device) -> Option<(Self, BTreeSet<u16>)> {
        let slot = d.id.parse().ok()?;
        if name(slot)? != d.name {
            return None;
        }
        let mut r = Self {
            slot,
            label: CString::new(d.name.clone()).ok()?,
        };
        let mut held = BTreeSet::new();
        r.read(&mut held, &mut BTreeSet::new()).ok()?;
        Some((r, held))
    }
    pub fn read(&mut self, down: &mut BTreeSet<u16>, pulse: &mut BTreeSet<u16>) -> io::Result<()> {
        let mut bits = 0;
        if unsafe { pitcrew_wheel_buttons(self.slot, self.label.as_ptr(), &mut bits) } == 0 {
            return Err(io::Error::from(io::ErrorKind::NotConnected));
        }
        let now: BTreeSet<u16> = (0..32).filter(|n| bits & (1u32 << n) != 0).collect();
        pulse.extend(now.difference(down));
        *down = now;
        Ok(())
    }
}
pub fn label(_: &Device, b: u16) -> u16 {
    b.saturating_add(1)
}
