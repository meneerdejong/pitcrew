//! Madness Engine asset-format transforms, as used in the existing PaintBooth reader.
pub(super) fn key(raw: &[u8]) -> Option<Vec<u8>> {
    let end = raw.iter().position(|b| *b == 0).unwrap_or(raw.len());
    if end == 0 || end > 256 {
        return None;
    }
    let mut bytes = raw[..end].to_vec();
    for (i, b) in bytes.iter_mut().enumerate() {
        *b ^= [0xac, 0xc7, 0x91][i % 3];
    }
    for pair in bytes.chunks_exact_mut(2) {
        pair.swap(0, 1);
    }
    Some(bytes)
}
pub(super) fn rc4(key: &[u8], data: &mut [u8]) {
    let mut state: [u8; 256] = std::array::from_fn(|i| i as u8);
    let mut j = 0u8;
    for i in 0..256 {
        j = j.wrapping_add(state[i]).wrapping_add(key[i % key.len()]);
        state.swap(i, j as usize);
    }
    let (mut i, mut j) = (0u8, 0u8);
    for byte in data {
        i = i.wrapping_add(1);
        j = j.wrapping_add(state[i as usize]);
        state.swap(i as usize, j as usize);
        *byte ^= state[state[i as usize].wrapping_add(state[j as usize]) as usize];
    }
}
const ROUNDS: usize = 30;
fn schedule() -> [u32; 64] {
    const SEED: [u32; 11] = [
        0xbb9fcbf5, 0xb296fa98, 0xdd9ccbdb, 0x96c2e3f2, 0x93e8dcf3, 0xbadbbc99, 0xcc9acd89,
        0xaae9bc98, 0xa8f9a8c5, 0xb6d8fbd0, 0xc6cea888,
    ];
    let mut tk = [0u32; 44];
    for (out, seed) in tk.chunks_exact_mut(4).zip(SEED) {
        let v = seed.to_le_bytes();
        out.copy_from_slice(&[v[1] as u32, v[3] as u32, v[0] as u32, v[2] as u32]);
    }
    let mut s = [0u32; 64];
    s[0] = 0xb7e15163;
    for i in 1..64 {
        s[i] = s[i - 1].wrapping_add(0x9e3779b9);
    }
    let (mut a, mut b) = (0u32, 0u32);
    for x in 0..3 * 64 {
        let i = x % 64;
        let j = x % 44;
        a = s[i].wrapping_add(a).wrapping_add(b).rotate_left(3);
        s[i] = a;
        let mut k = tk[j];
        if x < 44 {
            k ^= (0xaeb3f79au32 >> (j % 4 * 8)) & 255;
        }
        let shift = a.wrapping_add(b);
        b = k.wrapping_add(shift).rotate_left(shift);
        tk[j] = b;
    }
    s
}
fn mix(v: u32) -> u32 {
    v.wrapping_mul(v.wrapping_mul(2).wrapping_add(1))
        .rotate_left(2)
}
fn blocks(data: &mut [u8], transform: impl Fn([u32; 4], &[u32; 64]) -> [u32; 4]) {
    let s = schedule();
    for block in data.chunks_exact_mut(16) {
        let w = std::array::from_fn(|i| {
            u32::from_le_bytes(block[4 * i..4 * i + 4].try_into().unwrap())
        });
        for (out, word) in block.chunks_exact_mut(4).zip(transform(w, &s)) {
            out.copy_from_slice(&word.to_le_bytes());
        }
    }
}
pub(super) fn names(data: &mut [u8]) {
    blocks(data, |[mut a, mut b, mut c, mut d], s| {
        c = c.wrapping_sub(s[63]);
        a = a.wrapping_sub(s[62]);
        for r in (1..=ROUNDS).rev() {
            (a, b, c, d) = (d, a, b, c);
            let u = mix(d);
            let t = mix(b);
            c = c.wrapping_sub(s[2 * r + 1]).rotate_right(t) ^ u;
            a = a.wrapping_sub(s[2 * r]).rotate_right(u) ^ t;
        }
        [a, b.wrapping_sub(s[0]), c, d.wrapping_sub(s[1])]
    })
}
#[cfg(test)]
pub(super) fn encode_names(data: &mut [u8]) {
    blocks(data, |[mut a, mut b, mut c, mut d], s| {
        d = d.wrapping_add(s[1]);
        b = b.wrapping_add(s[0]);
        for r in 1..=ROUNDS {
            let u = mix(d);
            let t = mix(b);
            a = (a ^ t).rotate_left(u).wrapping_add(s[2 * r]);
            c = (c ^ u).rotate_left(t).wrapping_add(s[2 * r + 1]);
            (a, b, c, d) = (b, c, d, a);
        }
        [a.wrapping_add(s[62]), b, c.wrapping_add(s[63]), d]
    })
}
#[test]
fn original_paintbooth_name_table_vector_and_rc4_vector() {
    let mut data = (0..32).collect::<Vec<u8>>();
    names(&mut data);
    assert_eq!(
        data,
        [
            0xEA, 0x54, 0x3C, 0x49, 0xB2, 0x12, 0xAD, 0xB1, 0x48, 0x45, 0x2C, 0x70, 0x0E, 0xF3,
            0x9B, 0xCE, 0x23, 0x23, 0x6C, 0xEF, 0x19, 0xC6, 0xB6, 0x96, 0x53, 0x5B, 0xA0, 0xBB,
            0xD2, 0x8E, 0xF6, 0xDA
        ]
    );
    encode_names(&mut data);
    assert_eq!(data, (0..32).collect::<Vec<u8>>());
    let mut plain = b"Plaintext".to_vec();
    rc4(b"Key", &mut plain);
    assert_eq!(
        plain,
        [0xbb, 0xf3, 0x16, 0xe8, 0xd9, 0x40, 0xaf, 0x0a, 0xd3]
    );
}
