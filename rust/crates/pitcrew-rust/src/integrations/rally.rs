use super::{atomic, State};
use std::{
    fs,
    io::{self, Write},
    path::Path,
};
pub(super) const DR_FILE: &str = "hardware_settings_config.xml";
pub(super) const RBR_FILE: &str = "RichardBurnsRally.ini";
const ENDPOINT: &str = "127.0.0.1:6777";

fn backup(path: &Path, bytes: &[u8]) -> io::Result<()> {
    let mut name = path.as_os_str().to_os_string();
    name.push(".pitcrew.bak");
    if Path::new(&name).is_file() {
        return Ok(());
    }
    let mut temp = tempfile::NamedTempFile::new_in(path.parent().unwrap())?;
    temp.write_all(bytes)?;
    temp.as_file().sync_all()?;
    match temp.persist_noclobber(name) {
        Ok(_) => Ok(()),
        Err(e) if e.error.kind() == io::ErrorKind::AlreadyExists => Ok(()),
        Err(e) => Err(e.error),
    }
}

enum Encoding {
    Utf8,
    Utf8Bom,
    Utf16(bool),
}
fn xml_text(bytes: &[u8]) -> io::Result<(String, Encoding)> {
    let invalid = || io::Error::new(io::ErrorKind::InvalidData, DR_FILE);
    for (bom, le) in [([0xff, 0xfe], true), ([0xfe, 0xff], false)] {
        if let Some(rest) = bytes.strip_prefix(&bom) {
            if rest.len() % 2 != 0 {
                return Err(invalid());
            }
            let words: Vec<_> = rest
                .chunks_exact(2)
                .map(|p| {
                    if le {
                        u16::from_le_bytes([p[0], p[1]])
                    } else {
                        u16::from_be_bytes([p[0], p[1]])
                    }
                })
                .collect();
            return Ok((
                String::from_utf16(&words).map_err(|_| invalid())?,
                Encoding::Utf16(le),
            ));
        }
    }
    let (body, enc) = bytes
        .strip_prefix(&[0xef, 0xbb, 0xbf])
        .map_or((bytes, Encoding::Utf8), |b| (b, Encoding::Utf8Bom));
    Ok((
        std::str::from_utf8(body).map_err(|_| invalid())?.to_owned(),
        enc,
    ))
}

fn encoded(text: &str, enc: Encoding) -> Vec<u8> {
    match enc {
        Encoding::Utf8 => text.as_bytes().to_vec(),
        Encoding::Utf8Bom => [&[0xef, 0xbb, 0xbf], text.as_bytes()].concat(),
        Encoding::Utf16(le) => {
            let mut out = if le {
                vec![0xff, 0xfe]
            } else {
                vec![0xfe, 0xff]
            };
            for c in text.encode_utf16() {
                out.extend(if le { c.to_le_bytes() } else { c.to_be_bytes() });
            }
            out
        }
    }
}

pub(super) fn dirt(path: &Path) -> (State, u16) {
    let Ok((text, _)) = fs::read(path).and_then(|b| xml_text(&b)) else {
        return (State::Missing, 20777);
    };
    let Ok(doc) = roxmltree::Document::parse(&text) else {
        return (State::Missing, 20777);
    };
    let Some(udp) = doc
        .descendants()
        .filter(|n| n.has_tag_name("motion_platform"))
        .find_map(|n| n.children().find(|c| c.has_tag_name("udp")))
    else {
        return (State::Off, 20777);
    };
    let port = udp
        .attribute("port")
        .and_then(|v| v.parse::<u16>().ok())
        .filter(|p| *p > 0)
        .unwrap_or(20777);
    let status = if !udp
        .attribute("enabled")
        .is_some_and(|v| v.eq_ignore_ascii_case("true"))
    {
        State::Off
    } else if udp.attribute("extradata") != Some("3") {
        State::WrongFormat
    } else {
        State::Ready
    };
    (status, port)
}

fn close_of_start(text: &str, start: usize) -> usize {
    let mut quote = None;
    for (i, c) in text[start..].char_indices() {
        match quote {
            Some(q) if c == q => quote = None,
            Some(_) => {}
            None if matches!(c, '\'' | '"') => quote = Some(c),
            None if c == '>' => return start + i,
            _ => {}
        }
    }
    unreachable!("validated opening tag")
}
fn insert_child(text: &mut String, start: usize, tag: &str, child: &str) {
    let end = close_of_start(text, start);
    if text[..end].ends_with('/') {
        text.replace_range(end - 1..=end, &format!(">{child}</{tag}>"));
    } else {
        text.insert_str(end + 1, child);
    }
}

pub(super) fn enable_dirt(path: &Path) -> io::Result<()> {
    let original = fs::read(path)?;
    let (mut text, enc) = xml_text(&original)?;
    const DEFAULTS: [(&str, &str); 5] = [
        ("enabled", "true"),
        ("extradata", "3"),
        ("ip", "127.0.0.1"),
        ("port", "20777"),
        ("delay", "1"),
    ];
    let new_udp =
        "<udp enabled=\"true\" extradata=\"3\" ip=\"127.0.0.1\" port=\"20777\" delay=\"1\" />";
    let doc = roxmltree::Document::parse(&text).map_err(io::Error::other)?;
    let motion = doc
        .descendants()
        .find(|n| n.has_tag_name("motion_platform"));
    if let Some(udp) = motion.and_then(|m| m.children().find(|n| n.has_tag_name("udp"))) {
        let end = close_of_start(&text, udp.range().start);
        let at = end - usize::from(text[..end].ends_with('/'));
        let mut edits = Vec::new();
        let mut added = String::new();
        for (key, value) in DEFAULTS {
            if let Some(a) = udp.attribute_node(key) {
                if matches!(key, "enabled" | "extradata") && a.value() != value {
                    edits.push((a.range_value(), value.to_string()));
                }
            } else {
                added.push_str(&format!(" {key}=\"{value}\""));
            }
        }
        edits.push((at..at, added));
        edits.sort_by_key(|(r, _)| std::cmp::Reverse(r.start));
        for (r, value) in edits {
            text.replace_range(r, &value);
        }
    } else if let Some(m) = motion {
        let at = m.range().start;
        insert_child(&mut text, at, "motion_platform", new_udp);
    } else {
        let root = doc.root_element();
        let at = root.range().start;
        let end = text[at + 1..]
            .find(|c: char| c.is_whitespace() || matches!(c, '/' | '>'))
            .unwrap()
            + at
            + 1;
        let name = text[at + 1..end].to_owned();
        insert_child(
            &mut text,
            at,
            &name,
            &format!("<motion_platform>{new_udp}</motion_platform>"),
        );
    }
    roxmltree::Document::parse(&text).map_err(io::Error::other)?;
    backup(path, &original)?;
    atomic(path, &encoded(&text, enc))
}

fn section(lines: &[String]) -> Option<std::ops::Range<usize>> {
    let start = lines
        .iter()
        .position(|s| s.trim().eq_ignore_ascii_case("[NGP]"))?
        + 1;
    let end = lines[start..]
        .iter()
        .position(|s| s.trim_start().starts_with('['))
        .map_or(lines.len(), |i| start + i);
    Some(start..end)
}
fn key<'a>(line: &'a str, name: &str) -> Option<&'a str> {
    let (k, v) = line.trim().split_once('=')?;
    k.trim().eq_ignore_ascii_case(name).then_some(v.trim())
}

pub(super) fn rbr(path: &Path) -> State {
    let Ok(bytes) = fs::read(path) else {
        return State::Missing;
    };
    let text: String = bytes.into_iter().map(char::from).collect();
    let lines: Vec<String> = text.lines().map(str::to_owned).collect();
    let Some(range) = section(&lines) else {
        return State::Missing;
    };
    let value = |k| lines[range.clone()].iter().rev().find_map(|l| key(l, k));
    if value("udpTelemetry") == Some("1")
        && value("udpTelemetryEndpoints")
            .is_some_and(|v| v.split(',').any(|e| e.trim() == ENDPOINT))
    {
        State::Ready
    } else {
        State::Off
    }
}

pub(super) fn enable_rbr(path: &Path) -> io::Result<()> {
    let original = fs::read(path)?;
    let raw: String = original.iter().copied().map(char::from).collect();
    let newline = if raw.contains("\r\n") { "\r\n" } else { "\n" };
    let mut lines: Vec<String> = raw
        .replace("\r\n", "\n")
        .split('\n')
        .map(str::to_owned)
        .collect();
    let mut range = section(&lines).ok_or_else(|| io::Error::other("[NGP]"))?;
    for k in ["udpTelemetry", "udpTelemetryEndpoints"] {
        let matching: Vec<_> = range
            .clone()
            .filter(|i| key(&lines[*i], k).is_some())
            .collect();
        let value = if k == "udpTelemetry" {
            "1".into()
        } else {
            let old = matching
                .last()
                .and_then(|i| key(&lines[*i], k))
                .unwrap_or("");
            let mut parts: Vec<_> = old
                .split(',')
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .collect();
            if !parts.contains(&ENDPOINT) {
                parts.push(ENDPOINT);
            }
            parts.join(",")
        };
        let line = format!("{k}={value}");
        if matching.is_empty() {
            lines.insert(range.end, line);
            range.end += 1;
        } else {
            for i in matching {
                lines[i].clone_from(&line);
            }
        }
    }
    backup(path, &original)?;
    atomic(
        path,
        &lines
            .join(newline)
            .chars()
            .map(|c| c as u8)
            .collect::<Vec<_>>(),
    )
}
