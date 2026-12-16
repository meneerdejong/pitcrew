//! Read only the foreground AMS2/RaceRoom window. WinRT OCR runs locally on its own worker.
use super::dimensions;
use crate::game_window::game_process;
use image::RgbImage;
use pitcrew_core::setup::screen::{ScreenLine, ScreenText, ScreenWord};
use windows::{
    core::PWSTR,
    Graphics::Imaging::{BitmapAlphaMode, BitmapPixelFormat, SoftwareBitmap},
    Media::Ocr::OcrEngine,
    Security::Cryptography::CryptographicBuffer,
    Win32::{
        Foundation::{CloseHandle, RECT},
        Graphics::Gdi::*,
        System::{
            Threading::{
                OpenProcess, QueryFullProcessImageNameW, PROCESS_NAME_WIN32,
                PROCESS_QUERY_LIMITED_INFORMATION,
            },
            WinRT::{RoInitialize, RoUninitialize, RO_INIT_MULTITHREADED},
        },
        UI::WindowsAndMessaging::{GetForegroundWindow, GetWindowRect, GetWindowThreadProcessId},
    },
};
fn err(e: impl ToString) -> String {
    e.to_string()
}

pub(super) fn capture(game: &str) -> Result<Option<RgbImage>, String> {
    unsafe {
        let window = GetForegroundWindow();
        if window.0.is_null() {
            return Ok(None);
        }
        let mut pid = 0;
        GetWindowThreadProcessId(window, Some(&mut pid));
        let Ok(handle) = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid) else {
            return Ok(None);
        };
        let mut path = [0u16; 2048];
        let mut len = path.len() as u32;
        let found = QueryFullProcessImageNameW(
            handle,
            PROCESS_NAME_WIN32,
            PWSTR(path.as_mut_ptr()),
            &mut len,
        );
        let _ = CloseHandle(handle);
        if found.is_err() || !game_process(game, &String::from_utf16_lossy(&path[..len as usize])) {
            return Ok(None);
        }
        let mut rect = RECT::default();
        GetWindowRect(window, &mut rect).map_err(err)?;
        let (w, h) = (
            rect.right.saturating_sub(rect.left),
            rect.bottom.saturating_sub(rect.top),
        );
        if !dimensions(w as u32, h as u32) {
            return Ok(None);
        }
        let src = GetWindowDC(window);
        if src.0.is_null() {
            return Ok(None);
        }
        let dc = CreateCompatibleDC(src);
        let bitmap = CreateCompatibleBitmap(src, w, h);
        let bytes = (|| {
            if dc.0.is_null() || bitmap.0.is_null() {
                return None;
            }
            let old = SelectObject(dc, bitmap);
            let copied = BitBlt(dc, 0, 0, w, h, src, 0, 0, SRCCOPY).is_ok();
            SelectObject(dc, old);
            if !copied || GetForegroundWindow() != window {
                return None;
            }
            let mut info = BITMAPINFO::default();
            info.bmiHeader = BITMAPINFOHEADER {
                biSize: std::mem::size_of::<BITMAPINFOHEADER>() as u32,
                biWidth: w,
                biHeight: -h,
                biPlanes: 1,
                biBitCount: 32,
                biCompression: BI_RGB.0,
                ..Default::default()
            };
            let mut bgra = vec![0u8; w as usize * h as usize * 4];
            (GetDIBits(
                dc,
                bitmap,
                0,
                h as u32,
                Some(bgra.as_mut_ptr().cast()),
                &mut info,
                DIB_RGB_COLORS,
            ) == h)
                .then_some(bgra)
        })();
        if !bitmap.0.is_null() {
            let _ = DeleteObject(bitmap);
        }
        if !dc.0.is_null() {
            let _ = DeleteDC(dc);
        }
        ReleaseDC(window, src);
        Ok(bytes.map(|bgra| {
            RgbImage::from_fn(w as u32, h as u32, |x, y| {
                let i = (y as usize * w as usize + x as usize) * 4;
                image::Rgb([bgra[i + 2], bgra[i + 1], bgra[i]])
            })
        }))
    }
}
pub(super) fn recognize(img: &RgbImage) -> Result<ScreenText, String> {
    unsafe { RoInitialize(RO_INIT_MULTITHREADED) }.map_err(err)?;
    struct Apartment;
    impl Drop for Apartment {
        fn drop(&mut self) {
            unsafe { RoUninitialize() }
        }
    }
    let _apartment = Apartment;
    let engine = OcrEngine::TryCreateFromUserProfileLanguages().map_err(err)?;
    let limit = OcrEngine::MaxImageDimension().map_err(err)?;
    let factor = (f64::from(limit) / f64::from(img.width().max(img.height()))).min(1.0);
    let resized;
    let scaled = if factor < 1.0 {
        resized = image::imageops::resize(
            img,
            (img.width() as f64 * factor).round() as u32,
            (img.height() as f64 * factor).round() as u32,
            image::imageops::FilterType::Triangle,
        );
        &resized
    } else {
        img
    };
    let mut bytes = Vec::with_capacity(scaled.as_raw().len() / 3 * 4);
    for p in scaled.pixels() {
        bytes.extend_from_slice(&[p[2], p[1], p[0], 255]);
    }
    let buf = CryptographicBuffer::CreateFromByteArray(&bytes).map_err(err)?;
    let bmp = SoftwareBitmap::CreateCopyWithAlphaFromBuffer(
        &buf,
        BitmapPixelFormat::Bgra8,
        scaled.width() as i32,
        scaled.height() as i32,
        BitmapAlphaMode::Ignore,
    )
    .map_err(err)?;
    let result = engine
        .RecognizeAsync(&bmp)
        .map_err(err)?
        .get()
        .map_err(err)?;
    let mut text = ScreenText {
        width: img.width() as i32,
        height: img.height() as i32,
        lines: Vec::new(),
    };
    let scale_x = img.width() as f32 / scaled.width() as f32;
    let scale_y = img.height() as f32 / scaled.height() as f32;
    for line in result.Lines().map_err(err)? {
        let mut item = ScreenLine::default();
        for word in line.Words().map_err(err)? {
            let rect = word.BoundingRect().map_err(err)?;
            let label = word.Text().map_err(err)?.to_string();
            item.words.push(ScreenWord::new(
                &label,
                rect.X * scale_x,
                rect.Y * scale_y,
                rect.Width * scale_x,
                rect.Height * scale_y,
            ));
        }
        if !item.words.is_empty() {
            text.lines.push(item);
        }
    }
    Ok(text)
}
