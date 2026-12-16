//! Port of `SharedMemory/OnlineLobby.cs`.
//!
//! The online server of a session as a lobby id: everyone on that server gets the same id, and the server puts the
//! PitCrew users with one id in one voice room. Only the hash leaves the PC, never the address or the server's name.
//!
//! What each game tells about its online session (checked 26 October 2026):
//! - AMS2, RaceRoom: no server identity, but the names of everyone in the session; the server matches on those names.
//! - LMU: the server's name, public IP and port in the scoring info (mGameMode 2 = client, 3 = server and client),
//!   and the names too.
//! - Assetto Corsa: no names in shared memory; the server comes from race.ini (the C# `AcOnlineLobby`).
//! - ACC, AC EVO: only an "is online" flag and car positions without names. Nothing that tells which server; no room.
//! - ACR, BeamNG, Dirt Rally 2, RBR: single-car telemetry, no online session in what PitCrew reads; no room.

/// 24 hex characters for game + server, the same form as the C# `AcOnlineLobby`: the first 12 bytes of the SHA-256
/// of "game|server".
pub fn id(game: &str, server: &str) -> String {
    let hash = sha256(format!("{game}|{server}").as_bytes());
    hash[..12].iter().map(|byte| format!("{byte:02x}")).collect()
}

/// LMU's server, or `None` offline. Address, port and name when the game gives an address; the name alone only when
/// it does not (two servers may share a name). Should two drivers on one server still get different ids, the server
/// matches them on the names in the field instead.
pub fn for_lmu(game_mode: u8, port: u16, public_ip: u32, server_name: &str) -> Option<String> {
    if !matches!(game_mode, 2 | 3) {
        return None;
    }
    let server_name = server_name.trim();
    if public_ip != 0 && port != 0 {
        return Some(id("lmu", &format!("{public_ip}:{port}|{server_name}")));
    }
    if server_name.is_empty() {
        None
    } else {
        Some(id("lmu", &format!("name:{server_name}")))
    }
}

/// SHA-256 (FIPS 180-4). Written out here because the crate takes no hashing dependency for one 12-byte id.
pub(crate) fn sha256(data: &[u8]) -> [u8; 32] {
    const K: [u32; 64] = [
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5, 0xd807aa98,
        0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174, 0xe49b69c1, 0xefbe4786,
        0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da, 0x983e5152, 0xa831c66d, 0xb00327c8,
        0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967, 0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13,
        0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85, 0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819,
        0xd6990624, 0xf40e3585, 0x106aa070, 0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a,
        0x5b9cca4f, 0x682e6ff3, 0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7,
        0xc67178f2,
    ];
    let mut state: [u32; 8] =
        [0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19];

    // The message, a 1 bit, zeros up to 56 bytes modulo 64, and the length in bits.
    let mut message = data.to_vec();
    message.push(0x80);
    while message.len() % 64 != 56 {
        message.push(0);
    }
    message.extend_from_slice(&((data.len() as u64) * 8).to_be_bytes());

    for block in message.chunks_exact(64) {
        let mut w = [0u32; 64];
        for (i, word) in block.chunks_exact(4).enumerate() {
            w[i] = u32::from_be_bytes([word[0], word[1], word[2], word[3]]);
        }
        for i in 16..64 {
            let s0 = w[i - 15].rotate_right(7) ^ w[i - 15].rotate_right(18) ^ (w[i - 15] >> 3);
            let s1 = w[i - 2].rotate_right(17) ^ w[i - 2].rotate_right(19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16].wrapping_add(s0).wrapping_add(w[i - 7]).wrapping_add(s1);
        }
        let [mut a, mut b, mut c, mut d, mut e, mut f, mut g, mut h] = state;
        for i in 0..64 {
            let s1 = e.rotate_right(6) ^ e.rotate_right(11) ^ e.rotate_right(25);
            let choice = (e & f) ^ (!e & g);
            let t1 = h.wrapping_add(s1).wrapping_add(choice).wrapping_add(K[i]).wrapping_add(w[i]);
            let s0 = a.rotate_right(2) ^ a.rotate_right(13) ^ a.rotate_right(22);
            let majority = (a & b) ^ (a & c) ^ (b & c);
            let t2 = s0.wrapping_add(majority);
            h = g;
            g = f;
            f = e;
            e = d.wrapping_add(t1);
            d = c;
            c = b;
            b = a;
            a = t1.wrapping_add(t2);
        }
        for (slot, value) in state.iter_mut().zip([a, b, c, d, e, f, g, h]) {
            *slot = slot.wrapping_add(value);
        }
    }

    let mut out = [0u8; 32];
    for (bytes, word) in out.chunks_exact_mut(4).zip(state) {
        bytes.copy_from_slice(&word.to_be_bytes());
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn hex(bytes: &[u8]) -> String {
        bytes.iter().map(|byte| format!("{byte:02x}")).collect()
    }

    #[test]
    fn sha256_matches_the_standard_vectors() {
        assert_eq!(hex(&sha256(b"")), "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
        assert_eq!(hex(&sha256(b"abc")), "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
        assert_eq!(
            hex(&sha256(b"abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq")),
            "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1"
        );
        // 56 bytes of padding boundary and a message of more than one block.
        assert_eq!(hex(&sha256(&[b'a'; 1000])), "41edece42d63e8d9bf515a9ba6932e1c20cbc9f5a5d134645adb5db1b9737ea3");
    }

    #[test]
    fn id_is_24_lower_case_hex_of_game_and_server() {
        // The values .NET's SHA256 gives for the same text (computed on Station, 30 November 2026): the server
        // compares ids from the C# app and from this one.
        assert_eq!(id("lmu", "name:PitCrew"), "e80748a74b02a9ea96f525e9");
        assert_eq!(id("lmu", "16909060:54297|PitCrew"), "6f6808fb95d5c3c51ca3472c");
        assert_eq!(id("lmu", "name:PitCrew"), hex(&sha256(b"lmu|name:PitCrew"))[..24]);
        assert_ne!(id("lmu", "name:PitCrew"), id("ac", "name:PitCrew"));
    }

    #[test]
    fn lmu_gives_a_room_only_online() {
        assert_eq!(for_lmu(0, 54297, 0x0102_0304, "PitCrew"), None);
        assert_eq!(for_lmu(1, 54297, 0x0102_0304, "PitCrew"), None);
        // Address and port when the game gives them: the name is part of the id, trimmed.
        let client = for_lmu(2, 54297, 16_909_060, "  PitCrew ").unwrap();
        assert_eq!(client, id("lmu", "16909060:54297|PitCrew"));
        assert_eq!(for_lmu(3, 54297, 16_909_060, "PitCrew"), Some(client));
        // No address: the name alone, and nothing without a name.
        assert_eq!(for_lmu(2, 0, 16_909_060, "PitCrew"), Some(id("lmu", "name:PitCrew")));
        assert_eq!(for_lmu(2, 54297, 0, "PitCrew"), Some(id("lmu", "name:PitCrew")));
        assert_eq!(for_lmu(2, 0, 0, "   "), None);
    }
}
