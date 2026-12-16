use super::*;
use std::{
    fs::{self, File, OpenOptions},
    io::{self, Read},
    os::unix::fs::OpenOptionsExt,
    path::{Path, PathBuf},
};

fn link(id: &str) -> Option<(PathBuf, bool)> {
    let (dir, file) = id.split_once('/')?;
    if !matches!(dir, "by-id" | "by-path")
        || file.is_empty()
        || file.contains('/')
        || !file.ends_with("-joystick")
    {
        return None;
    }
    let by_event = file.ends_with("-event-joystick");
    let full = Path::new("/dev/input").join(dir).join(file);
    let node = fs::canonicalize(full).ok()?;
    let leaf = node.file_name()?.to_str()?;
    if node.parent() != Some(Path::new("/dev/input"))
        || !leaf
            .strip_prefix(if by_event { "event" } else { "js" })
            .is_some_and(|n| !n.is_empty() && n.bytes().all(|b| b.is_ascii_digit()))
    {
        return None;
    }
    Some((node, by_event))
}
#[derive(Default)]
pub(super) struct Chooser {
    devices: Vec<Device>,
    selected: Option<Device>,
}
impl Chooser {
    pub fn ui(&mut self, ui: &mut egui::Ui) {
        if ui.button(L::get("x.refresh")).clicked() {
            self.devices.clear();
            let mut seen = BTreeSet::new();
            for dir in ["by-id", "by-path"] {
                let base = Path::new("/dev/input").join(dir);
                for e in fs::read_dir(base)
                    .into_iter()
                    .flatten()
                    .filter_map(Result::ok)
                {
                    let name = e.file_name().to_string_lossy().to_string();
                    let id = format!("{dir}/{name}");
                    if let Some((target, _)) = link(&id) {
                        if seen.insert(target) {
                            self.devices.push(Device { id, name });
                        }
                    }
                }
            }
            self.devices.sort_by(|a, b| a.id.cmp(&b.id));
        }
        egui::ComboBox::from_id_salt("physical-radio")
            .selected_text(self.selected.as_ref().map_or("—", |d| &d.name))
            .show_ui(ui, |ui| {
                for d in &self.devices {
                    ui.selectable_value(&mut self.selected, Some(d.clone()), &d.name);
                }
            });
    }
    pub fn resolve(&self) -> Option<Device> {
        self.selected.clone()
    }
}
pub(super) struct Reader {
    file: File,
    event: bool,
}
impl Reader {
    pub fn open(d: &Device) -> Option<(Self, BTreeSet<u16>)> {
        let (path, event) = link(&d.id)?;
        let file = OpenOptions::new()
            .read(true)
            .custom_flags(0o4000)
            .open(path)
            .ok()?;
        let mut reader = Self { file, event };
        let mut held = BTreeSet::new();
        reader.read(&mut held, &mut BTreeSet::new()).ok()?;
        Some((reader, held))
    }
    pub fn read(&mut self, down: &mut BTreeSet<u16>, pulse: &mut BTreeSet<u16>) -> io::Result<()> {
        let mut buf = [0; 1536];
        for _ in 0..8 {
            match self.file.read(&mut buf) {
                Ok(0) => return Err(io::Error::from(io::ErrorKind::UnexpectedEof)),
                Ok(n) => parse(self.event, &buf[..n], down, pulse)?,
                Err(e) if e.kind() == io::ErrorKind::WouldBlock => break,
                Err(e) => return Err(e),
            }
        }
        Ok(())
    }
}
fn parse(
    event: bool,
    bytes: &[u8],
    down: &mut BTreeSet<u16>,
    pulse: &mut BTreeSet<u16>,
) -> io::Result<()> {
    let stamp = 2 * std::mem::size_of::<isize>();
    let size = if event { stamp + 8 } else { 8 };
    if bytes.len() % size != 0 {
        return Err(io::Error::other("joystick packet"));
    }
    for r in bytes.chunks_exact(size) {
        let (button, on) = if event {
            let kind = u16::from_ne_bytes(r[stamp..stamp + 2].try_into().unwrap());
            let code = u16::from_ne_bytes(r[stamp + 2..stamp + 4].try_into().unwrap());
            let v = i32::from_ne_bytes(r[stamp + 4..stamp + 8].try_into().unwrap());
            if kind == 0 && code == 3 {
                return Err(io::Error::other("dropped input"));
            }
            if kind != 1 || code < 256 || !matches!(v, 0 | 1) {
                continue;
            }
            (code, v == 1)
        } else {
            if r[6] & 0x7f != 1 {
                continue;
            }
            (u16::from(r[7]), i16::from_ne_bytes([r[4], r[5]]) != 0)
        };
        if on {
            if down.insert(button) {
                pulse.insert(button);
            }
        } else {
            down.remove(&button);
        }
    }
    Ok(())
}
pub fn label(d: &Device, b: u16) -> u16 {
    if d.id.ends_with("-event-joystick") {
        b.saturating_sub(256) + 1
    } else {
        b.saturating_add(1)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn named_linux_mappings_only_accept_button_events() {
        let mut down = BTreeSet::new();
        let change = |kind: u8, val: i16| {
            let mut b = [0; 8];
            b[4..6].copy_from_slice(&val.to_ne_bytes());
            b[6] = kind;
            b[7] = 3;
            b
        };
        parse(false, &change(0x82, 1), &mut down, &mut BTreeSet::new()).unwrap();
        assert!(down.is_empty());
        parse(false, &change(0x81, 1), &mut down, &mut BTreeSet::new()).unwrap();
        assert!(down.contains(&3));
        parse(false, &change(1, 0), &mut down, &mut BTreeSet::new()).unwrap();
        assert!(down.is_empty());
        let mut pulse = BTreeSet::new();
        let packet = [change(1, 1), change(1, 0)].concat();
        parse(false, &packet, &mut down, &mut pulse).unwrap();
        assert!(down.is_empty() && pulse.contains(&3));
        let n = 2 * std::mem::size_of::<isize>();
        let mut ev = vec![0; n + 8];
        ev[n..n + 2].copy_from_slice(&1u16.to_ne_bytes());
        ev[n + 2..n + 4].copy_from_slice(&304u16.to_ne_bytes());
        ev[n + 4..].copy_from_slice(&1i32.to_ne_bytes());
        parse(true, &ev, &mut down, &mut BTreeSet::new()).unwrap();
        assert!(down.contains(&304));
        ev[n + 4..].copy_from_slice(&0i32.to_ne_bytes());
        parse(true, &ev, &mut down, &mut BTreeSet::new()).unwrap();
        assert!(down.is_empty());
        assert!(parse(true, &ev[..5], &mut down, &mut BTreeSet::new()).is_err());
        assert!(link("../outside").is_none());
        assert!(link("by-id/../../fake-joystick").is_none());
    }
}
