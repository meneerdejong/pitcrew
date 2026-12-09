// Builds the bundled demo car from simple procedural geometry, without game assets.
//   node tools/PaintBoothHelper/tools/make-demo-car.mjs
// Conventions match the app: front of the car is -z, materials named *_PAINT.mtx / *_WINDOWS.mtx, one UV set (v = 0 at the top).
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const out = path.join(here, '..', 'web', 'demo', 'paintbooth_demo_car.glb');

// ---- tiny vector helpers
const sub = (a, b) => [a[0] - b[0], a[1] - b[1], a[2] - b[2]];
const add = (a, b) => [a[0] + b[0], a[1] + b[1], a[2] + b[2]];
const mul = (a, k) => [a[0] * k, a[1] * k, a[2] * k];
const cross = (a, b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
const len = (a) => Math.hypot(a[0], a[1], a[2]);
const norm = (a) => mul(a, 1 / (len(a) || 1));
const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
const rotX = (p, ang) => [p[0], p[1] * Math.cos(ang) - p[2] * Math.sin(ang), p[1] * Math.sin(ang) + p[2] * Math.cos(ang)];

// ---- parts: [name, material, centre, size, rotation about x (deg)]
const PAINT = 'DEMO_PAINT.mtx', GLASS = 'DEMO_WINDOWS.mtx', MISC = 'DEMO_MISC.mtx';
const boxes = [
  ['lower_body', PAINT, [0, 0.50, 0.0], [1.80, 0.42, 4.20], 0],
  ['hood', PAINT, [0, 0.74, -1.35], [1.70, 0.08, 1.45], 0],
  ['trunk', PAINT, [0, 0.74, 1.40], [1.70, 0.08, 1.20], 0],
  ['roof', PAINT, [0, 1.26, 0.10], [1.46, 0.07, 1.00], 0],
  ['door_left', PAINT, [0.92, 0.66, 0.05], [0.06, 0.34, 1.20], 0],
  ['door_right', PAINT, [-0.92, 0.66, 0.05], [0.06, 0.34, 1.20], 0],
  ['front_bumper', PAINT, [0, 0.44, -2.18], [1.86, 0.34, 0.14], 0],
  ['rear_bumper', PAINT, [0, 0.44, 2.18], [1.86, 0.34, 0.14], 0],
  ['spoiler', PAINT, [0, 1.00, 2.05], [1.60, 0.05, 0.28], 0],
  ['spoiler_post_left', PAINT, [0.55, 0.88, 2.05], [0.06, 0.24, 0.10], 0],
  ['spoiler_post_right', PAINT, [-0.55, 0.88, 2.05], [0.06, 0.24, 0.10], 0],
  ['windscreen', GLASS, [0, 1.02, -0.66], [1.44, 0.02, 0.78], -32],
  ['rear_glass', GLASS, [0, 1.02, 0.86], [1.44, 0.02, 0.70], 30],
  ['side_glass_left', GLASS, [0.74, 1.02, 0.10], [0.02, 0.40, 1.02], 0],
  ['side_glass_right', GLASS, [-0.74, 1.02, 0.10], [0.02, 0.40, 1.02], 0],
];

// faces of a box: origin corner and the two edge vectors (in the box's local space)
function boxFaces([sx, sy, sz]) {
  const hx = sx / 2, hy = sy / 2, hz = sz / 2;
  const F = (o, eu, ev) => ({ o, eu, ev });
  return [
    F([hx, -hy, -hz], [0, 0, sz], [0, sy, 0]),          // +x
    F([-hx, -hy, hz], [0, 0, -sz], [0, sy, 0]),         // -x
    F([-hx, hy, -hz], [sx, 0, 0], [0, 0, sz]),          // +y (top)
    F([-hx, -hy, hz], [sx, 0, 0], [0, 0, -sz]),         // -y
    F([-hx, -hy, hz], [sx, 0, 0], [0, sy, 0]),          // +z
    F([hx, -hy, -hz], [-sx, 0, 0], [0, sy, 0]),         // -z
  ];
}

const parts = [];      // { name, material, faces: [{ p: [4 positions], n, w, h, cell }] }
for (const [name, material, c, size, deg] of boxes) {
  const ang = (deg * Math.PI) / 180;
  const faces = boxFaces(size).map(({ o, eu, ev }) => {
    let a = eu, b = ev;
    let n = norm(cross(a, b));
    const centre = add(o, mul(add(a, b), 0.5));
    if (dot(n, centre) < 0) { [a, b] = [b, a]; n = norm(cross(a, b)); }       // make the winding face outward
    const pts = [o, add(o, a), add(add(o, a), b), add(o, b)].map((p) => add(rotX(p, ang), c));
    return { p: pts, n: rotX(n, ang), w: len(a), h: len(b) };
  });
  parts.push({ name, material, faces });
}
// wheels: 16-sided cylinders around the x axis, each one is a single mesh with the MISC material (not paintable)
const wheels = [];
for (const [sx, z] of [[1, -1.30], [-1, -1.30], [1, 1.30], [-1, 1.30]]) {
  const N = 16, R = 0.34, W = 0.26, cx = sx * 0.86, cy = R;
  const pos = [], nor = [], idx = [];
  for (let side = 0; side < 2; side++) {                                        // two discs
    const x = cx + (side ? W / 2 : -W / 2), nx = side ? 1 : -1, base = pos.length / 3;
    pos.push(x, cy, z); nor.push(nx, 0, 0);
    for (let i = 0; i < N; i++) { const t = (i / N) * Math.PI * 2; pos.push(x, cy + Math.sin(t) * R, z + Math.cos(t) * R); nor.push(nx, 0, 0); }
    for (let i = 0; i < N; i++) { const a = base + 1 + i, b = base + 1 + ((i + 1) % N); if (side) idx.push(base, b, a); else idx.push(base, a, b); }
  }
  const base = pos.length / 3;                                                   // the tread
  for (let i = 0; i <= N; i++) {
    const t = (i / N) * Math.PI * 2, ny = Math.sin(t), nz = Math.cos(t);
    pos.push(cx - W / 2, cy + ny * R, z + nz * R, cx + W / 2, cy + ny * R, z + nz * R); nor.push(0, ny, nz, 0, ny, nz);
  }
  for (let i = 0; i < N; i++) { const a = base + i * 2; idx.push(a, a + 1, a + 2, a + 1, a + 3, a + 2); }
  wheels.push({ name: 'wheel_' + wheels.length, pos, nor, idx });
}

// ---- UV layout: shelf-pack every face as a rectangle with the same texel density
const faces = parts.flatMap((p) => p.faces);
const PAD = 0.004;
function pack(scale) {
  const order = [...faces].sort((a, b) => b.h - a.h);
  let x = PAD, y = PAD, rowH = 0;
  for (const f of order) {
    const w = f.w * scale, h = f.h * scale;
    if (x + w + PAD > 1) { x = PAD; y += rowH + PAD; rowH = 0; }
    if (y + h + PAD > 1) return false;
    f.cell = { x, y, w, h };
    x += w + PAD; rowH = Math.max(rowH, h);
  }
  return true;
}
let lo = 0.01, hi = 1;
for (let i = 0; i < 40; i++) { const mid = (lo + hi) / 2; if (pack(mid)) lo = mid; else hi = mid; }
if (!pack(lo)) throw new Error('UV packing failed');

// ---- glTF
const chunks = [];             // binary blobs
let byteLength = 0;
const bufferViews = [], accessors = [];
function addBlob(typed, target) {
  const buf = Buffer.from(typed.buffer, typed.byteOffset, typed.byteLength);
  const pad = (4 - (byteLength % 4)) % 4;
  if (pad) { chunks.push(Buffer.alloc(pad)); byteLength += pad; }
  bufferViews.push({ buffer: 0, byteOffset: byteLength, byteLength: buf.length, target });
  chunks.push(buf); byteLength += buf.length;
  return bufferViews.length - 1;
}
function addAccessor(typed, componentType, type, target, withRange) {
  const bv = addBlob(typed, target);
  const count = typed.length / ({ SCALAR: 1, VEC2: 2, VEC3: 3 }[type]);
  const acc = { bufferView: bv, componentType, count, type };
  if (withRange) {
    const n = 3, min = [Infinity, Infinity, Infinity], max = [-Infinity, -Infinity, -Infinity];
    for (let i = 0; i < typed.length; i += n) for (let k = 0; k < n; k++) { min[k] = Math.min(min[k], typed[i + k]); max[k] = Math.max(max[k], typed[i + k]); }
    acc.min = min; acc.max = max;
  }
  accessors.push(acc);
  return accessors.length - 1;
}
const FLOAT = 5126, USHORT = 5123, ARRAY = 34962, ELEMENT = 34963;
const materials = [
  { name: PAINT, pbrMetallicRoughness: { baseColorFactor: [0.92, 0.92, 0.94, 1], metallicFactor: 0.1, roughnessFactor: 0.45 } },
  { name: GLASS, alphaMode: 'BLEND', pbrMetallicRoughness: { baseColorFactor: [0.55, 0.62, 0.7, 0.55], metallicFactor: 0.0, roughnessFactor: 0.05 } },
  { name: MISC, pbrMetallicRoughness: { baseColorFactor: [0.08, 0.08, 0.09, 1], metallicFactor: 0.0, roughnessFactor: 0.8 } },
];
const matIndex = { [PAINT]: 0, [GLASS]: 1, [MISC]: 2 };
const meshes = [], nodes = [];

for (const part of parts) {
  const pos = [], nor = [], uv = [], idx = [];
  for (const f of part.faces) {
    const base = pos.length / 3, { x, y, w, h } = f.cell;
    const uvs = [[x, y], [x + w, y], [x + w, y + h], [x, y + h]];
    f.p.forEach((p, i) => { pos.push(...p); nor.push(...f.n); uv.push(...uvs[i]); });
    idx.push(base, base + 1, base + 2, base, base + 2, base + 3);
  }
  const attributes = {
    POSITION: addAccessor(new Float32Array(pos), FLOAT, 'VEC3', ARRAY, true),
    NORMAL: addAccessor(new Float32Array(nor), FLOAT, 'VEC3', ARRAY, false),
    TEXCOORD_0: addAccessor(new Float32Array(uv), FLOAT, 'VEC2', ARRAY, false),
  };
  const indices = addAccessor(new Uint16Array(idx), USHORT, 'SCALAR', ELEMENT, false);
  meshes.push({ name: part.name, primitives: [{ attributes, indices, material: matIndex[part.material] }] });
  nodes.push({ name: part.name, mesh: meshes.length - 1 });
}
for (const wh of wheels) {
  const attributes = {
    POSITION: addAccessor(new Float32Array(wh.pos), FLOAT, 'VEC3', ARRAY, true),
    NORMAL: addAccessor(new Float32Array(wh.nor), FLOAT, 'VEC3', ARRAY, false),
  };
  const indices = addAccessor(new Uint16Array(wh.idx), USHORT, 'SCALAR', ELEMENT, false);
  meshes.push({ name: wh.name, primitives: [{ attributes, indices, material: matIndex[MISC] }] });
  nodes.push({ name: wh.name, mesh: meshes.length - 1 });
}

const json = {
  asset: { version: '2.0', generator: 'paintbooth demo car (original geometry)' },
  scene: 0, scenes: [{ nodes: nodes.map((_, i) => i) }],
  nodes, meshes, materials, accessors, bufferViews, buffers: [{ byteLength }],
};
let jsonBuf = Buffer.from(JSON.stringify(json), 'utf8');
jsonBuf = Buffer.concat([jsonBuf, Buffer.alloc((4 - (jsonBuf.length % 4)) % 4, 0x20)]);
const bin = Buffer.concat(chunks);
const binBuf = Buffer.concat([bin, Buffer.alloc((4 - (bin.length % 4)) % 4)]);
const header = Buffer.alloc(12);
header.writeUInt32LE(0x46546c67, 0); header.writeUInt32LE(2, 4); header.writeUInt32LE(12 + 8 + jsonBuf.length + 8 + binBuf.length, 8);
const jh = Buffer.alloc(8); jh.writeUInt32LE(jsonBuf.length, 0); jh.writeUInt32LE(0x4e4f534a, 4);
const bh = Buffer.alloc(8); bh.writeUInt32LE(binBuf.length, 0); bh.writeUInt32LE(0x004e4942, 4);
fs.mkdirSync(path.dirname(out), { recursive: true });
fs.writeFileSync(out, Buffer.concat([header, jh, jsonBuf, bh, binBuf]));
fs.writeFileSync(path.join(path.dirname(out), 'paintbooth_demo_car.json'), JSON.stringify({
  name: 'PitCrew Demo', folder: 'pitcrew_demo', texW: 4096, texH: 4096,
  uvSets: [{ sidx: 0, frac: 1, area: Math.round(faces.reduce((sum, f) => sum + f.cell.w * f.cell.h, 0) * 1000) / 1000 }],
}, null, 2) + '\n');
console.log('wrote', out, fs.statSync(out).size, 'bytes;', faces.length, 'paint/glass faces, uv scale', lo.toFixed(3));
