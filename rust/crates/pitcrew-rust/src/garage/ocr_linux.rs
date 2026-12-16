//! X11/XWayland advertises its active window and owning PID. Never fall back to a desktop screenshot.
use super::dimensions;
use crate::game_window::game_process;
use image::RgbImage;
use pitcrew_core::setup::screen::{ScreenLine, ScreenText, ScreenWord};
use std::{
    io::Read,
    process::{Command, Stdio},
    time::{Duration, Instant},
};
use x11rb::{
    connection::Connection,
    protocol::xproto::{AtomEnum, ConnectionExt, ImageFormat, ImageOrder},
};

pub(super) fn capture(game: &str) -> Result<Option<RgbImage>, String> {
    let Ok((conn, screen)) = x11rb::connect(None) else {
        return Ok(None);
    };
    let root = &conn.setup().roots[screen];
    let attr = |name: &[u8]| {
        conn.intern_atom(true, name)
            .ok()?
            .reply()
            .ok()
            .map(|r| r.atom)
            .filter(|a| *a != 0)
    };
    let Some(active) = attr(b"_NET_ACTIVE_WINDOW") else {
        return Ok(None);
    };
    let value = |win, prop, kind: AtomEnum| {
        conn.get_property(false, win, prop, kind, 0, 1)
            .ok()?
            .reply()
            .ok()?
            .value32()?
            .next()
    };
    let Some(win) = value(root.root, active, AtomEnum::WINDOW).filter(|id| *id != 0) else {
        return Ok(None);
    };
    let Some(pid) = attr(b"_NET_WM_PID")
        .and_then(|a| value(win, a, AtomEnum::CARDINAL))
        .filter(|pid| *pid > 0)
    else {
        return Ok(None);
    };
    // Wine puts the executable in a process argument. Match only a complete filename.
    let mut args = Vec::new();
    if let Ok(file) = std::fs::File::open(format!("/proc/{pid}/cmdline")) {
        let _ = file.take(16384).read_to_end(&mut args);
    }
    let mut argv = args
        .split(|b| *b == 0)
        .filter_map(|s| std::str::from_utf8(s).ok());
    let exe = argv.next().unwrap_or("");
    let loader = exe.rsplit('/').next().unwrap_or(exe);
    let wine = matches!(
        loader,
        "wine" | "wine64" | "wine-preloader" | "wine64-preloader"
    );
    if !game_process(game, exe) && !(wine && argv.next().is_some_and(|s| game_process(game, s))) {
        return Ok(None);
    }
    let geom = conn.get_geometry(win).map_err(err)?.reply().map_err(err)?;
    let (w, h) = (u32::from(geom.width), u32::from(geom.height));
    if !dimensions(w, h) {
        return Ok(None);
    }
    let raw = conn
        .get_image(
            ImageFormat::Z_PIXMAP,
            win,
            0,
            0,
            geom.width,
            geom.height,
            u32::MAX,
        )
        .map_err(err)?
        .reply()
        .map_err(err)?;
    if value(root.root, active, AtomEnum::WINDOW) != Some(win) {
        return Ok(None);
    }
    let setup = conn.setup();
    let format = setup
        .pixmap_formats
        .iter()
        .find(|f| f.depth == raw.depth)
        .ok_or("Unknown X11 pixel depth")?;
    let visual = root
        .allowed_depths
        .iter()
        .flat_map(|d| &d.visuals)
        .find(|v| v.visual_id == raw.visual)
        .ok_or("Unknown X11 visual")?;
    let bpp = usize::from(format.bits_per_pixel) / 8;
    if !(2..=4).contains(&bpp) || format.scanline_pad == 0 {
        return Ok(None);
    }
    let pad = usize::from(format.scanline_pad) / 8;
    if pad == 0 {
        return Ok(None);
    }
    let stride = (w as usize * bpp).div_ceil(pad) * pad;
    if raw.data.len() < stride * h as usize {
        return Err("Short X11 image".into());
    }
    let chan = |pixel: u32, mask: u32| {
        if mask == 0 {
            0
        } else {
            let shift = mask.trailing_zeros();
            ((((pixel & mask) >> shift) as u64 * 255) / ((mask >> shift) as u64)) as u8
        }
    };
    Ok(Some(RgbImage::from_fn(w, h, |x, y| {
        let i = y as usize * stride + x as usize * bpp;
        let mut v = 0;
        for (n, &byte) in raw.data[i..i + bpp].iter().enumerate() {
            let pos = if setup.image_byte_order == ImageOrder::LSB_FIRST {
                n
            } else {
                bpp - 1 - n
            };
            v |= u32::from(byte) << (8 * pos);
        }
        image::Rgb([
            chan(v, visual.red_mask),
            chan(v, visual.green_mask),
            chan(v, visual.blue_mask),
        ])
    })))
}
fn err(e: impl ToString) -> String {
    e.to_string()
}

pub(super) fn recognize(img: &RgbImage) -> Result<ScreenText, String> {
    let tmp = tempfile::tempdir().map_err(err)?;
    let input = tmp.path().join("garage.png");
    let out = tmp.path().join("text");
    img.save(&input).map_err(err)?;
    let mut cmd = Command::new("tesseract")
        .arg(&input)
        .arg(&out)
        .args(["-l", "eng", "--psm", "11", "tsv"])
        .env("OMP_THREAD_LIMIT", "2")
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()
        .map_err(err)?;
    let until = Instant::now() + Duration::from_secs(12);
    loop {
        if let Some(status) = cmd.try_wait().map_err(err)? {
            if !status.success() {
                return Err(format!("Tesseract {status}"));
            }
            break;
        }
        if Instant::now() >= until {
            let _ = cmd.kill();
            let _ = cmd.wait();
            return Err("Tesseract timed out".into());
        }
        std::thread::sleep(Duration::from_millis(60));
    }
    let mut tsv = String::new();
    std::fs::File::open(out.with_extension("tsv"))
        .map_err(err)?
        .take(4_000_001)
        .read_to_string(&mut tsv)
        .map_err(err)?;
    if tsv.len() > 4_000_000 {
        return Err("Tesseract output too large".into());
    }
    Ok(parse(&tsv, img.width(), img.height()))
}
fn parse(tsv: &str, w: u32, h: u32) -> ScreenText {
    let mut text = ScreenText {
        width: w as i32,
        height: h as i32,
        lines: Vec::new(),
    };
    let mut last = None;
    for line in tsv.lines().skip(1).take(100_000) {
        let s: Vec<_> = line.splitn(12, '\t').collect();
        if s.len() != 12 || s[0] != "5" || s[11].trim().is_empty() {
            continue;
        }
        let (Ok(x), Ok(y), Ok(w), Ok(h)) = (s[6].parse(), s[7].parse(), s[8].parse(), s[9].parse())
        else {
            continue;
        };
        let group = (s[1], s[2], s[3], s[4]);
        if last != Some(group) {
            text.lines.push(ScreenLine::default());
            last = Some(group);
        }
        text.lines
            .last_mut()
            .unwrap()
            .words
            .push(ScreenWord::new(s[11], x, y, w, h));
    }
    text
}
#[cfg(test)]
mod tests {
    #[test]
    fn keeps_words_and_ocr_coordinates_in_their_lines() {
        let text=super::parse("header\n5\t1\t1\t1\t1\t1\t23\t17\t32\t9\t96\tBrake\n5\t1\t1\t1\t1\t2\t59\t17\t20\t9\t91\tbias\n5\t1\t2\t1\t1\t1\t99\t18\t20\t9\t95\t52%",640,360);
        assert_eq!(text.lines.len(), 2);
        assert_eq!(text.lines[0].text(), "Brake bias");
        assert_eq!(text.lines[1].x(), 99.);
    }
}
