use eframe::egui::Key;
/// Windows virtual key and X11 keysym for buttons PitCrew can bind.
pub(super) fn codes(key: &str) -> Option<(i32, u32)> {
    if key.len() == 1 {
        let byte = key.as_bytes()[0];
        if byte.is_ascii_alphanumeric() {
            return Some((
                i32::from(byte.to_ascii_uppercase()),
                u32::from(byte.to_ascii_lowercase()),
            ));
        }
    }
    if let Some(n) = key
        .strip_prefix('F')
        .and_then(|n| n.parse::<u32>().ok())
        .filter(|n| (1..=24).contains(n))
    {
        return Some((0x6f + n as i32, 0xffbd + n));
    }
    Some(match key {
        "Space" => (0x20, 0x20),
        "Enter" => (13, 0xff0d),
        "Tab" => (9, 0xff09),
        "Backspace" => (8, 0xff08),
        "Insert" => (45, 0xff63),
        "Delete" => (46, 0xffff),
        "Home" => (36, 0xff50),
        "End" => (35, 0xff57),
        "PageUp" => (33, 0xff55),
        "PageDown" => (34, 0xff56),
        "ArrowUp" => (38, 0xff52),
        "ArrowLeft" => (37, 0xff51),
        "ArrowRight" => (39, 0xff53),
        "ArrowDown" => (40, 0xff54),
        _ => return None,
    })
}
pub(super) fn name(key: Key) -> Option<String> {
    let s = format!("{key:?}");
    let s = s.strip_prefix("Num").unwrap_or(&s);
    codes(s).map(|_| s.to_string())
}
#[cfg(windows)]
#[derive(Default)]
pub(super) struct Keyboard;
#[cfg(windows)]
impl Keyboard {
    pub fn read(&mut self, keys: [&str; 4]) -> [bool; 4] {
        keys.map(|key| {
            codes(key).is_some_and(|(vk, _)| unsafe {
                windows::Win32::UI::Input::KeyboardAndMouse::GetAsyncKeyState(vk) < 0
            })
        })
    }
}
#[cfg(target_os = "linux")]
#[derive(Default)]
pub(super) struct Keyboard {
    map: Option<(x11rb::rust_connection::RustConnection, Vec<u32>, u8, u8)>,
}
#[cfg(target_os = "linux")]
impl Keyboard {
    pub fn read(&mut self, keys: [&str; 4]) -> [bool; 4] {
        use x11rb::{connection::Connection, protocol::xproto::ConnectionExt};
        if self.map.is_none() {
            if let Ok((conn, _)) = x11rb::connect(None) {
                let min = conn.setup().min_keycode;
                let max = conn.setup().max_keycode;
                let mapping = conn
                    .get_keyboard_mapping(min, max - min + 1)
                    .ok()
                    .and_then(|c| c.reply().ok());
                if let Some(m) = mapping.filter(|m| m.keysyms_per_keycode > 0) {
                    self.map = Some((conn, m.keysyms, min, m.keysyms_per_keycode));
                }
            }
        }
        let Some((conn, map, min, n)) = self.map.as_ref() else {
            return [false; 4];
        };
        let Some(keys_down) = conn.query_keymap().ok().and_then(|r| r.reply().ok()) else {
            self.map = None;
            return [false; 4];
        };
        let mut down = [false; 4];
        for (i, key) in keys.iter().enumerate() {
            let Some((_, sym)) = codes(key) else { continue };
            if let Some(index) = map.chunks(*n as usize).position(|code| code.contains(&sym)) {
                let code = *min as usize + index;
                down[i] = code < 256 && keys_down.keys[code / 8] & (1 << (code % 8)) != 0;
            }
        }
        down
    }
}
