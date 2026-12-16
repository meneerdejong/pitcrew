use image::RgbImage;
use pitcrew_core::{
    championship::dotnet::utc_now_iso,
    setup::{
        screen::{
            setup_screen_reader, ScreenLine, ScreenText, SetupScreenMemory, SetupScreenStyle,
        },
        setup_catalog, SetupCapabilityCar,
    },
};
use pitcrew_services::{engine::stand_ins::SetupScreenWatcher, logging::AppLog};
use std::{
    cell::{Cell, RefCell},
    path::Path,
    sync::mpsc::{self, Receiver},
    time::{Duration, Instant},
};
#[cfg(target_os = "linux")]
#[path = "ocr_linux.rs"]
mod platform;
#[cfg(windows)]
#[path = "ocr_windows.rs"]
mod platform;

type ResultSlot = (
    SetupCapabilityCar,
    Receiver<Result<Option<ScreenText>, String>>,
);
pub struct Watcher {
    memory: SetupScreenMemory,
    next: Cell<Instant>,
    pending: RefCell<Option<ResultSlot>>,
    last_full: RefCell<Option<(SetupCapabilityCar, Instant)>>,
    last_error: RefCell<Option<String>>,
}
impl Watcher {
    pub fn new(folder: &Path) -> Self {
        Self {
            memory: SetupScreenMemory::new(&folder.join("carlo_setup_screens.json")),
            next: Cell::new(Instant::now()),
            pending: RefCell::new(None),
            last_full: RefCell::new(None),
            last_error: RefCell::new(None),
        }
    }
    fn learn(&self, car: &SetupCapabilityCar, text: &ScreenText, now: Instant) -> bool {
        let style = if setup_catalog::is_race_room(&car.game) {
            SetupScreenStyle::Arrows
        } else {
            SetupScreenStyle::Panels
        };
        let reading = setup_screen_reader::read(text, style);
        if reading.is_setup_screen() {
            self.last_full.replace(Some((car.clone(), now)));
        } else if reading.adjustable() < 2
            || !self
                .last_full
                .borrow()
                .as_ref()
                .is_some_and(|(previous, at)| {
                    previous == car && now.duration_since(*at) < Duration::from_secs(120)
                })
        {
            return false;
        }
        self.memory.merge(
            &car.game,
            &car.car,
            &reading,
            &utc_now_iso(),
            &car.car_class,
        )
    }
}
impl SetupScreenWatcher for Watcher {
    fn memory(&self) -> &SetupScreenMemory {
        &self.memory
    }
    fn tick(&self, car: &SetupCapabilityCar, driving: bool) -> bool {
        let now = Instant::now();
        let ready = self
            .pending
            .borrow()
            .as_ref()
            .and_then(|(id, rx)| match rx.try_recv() {
                Ok(result) => Some((id.clone(), result)),
                Err(mpsc::TryRecvError::Disconnected) => Some((id.clone(), Ok(None))),
                _ => None,
            });
        let mut learned = false;
        if let Some((id, result)) = ready {
            self.pending.replace(None);
            match result {
                Ok(Some(text)) if &id == car => {
                    learned = self.learn(car, &text, now);
                    self.last_error.replace(None);
                }
                Err(e) if self.last_error.borrow().as_ref() != Some(&e) => {
                    AppLog::sync().append(&format!("Garage OCR: {e}\n"));
                    self.last_error.replace(Some(e));
                }
                _ => {}
            }
        }
        if driving
            || self.pending.borrow().is_some()
            || now < self.next.get()
            || !(setup_catalog::is_ams2(&car.game) || setup_catalog::is_race_room(&car.game))
        {
            return learned;
        }
        self.next.set(now + Duration::from_secs(3));
        let (tx, rx) = mpsc::sync_channel(1);
        let game = if setup_catalog::is_ams2(&car.game) { "AMS2" } else { "RR" };
        std::thread::spawn(move || {
            let result = capture_game_window(game).and_then(|image| {
                image
                    .map(|img| {
                        let mut text = platform::recognize(&img)?;
                        measure(&img, &mut text);
                        Ok(text)
                    })
                    .transpose()
            });
            let _ = tx.send(result);
        });
        self.pending.replace(Some((car.clone(), rx)));
        learned
    }
}
pub(crate) fn capture_game_window(game:&str) -> Result<Option<RgbImage>,String> {
    platform::capture(game)
}
fn dimensions(w: u32, h: u32) -> bool {
    w >= 640 && h >= 360 && w <= 8192 && h <= 8192 && u64::from(w) * u64::from(h) <= 16_777_216
}
fn luma(img: &RgbImage, x: u32, y: u32) -> usize {
    let [r, g, b] = img.get_pixel(x, y).0;
    (299 * r as usize + 587 * g as usize + 114 * b as usize) / 1000
}
fn mark(img: &RgbImage, line: &ScreenLine, direction: i32, lit: usize) -> bool {
    let w = img.width() as f32;
    let start = if direction < 0 {
        line.x() - w * 0.015
    } else {
        line.right() + w * 0.015
    };
    let y0 = (line.y() + line.height() * 0.25).clamp(0.0, img.height() as f32 - 1.0) as u32;
    let y1 = (line.y() + line.height() * 0.75).clamp(0.0, img.height() as f32 - 1.0) as u32;
    if y0 >= y1 {
        return false;
    }
    let mut first = None;
    let mut last = 0;
    for k in 0..=(0.15 * w) as i32 {
        let x = start as i32 + direction * k;
        if x < 0 || x >= w as i32 {
            break;
        }
        if (y0..=y1).any(|y| luma(img, x as u32, y) >= lit) {
            first.get_or_insert(k);
            last = k;
        } else if first.is_some() && k - last > 3.max((line.height() * 0.15) as i32) {
            break;
        }
    }
    first.is_some_and(|first| (1..=6.max(line.height() as i32)).contains(&(last - first)))
}
fn measure(img: &RgbImage, text: &mut ScreenText) {
    for line in &mut text.lines {
        let mut bright = 0.0f32;
        for word in &mut line.words {
            let x0 = word.x.max(0.0) as u32;
            let y0 = word.y.max(0.0) as u32;
            let x1 = (word.right().max(0.0) as u32).min(img.width() - 1);
            let y1 = (word.bottom().max(0.0) as u32).min(img.height() - 1);
            if x1 < x0 || y1 < y0 {
                continue;
            }
            let step = ((x1 - x0) * (y1 - y0) / 4000).max(1) as usize;
            let mut hist = [0u32; 256];
            let mut count = 0;
            for y in y0..=y1 {
                for x in (x0..=x1).step_by(step) {
                    hist[luma(img, x, y)] += 1;
                    count += 1;
                }
            }
            let mut seen = 0;
            word.brightness = (0..=255)
                .rev()
                .find(|&v| {
                    seen += hist[v];
                    seen >= (count / 10).max(1)
                })
                .unwrap_or(0) as f32;
            bright = bright.max(word.brightness);
        }
        if !line.words.is_empty() {
            let threshold = (bright * 0.7).max(150.0).ceil() as usize;
            line.left_mark = Some(mark(img, line, -1, threshold));
            line.right_mark = Some(mark(img, line, 1, threshold));
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn learns_the_tested_cars_garage_and_ignores_the_session_menu() {
        let folder = tempfile::tempdir().unwrap();
        let car = SetupCapabilityCar::from("AMS2", "Ginetta G58", "P1").unwrap();
        let w = Watcher::new(folder.path());
        let menu = serde_json::from_str(include_str!(
            "../../../../../tools/setup-screen-test/fixtures/ams2-garage-menu.json"
        ))
        .unwrap();
        assert!(!w.learn(&car, &menu, Instant::now()));
        let tyres = serde_json::from_str(include_str!(
            "../../../../../tools/setup-screen-test/fixtures/ams2-ginetta-tyres.json"
        ))
        .unwrap();
        assert!(w.learn(&car, &tyres, Instant::now()));
        assert!(Watcher::new(folder.path())
            .memory
            .for_car(&car.game, &car.car, &car.car_class, false)
            .is_some());
        assert!(!crate::game_window::game_process("AMS2","MyAMS2.exe"));
        assert!(crate::game_window::game_process("RR","C:\\Games\\RRRE64.exe"));
    }
}

#[cfg(test)]
mod native_ocr {
    use super::*;
    use ab_glyph::{point, Font, FontRef, PxScale, ScaleFont};

    #[test]
    #[ignore = "requires a Windows OCR language or Tesseract English data on Linux"]
    fn reads_rasterised_garage_text_with_the_platform_ocr() {
        let font = FontRef::try_from_slice(epaint_default_fonts::HACK_REGULAR).unwrap();
        let size = PxScale::from(42.);
        let scaled = font.as_scaled(size);
        let mut img = RgbImage::from_pixel(800, 360, image::Rgb([20; 3]));
        for (row, line) in ["Brake bias", "Camber", "Suspension"].iter().enumerate() {
            let mut x = 28.;
            for c in line.chars() {
                let id = font.glyph_id(c);
                let g = id.with_scale_and_position(size, point(x, 90. + 70. * row as f32));
                if let Some(shape) = font.outline_glyph(g) {
                    let bounds = shape.px_bounds();
                    shape.draw(|dx, dy, a| {
                        let v = (20. + a * 225.) as u8;
                        img.put_pixel(
                            bounds.min.x as u32 + dx,
                            bounds.min.y as u32 + dy,
                            image::Rgb([v; 3]),
                        );
                    });
                }
                x += scaled.h_advance(id);
            }
        }
        let mut text = platform::recognize(&img).unwrap();
        measure(&img, &mut text);
        let labels = text
            .lines
            .iter()
            .map(|line| line.text().to_ascii_lowercase())
            .collect::<Vec<_>>()
            .join(" ");
        assert!(
            labels.contains("brake") && labels.contains("camber"),
            "{labels}"
        );
        assert!(text
            .lines
            .iter()
            .flat_map(|l| &l.words)
            .any(|w| w.brightness > 180.));
    }
}
