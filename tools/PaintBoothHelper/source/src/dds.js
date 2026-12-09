import { pt } from './i18n.js';
// Minimal DDS writer: DXT1 / DXT5 with a full mipmap chain, matching what AMS2's livery overrides expect
// ("DXT1 with MIPs" / "DXT5 with MIPs saved with alpha channel").

const yieldToUI = () => new Promise((r) => setTimeout(r, 0));

function downsample(src, w, h) {
  const nw = Math.max(1, w >> 1), nh = Math.max(1, h >> 1);
  const dst = new Uint8Array(nw * nh * 4);
  for (let y = 0; y < nh; y++) {
    const y0 = Math.min(h - 1, y * 2), y1 = Math.min(h - 1, y * 2 + 1);
    for (let x = 0; x < nw; x++) {
      const x0 = Math.min(w - 1, x * 2), x1 = Math.min(w - 1, x * 2 + 1);
      const a = (y0 * w + x0) * 4, b = (y0 * w + x1) * 4, c = (y1 * w + x0) * 4, d = (y1 * w + x1) * 4;
      const o = (y * nw + x) * 4;
      for (let k = 0; k < 4; k++) dst[o + k] = (src[a + k] + src[b + k] + src[c + k] + src[d + k] + 2) >> 2;
    }
  }
  return { data: dst, w: nw, h: nh };
}

const to565 = (r, g, b) => ((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3);

const EXP5 = new Float32Array(32), EXP6 = new Float32Array(64);
for (let i = 0; i < 32; i++) EXP5[i] = (i * 255) / 31;
for (let i = 0; i < 64; i++) EXP6[i] = (i * 255) / 63;
const clamp255 = (v) => (v < 0 ? 0 : v > 255 ? 255 : v);
const expand565 = (c, o) => { o[0] = EXP5[(c >> 11) & 31]; o[1] = EXP6[(c >> 5) & 63]; o[2] = EXP5[c & 31]; };
const P0 = [0, 0, 0], P1 = [0, 0, 0];

/** Try the endpoints e0 / e1 (0..255 floats): returns the best 4-colour block for them (colours c0 > c1, 2-bit indices, error). */
function evalEndpoints(px, e0, e1, res) {
  let q0 = to565(Math.round(clamp255(e0[0])), Math.round(clamp255(e0[1])), Math.round(clamp255(e0[2])));
  let q1 = to565(Math.round(clamp255(e1[0])), Math.round(clamp255(e1[1])), Math.round(clamp255(e1[2])));
  if (q0 < q1) { const t = q0; q0 = q1; q1 = t; }
  res.c0 = q0; res.c1 = q1;
  if (q0 === q1) { res.bits = 0; res.err = 1e9; res.same = true; return res; }
  res.same = false;
  expand565(q0, P0); expand565(q1, P1);
  const pal = [P0[0], P0[1], P0[2], P1[0], P1[1], P1[2], (2 * P0[0] + P1[0]) / 3, (2 * P0[1] + P1[1]) / 3, (2 * P0[2] + P1[2]) / 3,
    (P0[0] + 2 * P1[0]) / 3, (P0[1] + 2 * P1[1]) / 3, (P0[2] + 2 * P1[2]) / 3];       // order: c0, c1, 2/3 c0, 1/3 c0
  let bits = 0, err = 0;
  for (let i = 15; i >= 0; i--) {
    const r = px[i * 3], g = px[i * 3 + 1], b = px[i * 3 + 2];
    let best = 0, bd = 1e9;
    for (let k = 0; k < 4; k++) {
      const dr = r - pal[k * 3], dg = g - pal[k * 3 + 1], db = b - pal[k * 3 + 2];
      const dd = dr * dr + dg * dg + db * db;
      if (dd < bd) { bd = dd; best = k; }
    }
    err += bd;
    res.idx[i] = best;
    bits = (bits << 2) | best;
  }
  res.bits = bits >>> 0; res.err = err;
  return res;
}
const trialA = { idx: new Uint8Array(16) }, trialB = { idx: new Uint8Array(16) };
const W_A = [1, 0, 2 / 3, 1 / 3];      // weight of colour 0 for index 0..3 (palette order: c0, c1, 2/3 c0 + 1/3 c1, 1/3 c0 + 2/3 c1)

/** DXT1 colour block: endpoints along the block's main colour direction, then a least-squares refinement. */
function encodeColorBlock(px, out, o) {
  let mr = 0, mg = 0, mb = 0, minR = 255, minG = 255, minB = 255, maxR = 0, maxG = 0, maxB = 0;
  for (let i = 0; i < 48; i += 3) {
    const r = px[i], g = px[i + 1], b = px[i + 2];
    mr += r; mg += g; mb += b;
    if (r < minR) minR = r; if (r > maxR) maxR = r;
    if (g < minG) minG = g; if (g > maxG) maxG = g;
    if (b < minB) minB = b; if (b > maxB) maxB = b;
  }
  const write = (q0, q1, bits) => {
    out[o] = q0 & 255; out[o + 1] = q0 >> 8; out[o + 2] = q1 & 255; out[o + 3] = q1 >> 8;
    out[o + 4] = bits & 255; out[o + 5] = (bits >>> 8) & 255; out[o + 6] = (bits >>> 16) & 255; out[o + 7] = (bits >>> 24) & 255;
  };
  if (maxR === minR && maxG === minG && maxB === minB) {                       // one flat colour
    const q = to565(minR, minG, minB);
    write(q, q, 0);
    return;
  }
  mr /= 16; mg /= 16; mb /= 16;
  let cxx = 0, cxy = 0, cxz = 0, cyy = 0, cyz = 0, czz = 0;
  for (let i = 0; i < 48; i += 3) {
    const r = px[i] - mr, g = px[i + 1] - mg, b = px[i + 2] - mb;
    cxx += r * r; cxy += r * g; cxz += r * b; cyy += g * g; cyz += g * b; czz += b * b;
  }
  let ax = maxR - minR, ay = maxG - minG, az = maxB - minB;                    // main axis by power iteration
  for (let it = 0; it < 4; it++) {
    const nx = cxx * ax + cxy * ay + cxz * az, ny = cxy * ax + cyy * ay + cyz * az, nz = cxz * ax + cyz * ay + czz * az;
    const len = Math.hypot(nx, ny, nz);
    if (len < 1e-6) break;
    ax = nx / len; ay = ny / len; az = nz / len;
  }
  const al = Math.hypot(ax, ay, az) || 1; ax /= al; ay /= al; az /= al;
  let tmin = 1e9, tmax = -1e9;
  for (let i = 0; i < 48; i += 3) {
    const t = (px[i] - mr) * ax + (px[i + 1] - mg) * ay + (px[i + 2] - mb) * az;
    if (t < tmin) tmin = t; if (t > tmax) tmax = t;
  }
  const ins = (tmax - tmin) / 32;                                               // a slight inset helps smooth gradients
  tmin += ins; tmax -= ins;
  const e0 = [mr + ax * tmax, mg + ay * tmax, mb + az * tmax], e1 = [mr + ax * tmin, mg + ay * tmin, mb + az * tmin];
  let best = evalEndpoints(px, e0, e1, trialA);
  // least-squares refinement of both endpoints for the chosen indices (twice)
  for (let pass = 0; pass < 2 && !best.same; pass++) {
    let aa = 0, bb = 0, ab = 0, ar = 0, ag = 0, abl = 0, br = 0, bg = 0, bbl = 0;
    for (let i = 0; i < 16; i++) {
      const a = W_A[best.idx[i]], b = 1 - a;
      const r = px[i * 3], g = px[i * 3 + 1], bl = px[i * 3 + 2];
      aa += a * a; bb += b * b; ab += a * b;
      ar += a * r; ag += a * g; abl += a * bl; br += b * r; bg += b * g; bbl += b * bl;
    }
    const det = aa * bb - ab * ab;
    if (Math.abs(det) < 1e-4) break;
    const f0 = [(bb * ar - ab * br) / det, (bb * ag - ab * bg) / det, (bb * abl - ab * bbl) / det];
    const f1 = [(aa * br - ab * ar) / det, (aa * bg - ab * ag) / det, (aa * bbl - ab * abl) / det];
    const other = pass % 2 ? trialA : trialB;
    const t = evalEndpoints(px, f0, f1, other);
    if (t.same || t.err >= best.err) break;
    best = t;
  }
  if (best.same) { write(best.c0, best.c1, 0); return; }
  write(best.c0, best.c1, best.bits);
}

function encodeAlphaBlock(al, out, o) {
  let mn = 255, mx = 0;
  for (let i = 0; i < 16; i++) { if (al[i] < mn) mn = al[i]; if (al[i] > mx) mx = al[i]; }
  out[o] = mx; out[o + 1] = mn;
  if (mx === mn) { for (let k = 2; k < 8; k++) out[o + k] = 0; return; }
  const pal = [mx, mn];
  for (let k = 1; k <= 6; k++) pal.push(((7 - k) * mx + k * mn) / 7);
  let lo = 0, hi = 0; // 48 bits of 3-bit indices, split in two 24-bit halves
  for (let i = 0; i < 16; i++) {
    let best = 0, bd = 1e9;
    for (let k = 0; k < 8; k++) { const d = Math.abs(al[i] - pal[k]); if (d < bd) { bd = d; best = k; } }
    if (i < 8) lo |= best << (3 * i); else hi |= best << (3 * (i - 8));
  }
  out[o + 2] = lo & 255; out[o + 3] = (lo >> 8) & 255; out[o + 4] = (lo >> 16) & 255;
  out[o + 5] = hi & 255; out[o + 6] = (hi >> 8) & 255; out[o + 7] = (hi >> 16) & 255;
}

async function encodeLevel(data, w, h, dxt5, onRows) {
  const bw = Math.max(1, (w + 3) >> 2), bh = Math.max(1, (h + 3) >> 2);
  const bs = dxt5 ? 16 : 8;
  const out = new Uint8Array(bw * bh * bs);
  const px = new Uint8Array(48), al = new Uint8Array(16);
  let o = 0;
  for (let by = 0; by < bh; by++) {
    for (let bx = 0; bx < bw; bx++) {
      let n = 0;
      for (let y = 0; y < 4; y++) {
        const yy = Math.min(h - 1, by * 4 + y);
        for (let x = 0; x < 4; x++) {
          const xx = Math.min(w - 1, bx * 4 + x);
          const s = (yy * w + xx) * 4;
          px[n * 3] = data[s]; px[n * 3 + 1] = data[s + 1]; px[n * 3 + 2] = data[s + 2];
          al[n] = data[s + 3];
          n++;
        }
      }
      if (dxt5) { encodeAlphaBlock(al, out, o); encodeColorBlock(px, out, o + 8); }
      else encodeColorBlock(px, out, o);
      o += bs;
    }
    if ((by & 63) === 63) { await yieldToUI(); onRows && onRows(by / bh); }
  }
  return out;
}

/** rgba: Uint8Array/Uint8ClampedArray, top row first. Returns a Uint8Array containing the full .dds file. */
export async function encodeDDS(rgba, width, height, format = 'dxt1', onProgress) {
  const dxt5 = format === 'dxt5';
  const levels = [];
  let cur = { data: rgba instanceof Uint8Array ? rgba : new Uint8Array(rgba.buffer, rgba.byteOffset, rgba.byteLength), w: width, h: height };
  while (true) {
    levels.push(cur);
    if (cur.w === 1 && cur.h === 1) break;
    cur = downsample(cur.data, cur.w, cur.h);
  }
  const encoded = [];
  let total = 0;
  for (let i = 0; i < levels.length; i++) {
    const lv = levels[i];
    const e = await encodeLevel(lv.data, lv.w, lv.h, dxt5, (f) => onProgress && onProgress((i + f) / levels.length));
    encoded.push(e);
    total += e.length;
    onProgress && onProgress((i + 1) / levels.length);
    await yieldToUI();
  }
  const file = new Uint8Array(128 + total);
  const dv = new DataView(file.buffer);
  file.set([0x44, 0x44, 0x53, 0x20], 0);
  dv.setUint32(4, 124, true);
  dv.setUint32(8, 0x000A1007, true);     // CAPS | HEIGHT | WIDTH | PIXELFORMAT | MIPMAPCOUNT | LINEARSIZE
  dv.setUint32(12, height, true);
  dv.setUint32(16, width, true);
  dv.setUint32(20, encoded[0].length, true);
  dv.setUint32(28, levels.length, true);
  dv.setUint32(76, 32, true);            // pixel format size
  dv.setUint32(80, 4, true);             // DDPF_FOURCC
  file.set(new TextEncoder().encode(dxt5 ? 'DXT5' : 'DXT1'), 84);
  dv.setUint32(108, 0x00401008, true);   // TEXTURE | MIPMAP | COMPLEX
  let off = 128;
  for (const e of encoded) { file.set(e, off); off += e.length; }
  return file;
}

// ---- decoder (top mip level only): DXT1 / DXT3 / DXT5 and plain 32-bit BGRA/RGBA -> RGBA8 ----------------------------
function decodeColorBlock(src, o, out, bx, by, w, h, opaque, alphaOf) {
  const c0 = src[o] | (src[o + 1] << 8), c1 = src[o + 2] | (src[o + 3] << 8);
  const rgb = (c) => [((c >> 11) & 31) * 255 / 31, ((c >> 5) & 63) * 255 / 63, (c & 31) * 255 / 31];
  const p0 = rgb(c0), p1 = rgb(c1);
  const pal = [p0, p1];
  let transparentIdx3 = false;
  if (c0 > c1 || !opaque) {
    if (c0 > c1) {
      pal.push([(2 * p0[0] + p1[0]) / 3, (2 * p0[1] + p1[1]) / 3, (2 * p0[2] + p1[2]) / 3]);
      pal.push([(p0[0] + 2 * p1[0]) / 3, (p0[1] + 2 * p1[1]) / 3, (p0[2] + 2 * p1[2]) / 3]);
    } else {
      pal.push([(p0[0] + p1[0]) / 2, (p0[1] + p1[1]) / 2, (p0[2] + p1[2]) / 2]);
      pal.push([0, 0, 0]); transparentIdx3 = opaque;
    }
  } else {
    pal.push([(p0[0] + p1[0]) / 2, (p0[1] + p1[1]) / 2, (p0[2] + p1[2]) / 2]);
    pal.push([0, 0, 0]); transparentIdx3 = true;
  }
  const bits = src[o + 4] | (src[o + 5] << 8) | (src[o + 6] << 16) | (src[o + 7] << 24);
  for (let i = 0; i < 16; i++) {
    const x = bx * 4 + (i & 3), y = by * 4 + (i >> 2);
    if (x >= w || y >= h) continue;
    const idx = (bits >>> (2 * i)) & 3;
    const d = (y * w + x) * 4;
    out[d] = pal[idx][0]; out[d + 1] = pal[idx][1]; out[d + 2] = pal[idx][2];
    out[d + 3] = alphaOf ? alphaOf(i) : (transparentIdx3 && idx === 3 ? 0 : 255);
  }
}

export function decodeDDS(buf) {
  const src = buf instanceof Uint8Array ? buf : new Uint8Array(buf);
  const dv = new DataView(src.buffer, src.byteOffset, src.byteLength);
  if (dv.getUint32(0, true) !== 0x20534444) throw new Error(pt("m_85eab1e512"));
  const h = dv.getUint32(12, true), w = dv.getUint32(16, true);
  const flags = dv.getUint32(80, true);
  const fourcc = String.fromCharCode(src[84], src[85], src[86], src[87]);
  const out = new Uint8ClampedArray(w * h * 4);
  const bw = (w + 3) >> 2, bh = (h + 3) >> 2;
  if (flags & 4) {
    if (fourcc === 'DXT1') {
      for (let by = 0; by < bh; by++) for (let bx = 0; bx < bw; bx++) decodeColorBlock(src, 128 + (by * bw + bx) * 8, out, bx, by, w, h, true, null);
    } else if (fourcc === 'DXT3') {
      for (let by = 0; by < bh; by++) for (let bx = 0; bx < bw; bx++) {
        const o = 128 + (by * bw + bx) * 16;
        decodeColorBlock(src, o + 8, out, bx, by, w, h, false, (i) => { const n = (src[o + (i >> 1)] >> ((i & 1) * 4)) & 15; return n * 17; });
      }
    } else if (fourcc === 'DXT5') {
      for (let by = 0; by < bh; by++) for (let bx = 0; bx < bw; bx++) {
        const o = 128 + (by * bw + bx) * 16;
        const a0 = src[o], a1 = src[o + 1];
        const pal = [a0, a1];
        if (a0 > a1) for (let k = 1; k <= 6; k++) pal.push(((7 - k) * a0 + k * a1) / 7);
        else { for (let k = 1; k <= 4; k++) pal.push(((5 - k) * a0 + k * a1) / 5); pal.push(0, 255); }
        let lo = src[o + 2] | (src[o + 3] << 8) | (src[o + 4] << 16), hi = src[o + 5] | (src[o + 6] << 8) | (src[o + 7] << 16);
        decodeColorBlock(src, o + 8, out, bx, by, w, h, false, (i) => pal[(i < 8 ? (lo >> (3 * i)) : (hi >> (3 * (i - 8)))) & 7]);
      }
    } else throw new Error(pt("m_17ca22e052", {p0: fourcc}));
  } else {
    // uncompressed 32-bit
    const bits = dv.getUint32(88, true), rm = dv.getUint32(92, true);
    if (bits !== 32) throw new Error(pt("m_f37b83ec81", {p0: bits}));
    const bgra = rm === 0x00ff0000;
    for (let i = 0; i < w * h; i++) {
      const o = 128 + i * 4;
      out[i * 4] = bgra ? src[o + 2] : src[o]; out[i * 4 + 1] = src[o + 1]; out[i * 4 + 2] = bgra ? src[o] : src[o + 2]; out[i * 4 + 3] = src[o + 3];
    }
  }
  return { w, h, rgba: out, fourcc: (flags & 4) ? fourcc : 'RGBA' };
}
