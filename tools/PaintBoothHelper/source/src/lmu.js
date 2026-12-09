// Le Mans Ultimate: reads a livery template (.psd from the game's Support\LiveryTemplates folder) and prepares what the 2D painter needs.
//
// A template is a Photoshop file with (bottom to top): the base colour, groups the game needs untouched (carbon shapes, number plates,
// class stickers, car stickers, display panel), a Levels adjustment, a "Mask (disable for export)" layer, a hidden "Region" group (the
// material map) and a hidden wireframe layer. The livery is exported as two uncompressed 32-bit TGA files:
//   customskin.tga         = base + your art + the fixed groups, through Levels
//   customskin_region.tga  = the Region group (black base paint, red carbon, green / blue other finishes, white logos and plates)
// Nothing here changes the game's files; the template is read from the user's own install through the local helper.
import { readPsd, initializeCanvas, getLayerImageData, getLayerMaskImageData } from 'ag-psd';

const W = 4096;

// ag-psd needs a canvas factory even when it only hands back raw pixels (useImageData)
let canvasReady = false;
function ensureCanvas() {
  if (canvasReady) return;
  if (typeof document === 'undefined') {
    const mk = (w, h) => ({ width: w, height: h, data: new Uint8ClampedArray(w * h * 4) });
    initializeCanvas((w, h) => ({ width: w, height: h, getContext: () => ({ createImageData: mk }) }), mk);
  }
  canvasReady = true;
}

/** An RGBA surface (straight alpha, bytes) the size of the livery. Bytes keep the memory down: 4096 x 4096 is 64 MB. */
function surface(w, h) { return { w, h, d: new Uint8ClampedArray(w * h * 4) }; }

const pixelsOf = (l) => l.imageData || (l.rawData ? getLayerImageData(l) : null);
const maskPixelsOf = (l) => (l.mask && (l.mask.imageData || (l.rawData ? getLayerMaskImageData(l) : null))) || null;

const BLEND = {
  normal: (b, s) => s,
  multiply: (b, s) => b * s,
  screen: (b, s) => b + s - b * s,
  overlay: (b, s) => (b <= 0.5 ? 2 * b * s : 1 - 2 * (1 - b) * (1 - s)),
  darken: (b, s) => Math.min(b, s),
  lighten: (b, s) => Math.max(b, s),
  'linear dodge': (b, s) => Math.min(1, b + s),
  add: (b, s) => Math.min(1, b + s),
  'color dodge': (b, s) => (s >= 1 ? 1 : Math.min(1, b / (1 - s))),
  'linear burn': (b, s) => Math.max(0, b + s - 1),
  'color burn': (b, s) => (s <= 0 ? 0 : 1 - Math.min(1, (1 - b) / s)),
  'soft light': (b, s) => (s <= 0.5 ? b - (1 - 2 * s) * b * (1 - b) : b + (2 * s - 1) * ((b <= 0.25 ? ((16 * b - 12) * b + 4) * b : Math.sqrt(b)) - b)),
  'hard light': (b, s) => (s <= 0.5 ? 2 * b * s : 1 - 2 * (1 - b) * (1 - s)),
  difference: (b, s) => Math.abs(b - s),
  exclusion: (b, s) => b + s - 2 * b * s,
};

/** Draws one layer's pixels (RGBA bytes at left/top) onto the surface with opacity, blend mode and an optional raster mask. */
function drawPixels(dst, layer, opacity, blend) {
  const img = pixelsOf(layer);
  if (!img) return;
  const fn = BLEND[blend] || BLEND.normal;
  const mask = layer.mask && !layer.mask.disabled ? layer.mask : null;
  const mimg = mask && maskPixelsOf(layer);
  const mdef = mask ? (mask.defaultColor ?? 0) : 255;
  const L = layer.left || 0, T = layer.top || 0, w = img.width, h = img.height;
  const d = dst.d;
  for (let y = 0; y < h; y++) {
    const dy = T + y;
    if (dy < 0 || dy >= dst.h) continue;
    for (let x = 0; x < w; x++) {
      const dx = L + x;
      if (dx < 0 || dx >= dst.w) continue;
      const si = (y * w + x) * 4;
      let sa = img.data[si + 3] / 255;
      if (sa === 0) continue;
      if (mask) {
        let mv = mdef;
        if (mimg) {
          const mx = dx - (mask.left || 0), my = dy - (mask.top || 0);
          if (mx >= 0 && my >= 0 && mx < mimg.width && my < mimg.height) mv = mimg.data[(my * mimg.width + mx) * 4];
        }
        sa *= mv / 255;
      }
      sa *= opacity;
      if (sa <= 0) continue;
      const di = (dy * dst.w + dx) * 4;
      const ba = d[di + 3] / 255;
      const oa = sa + ba * (1 - sa);
      for (let c = 0; c < 3; c++) {
        const cs = img.data[si + c] / 255, cb = d[di + c] / 255;
        const mixed = ba === 0 ? cs : (1 - ba) * cs + ba * fn(cb, cs);
        d[di + c] = (ba === 0 ? cs : ((1 - sa / oa) * cb + (sa / oa) * mixed)) * 255;
      }
      d[di + 3] = oa * 255;
    }
  }
}

const fxOn = (l, key) => (l.effects && Array.isArray(l.effects[key]) ? l.effects[key].find((e) => e.enabled) : null);
const fxColor = (c) => [Math.round(c?.r ?? 0), Math.round(c?.g ?? 0), Math.round(c?.b ?? 0)];

/**
 * Photoshop layer effects that the templates use: "Color overlay" (solidFill: the layer's shape in one colour) and an outside "Stroke".
 * Returns the pixel layers to draw for this layer (stroke first, then the layer itself).
 */
function withEffects(layer) {
  const img = pixelsOf(layer);
  if (!img) return [];
  const fill = fxOn(layer, 'solidFill'), stroke = fxOn(layer, 'stroke');
  if (!fill && !stroke) return [layer];
  const out = [];
  const maskPx = layer.mask ? maskPixelsOf(layer) : null;
  const decoded = { ...layer, imageData: img, mask: layer.mask ? { ...layer.mask, imageData: maskPx } : undefined };
  let main = decoded;
  if (fill) {
    const c = fxColor(fill.color), k = fill.opacity ?? 1;
    const d = new Uint8ClampedArray(img.data);
    for (let i = 0; i < d.length; i += 4) { d[i] = d[i] * (1 - k) + c[0] * k; d[i + 1] = d[i + 1] * (1 - k) + c[1] * k; d[i + 2] = d[i + 2] * (1 - k) + c[2] * k; }
    main = { ...decoded, imageData: { width: img.width, height: img.height, data: d } };
  }
  if (stroke && stroke.position === 'outside' && stroke.fillType !== 'gradient' && stroke.fillType !== 'pattern') {
    const r = Math.max(1, Math.round(stroke.size?.value ?? 1));
    const c = fxColor(stroke.color), k = stroke.opacity ?? 1;
    const w = img.width + 2 * r, h = img.height + 2 * r;
    const d = new Uint8ClampedArray(w * h * 4);
    const a = img.data;
    // circular maximum filter of the alpha channel
    const offs = [];
    for (let dy = -r; dy <= r; dy++) for (let dx = -r; dx <= r; dx++) if (dx * dx + dy * dy <= r * r + r * 0.5) offs.push([dx, dy]);
    for (let y = 0; y < img.height; y++) for (let x = 0; x < img.width; x++) {
      const av = a[(y * img.width + x) * 4 + 3];
      if (av === 0) continue;
      for (const [dx, dy] of offs) { const di = ((y + r + dy) * w + (x + r + dx)) * 4 + 3; if (d[di] < av) d[di] = av; }
    }
    for (let i = 0; i < w * h; i++) { d[i * 4] = c[0]; d[i * 4 + 1] = c[1]; d[i * 4 + 2] = c[2]; d[i * 4 + 3] = Math.round(d[i * 4 + 3] * k); }
    out.push({ ...decoded, left: (layer.left || 0) - r, top: (layer.top || 0) - r, imageData: { width: w, height: h, data: d } });
  }
  out.push(main);
  return out;
}

function blendName(l) { return (l.blendMode || 'normal').toLowerCase(); }

/** Composites a list of layers (bottom to top) onto dst. skip(layer) says which to leave out. */
function drawLayers(dst, layers, skip, parentOpacity = 1) {
  for (const l of layers) {
    if (l.hidden || (skip && skip(l))) continue;
    const op = (l.opacity ?? 1) * parentOpacity;
    if (l.children) {
      if (blendName(l) === 'pass through' || blendName(l) === 'normal') {
        // groups are flattened (pass through); a group with a mask or its own opacity is drawn into its own surface first
        if (l.mask || (l.opacity ?? 1) < 1 || fxOn(l, 'solidFill')) {
          const g = surface(dst.w, dst.h);
          drawLayers(g, l.children, skip, 1);
          const gf = fxOn(l, 'solidFill');
          if (gf) { const c = fxColor(gf.color); for (let i = 0; i < g.w * g.h; i++) if (g.d[i * 4 + 3] > 0) { g.d[i * 4] = c[0]; g.d[i * 4 + 1] = c[1]; g.d[i * 4 + 2] = c[2]; } }
          drawSurface(dst, g, op, 'normal', l.mask, l);
        } else drawLayers(dst, l.children, skip, parentOpacity);
      } else {
        const g = surface(dst.w, dst.h);
        drawLayers(g, l.children, skip, 1);
        drawSurface(dst, g, op, blendName(l), l.mask, l);
      }
    } else if (l.adjustment) {
      continue;                                   // adjustments are handled by the caller (Levels)
    } else for (const px of withEffects(l)) drawPixels(dst, px, op, blendName(l));
  }
}

function drawSurface(dst, src, opacity, blend, mask, maskLayer) {
  const fn = BLEND[blend] || BLEND.normal;
  const mimg = mask && maskLayer && maskPixelsOf(maskLayer);
  const d = dst.d, s = src.d;
  for (let i = 0; i < dst.w * dst.h; i++) {
    let sa = s[i * 4 + 3] / 255;
    if (sa === 0) continue;
    if (mask) {
      const x = i % dst.w, y = (i / dst.w) | 0;
      let mv = mask.defaultColor ?? 0;
      if (mimg) { const mx = x - (mask.left || 0), my = y - (mask.top || 0); if (mx >= 0 && my >= 0 && mx < mimg.width && my < mimg.height) mv = mimg.data[(my * mimg.width + mx) * 4]; }
      sa *= mv / 255;
    }
    sa *= opacity;
    if (sa <= 0) continue;
    const ba = d[i * 4 + 3] / 255, oa = sa + ba * (1 - sa);
    for (let c = 0; c < 3; c++) {
      const cs = s[i * 4 + c] / 255, cb = d[i * 4 + c] / 255;
      const mixed = ba === 0 ? cs : (1 - ba) * cs + ba * fn(cb, cs);
      d[i * 4 + c] = (ba === 0 ? cs : ((1 - sa / oa) * cb + (sa / oa) * mixed)) * 255;
    }
    d[i * 4 + 3] = oa * 255;
  }
}

const isMask = (l) => /^(mask|maks)\b|disable for export/i.test(l.name || '');
const isRegion = (l) => /^regions?$/i.test((l.name || '').trim());
const isGuide = (l) => /^(uvw|wire|wireframe)$/i.test((l.name || '').trim())
  // some templates call it "Background" (or anything): a full-canvas pixel layer that blends with screen / difference is the wireframe
  || (!l.children && ['screen', 'difference', 'linear dodge', 'lighten'].includes((l.blendMode || '').toLowerCase()) && (l.right ?? 0) - (l.left ?? 0) >= 3000);
const isBaseArt = (l) => /^(paint|livery|base|car|design|artwork|colou?r fill)\b/i.test((l.name || '').trim());

/** Finds the Levels-type adjustment among the top-level layers and returns its master output range, or null. */
function levelsOf(top) {
  for (const l of top) {
    if (l.hidden) continue;
    const a = l.adjustment;
    if (a && a.type === 'levels') {
      const r = a.rgb || a.master || a.composite;
      if (r) return { inLow: (r.shadowInput ?? 0) / 255, inHigh: (r.highlightInput ?? 255) / 255, outLow: (r.shadowOutput ?? 0) / 255, outHigh: (r.highlightOutput ?? 255) / 255, gamma: r.midtoneInput ?? 1 };
    }
    if (l.children && /clamp|levels|albedo/i.test(l.name || '')) { const inner = levelsOf(l.children); if (inner) return inner; }   // e.g. a "Clamp" group that holds the Levels layer
  }
  return null;
}

/**
 * Parses a template. Returns:
 *   width, height
 *   baseColour  [r,g,b] 0..255 of the base layer (a flat colour in every template checked)
 *   fixed       RGBA bytes (straight alpha): the groups that must stay on top of the livery (carbon shapes, plates, stickers ...)
 *   region      RGBA bytes: the default material map
 *   guide       RGBA bytes: the wireframe as white lines with alpha (or null)
 *   mask        RGBA bytes: the "Mask" layer as a dark overlay outside the paintable UV area (or null)
 *   levels      { outLow, outHigh, gamma } or null
 */
export function readTemplate(arrayBuffer) {
  ensureCanvas();
  // useRawData: layers stay compressed until they are drawn (some templates are 450 MB of pixels once decoded); each one is decoded on demand and dropped
  const psd = readPsd(arrayBuffer, { useRawData: true, skipCompositeImageData: true, skipThumbnail: true, skipLinkedFilesData: true });
  const top = psd.children || [];
  const w = psd.width, h = psd.height;

  // base = the bottom-most visible entry (a layer, or a group in some templates) plus the "paint" art groups right above it
  const utility = (l) => isMask(l) || isRegion(l) || isGuide(l) || !!l.adjustment;
  let baseIdx = top.findIndex((l) => !l.hidden && !utility(l));
  if (baseIdx < 0) baseIdx = 0;
  let firstFixed = baseIdx + 1;
  while (firstFixed < top.length && !top[firstFixed].hidden && !utility(top[firstFixed]) && isBaseArt(top[firstFixed])) firstFixed++;
  let baseColour = [209, 209, 209];
  {
    const bs = surface(w, h);
    drawLayers(bs, top.slice(baseIdx, firstFixed), utility);
    const votes = new Map();                                   // the most common colour on a grid = the flat base colour
    for (let gy = 1; gy < 16; gy++) for (let gx = 1; gx < 16; gx++) {
      const i = ((gy * (h >> 4)) * w + gx * (w >> 4)) * 4;
      if (bs.d[i + 3] < 200) continue;
      const k = bs.d[i] + ',' + bs.d[i + 1] + ',' + bs.d[i + 2];
      votes.set(k, (votes.get(k) || 0) + 1);
    }
    const best = [...votes.entries()].sort((a, b) => b[1] - a[1])[0];
    if (best) baseColour = best[0].split(',').map(Number);
  }

  // fixed groups: every visible layer above the base art, minus the utility layers
  const fixedSurf = surface(w, h);
  drawLayers(fixedSurf, top.slice(firstFixed), utility);

  // region map: the Region group, opaque black underneath
  const regionSurf = surface(w, h);
  const regionGroup = top.find(isRegion);
  if (regionGroup && regionGroup.children) {
    const ex = { ...regionGroup, hidden: false, children: regionGroup.children.map((c) => ({ ...c, hidden: false })) };
    drawLayers(regionSurf, ex.children, null);
  }

  const toBytes = (s, opaque) => {
    if (!opaque) return s.d;
    for (let i = 0; i < w * h; i++) {                       // the region map is opaque: what no layer covers is black (base paint)
      if (s.d[i * 4 + 3] === 0) { s.d[i * 4] = 0; s.d[i * 4 + 1] = 0; s.d[i * 4 + 2] = 0; }
      s.d[i * 4 + 3] = 255;
    }
    return s.d;
  };

  const layerBytes = (l) => {
    if (!l) return null;
    const s = surface(w, h);
    drawPixels(s, l, 1, 'normal');
    return toBytes(s, false);
  };
  const maskLayer = top.find(isMask);
  const guideLayer = top.find(isGuide);
  // the wireframe layer is black with white lines and blends with "screen": as an overlay that is white lines with the brightness as alpha
  const guideBytes = () => {
    const g = layerBytes(guideLayer ? { ...guideLayer, hidden: false } : null);
    if (!g) return null;
    for (let i = 0; i < g.length; i += 4) { const v = Math.max(g[i], g[i + 1], g[i + 2]) * (g[i + 3] / 255); g[i] = g[i + 1] = g[i + 2] = 255; g[i + 3] = v; }
    return g;
  };
  const lv = levelsOf(top);
  return {
    width: w, height: h, baseColour,
    fixed: toBytes(fixedSurf, false),
    region: toBytes(regionSurf, true),
    guide: guideBytes(),
    mask: layerBytes(maskLayer),
    levels: lv,
    layerNames: top.map((l) => l.name),
  };
}

/** Applies a Levels record (the master channel) to 0..255 values. */
export function levelsTable(lv) {
  const t = new Uint8ClampedArray(256);
  for (let v = 0; v < 256; v++) {
    if (!lv) { t[v] = v; continue; }
    let x = (v / 255 - lv.inLow) / Math.max(1e-6, lv.inHigh - lv.inLow);
    x = Math.min(1, Math.max(0, x));
    x = Math.pow(x, 1 / (lv.gamma || 1));
    t[v] = Math.round((lv.outLow + x * (lv.outHigh - lv.outLow)) * 255);
  }
  return t;
}

/** Flat livery (RGBA bytes) + fixed groups on top, through Levels: the content of customskin.tga. */
export function composeLivery(paintRgba, fixedRgba, lv) {
  const out = new Uint8ClampedArray(paintRgba.length);
  const t = levelsTable(lv);
  for (let i = 0; i < paintRgba.length; i += 4) {
    const fa = fixedRgba[i + 3] / 255;
    for (let c = 0; c < 3; c++) out[i + c] = t[Math.round(paintRgba[i + c] * (1 - fa) + fixedRgba[i + c] * fa)];
    out[i + 3] = 255;
  }
  return out;
}

/** Uncompressed 32-bit TGA (BGRA), rows bottom to top like Photoshop writes them. */
export function encodeTGA(rgba, w, h) {
  const out = new Uint8Array(18 + w * h * 4);
  out[2] = 2;                                             // uncompressed true colour
  out[12] = w & 255; out[13] = w >> 8; out[14] = h & 255; out[15] = h >> 8;
  out[16] = 32;
  out[17] = 8;                                            // 8 alpha bits, origin bottom-left
  let o = 18;
  for (let y = h - 1; y >= 0; y--) {
    for (let x = 0; x < w; x++) {
      const i = (y * w + x) * 4;
      out[o++] = rgba[i + 2]; out[o++] = rgba[i + 1]; out[o++] = rgba[i]; out[o++] = rgba[i + 3];
    }
  }
  return out;
}

/** A flat one-panel "car" for the paint engine: a 2 x 2 plane whose UV is the whole livery (v = 0 at the top). Returns .glb bytes. */
export function flatGlb() {
  const pos = new Float32Array([-1, -1, 0, 1, -1, 0, -1, 1, 0, 1, 1, 0]);
  const nrm = new Float32Array([0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1]);
  const uv = new Float32Array([0, 1, 1, 1, 0, 0, 1, 0]);
  const idx = new Uint16Array([0, 1, 2, 1, 3, 2]);
  const bin = new Uint8Array(pos.byteLength + nrm.byteLength + uv.byteLength + idx.byteLength + 4);
  let o = 0;
  const put = (a) => { bin.set(new Uint8Array(a.buffer), o); const at = o; o += a.byteLength; return at; };
  const pO = put(pos), nO = put(nrm), uO = put(uv), iO = put(idx);
  const gltf = {
    asset: { version: '2.0', generator: 'PaintBooth flat template' }, scene: 0, scenes: [{ nodes: [0] }],
    nodes: [{ name: 'template', mesh: 0 }],
    meshes: [{ name: 'template', primitives: [{ attributes: { POSITION: 0, NORMAL: 1, TEXCOORD_0: 2 }, indices: 3, material: 0 }] }],
    materials: [{ name: 'PAINT_template', pbrMetallicRoughness: { baseColorFactor: [0.85, 0.85, 0.87, 1], metallicFactor: 0.2, roughnessFactor: 0.5 }, doubleSided: true }],
    accessors: [
      { bufferView: 0, componentType: 5126, count: 4, type: 'VEC3', min: [-1, -1, 0], max: [1, 1, 0] },
      { bufferView: 1, componentType: 5126, count: 4, type: 'VEC3' },
      { bufferView: 2, componentType: 5126, count: 4, type: 'VEC2' },
      { bufferView: 3, componentType: 5123, count: 6, type: 'SCALAR' },
    ],
    bufferViews: [
      { buffer: 0, byteOffset: pO, byteLength: pos.byteLength, target: 34962 }, { buffer: 0, byteOffset: nO, byteLength: nrm.byteLength, target: 34962 },
      { buffer: 0, byteOffset: uO, byteLength: uv.byteLength, target: 34962 }, { buffer: 0, byteOffset: iO, byteLength: idx.byteLength, target: 34963 },
    ],
    buffers: [{ byteLength: bin.length }],
  };
  let json = new TextEncoder().encode(JSON.stringify(gltf));
  const pad = (4 - (json.length % 4)) % 4;
  if (pad) { const j = new Uint8Array(json.length + pad).fill(0x20); j.set(json); json = j; }
  const total = 12 + 8 + json.length + 8 + bin.length;
  const out = new ArrayBuffer(total), dv = new DataView(out), u8 = new Uint8Array(out);
  dv.setUint32(0, 0x46546c67, true); dv.setUint32(4, 2, true); dv.setUint32(8, total, true);
  dv.setUint32(12, json.length, true); dv.setUint32(16, 0x4e4f534a, true); u8.set(json, 20);
  const bo = 20 + json.length;
  dv.setUint32(bo, bin.length, true); dv.setUint32(bo + 4, 0x004e4942, true); u8.set(bin, bo + 8);
  return out;
}

/** Box-filter downscale of RGBA bytes by an integer factor (for the overlay pictures in the 2D view). */
export function downscale(rgba, w, h, f) {
  const nw = Math.floor(w / f), nh = Math.floor(h / f);
  const out = new Uint8ClampedArray(nw * nh * 4);
  const n = f * f;
  for (let y = 0; y < nh; y++) for (let x = 0; x < nw; x++) {
    let r = 0, g = 0, b = 0, a = 0;
    for (let dy = 0; dy < f; dy++) for (let dx = 0; dx < f; dx++) {
      const i = ((y * f + dy) * w + (x * f + dx)) * 4;
      const al = rgba[i + 3];
      r += rgba[i] * al; g += rgba[i + 1] * al; b += rgba[i + 2] * al; a += al;
    }
    const o = (y * nw + x) * 4;
    if (a > 0) { out[o] = r / a; out[o + 1] = g / a; out[o + 2] = b / a; }
    out[o + 3] = a / n;
  }
  return { data: out, w: nw, h: nh };
}
