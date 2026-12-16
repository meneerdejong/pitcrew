//! Game chat uses the key the driver chose, and stays with the same foreground game throughout typing.
use super::keys::codes;
fn game_process(exe: &str, game: &str) -> bool {
    let exe = exe
        .rsplit(['/', '\\'])
        .next()
        .unwrap_or("")
        .to_ascii_lowercase();
    let name = exe.strip_suffix(".exe").unwrap_or(&exe);
    let g = game.to_ascii_lowercase();
    match name {
        "ams2" | "ams2avx" => g == "ams2" || g.contains("automobilista"),
        "rrre" | "rrre64" => g.contains("raceroom") || g == "r3e",
        "acs" | "acs_x86" => g == "ac" || g == "assetto corsa",
        "acc" | "ac2-win64-shipping" => g == "acc" || g.contains("competizione"),
        "assettocorsaevo" | "assettocorsaevo-win64-shipping" => g.contains("evo"),
        "acr" | "acr-win64-shipping" | "assettocorsarally" => {
            g.contains("corsa rally") || g == "acr"
        }
        "lemansultimate" => g == "lmu" || g.contains("le mans"),
        "beamng.drive.x64" | "beamng.drive" => g.contains("beamng"),
        "dirtrally2" => g.contains("dirt"),
        "richardburnsrally_sse" | "richardburnsrally" => g == "rbr" || g.contains("richard burns"),
        _ => false,
    }
}
pub(super) fn clean(text: &str) -> String {
    text.chars()
        .filter(|c| !c.is_control())
        .take(240)
        .collect::<String>()
        .trim()
        .to_owned()
}
#[cfg(windows)]
pub(super) fn send(game: &str, key: &str, text: &str) -> Result<(), &'static str> {
    use windows::{
        core::PWSTR,
        Win32::{
            Foundation::CloseHandle,
            System::Threading::{
                OpenProcess, QueryFullProcessImageNameW, PROCESS_NAME_WIN32,
                PROCESS_QUERY_LIMITED_INFORMATION,
            },
            UI::{
                Input::KeyboardAndMouse::*,
                WindowsAndMessaging::{GetForegroundWindow, GetWindowThreadProcessId},
            },
        },
    };
    let (vk, _) = codes(key).ok_or("ui.game_chat.no_key")?;
    let text = clean(text);
    if text.is_empty() {
        return Err("ui.game_chat.not_heard");
    }
    unsafe {
        let win = GetForegroundWindow();
        let mut pid = 0;
        GetWindowThreadProcessId(win, Some(&mut pid));
        let handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid)
            .map_err(|_| "ui.game_chat.no_game")?;
        let mut path = [0u16; 2048];
        let mut len = path.len() as u32;
        let res = QueryFullProcessImageNameW(
            handle,
            PROCESS_NAME_WIN32,
            PWSTR(path.as_mut_ptr()),
            &mut len,
        );
        let _ = CloseHandle(handle);
        if res.is_err() || !game_process(&String::from_utf16_lossy(&path[..len as usize]), game) {
            return Err("ui.game_chat.no_game");
        }
        let tap = |code: u16, flags: KEYBD_EVENT_FLAGS| -> Result<(), &'static str> {
            if GetForegroundWindow() != win {
                return Err("ui.game_chat.no_game");
            }
            let btn = |down| INPUT {
                r#type: INPUT_KEYBOARD,
                Anonymous: INPUT_0 {
                    ki: KEYBDINPUT {
                        wVk: VIRTUAL_KEY(0),
                        wScan: code,
                        dwFlags: if down { flags } else { flags | KEYEVENTF_KEYUP },
                        ..Default::default()
                    },
                },
            };
            if SendInput(
                &[btn(true), btn(false)],
                std::mem::size_of::<INPUT>() as i32,
            ) != 2
            {
                return Err("ui.game_chat.no_game");
            }
            Ok(())
        };
        let scan = MapVirtualKeyW(vk as u32, MAPVK_VK_TO_VSC) as u16;
        if scan == 0 {
            return Err("ui.game_chat.no_key");
        }
        tap(scan, KEYEVENTF_SCANCODE)?;
        std::thread::sleep(std::time::Duration::from_millis(100));
        for unit in text.encode_utf16() {
            tap(unit, KEYEVENTF_UNICODE)?;
        }
        tap(0x1c, KEYEVENTF_SCANCODE)
    }
}
#[cfg(target_os = "linux")]
pub(super) fn send(game: &str, key: &str, text: &str) -> Result<(), &'static str> {
    use x11rb::{
        connection::Connection,
        protocol::{
            xproto::{AtomEnum, ConnectionExt as _, KEY_PRESS_EVENT, KEY_RELEASE_EVENT},
            xtest::ConnectionExt as _,
        },
    };
    let (_, symbol) = codes(key).ok_or("ui.game_chat.no_key")?;
    let text = clean(text);
    if text.is_empty() {
        return Err("ui.game_chat.not_heard");
    }
    let no = |_| "ui.game_chat.no_game";
    let (conn, screen) = x11rb::connect(None).map_err(no)?;
    let root = conn.setup().roots[screen].root;
    let active = conn
        .intern_atom(true, b"_NET_ACTIVE_WINDOW")
        .map_err(|_| "ui.game_chat.no_game")?
        .reply()
        .map_err(|_| "ui.game_chat.no_game")?
        .atom;
    let pid_atom = conn
        .intern_atom(true, b"_NET_WM_PID")
        .map_err(|_| "ui.game_chat.no_game")?
        .reply()
        .map_err(|_| "ui.game_chat.no_game")?
        .atom;
    let prop = |win, atom, kind: AtomEnum| {
        conn.get_property(false, win, atom, kind, 0, 1)
            .ok()?
            .reply()
            .ok()?
            .value32()?
            .next()
    };
    let win = prop(root, active, AtomEnum::WINDOW)
        .filter(|v| *v != 0)
        .ok_or("ui.game_chat.no_game")?;
    let pid = prop(win, pid_atom, AtomEnum::CARDINAL).ok_or("ui.game_chat.no_game")?;
    use std::io::Read as _;
    let mut args=Vec::new();
    std::fs::File::open(format!("/proc/{pid}/cmdline")).and_then(|f| f.take(16384).read_to_end(&mut args)).map_err(|_|"ui.game_chat.no_game")?;
    let mut argv = args
        .split(|b| *b == 0)
        .filter_map(|s| std::str::from_utf8(s).ok());
    let exe = argv.next().unwrap_or("");
    let wine = matches!(
        exe.rsplit('/').next().unwrap_or(exe),
        "wine" | "wine64" | "wine-preloader" | "wine64-preloader"
    );
    if !game_process(exe, game) && !(wine && argv.next().is_some_and(|s| game_process(s, game))) {
        return Err("ui.game_chat.no_game");
    }
    let (min, max) = (conn.setup().min_keycode, conn.setup().max_keycode);
    let map = conn
        .get_keyboard_mapping(min, max - min + 1)
        .ok()
        .and_then(|c| c.reply().ok())
        .filter(|m| m.keysyms_per_keycode > 0)
        .ok_or("ui.game_chat.no_key")?;
    let n = map.keysyms_per_keycode as usize;
    let lookup = |key| {
        map.keysyms
            .chunks(n)
            .position(|m| m.contains(&key))
            .map(|k| min + k as u8)
    };
    let opener = lookup(symbol).ok_or("ui.game_chat.no_key")?;
    let enter = lookup(0xff0d).ok_or("ui.game_chat.no_key")?;
    let spare = map
        .keysyms
        .chunks(n)
        .rposition(|syms| syms.iter().all(|s| *s == 0))
        .map(|k| min + k as u8)
        .ok_or("ui.game_chat.no_key")?;
    let tap = |code: u8| -> Result<(), &'static str> {
        if prop(root, active, AtomEnum::WINDOW) != Some(win) {
            return Err("ui.game_chat.no_game");
        }
        for event in [KEY_PRESS_EVENT, KEY_RELEASE_EVENT] {
            conn.xtest_fake_input(event, code, 0, 0, 0, 0, 0)
                .map_err(|_| "ui.game_chat.no_game")?
                .check()
                .map_err(|_| "ui.game_chat.no_game")?;
        }
        Ok(())
    };
    tap(opener)?;
    std::thread::sleep(std::time::Duration::from_millis(100));
    let result = (|| {
        for ch in text.chars() {
            let c = ch as u32;
            let sym = if c <= 255 { c } else { 0x01000000 | c };
            // Directly mapped lowercase keys do not need a temporary layout change.
            if let Some(idx) = map.keysyms.chunks(n).position(|row| row[0] == sym) {
                tap(min + idx as u8)?;
                continue;
            }
            conn.change_keyboard_mapping(1, spare, n as u8, &vec![sym; n])
                .map_err(|_| "ui.game_chat.no_key")?
                .check()
                .map_err(|_| "ui.game_chat.no_key")?;
            tap(spare)?;
            std::thread::sleep(std::time::Duration::from_millis(12));
        }
        tap(enter)
    })();
    if let Ok(cookie) = conn.change_keyboard_mapping(1, spare, n as u8, &vec![0; n]) {
        let _ = cookie.check();
    }
    result
}
#[cfg(test)]
mod tests {
    #[test]
    fn a_driver_message_cannot_be_sent_to_an_unrelated_window_or_contain_control_keys() {
        assert!(!super::game_process("editor.exe", "AMS2"));
        assert!(!super::game_process("AMS2.exe", "LMU"));
        assert!(super::game_process(
            "C:\\Games\\AMS2AVX.exe",
            "Automobilista 2"
        ));
        assert_eq!(super::clean(" Hello\nworld\r\u{1b} "), "Helloworld");
        assert_eq!(super::clean(&"車".repeat(900)).chars().count(), 240);
    }
}
