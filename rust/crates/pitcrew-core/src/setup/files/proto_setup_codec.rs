//! Port of `Setup/Files/ProtoSetupCodec.cs`.
//!
//! AC EVO saves a setup (`Documents\ACE\Car Setups\<car>\<track>\*.carsetup`) as protobuf with no published schema.
//! This walks the wire format: every float and whole number becomes a value named by its field path, `2[1].2.1` =
//! the second field 2, in it field 2, in that field 1; a packed list of floats gets `[i]` per item. Floats are four
//! bytes wherever they sit, so writing one never moves another byte. What a path means (the MX-5 Cup: `2[n].1` looks
//! like the spring of wheel n, `4[n].1` its pressure in psi) is not mapped yet: that wants a setup saved in the game
//! before and after one known click.

use super::setup_file::{format_error, SetupFormatError, SetupValue, SetupValueKind, ValueEncoding};
use crate::setup::text::round_trip_f32;
use std::collections::HashMap;

const MAX_DEPTH: usize = 16;

pub(crate) fn read(data: &[u8]) -> Result<Vec<SetupValue>, SetupFormatError> {
    let mut values = Vec::new();
    if !try_walk(data, 0, data.len(), "", &mut values, 0) {
        return format_error("Assetto Corsa EVO: the file is not a setup this reader knows.");
    }
    Ok(values)
}

fn try_walk(b: &[u8], from: usize, to: usize, path: &str, values: &mut Vec<SetupValue>, depth: usize) -> bool {
    if depth > MAX_DEPTH {
        return false;
    }
    // First pass: is this a message at all, and which fields repeat (those get an index in the path).
    let mut fields: Vec<(i32, u32, usize, usize)> = Vec::new();
    let mut i = from;
    while i < to {
        let Some(key) = try_varint(b, &mut i, to) else { return false };
        let (field, wire) = ((key >> 3) as i32, (key & 7) as u32);
        if field == 0 {
            return false;
        }
        let mut start = i;
        match wire {
            0 => {
                if try_varint(b, &mut i, to).is_none() {
                    return false;
                }
            }
            1 => i += 8,
            5 => i += 4,
            2 => {
                let Some(n) = try_varint(b, &mut i, to).filter(|n| *n <= (to - i) as u64) else { return false };
                start = i;
                i += n as usize;
            }
            _ => return false,
        }
        if i > to {
            return false;
        }
        fields.push((field, wire, start, i - start));
    }

    let mut count: HashMap<i32, usize> = HashMap::new();
    for (field, ..) in &fields {
        *count.entry(*field).or_insert(0) += 1;
    }
    let mut seen: HashMap<i32, usize> = HashMap::new();
    let mut local = Vec::new();
    for (field, wire, start, length) in fields {
        let nth = seen.entry(field).or_insert(0);
        let seg = if count[&field] > 1 { format!("{field}[{nth}]") } else { format!("{field}") };
        *nth += 1;
        let p = if path.is_empty() { seg } else { format!("{path}.{seg}") };
        match wire {
            5 => local.push(float(p, b, start)),
            0 => {
                let mut at = start;
                let v = try_varint(b, &mut at, to).unwrap_or(0);
                local.push(SetupValue {
                    encoding: ValueEncoding::Varint,
                    ..SetupValue::at(p, v.to_string(), SetupValueKind::Number, start, at - start)
                });
            }
            2 => {
                // Text (a name), a nested message, or a packed list of floats, in that order of belief.
                if length > 0 && is_text(b, start, length) {
                    continue;
                }
                let mut nested = Vec::new();
                if try_walk(b, start, start + length, &p, &mut nested, depth + 1) {
                    local.append(&mut nested);
                } else if length % 4 == 0 {
                    for k in 0..length / 4 {
                        local.push(float(format!("{p}[{k}]"), b, start + 4 * k));
                    }
                }
            }
            _ => {}
        }
    }
    values.append(&mut local);
    true
}

fn float(key: String, b: &[u8], at: usize) -> SetupValue {
    let value = f32::from_le_bytes([b[at], b[at + 1], b[at + 2], b[at + 3]]);
    SetupValue {
        encoding: ValueEncoding::Float32,
        ..SetupValue::at(key, round_trip_f32(value), SetupValueKind::Number, at, 4)
    }
}

fn is_text(b: &[u8], start: usize, length: usize) -> bool {
    b[start..start + length].iter().all(|c| (0x20..=0x7e).contains(c))
}

/// A varint at `i`, which moves past it; `None` when the bytes run out before it ends or it is longer than ten bytes.
fn try_varint(b: &[u8], i: &mut usize, to: usize) -> Option<u64> {
    let mut value = 0u64;
    let mut shift = 0;
    while shift < 64 {
        if *i >= to {
            return None;
        }
        let c = b[*i];
        *i += 1;
        value |= u64::from(c & 0x7f) << shift;
        if c < 0x80 {
            return Some(value);
        }
        shift += 7;
    }
    None
}

pub(crate) fn varint(mut v: u64) -> Vec<u8> {
    let mut out = Vec::new();
    loop {
        let c = (v & 0x7f) as u8;
        v >>= 7;
        out.push(if v != 0 { c | 0x80 } else { c });
        if v == 0 {
            break;
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn varints_are_written_and_read_back() {
        for (value, bytes) in [(0u64, vec![0u8]), (1, vec![1]), (127, vec![0x7f]), (128, vec![0x80, 1]), (300, vec![0xac, 2])] {
            assert_eq!(varint(value), bytes);
            let mut i = 0;
            assert_eq!(try_varint(&bytes, &mut i, bytes.len()), Some(value));
            assert_eq!(i, bytes.len());
        }
        assert_eq!(varint(u64::MAX).len(), 10);
        let mut i = 0;
        assert_eq!(try_varint(&varint(u64::MAX), &mut i, 10), Some(u64::MAX));
        // Cut short, or never ending.
        let mut i = 0;
        assert_eq!(try_varint(&[0x80, 0x80], &mut i, 2), None);
        let mut i = 0;
        assert_eq!(try_varint(&[0xff; 11], &mut i, 11), None);
    }

    fn keys(data: &[u8]) -> Vec<String> {
        read(data).unwrap().iter().map(|v| format!("{}={}", v.key, v.raw)).collect()
    }

    #[test]
    fn fields_are_named_by_their_path() {
        // field 1 varint 150; field 2 (twice) float; field 3: a name (skipped); field 4: nested { 1: varint 5 };
        // field 5: fixed64 (no value); field 6: four bytes that are no message: one packed float.
        let mut data = vec![0x08, 0x96, 0x01];
        data.extend([0x15]);
        data.extend(1.5f32.to_le_bytes());
        data.extend([0x15]);
        data.extend((-2.25f32).to_le_bytes());
        data.extend([0x1a, 0x03, b'M', b'X', b'5']);
        data.extend([0x22, 0x02, 0x08, 0x05]);
        data.extend([0x29, 1, 2, 3, 4, 5, 6, 7, 8]);
        data.extend([0x32, 0x04]);
        data.extend(8800f32.to_le_bytes());
        assert_eq!(keys(&data), ["1=150", "2[0]=1.5", "2[1]=-2.25", "4.1=5", "6[0]=8800"]);
        let values = read(&data).unwrap();
        assert_eq!((values[0].start, values[0].length, values[0].encoding), (1, 2, ValueEncoding::Varint));
        assert_eq!((values[1].start, values[1].length, values[1].encoding), (4, 4, ValueEncoding::Float32));
        assert_eq!(values[1].number(), Some(1.5));
    }

    #[test]
    fn what_is_no_message_is_refused() {
        assert!(read(&[0x00, 0x01]).is_err(), "field 0");
        assert!(read(&[0x0b]).is_err(), "a wire type that does not exist");
        assert!(read(&[0x0d, 0x00, 0x00]).is_err(), "a float cut short");
        assert!(read(&[0x0a, 0x05, 0x01]).is_err(), "a length past the end");
        assert!(read(&[0x08]).is_err(), "a varint cut short");
        assert!(read(&[]).unwrap().is_empty(), "an empty file is an empty setup");
    }
}
