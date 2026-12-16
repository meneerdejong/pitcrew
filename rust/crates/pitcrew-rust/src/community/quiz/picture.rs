use eframe::egui::ColorImage;
use image::{ImageFormat, ImageReader};
use std::{
    io::{Cursor, Read},
    sync::{Arc, LazyLock},
    time::Duration,
};
use url::Url;

const HTTP_LIMIT: usize = 4_000_000;
pub(super) fn allowed_url(raw: &str) -> Option<Url> {
    if raw.trim().is_empty() {
        return None;
    }
    let base = Url::parse("https://pit.pitcrewdrive.nl/images/quiz/").ok()?;
    let uri = Url::parse(raw)
        .or_else(|_| base.join(raw.trim_start_matches('/')))
        .ok()?;
    (uri.scheme() == "https"
        && uri.port().is_none()
        && uri.username().is_empty()
        && uri.password().is_none()
        && matches!(
            uri.host_str(),
            Some("pit.pitcrewdrive.nl" | "pitcrewdrive.nl" | "api.pitcrewdrive.nl")
        ))
    .then_some(uri)
}
pub(super) fn fetch(raw: &str) -> Option<ColorImage> {
    let uri = allowed_url(raw)?;
    let http = ureq::AgentBuilder::new()
        .redirects(0)
        .timeout(Duration::from_secs(10))
        .build();
    let response = http.get(uri.as_str()).call().ok()?;
    if !(200..300).contains(&response.status())
        || response
            .header("Content-Length")
            .and_then(|v| v.parse::<usize>().ok())
            .is_some_and(|n| n > HTTP_LIMIT)
    {
        return None;
    }
    let svg = uri.path().to_ascii_lowercase().ends_with(".svg")
        || response
            .header("Content-Type")
            .is_some_and(|v| v.starts_with("image/svg+xml"));
    let mut bytes = Vec::new();
    response
        .into_reader()
        .take(HTTP_LIMIT as u64 + 1)
        .read_to_end(&mut bytes)
        .ok()?;
    if bytes.len() > HTTP_LIMIT {
        return None;
    }
    decode(&bytes, svg)
}

fn decode(bytes: &[u8], svg: bool) -> Option<ColorImage> {
    if svg {
        return vector(bytes);
    }
    let dimensions = ImageReader::new(Cursor::new(bytes))
        .with_guessed_format()
        .ok()?;
    let format = dimensions.format()?;
    if !matches!(
        format,
        ImageFormat::Png | ImageFormat::Jpeg | ImageFormat::WebP
    ) {
        return None;
    }
    let (w, h) = dimensions.into_dimensions().ok()?;
    if w == 0 || h == 0 || w > 2048 || h > 2048 || w * h > 4_000_000 {
        return None;
    }
    let mut reader = ImageReader::with_format(Cursor::new(bytes), format);
    let mut limits = image::Limits::default();
    limits.max_image_width = Some(2048);
    limits.max_image_height = Some(2048);
    limits.max_alloc = Some(64 * 1024 * 1024);
    reader.limits(limits);
    let rgba = reader.decode().ok()?.into_rgba8();
    Some(ColorImage::from_rgba_unmultiplied(
        [w as usize, h as usize],
        rgba.as_raw(),
    ))
}

fn valid_paint(value: &str) -> bool {
    let low = value.to_ascii_lowercase();
    if low.contains('\\') || low.contains("/*") || low.contains("@import") {
        return false;
    }
    let mut rest = low.as_str();
    while let Some((_, tail)) = rest.split_once("url") {
        let after = tail.trim_start();
        if let Some(function) = after.strip_prefix('(') {
            let Some((v, next)) = function.split_once(')') else {
                return false;
            };
            let v = v.trim().trim_matches(['\'', '"']);
            if !v.strip_prefix('#').is_some_and(|id| {
                !id.is_empty()
                    && id
                        .bytes()
                        .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'.' | b'_' | b'-'))
            }) {
                return false;
            }
            rest = next;
        } else {
            rest = tail;
        }
    }
    true
}

fn vector(bytes: &[u8]) -> Option<ColorImage> {
    if bytes.is_empty() || bytes.len() > 32_768 {
        return None;
    }
    let xml = std::str::from_utf8(bytes).ok()?;
    let doc = roxmltree::Document::parse(xml).ok()?;
    if doc.root_element().tag_name().name() != "svg" {
        return None;
    }
    let mut elements = 0;
    let mut path_length = 0;
    for node in doc.descendants() {
        if node.is_pi() {
            return None;
        }
        if node.is_text() && !valid_paint(node.text().unwrap_or("")) {
            return None;
        }
        if !node.is_element() {
            continue;
        }
        elements += 1;
        if elements > 256 || node.ancestors().count() > 18 || node.attributes().len() > 32 {
            return None;
        }
        if node.tag_name().namespace() != Some("http://www.w3.org/2000/svg")
            || !matches!(
                node.tag_name().name(),
                "svg"
                    | "g"
                    | "defs"
                    | "rect"
                    | "line"
                    | "circle"
                    | "ellipse"
                    | "polygon"
                    | "polyline"
                    | "path"
                    | "text"
                    | "linearGradient"
                    | "radialGradient"
                    | "stop"
            )
        {
            return None;
        }
        for a in node.attributes() {
            let v = a.value().trim();
            if v.len() > 1024
                || matches!(
                    a.name(),
                    "filter" | "mask" | "clip-path" | "style" | "href" | "base"
                )
                || !valid_paint(v)
            {
                return None;
            }
            if a.name() == "d" {
                path_length += v.len();
                if path_length > 8192 {
                    return None;
                }
            }
            if node == doc.root_element() && matches!(a.name(), "width" | "height") {
                let dimension = v
                    .trim_end_matches("px")
                    .trim_end_matches('%')
                    .parse::<f32>()
                    .ok()?;
                if !(dimension > 0. && dimension <= 4096.) {
                    return None;
                }
            }
            if node == doc.root_element() && a.name() == "viewBox" {
                let coordinates: Vec<_> = v
                    .split(|c: char| c.is_ascii_whitespace() || c == ',')
                    .filter(|s| !s.is_empty())
                    .map(str::parse::<f32>)
                    .collect::<Result<_, _>>()
                    .ok()?;
                if coordinates.len() != 4
                    || !coordinates.iter().all(|n| n.is_finite())
                    || coordinates[2..].iter().any(|n| *n <= 0. || *n > 4096.)
                {
                    return None;
                }
            }
        }
    }
    use resvg::{tiny_skia, usvg};
    static FONTS: LazyLock<Arc<usvg::fontdb::Database>> = LazyLock::new(|| {
        let mut fonts = usvg::fontdb::Database::new();
        fonts.load_system_fonts();
        Arc::new(fonts)
    });
    let options = usvg::Options {
        fontdb: FONTS.clone(),
        ..Default::default()
    };
    let tree = usvg::Tree::from_data(bytes, &options).ok()?;
    let size = tree.size();
    let scale = (520. / size.width()).min(300. / size.height());
    let w = (size.width() * scale).round().clamp(1., 520.) as u32;
    let h = (size.height() * scale).round().clamp(1., 300.) as u32;
    let mut pixmap = tiny_skia::Pixmap::new(w, h)?;
    resvg::render(
        &tree,
        tiny_skia::Transform::from_scale(scale, scale),
        &mut pixmap.as_mut(),
    );
    Some(ColorImage::from_rgba_premultiplied(
        [w as usize, h as usize],
        pixmap.data(),
    ))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn a_local_sign_renders_and_untrusted_hosts_or_external_vector_content_are_refused() {
        assert_eq!(
            allowed_url("sign.svg").unwrap().as_str(),
            "https://pit.pitcrewdrive.nl/images/quiz/sign.svg"
        );
        assert!(allowed_url("https://example.invalid/sign.svg").is_none());
        assert!(allowed_url("https://who@pit.pitcrewdrive.nl/sign.svg").is_none());
        let img=decode(br#"<svg xmlns="http://www.w3.org/2000/svg" width="40" height="30"><rect width="40" height="30" fill="red"/></svg>"#,true).unwrap();
        assert_eq!(img.size, [400, 300]);
        assert_eq!(img.pixels[100], eframe::egui::Color32::RED);
        assert!(decode(
            br#"<svg xmlns="http://www.w3.org/2000/svg"><image href="unavailable"/></svg>"#,
            true
        )
        .is_none());
    }
}
