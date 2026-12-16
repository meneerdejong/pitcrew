//! The little of WebSocket (RFC 6455) the Assetto Corsa link needs, on the standard library alone: the server's side
//! of the handshake (one SHA-1 and its base64) and the frames of text messages.
//!
//! The C# `AcProximityServer` does the handshake by hand too and leaves the frames to .NET's
//! `WebSocket.CreateFromStream`; this is that part.

use std::io::{self, Read, Write};

/// Fixed key from the WebSocket standard (RFC 6455).
const HANDSHAKE_GUID: &str = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

/// SHA-1 (FIPS 180-4). Written out here because the crate takes no hashing dependency for one handshake.
fn sha1(data: &[u8]) -> [u8; 20] {
    let mut h: [u32; 5] = [0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476, 0xC3D2E1F0];
    let mut message = data.to_vec();
    message.push(0x80);
    while message.len() % 64 != 56 {
        message.push(0);
    }
    message.extend_from_slice(&((data.len() as u64) * 8).to_be_bytes());
    for block in message.chunks_exact(64) {
        let mut w = [0u32; 80];
        for (i, word) in block.chunks_exact(4).enumerate() {
            w[i] = u32::from_be_bytes([word[0], word[1], word[2], word[3]]);
        }
        for i in 16..80 {
            w[i] = (w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16]).rotate_left(1);
        }
        let [mut a, mut b, mut c, mut d, mut e] = h;
        for (i, word) in w.iter().enumerate() {
            let (f, k) = match i {
                0..=19 => ((b & c) | (!b & d), 0x5A827999),
                20..=39 => (b ^ c ^ d, 0x6ED9EBA1),
                40..=59 => ((b & c) | (b & d) | (c & d), 0x8F1BBCDC),
                _ => (b ^ c ^ d, 0xCA62C1D6u32),
            };
            let next = a.rotate_left(5).wrapping_add(f).wrapping_add(e).wrapping_add(k).wrapping_add(*word);
            e = d;
            d = c;
            c = b.rotate_left(30);
            b = a;
            a = next;
        }
        for (sum, value) in h.iter_mut().zip([a, b, c, d, e]) {
            *sum = sum.wrapping_add(value);
        }
    }
    let mut digest = [0u8; 20];
    for (bytes, word) in digest.chunks_exact_mut(4).zip(h) {
        bytes.copy_from_slice(&word.to_be_bytes());
    }
    digest
}

fn base64(data: &[u8]) -> String {
    const ALPHABET: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut text = String::with_capacity(data.len().div_ceil(3) * 4);
    for chunk in data.chunks(3) {
        let bits = (chunk[0] as u32) << 16 | (*chunk.get(1).unwrap_or(&0) as u32) << 8 | *chunk.get(2).unwrap_or(&0) as u32;
        text.push(ALPHABET[(bits >> 18) as usize & 63] as char);
        text.push(ALPHABET[(bits >> 12) as usize & 63] as char);
        text.push(if chunk.len() > 1 { ALPHABET[(bits >> 6) as usize & 63] as char } else { '=' });
        text.push(if chunk.len() > 2 { ALPHABET[bits as usize & 63] as char } else { '=' });
    }
    text
}

/// The Sec-WebSocket-Accept value for a client's Sec-WebSocket-Key.
pub(crate) fn accept_key(key: &str) -> String {
    base64(&sha1(format!("{key}{HANDSHAKE_GUID}").as_bytes()))
}

/// What the server answers to the HTTP upgrade.
pub(crate) fn handshake_response(key: &str) -> Vec<u8> {
    format!("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {}\r\n\r\n", accept_key(key))
        .into_bytes()
}

/// The Sec-WebSocket-Key of an HTTP upgrade request that is complete (it ends in an empty line); `None` for a
/// complete request that is no WebSocket.
pub(crate) fn handshake_key(request: &str) -> Option<String> {
    request.split("\r\n").find_map(|line| {
        let name = line.get(..18)?;
        name.eq_ignore_ascii_case("Sec-WebSocket-Key:").then(|| line[18..].trim().to_owned())
    })
}

pub(crate) const OP_CONTINUATION: u8 = 0;
pub(crate) const OP_TEXT: u8 = 1;
pub(crate) const OP_BINARY: u8 = 2;
pub(crate) const OP_CLOSE: u8 = 8;
pub(crate) const OP_PING: u8 = 9;
pub(crate) const OP_PONG: u8 = 10;

/// The head of one frame: what follows is `length` bytes of payload, to be unmasked with `mask`.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) struct FrameHead {
    pub fin: bool,
    pub opcode: u8,
    pub mask: Option<[u8; 4]>,
    pub length: u64,
}

/// Reads the head of a frame. An error of kind `InvalidData` for reserved bits or a control frame that is fragmented
/// or longer than 125 bytes.
pub(crate) fn read_frame_head(stream: &mut impl Read) -> io::Result<FrameHead> {
    let mut start = [0u8; 2];
    stream.read_exact(&mut start)?;
    let (fin, opcode) = (start[0] & 0x80 != 0, start[0] & 0x0F);
    let masked = start[1] & 0x80 != 0;
    let mut length = (start[1] & 0x7F) as u64;
    if start[0] & 0x70 != 0 || (opcode >= 8 && (!fin || length > 125)) {
        return Err(io::Error::new(io::ErrorKind::InvalidData, "WebSocket frame the protocol does not allow"));
    }
    if length == 126 {
        let mut extended = [0u8; 2];
        stream.read_exact(&mut extended)?;
        length = u16::from_be_bytes(extended) as u64;
    } else if length == 127 {
        let mut extended = [0u8; 8];
        stream.read_exact(&mut extended)?;
        length = u64::from_be_bytes(extended);
    }
    let mask = if masked {
        let mut key = [0u8; 4];
        stream.read_exact(&mut key)?;
        Some(key)
    } else {
        None
    };
    Ok(FrameHead { fin, opcode, mask, length })
}

/// Takes the client's mask off a payload.
pub(crate) fn unmask(payload: &mut [u8], mask: [u8; 4]) {
    for (i, byte) in payload.iter_mut().enumerate() {
        *byte ^= mask[i % 4];
    }
}

/// One whole frame; `mask` for a client's frame (a server's frames go out unmasked).
pub(crate) fn encode_frame(opcode: u8, payload: &[u8], mask: Option<[u8; 4]>) -> Vec<u8> {
    let mut frame = vec![0x80 | opcode];
    let masked = if mask.is_some() { 0x80 } else { 0 };
    match payload.len() {
        length @ 0..=125 => frame.push(masked | length as u8),
        length @ 126..=65535 => {
            frame.push(masked | 126);
            frame.extend_from_slice(&(length as u16).to_be_bytes());
        }
        length => {
            frame.push(masked | 127);
            frame.extend_from_slice(&(length as u64).to_be_bytes());
        }
    }
    match mask {
        Some(key) => {
            frame.extend_from_slice(&key);
            let start = frame.len();
            frame.extend_from_slice(payload);
            unmask(&mut frame[start..], key);
        }
        None => frame.extend_from_slice(payload),
    }
    frame
}

pub(crate) fn write_frame(stream: &mut impl Write, opcode: u8, payload: &[u8]) -> io::Result<()> {
    stream.write_all(&encode_frame(opcode, payload, None))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn hex(bytes: &[u8]) -> String {
        bytes.iter().map(|byte| format!("{byte:02x}")).collect()
    }

    #[test]
    fn sha1_of_the_standard_vectors() {
        assert_eq!(hex(&sha1(b"")), "da39a3ee5e6b4b0d3255bfef95601890afd80709");
        assert_eq!(hex(&sha1(b"abc")), "a9993e364706816aba3e25717850c26c9cd0d89d");
        assert_eq!(hex(&sha1(b"abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq")), "84983e441c3bd26ebaae4aa1f95129e5e54670f1");
    }

    #[test]
    fn base64_with_and_without_padding() {
        assert_eq!((base64(b""), base64(b"f"), base64(b"fo"), base64(b"foo")), ("".into(), "Zg==".into(), "Zm8=".into(), "Zm9v".into()));
        assert_eq!(base64(b"foobar"), "Zm9vYmFy");
        assert_eq!(base64(&[0xFB, 0xFF]), "+/8=");
    }

    #[test]
    fn the_handshake_of_the_standard() {
        // The example of RFC 6455, section 1.3.
        assert_eq!(accept_key("dGhlIHNhbXBsZSBub25jZQ=="), "s3pPLMBiTxaQ9kYGzzhZRbK+xOo=");
        let request = "GET / HTTP/1.1\r\nHost: 127.0.0.1:4581\r\nUpgrade: websocket\r\nsec-websocket-key:  dGhlIHNhbXBsZSBub25jZQ== \r\n\r\n";
        assert_eq!(handshake_key(request).as_deref(), Some("dGhlIHNhbXBsZSBub25jZQ=="));
        assert_eq!(handshake_key("GET / HTTP/1.1\r\nHost: 127.0.0.1:4581\r\n\r\n"), None);
        let response = String::from_utf8(handshake_response("dGhlIHNhbXBsZSBub25jZQ==")).unwrap();
        assert!(response.starts_with("HTTP/1.1 101 Switching Protocols\r\n"));
        assert!(response.ends_with("Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo=\r\n\r\n"));
    }

    #[test]
    fn frames_round_trip_at_every_length_form() {
        for length in [0usize, 5, 125, 126, 65535, 65536] {
            let payload: Vec<u8> = (0..length).map(|i| (i * 7) as u8).collect();
            for mask in [None, Some([0x12, 0x34, 0x56, 0x78])] {
                let frame = encode_frame(OP_TEXT, &payload, mask);
                let mut stream = frame.as_slice();
                let head = read_frame_head(&mut stream).unwrap();
                assert_eq!(head, FrameHead { fin: true, opcode: OP_TEXT, mask, length: length as u64 });
                let mut body = stream.to_vec();
                assert_eq!(body.len(), length);
                if let Some(key) = head.mask {
                    unmask(&mut body, key);
                }
                assert_eq!(body, payload);
            }
        }
        // The masked "Hello" of RFC 6455, section 5.7.
        let mut stream: &[u8] = &[0x81, 0x85, 0x37, 0xfa, 0x21, 0x3d, 0x7f, 0x9f, 0x4d, 0x51, 0x58];
        let head = read_frame_head(&mut stream).unwrap();
        let mut body = stream.to_vec();
        unmask(&mut body, head.mask.unwrap());
        assert_eq!(body, b"Hello");
    }

    #[test]
    fn frames_the_protocol_does_not_allow_are_errors() {
        // A reserved bit, a fragmented ping, a close that is too long, a frame cut short.
        for bad in [&[0xC1u8, 0x00][..], &[0x09, 0x00], &[0x88, 126, 0, 200], &[0x81]] {
            let mut stream = bad;
            assert!(read_frame_head(&mut stream).is_err());
        }
        let mut written = Vec::new();
        write_frame(&mut written, OP_PONG, b"hi").unwrap();
        assert_eq!(written, [0x8A, 2, b'h', b'i']);
    }
}
