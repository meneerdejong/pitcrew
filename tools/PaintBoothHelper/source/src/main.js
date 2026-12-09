import { pt, label as trLabel, localizeMarkup, installLanguageSelector } from './i18n.js';
import * as THREE from 'three';
import { OrbitControls } from 'three/examples/jsm/controls/OrbitControls.js';
import { RoomEnvironment } from 'three/examples/jsm/environments/RoomEnvironment.js';
import { PaintSystem } from './paint.js';
import { Car, CARS, FINISHES, carbonShaderPatch } from './car.js';
import { readTemplate, composeLivery, encodeTGA, flatGlb, downscale } from './lmu.js';
import { encodeDDS, decodeDDS } from './dds.js';
import { setupXR } from './xr.js';
import * as gallery from './gallery.js';

const $ = (id) => document.getElementById(id);

// The game files are read by a local helper (the dev server here; the PaintBooth Helper or the PitCrew app from 0.8.3). On the website
// there is none until "Connect" finds it (or ?helper=http://127.0.0.1:PORT is given once, remembered), so the web build falls back to the demo car.
// When this page is served BY the helper itself (http://127.0.0.1:4590/), the helper is simply the same origin.
let HELPER = (() => {
  if (/^(127\.0\.0\.1|localhost)$/.test(location.hostname) && location.port === '4590') return '';
  const q = new URLSearchParams(location.search).get('helper');
  if (q) { try { localStorage.setItem('paintbooth-helper', q); } catch { /* private mode */ } return q.replace(/\/$/, ''); }
  if (import.meta.env.DEV) return '';
  try { return localStorage.getItem('paintbooth-helper') || null; } catch { return null; }
})();
// On the website the painter is a page of its own, so it gets a link back to the site: to the page you came from (the gallery,
// the PaintBooth page), else the PaintBooth page. Not when the helper or the PitCrew app serves it (127.0.0.1:4590): no website there.
if (location.port !== '4590' && !import.meta.env.DEV) {
  const back = $('siteBack');
  try {
    const ref = document.referrer ? new URL(document.referrer) : null;
    if (ref && ref.origin === location.origin && !ref.pathname.includes('/paintbooth/')) back.href = ref.href;
  } catch { /* no usable referrer */ }
  back.hidden = false;
}
let game = 'ams2';                                                // which game's cars the library shows: 'ams2' | 'ac' | 'beamng'
const GAME_NAMES = { ams2: 'Automobilista 2', ac: 'Assetto Corsa', beamng: 'BeamNG.drive', lmu: 'Le Mans Ultimate' };
const GAME_SHORT = { ams2: 'AMS2', ac: 'AC', beamng: 'BeamNG', lmu: 'LMU' };
const API_PREFIX = { ams2: '/api', ac: '/api/ac', beamng: '/api/bng', lmu: '/api/lmu' };
/** API address of the current car (Assetto Corsa lives under /api/ac). */
const carApi = (id, suffix) => api(`${API_PREFIX[game]}/car/${id}${suffix}`);
const DEFAULT_HELPER = 'http://127.0.0.1:4590';        // where the PaintBooth Helper / the PitCrew app (0.8.3+) listens
function api(path) {
  if (HELPER === null) throw new Error(pt("m_293f6241a0"));
  return HELPER + path;
}
const canvas = $('gl');
const view3d = $('view3d');
const view2d = $('view2d');

// ------------------------------------------------------------------------------------------- renderer / scenes
const renderer = new THREE.WebGLRenderer({ canvas, antialias: true, powerPreference: 'high-performance' });
renderer.setPixelRatio(Math.min(window.devicePixelRatio, 2));
renderer.toneMapping = THREE.ACESFilmicToneMapping;
renderer.toneMappingExposure = 1.0;
renderer.setSize(window.innerWidth, window.innerHeight, false);

const scene3d = new THREE.Scene();
scene3d.background = new THREE.Color(0x232730);
const pmrem = new THREE.PMREMGenerator(renderer);
scene3d.environment = pmrem.fromScene(new RoomEnvironment(), 0.04).texture;
const sun = new THREE.DirectionalLight(0xffffff, 1.2);
sun.position.set(4, 8, 3);
scene3d.add(sun);
const ground = new THREE.Mesh(new THREE.CircleGeometry(12, 64),
  new THREE.MeshStandardMaterial({ color: 0x1b1e25, roughness: 0.9, metalness: 0 }));
ground.rotation.x = -Math.PI / 2;
scene3d.add(ground);
const grid = new THREE.GridHelper(24, 48, 0x3a3f4b, 0x2b2f39);
grid.position.y = 0.001;
scene3d.add(grid);

const camera3d = new THREE.PerspectiveCamera(40, 1, 0.05, 200);
camera3d.position.set(4.5, 2.2, -5);
const controls = new OrbitControls(camera3d, view3d);
controls.enableDamping = true;
controls.dampingFactor = 0.12;
controls.mouseButtons = { LEFT: null, MIDDLE: THREE.MOUSE.PAN, RIGHT: THREE.MOUSE.ROTATE };
controls.target.set(0, 0.7, 0);
view3d.addEventListener('contextmenu', (e) => e.preventDefault());
view2d.addEventListener('contextmenu', (e) => e.preventDefault());

const scene2d = new THREE.Scene();
scene2d.background = new THREE.Color(0x14161b);
const camera2d = new THREE.OrthographicCamera(-1, 1, 1, -1, -10, 10);
const view2 = { cx: 0.5, cy: 0.75, half: 0.85 };   // centre and half-height in 2D-view world units

// ------------------------------------------------------------------------------------------- state
const paint = new PaintSystem(renderer);
let car = null;
let cfg = CARS.a110;
let aspect = cfg.texH / cfg.texW;
let quad2d = null, templateQuad = null, wire2d = null;
let lmuQuads = [];                                                 // Le Mans Ultimate: template layers drawn over the paint in the 2D view
const state = {
  tool: 'brush',
  color: '#d0202a',
  size: 55,
  softness: 35,
  opacity: 100,
  mirror: true,
  rotation: 0,
  decalAspect: 1,
  hasDecal: false,
  style: 'normal',        // paint style: normal | shift | pearl | chrome | weave (painted carbon look) | gamecarbon (the transparency mask)
  color2: '#2a3fd0',      // second colour of the colour shift
  action: 'brush',        // what a click does on the Paint tab: brush | erase | fill
  spray: { on: false, erase: false, effect: 0, shape: 0, amount: 0.6 },   // on = click / drag paints with the spray can; off = a click fills the panel
  decalMirror: true,      // decals have their own mirror setting (the copy is flipped so it reads correctly)
  decal: { source: 'shape', shape: 'circle', image: null },
  carbonFill: false,      // carbon tool: click fills a whole panel instead of brushing
  carbonUsed: false,
  carbonMode: 'reveal',   // carbon tool: 'reveal' = show carbon fibre, 'cover' = paint over it again
  finish: 'Default',
  panelLock: true,   // brush / erase stay inside the panel (UV island) under the cursor
  windows: false,    // windows take paint only when enabled
};
const raycaster = new THREE.Raycaster();
raycaster.firstHitOnly = true;

const brushRadius = () => 0.004 * Math.pow(100, (state.size - 1) / 99);   // metres, 4 mm .. 40 cm
const linear = (hex) => new THREE.Color(hex);
const mirrorV = (v) => new THREE.Vector3(-v.x, v.y, v.z);

let statusTimer = 0;
function setStatus(text) {
  $('status').textContent = text;
  const bar = $('statusbar');
  clearTimeout(statusTimer);
  const long = text.includes('\n') || text.length > 110;         // long messages open the bar for a few seconds
  bar.classList.toggle('open', long);
  if (long) statusTimer = setTimeout(() => bar.classList.remove('open'), 14000);
}
$('statusbar').addEventListener('click', () => { clearTimeout(statusTimer); $('statusbar').classList.toggle('open'); });

// ------------------------------------------------------------------------------------------- layout
// sidebar width, which views are shown, how they are split (side by side / stacked) and the split position are remembered
const ui = { side: 320, show3d: true, show2d: true, split: 0.58, stacked: false, tab: 'paint' };
try { Object.assign(ui, JSON.parse(localStorage.getItem('ui-layout') || '{}')); } catch { /* private mode */ }
const saveUi = () => { try { localStorage.setItem('ui-layout', JSON.stringify(ui)); } catch { /* ignore */ } };
const STATUS_H = 28;

function layout() {
  renderer.setSize(window.innerWidth, window.innerHeight, false);
  const collapsed = document.body.classList.contains('side-collapsed');
  const sbW = collapsed ? 0 : Math.min(Math.max(240, ui.side), Math.max(240, window.innerWidth - 200));
  document.documentElement.style.setProperty('--sidebar', collapsed ? '0px' : sbW + 'px');
  const x0 = sbW, W = window.innerWidth - sbW, H = window.innerHeight - STATUS_H;
  const both = ui.show3d && ui.show2d;
  document.body.classList.toggle('stacked', ui.stacked && both);
  const place = (el, x, y, w, h) => Object.assign(el.style, { left: x + 'px', top: y + 'px', width: Math.max(0, w) + 'px', height: Math.max(0, h) + 'px' });
  view3d.hidden = !ui.show3d; view2d.hidden = !ui.show2d;
  const splitter = $('splitter');
  splitter.hidden = !both;
  if (both && ui.stacked) {
    const h3 = Math.round(Math.min(0.85, Math.max(0.15, ui.split)) * H);
    place(view3d, x0, 0, W, h3); place(view2d, x0, h3, W, H - h3);
    Object.assign(splitter.style, { left: x0 + 'px', top: h3 - 4 + 'px', width: W + 'px', height: '8px' });
  } else if (both) {
    const w3 = Math.round(Math.min(0.85, Math.max(0.15, ui.split)) * W);
    place(view3d, x0, 0, w3, H); place(view2d, x0 + w3, 0, W - w3, H);
    Object.assign(splitter.style, { left: x0 + w3 - 4 + 'px', top: '0px', width: '8px', height: H + 'px' });
  } else {
    place(view3d, x0, 0, W, H); place(view2d, x0, 0, W, H);
  }
  $('btn3d').classList.toggle('on', ui.show3d);
  $('btn2d').classList.toggle('on', ui.show2d);
  $('btnStack').classList.toggle('on', ui.stacked);
  $('btnStack').innerHTML = ui.stacked ? '&#8645;' : '&#8646;';
  $('viewbar').style.right = '8px';
}
window.addEventListener('resize', layout);

function dragTo(el, onMove) {
  el.addEventListener('pointerdown', (e) => { e.preventDefault(); el.setPointerCapture(e.pointerId); el.classList.add('drag'); el._drag = true; });
  el.addEventListener('pointermove', (e) => { if (el._drag) onMove(e); });
  const end = () => { if (el._drag) { el._drag = false; el.classList.remove('drag'); saveUi(); } };
  el.addEventListener('pointerup', end); el.addEventListener('pointercancel', end); el.addEventListener('lostpointercapture', end);
}
dragTo($('splitter'), (e) => {
  const sb = document.body.classList.contains('side-collapsed') ? 0 : $('sidebar').getBoundingClientRect().right;
  if (ui.stacked) ui.split = (e.clientY) / (window.innerHeight - STATUS_H);
  else ui.split = (e.clientX - sb) / (window.innerWidth - sb);
  layout();
});
dragTo($('sideResize'), (e) => { ui.side = Math.round(Math.min(720, Math.max(240, e.clientX))); layout(); });
$('splitter').addEventListener('dblclick', () => { ui.split = 0.58; layout(); saveUi(); });

// show / hide the views (at least one stays open)
$('btn3d').addEventListener('click', () => { ui.show3d = !ui.show3d; if (!ui.show3d) ui.show2d = true; layout(); saveUi(); });
$('btn2d').addEventListener('click', () => {
  ui.show2d = !ui.show2d; if (!ui.show2d) ui.show3d = true; layout(); saveUi();
  if (ui.show2d && (fit2DPending || !Number.isFinite(view2.half))) fit2D();
});
$('btnStack').addEventListener('click', () => { ui.stacked = !ui.stacked; layout(); saveUi(); });

function toggleSidebar(force) {
  const collapsed = force ?? !document.body.classList.contains('side-collapsed');
  document.body.classList.toggle('side-collapsed', collapsed);
  requestAnimationFrame(layout);
}
$('toggleSide').addEventListener('click', () => toggleSidebar());
if (window.innerWidth < 900) toggleSidebar(true);

// tabs in the tool panel
let uiReady = false;                          // set once the whole page is wired up
function showTab(name) {
  if (!document.querySelector(`.tab[data-tab="${name}"]`)) name = 'paint';
  ui.tab = name;
  document.querySelectorAll('#tabs button').forEach((b) => b.classList.toggle('on', b.dataset.tab === name));
  document.querySelectorAll('.tab').forEach((p) => { p.hidden = p.dataset.tab !== name; });
  $('sideBody').scrollTop = 0;
  saveUi();
  if (!uiReady) return;
  applyTool();
  buildChips();
  syncControls();
  if (name === 'decal') ensureDecal();
  if (name === 'wheels') ensureWheels();
}
$('tabs').addEventListener('click', (e) => { const b = e.target.closest('button'); if (b) showTab(b.dataset.tab); });
showTab(ui.tab);
layout();

// ------------------------------------------------------------------------------------------- colour wheel (always visible)
// One wheel edits the colours that belong to the open tab. The colours themselves live in hidden <input type="color"> elements
// (so all the existing code that reads them keeps working); the wheel writes their value and fires an 'input' event.
const CHIP_SETS = {
  paint: [['color', 'Paint'], ['color2', '2nd colour'], ['base', 'Base'], ['windowColor', 'Windows']],
  decal: [['textFill', 'Fill'], ['textStroke', 'Outline']],
  wheels: [['wheelRimColor', 'Rims'], ['wheelTireColor', 'Tire text']],
};
let wheelTarget = 'color';
let wheelApplying = false;
const wheelHsv = { h: 0, s: 1, v: 1 };
function hsvToHex(h, s, v) {
  const f = (n) => { const k = (n + h * 6) % 6; return v - v * s * Math.max(0, Math.min(k, 4 - k, 1)); };
  return '#' + [f(5), f(3), f(1)].map((x) => Math.round(x * 255).toString(16).padStart(2, '0')).join('');
}
function hexToHsv(hex) {
  const r = parseInt(hex.slice(1, 3), 16) / 255, g = parseInt(hex.slice(3, 5), 16) / 255, b = parseInt(hex.slice(5, 7), 16) / 255;
  const mx = Math.max(r, g, b), mn = Math.min(r, g, b), d = mx - mn;
  let h = 0;
  if (d > 0) h = mx === r ? ((g - b) / d + 6) % 6 : mx === g ? (b - r) / d + 2 : (r - g) / d + 4;
  return { h: h / 6, s: mx === 0 ? 0 : d / mx, v: mx };
}
function drawWheel() {
  const cv = $('hueWheel'), g = cv.getContext('2d'), N = cv.width, R = N / 2 - 6;
  const im = g.createImageData(N, N);
  const px = (x, y) => (y * N + x) * 4;
  for (let y = 0; y < N; y++) for (let x = 0; x < N; x++) {
    const dx = x + 0.5 - N / 2, dy = y + 0.5 - N / 2, r = Math.hypot(dx, dy);
    if (r > R + 1) continue;
    const h = (Math.atan2(dy, dx) / (2 * Math.PI) + 1) % 1, s = Math.min(1, r / R);
    const hex = hsvToHex(h, s, wheelHsv.v), o = px(x, y);
    im.data[o] = parseInt(hex.slice(1, 3), 16); im.data[o + 1] = parseInt(hex.slice(3, 5), 16); im.data[o + 2] = parseInt(hex.slice(5, 7), 16);
    im.data[o + 3] = Math.round(255 * Math.min(1, Math.max(0, R + 1 - r)));
  }
  g.putImageData(im, 0, 0);
  const a = wheelHsv.h * 2 * Math.PI, mx = N / 2 + Math.cos(a) * wheelHsv.s * R, my = N / 2 + Math.sin(a) * wheelHsv.s * R;
  g.lineWidth = 3; g.strokeStyle = '#000'; g.beginPath(); g.arc(mx, my, 8, 0, 7); g.stroke();
  g.lineWidth = 2; g.strokeStyle = '#fff'; g.beginPath(); g.arc(mx, my, 8, 0, 7); g.stroke();
}
function refreshWheelUi() {
  const hex = hsvToHex(wheelHsv.h, wheelHsv.s, wheelHsv.v);
  $('swatchBig').style.background = hex;
  if (document.activeElement !== $('hexIn')) $('hexIn').value = hex;
  $('valSlider').value = Math.round(wheelHsv.v * 100);
  drawWheel();
  for (const b of $('chips').children) b.querySelector('i').style.background = $(b.dataset.input).value;
}
function loadWheelFromTarget() {
  const hsv = hexToHsv($(wheelTarget).value);
  if (hsv.v > 0) wheelHsv.h = hsv.s > 0 ? hsv.h : wheelHsv.h;
  wheelHsv.s = hsv.s; wheelHsv.v = hsv.v;
  refreshWheelUi();
}
function applyWheel() {
  const inp = $(wheelTarget);
  if (inp.disabled) return;
  inp.value = hsvToHex(wheelHsv.h, wheelHsv.s, wheelHsv.v);
  wheelApplying = true;
  inp.dispatchEvent(new Event('input', { bubbles: true }));
  wheelApplying = false;
  refreshWheelUi();
}
function buildChips() {
  const set = (CHIP_SETS[ui.tab] || CHIP_SETS.paint).filter(([id]) => !$(id).disabled);
  if (!set.some(([id]) => id === wheelTarget)) wheelTarget = set[0][0];
  const host = $('chips');
  host.innerHTML = '';
  for (const [id, label] of set) {
    const b = document.createElement('button');
    b.dataset.input = id; b.className = id === wheelTarget ? 'on' : '';
    b.append(document.createElement('i'), document.createTextNode(trLabel(label)));
    host.appendChild(b);
  }
  loadWheelFromTarget();
}
$('chips').addEventListener('click', (e) => {
  const b = e.target.closest('button'); if (!b) return;
  wheelTarget = b.dataset.input;
  for (const c of $('chips').children) c.classList.toggle('on', c === b);
  loadWheelFromTarget();
});
{
  const cv = $('hueWheel');
  let drag = false;
  const pick = (e) => {
    const r = cv.getBoundingClientRect(), N = cv.width, R = N / 2 - 6;
    const x = ((e.clientX - r.left) / r.width) * N - N / 2, y = ((e.clientY - r.top) / r.height) * N - N / 2;
    wheelHsv.h = (Math.atan2(y, x) / (2 * Math.PI) + 1) % 1;
    wheelHsv.s = Math.min(1, Math.hypot(x, y) / R);
    applyWheel();
  };
  cv.addEventListener('pointerdown', (e) => { drag = true; cv.setPointerCapture(e.pointerId); pick(e); });
  cv.addEventListener('pointermove', (e) => { if (drag) pick(e); });
  cv.addEventListener('pointerup', () => { drag = false; });
  cv.addEventListener('pointercancel', () => { drag = false; });
  $('valSlider').addEventListener('input', (e) => { wheelHsv.v = +e.target.value / 100; applyWheel(); });
  $('hexIn').addEventListener('input', (e) => {
    if (!/^#[0-9a-fA-F]{6}$/.test(e.target.value)) return;
    const hsv = hexToHsv(e.target.value.toLowerCase());
    if (hsv.s > 0) wheelHsv.h = hsv.h;
    wheelHsv.s = hsv.s; wheelHsv.v = hsv.v;
    applyWheel();
  });
  $('hexIn').addEventListener('blur', () => refreshWheelUi());
  // a colour changed somewhere else (keys, VR panel, restored state): keep the wheel in step
  for (const ids of Object.values(CHIP_SETS)) for (const [id] of ids) {
    $(id).addEventListener('input', () => { if (wheelApplying) return; if (id === wheelTarget) loadWheelFromTarget(); else refreshWheelUi(); });
  }
  $('mirrorQuick').addEventListener('change', (e) => {
    if (ui.tab === 'decal') state.decalMirror = e.target.checked; else state.mirror = e.target.checked;
    syncControls();
  });
}

// ------------------------------------------------------------------------------------------- 2D view helpers
function update2DCamera(rect) {
  const a = rect.width / Math.max(1, rect.height);
  camera2d.left = -view2.half * a; camera2d.right = view2.half * a;
  camera2d.top = view2.half; camera2d.bottom = -view2.half;
  camera2d.position.set(view2.cx, view2.cy, 5);
  camera2d.updateProjectionMatrix();
}

function build2DScene() {
  if (quad2d) { scene2d.remove(quad2d); quad2d.geometry.dispose(); }
  const g = new THREE.BufferGeometry();
  g.setAttribute('position', new THREE.Float32BufferAttribute([0, aspect, 0, 1, aspect, 0, 0, 0, 0, 1, 0, 0], 3));
  g.setAttribute('uv', new THREE.Float32BufferAttribute([0, 0, 1, 0, 0, 1, 1, 1], 2));   // v = 0 at the top
  g.setIndex([0, 2, 1, 1, 2, 3]);
  const mat2d = new THREE.MeshBasicMaterial({ map: paint.texture, toneMapped: false });
  mat2d.onBeforeCompile = carbonShaderPatch;
  mat2d.customProgramCacheKey = () => 'livery-carbon-v1-basic';
  quad2d = new THREE.Mesh(g, mat2d);
  scene2d.add(quad2d);
  if (wire2d) { scene2d.remove(wire2d); wire2d.geometry.dispose(); }
  wire2d = car.buildWireframe(aspect);
  wire2d.material.toneMapped = false;
  wire2d.visible = $('wire').checked;
  wire2d.renderOrder = 5;
  scene2d.add(wire2d);
  if (templateQuad) { templateQuad.geometry.dispose(); templateQuad.geometry = g.clone(); templateQuad.position.z = 0.1; scene2d.add(templateQuad); }
  for (const q of lmuQuads) { q.geometry.dispose(); q.geometry = g.clone(); q.position.z = 0.1; scene2d.add(q); }
}

let fit2DPending = false;
function fit2D() {
  const r = view2d.getBoundingClientRect();
  // Hidden (the UV view closed while a car loads): fit when it opens, not now. A zero size made the view infinitely large,
  // and the UV layout never showed again after reopening the panel.
  if (r.width < 2 || r.height < 2) { fit2DPending = true; return; }
  fit2DPending = false;
  const a = r.width / Math.max(1, r.height);
  view2.half = Math.max(aspect * 0.53, 0.53 / a);
  view2.cx = 0.5; view2.cy = aspect / 2;
}
view2d.addEventListener('dblclick', fit2D);

function pointerToUV(e) {
  const r = view2d.getBoundingClientRect();
  const nx = ((e.clientX - r.left) / r.width) * 2 - 1;
  const ny = -(((e.clientY - r.top) / r.height) * 2 - 1);
  const wx = camera2d.position.x + nx * camera2d.right;
  const wy = camera2d.position.y + ny * camera2d.top;
  return { u: wx, v: 1 - wy / aspect };
}

// ------------------------------------------------------------------------------------------- brush cursor (3D)
const ringGeo = new THREE.RingGeometry(0.9, 1, 64);
const ringMat = new THREE.MeshBasicMaterial({ color: 0xffffff, side: THREE.DoubleSide, depthTest: false, transparent: true, opacity: 0.9, toneMapped: false });
const ring = new THREE.Mesh(ringGeo, ringMat);
const ringMirror = new THREE.Mesh(ringGeo, ringMat.clone());
ringMirror.material.opacity = 0.45;
for (const m of [ring, ringMirror]) { m.renderOrder = 20; m.visible = false; scene3d.add(m); }

const decalGeo = new THREE.PlaneGeometry(1, 1);
{ const uv = decalGeo.attributes.uv; for (let i = 0; i < uv.count; i++) uv.setY(i, 1 - uv.getY(i)); }
const decalPreviewMat = new THREE.MeshBasicMaterial({ transparent: true, opacity: 0.6, depthTest: false, side: THREE.DoubleSide, toneMapped: false });
const decalPreview = new THREE.Mesh(decalGeo, decalPreviewMat);
const decalPreviewMirror = new THREE.Mesh(decalGeo, decalPreviewMat.clone());
decalPreviewMirror.material.opacity = 0.3;
for (const m of [decalPreview, decalPreviewMirror]) { m.renderOrder = 21; m.visible = false; scene3d.add(m); }

function hideCursors() { for (const m of [ring, ringMirror, decalPreview, decalPreviewMirror]) m.visible = false; }

function placeCursor(hit, frame, mirrored) {
  const isDecal = state.tool === 'decal';
  const cur = isDecal ? (mirrored ? decalPreviewMirror : decalPreview) : (mirrored ? ringMirror : ring);
  cur.visible = true;
  const n = hit.normal, p = hit.point;
  if (isDecal) {
    const { right, up, size } = frame;
    cur.matrix.makeBasis(right, up, n).setPosition(p.clone().addScaledVector(n, 0.004));
    cur.matrix.scale(new THREE.Vector3(size.x, size.y, 1));
    cur.matrixAutoUpdate = false;
    cur.matrixWorldNeedsUpdate = true;
    cur.material.map = paint.decalTexture;
  } else {
    cur.matrixAutoUpdate = true;
    cur.position.copy(p).addScaledVector(n, 0.004);
    cur.quaternion.setFromUnitVectors(new THREE.Vector3(0, 0, 1), n);
    cur.scale.setScalar(brushRadius());
  }
}

// ------------------------------------------------------------------------------------------- stamping
function decalFrame(normal, upHint) {
  let up = upHint.clone().addScaledVector(normal, -upHint.dot(normal));
  if (up.lengthSq() < 1e-6) up = new THREE.Vector3(0, 0, -1).addScaledVector(normal, normal.z);
  up.normalize();
  let right = new THREE.Vector3().crossVectors(up, normal).normalize();
  up = new THREE.Vector3().crossVectors(normal, right).normalize();
  const q = new THREE.Quaternion().setFromAxisAngle(normal, THREE.MathUtils.degToRad(state.rotation));
  right.applyQuaternion(q); up.applyQuaternion(q);
  const w = brushRadius() * 8;
  const size = new THREE.Vector2(w, w / state.decalAspect);
  return { right, up, size };
}

const STYLE_ID = { normal: 0, shift: 1, pearl: 2, chrome: 3 };
/** in-plane axes for the shape of a spray stamp */
function brushFrame(normal, upHint) {
  let up = upHint.clone().addScaledVector(normal, -upHint.dot(normal));
  if (up.lengthSq() < 1e-6) up = new THREE.Vector3(0, 0, -1).addScaledVector(normal, normal.z);
  up.normalize();
  const right = new THREE.Vector3().crossVectors(up, normal).normalize();
  return { right, up: new THREE.Vector3().crossVectors(normal, right).normalize() };
}
const styleFields = () => ({ style: STYLE_ID[state.style] || 0, color2: linear(state.color2), ...(state.style === 'weave' ? { weave: true } : {}) });

function makeStamp(hit, upHint) {
  const r = brushRadius();
  const island = state.tool !== 'decal' && state.panelLock ? (hit.island ?? -1) : -1;   // decals may wrap over panels
  const base = { hit: hit.point.clone(), normal: hit.normal.clone(), radius: r, opacity: state.opacity / 100, island };
  if (state.tool === 'decal') {
    const f = decalFrame(hit.normal, upHint);
    return { ...base, mode: 'decal', color: new THREE.Color(1, 1, 1), hardness: 1, right: f.right, up: f.up, size: f.size, thickness: Math.max(f.size.x, f.size.y) * 0.4 };
  }
  const soft = state.softness / 100;
  const f = brushFrame(hit.normal, upHint);
  const spray = { right: f.right, up: f.up, shape: state.spray.shape, effect: state.spray.effect, amount: state.spray.amount };
  if (state.tool === 'carbon') state.carbonUsed = true;
  if (state.tool === 'carbon') return { ...base, ...spray, mode: 'brush', color: new THREE.Color(1, 1, 1), hardness: (1 - soft) * 0.95, fx: state.carbonMode };
  const erase = state.tool === 'erase';
  const onLayer = erase && !paint.activeIsBase;
  return { ...base, ...spray, mode: 'brush', color: erase ? (onLayer ? new THREE.Color(1, 1, 1) : paint.baseColor.clone()) : linear(state.color),
    ...(onLayer ? { erase: true } : {}), ...(state.tool === 'brush' ? styleFields() : {}), hardness: (1 - soft) * 0.95 };
}

function queueWithMirror(stamp) {
  paint.queueStamp(stamp);
  const isDecal = stamp.mode === 'decal';
  if (!(isDecal ? state.decalMirror : state.mirror)) return;
  if (isDecal && Math.abs(stamp.hit.x) < 0.04 && Math.abs(stamp.normal.x) < 0.5) return;   // flat on the centre line: the copy would land on top of itself (a fin's two faces are different: they do get a copy)
  const hit = mirrorV(stamp.hit), normal = mirrorV(stamp.normal);
  const m = { ...stamp, hit, normal };
  if (isDecal) { m.right = mirrorV(stamp.right).negate(); m.up = mirrorV(stamp.up); }   // a copy that reads the right way round on the other side
  else if (stamp.right) { m.right = mirrorV(stamp.right); m.up = mirrorV(stamp.up); }
  if (!isDecal && stamp.island >= 0) {                       // panel-locked: the mirror stamp belongs to the matching panel
    const isl = car.mirrorIsland(stamp.island);        // the matching panel on the other side, found by shape and position
    if (isl < 0) return;                              // nothing matches on the other side (an asymmetric part)
    m.island = isl;
  }
  paint.queueStamp(m);
}

/** Fill tool: the panel under the cursor (and its mirror), or the whole livery with Shift. */
function fillPanel(hit, whole, fx = null) {
  if (!fx) ensurePaintLayer();
  if (whole) {
    paint.pushUndo(fx ? 'fx' : 'layer');
    if (fx) fillAllCarbon(fx); else colourAllPanels();
    return;
  }
  if (!hit || hit.paintable === false || !(hit.island >= 0)) return;
  paint.pushUndo(fx ? 'fx' : 'layer');
  queueWithMirror({ mode: 'fillIsland', hit: hit.point.clone(), normal: hit.normal.clone(), island: hit.island,
    color: fx ? new THREE.Color(1, 1, 1) : linear(state.color), opacity: fx ? 1 : state.opacity / 100, ...(fx ? { fx } : styleFields()) });
  if (fx) state.carbonUsed = true;
}

/** Every panel of the selected layer in the paint colour + style (a plain colour on the Base keeps it a flat base). */
function colourAllPanels() {
  const plain = state.style === 'normal' || state.style === 'gamecarbon';
  if (plain && state.opacity >= 100) { paint.fill(linear(state.color)); return; }
  if (paint.activeIsBase) paint.baseFlat = false;
  paint.queueStamp({ mode: 'fillIsland', island: -1, hit: new THREE.Vector3(), normal: new THREE.Vector3(0, 1, 0), color: linear(state.color),
    opacity: state.opacity / 100, ...styleFields() });
}

/** Carbon mask on (reveal) / off (cover) for every carbon-material part at once. */
function fillAllCarbon(fx) {
  paint.queueStamp({ mode: 'fillIsland', island: -1, hit: new THREE.Vector3(), normal: new THREE.Vector3(0, 1, 0), color: new THREE.Color(1, 1, 1), opacity: 1, fx, carbonOnly: true });
  if (fx === 'reveal') state.carbonUsed = true;
}

const stroke = { active: false, last: null };

function strokeTo(hit, upHint) {
  if (state.tool === 'decal') return;                       // decals are placed once on press
  const r = brushRadius();
  const spacing = Math.max(r * 0.22, 0.003);
  if (stroke.last && stroke.last.point.distanceTo(hit.point) < r * 10 + 0.05) {
    const from = stroke.last;
    const d = from.point.distanceTo(hit.point);
    const steps = Math.floor(d / spacing);
    for (let i = 1; i <= steps; i++) {
      const t = (i * spacing) / d;
      const s = { point: from.point.clone().lerp(hit.point, t), normal: from.normal.clone().lerp(hit.normal, t).normalize(), island: t < 0.5 ? from.island : hit.island };
      queueWithMirror(makeStamp(s, upHint));
      if (i === steps) stroke.last = s;
    }
    if (steps === 0) return;                                  // not moved far enough yet; keep last
  } else {
    queueWithMirror(makeStamp(hit, upHint));
    stroke.last = { point: hit.point.clone(), normal: hit.normal.clone(), island: hit.island };
  }
}

/** Painting goes on its own layer above the Base, so changing the Base colour never repaints the panels. */
function ensurePaintLayer() { if (paint.activeIsBase) paint.addLayer(trLabel('Paint')); }

function beginStroke() {
  if (state.tool !== 'carbon') ensurePaintLayer();
  stroke.active = true;
  stroke.last = null;
  paint.pushUndo(state.tool === 'carbon' ? 'fx' : 'layer');
}

// ------------------------------------------------------------------------------------------- 3D picking
const paintableSet = new Set();
function pick3D(e) {
  const r = view3d.getBoundingClientRect();
  const ndc = new THREE.Vector2(((e.clientX - r.left) / r.width) * 2 - 1, -(((e.clientY - r.top) / r.height) * 2 - 1));
  raycaster.setFromCamera(ndc, camera3d);
  return hitFromRaycaster();
}
/** Ray from a VR controller (world space). */
function pickRay(origin, direction) {
  raycaster.set(origin, direction);
  return hitFromRaycaster();
}
function hitFromRaycaster() {
  if (!car) return null;
  const hits = raycaster.intersectObjects(car.pickTargets, false);
  if (!hits.length) return null;
  const h = hits[0];
  const g = h.object.geometry, nAttr = g.attributes.normal, pAttr = g.attributes.position;
  const { a, b, c } = h.face;
  const local = h.object.worldToLocal(h.point.clone());
  const bary = new THREE.Vector3();
  THREE.Triangle.getBarycoord(local, new THREE.Vector3().fromBufferAttribute(pAttr, a), new THREE.Vector3().fromBufferAttribute(pAttr, b), new THREE.Vector3().fromBufferAttribute(pAttr, c), bary);
  const n = new THREE.Vector3()
    .addScaledVector(new THREE.Vector3().fromBufferAttribute(nAttr, a), bary.x)
    .addScaledVector(new THREE.Vector3().fromBufferAttribute(nAttr, b), bary.y)
    .addScaledVector(new THREE.Vector3().fromBufferAttribute(nAttr, c), bary.z);
  n.applyNormalMatrix(new THREE.Matrix3().getNormalMatrix(h.object.matrixWorld)).normalize();
  const island = car.islandOf(h.object, h.faceIndex);
  const uv = paintableSet.has(h.object) && h.uv ? h.uv.clone() : null;   // the livery UV (the pipette reads the paint there)
  if (n.dot(raycaster.ray.direction) > 0) return { point: h.point.clone(), normal: n.negate(), paintable: false, island, uv };   // seeing the inside
  return { point: h.point.clone(), normal: n, paintable: paintableSet.has(h.object) && (state.tool !== 'carbon' || !!h.object.userData.isCarbon), island, uv };
}
const camUp = () => new THREE.Vector3(0, 1, 0).applyQuaternion(camera3d.quaternion);

view3d.addEventListener('pointerdown', (e) => {
  if (e.button !== 0 || !car || state.tool === 'none') return;
  view3d.setPointerCapture(e.pointerId);
  if (state.tool === 'fill' || (state.tool === 'carbon' && state.carbonFill)) { fillPanel(pick3D(e), e.shiftKey, state.tool === 'carbon' ? state.carbonMode : null); return; }
  const hit = pick3D(e);
  if (!hit || !hit.paintable) return;
  beginStroke();
  if (state.tool === 'decal') { queueWithMirror(makeStamp(hit, camUp())); stroke.active = false; return; }
  strokeTo(hit, camUp());
});
view3d.addEventListener('pointermove', (e) => {
  if (!car) return;
  const events = stroke.active && e.getCoalescedEvents ? e.getCoalescedEvents() : [e];
  let last = null;
  for (const ev of events.length ? events : [e]) {
    const hit = pick3D(ev);
    if (hit) last = hit;
    if (stroke.active && hit && hit.paintable) strokeTo(hit, camUp());
  }
  if (last && (e.buttons & 6) === 0) updateCursors(last, camUp());
  else if (!last || (e.buttons & 6)) hideCursors();
});
/** Brush ring / decal preview at a hit (and its mirror image). */
function updateCursors(hit, upHint) {
  hideCursors();
  if (!hit || state.tool === 'fill' || state.tool === 'none') return;
  const frame = state.tool === 'decal' ? decalFrame(hit.normal, upHint) : null;
  placeCursor(hit, frame, false);
  if (state.mirror) {
    const mh = { point: mirrorV(hit.point), normal: mirrorV(hit.normal) };
    const mf = frame ? { right: mirrorV(frame.right), up: mirrorV(frame.up), size: frame.size } : null;
    placeCursor(mh, mf, true);
  }
}
view3d.addEventListener('pointerleave', hideCursors);
const endStroke = () => { stroke.active = false; stroke.last = null; };
view3d.addEventListener('pointerup', endStroke);
view3d.addEventListener('pointercancel', endStroke);

// ------------------------------------------------------------------------------------------- 2D view input
const pan2d = { active: false, x: 0, y: 0 };
view2d.addEventListener('pointerdown', (e) => {
  view2d.setPointerCapture(e.pointerId);
  if (e.button === 1 || e.button === 2) { pan2d.active = true; pan2d.x = e.clientX; pan2d.y = e.clientY; return; }
  if (e.button !== 0 || !car || state.tool === 'none') return;
  if (state.tool === 'fill' || (state.tool === 'carbon' && state.carbonFill)) { const p = pointerToUV(e); fillPanel(car.surfaceAtUV(p.u, p.v, state.tool === 'carbon'), e.shiftKey, state.tool === 'carbon' ? state.carbonMode : null); return; }
  const { u, v } = pointerToUV(e);
  const s = car.surfaceAtUV(u, v, state.tool === 'carbon');
  if (!s) return;
  beginStroke();
  if (state.tool === 'decal') { queueWithMirror(makeStamp(s, new THREE.Vector3(0, 1, 0))); stroke.active = false; return; }
  strokeTo(s, new THREE.Vector3(0, 1, 0));
});
view2d.addEventListener('pointermove', (e) => {
  if (pan2d.active) {
    const r = view2d.getBoundingClientRect();
    const wpp = (view2.half * 2) / r.height;
    view2.cx -= (e.clientX - pan2d.x) * wpp;
    view2.cy += (e.clientY - pan2d.y) * wpp;
    pan2d.x = e.clientX; pan2d.y = e.clientY;
    return;
  }
  if (!stroke.active || !car) return;
  const events = e.getCoalescedEvents ? e.getCoalescedEvents() : [e];
  for (const ev of events.length ? events : [e]) {
    const { u, v } = pointerToUV(ev);
    const s = car.surfaceAtUV(u, v, state.tool === 'carbon');
    if (s) strokeTo(s, new THREE.Vector3(0, 1, 0));
    else stroke.last = null;
  }
});
view2d.addEventListener('pointerup', () => { pan2d.active = false; endStroke(); });
view2d.addEventListener('pointercancel', () => { pan2d.active = false; endStroke(); });
view2d.addEventListener('wheel', (e) => {
  e.preventDefault();
  const r = view2d.getBoundingClientRect();
  const before = pointerToUV(e);
  const wx = before.u, wy = (1 - before.v) * aspect;
  view2.half = Math.min(4, Math.max(0.02, view2.half * Math.exp(e.deltaY * 0.001)));
  update2DCamera(r);
  const after = pointerToUV(e);
  view2.cx += wx - after.u;
  view2.cy += wy - (1 - after.v) * aspect;
}, { passive: false });

// ------------------------------------------------------------------------------------------- UI wiring
function refreshOutputs() {
  $('sizeOut').textContent = pt("m_3101d1ceb3", {p0: (brushRadius() * 200).toFixed(1)});
  $('decalSizeOut').textContent = pt("m_3101d1ceb3", {p0: (brushRadius() * 800).toFixed(0)});
  $('hardOut').textContent = state.softness + '%';
  $('opOut').textContent = state.opacity + '%';
  $('decalOpOut').textContent = state.opacity + '%';
  $('rotOut').textContent = state.rotation + '°';
  $('sprayAmountOut').textContent = Math.round(state.spray.amount * 100) + '%';
}
/** DOM controls that show the same setting in two places */
function syncControls() {
  $('color').value = state.color; $('color2').value = state.color2;
  for (const id of ['size', 'decalSize']) $(id).value = state.size;
  for (const id of ['opacity', 'decalOpacity']) $(id).value = state.opacity;
  $('mirror').checked = state.mirror; $('decalMirror').checked = state.decalMirror;
  $('sprayOn').checked = state.spray.on; $('sprayErase').checked = state.spray.erase;
  $('mirrorQuick').checked = ui.tab === 'decal' ? state.decalMirror : state.mirror;
  $('panelLock').checked = state.panelLock;
  $('paintWindows').checked = state.windows;
  refreshOutputs();
}
const STYLE_HINTS = {
  normal: '',
  shift: pt("m_eaa947a4e3"),
  pearl: pt("m_eec01513a3"),
  chrome: pt("m_7bd6a1ab0e"),
  weave: pt("m_905422645a"),
  gamecarbon: pt("m_eae3aa08ed"),
};
/** which painting tool the current tab and paint settings mean: on the Paint tab a click fills a panel unless the spray can is on */
function toolForUi() {
  if (ui.tab === 'decal') return 'decal';
  if (ui.tab === 'wheels') return 'none';
  if (ui.tab === 'more') return state.tool;
  if (state.style === 'gamecarbon') return 'carbon';
  return state.spray.on ? (state.spray.erase ? 'erase' : 'brush') : 'fill';
}
function applyTool() {
  state.tool = toolForUi();
  document.body.classList.toggle('style-shift', state.style === 'shift');
  $('styleHint').textContent = STYLE_HINTS[state.style] || '';
  if (car) car.highlightCarbon(state.tool === 'carbon');
  hideCursors();
}
/** public: pick a tool by name (keys, VR panel, other code) */
function setTool(t) {
  if (t === 'decal') showTab('decal');
  else {
    if (t === 'carbon') state.style = 'gamecarbon';
    else {
      if (state.style === 'gamecarbon') state.style = 'normal';
      if (t === 'brush') { state.spray.on = true; state.spray.erase = false; }
      else if (t === 'erase') { state.spray.on = true; state.spray.erase = true; }
      else if (t === 'fill') state.spray.on = false;
    }
    $('paintStyle').value = state.style;
    syncControls();
    showTab('paint');
  }
  applyTool();
}
$('color').addEventListener('input', (e) => { state.color = e.target.value; });
$('color2').addEventListener('input', (e) => { state.color2 = e.target.value; });
$('paintStyle').addEventListener('change', (e) => { state.style = e.target.value; applyTool(); });
$('sprayOn').addEventListener('change', (e) => { state.spray.on = e.target.checked; applyTool(); });
$('sprayErase').addEventListener('change', (e) => { state.spray.erase = e.target.checked; if (e.target.checked) { state.spray.on = true; $('sprayOn').checked = true; } applyTool(); });
for (const id of ['size', 'decalSize']) $(id).addEventListener('input', (e) => { state.size = +e.target.value; syncControls(); });
for (const id of ['opacity', 'decalOpacity']) $(id).addEventListener('input', (e) => { state.opacity = +e.target.value; syncControls(); });
$('hardness').addEventListener('input', (e) => { state.softness = +e.target.value; refreshOutputs(); });
$('rot').addEventListener('input', (e) => { state.rotation = +e.target.value; refreshOutputs(); });
$('mirror').addEventListener('change', (e) => { state.mirror = e.target.checked; syncControls(); });
$('decalMirror').addEventListener('change', (e) => { state.decalMirror = e.target.checked; });
$('sprayEffect').addEventListener('change', (e) => { state.spray.effect = +e.target.value; });
$('sprayShape').addEventListener('change', (e) => { state.spray.shape = +e.target.value; });
$('sprayAmount').addEventListener('input', (e) => { state.spray.amount = +e.target.value / 100; refreshOutputs(); });
$('colorAll').addEventListener('click', () => {
  if (state.style === 'gamecarbon') { setStatus(pt("m_2a801a307c")); return; }
  ensurePaintLayer();
  paint.pushUndo('layer'); colourAllPanels();
  setStatus(pt(paint.activeIsBase ? 'panelsColouredBase' : 'panelsColouredLayer'));
});
{
  const sel = $('finish');
  setFinishList(null);
  sel.addEventListener('change', () => { state.finish = sel.value; if (car) car.applyFinish(state.finish); });
  $('carbonMethod').addEventListener('change', (e) => { state.carbonFill = e.target.value === 'fill'; });
  $('carbonAll').addEventListener('click', () => { paint.pushUndo('fx'); fillAllCarbon('reveal'); });
  $('carbonNone').addEventListener('click', () => { paint.pushUndo('fx'); fillAllCarbon('cover'); });
  $('makeOpaque').addEventListener('click', () => { paint.pushUndo('fx'); paint.makeOpaque(); setStatus(pt("m_b8f6a44134")); });
  document.querySelectorAll('input[name=carbonMode]').forEach((r) => r.addEventListener('change', () => { state.carbonMode = r.value; }));
}
$('panelLock').addEventListener('change', (e) => { state.panelLock = e.target.checked; });
$('paintWindows').addEventListener('change', (e) => {
  state.windows = e.target.checked; applyWindows();
  paint.setWindowsPainted(state.windows);                 // unticking returns the windows to clear glass
  setStatus(state.windows ? pt("m_b50a230622") : pt("m_46b9a9feaf"));
});
$('windowOpacity').addEventListener('input', (e) => { $('windowOpacityOut').textContent = e.target.value + '%'; paint.setWindowOpacity(+e.target.value / 100); });
function applyWindows() {
  if (!car) return;
  const can = car.windowsLivery !== false;                 // some cars' windows have no space of their own in the livery texture
  $('paintWindows').disabled = !can;
  $('windowColor').disabled = !can; $('windowOpacity').disabled = !can;
  $('windowNote').textContent = can ? pt("m_1b110e3d02")
    : pt("m_1493c5d13f");
  if (!can && state.windows) { state.windows = false; $('paintWindows').checked = false; paint.windowsOn = false; }
  if (uiReady) buildChips();
  car.setPaintWindows(state.windows);
  paint.setWindowsEnabled(state.windows);
  paint.windowsOn = state.windows;
}
$('wire').addEventListener('change', (e) => { if (wire2d) wire2d.visible = e.target.checked; });
$('windowColor').addEventListener('input', (e) => paint.setWindowColor(e.target.value));
$('base').addEventListener('input', (e) => {
  if (!paint.setBaseColor(e.target.value)) setStatus(pt("m_761962208c"));
});
$('undo').addEventListener('click', () => paint.undo());
$('redo').addEventListener('click', () => paint.redo());
$('clear').addEventListener('click', () => { paint.pushUndo(); paint.clearActiveLayer(); });
let resTouched = false;
$('res').addEventListener('change', (e) => { resTouched = true; const w = +e.target.value; applyResolution(w); });

$('templateFile').addEventListener('change', async (e) => {
  const f = e.target.files[0]; if (!f) return;
  const tex = await new THREE.TextureLoader().loadAsync(URL.createObjectURL(f));
  tex.colorSpace = THREE.SRGBColorSpace; tex.flipY = false;
  if (!templateQuad) templateQuad = new THREE.Mesh(quad2d.geometry.clone(), new THREE.MeshBasicMaterial({ map: tex, transparent: true, opacity: 0.55, toneMapped: false, depthTest: false }));
  templateQuad.material.map = tex; templateQuad.material.needsUpdate = true;
  templateQuad.renderOrder = 4; templateQuad.visible = true; scene2d.add(templateQuad);
  $('showTemplate').checked = true;
});
$('showTemplate').addEventListener('change', (e) => { if (templateQuad) templateQuad.visible = e.target.checked; });
$('loadCar').addEventListener('click', () => $('carFile').click());
$('carFile').addEventListener('change', async (e) => { const f = e.target.files[0]; if (f) await loadCar(await f.arrayBuffer()); });

window.addEventListener('keydown', (e) => {
  if (['INPUT', 'SELECT', 'TEXTAREA'].includes(document.activeElement?.tagName) && document.activeElement.type !== 'checkbox' && document.activeElement.type !== 'range') return;
  const k = e.key.toLowerCase();
  if ((e.ctrlKey || e.metaKey) && k === 'z') { e.shiftKey ? paint.redo() : paint.undo(); e.preventDefault(); return; }
  if ((e.ctrlKey || e.metaKey) && k === 'y') { paint.redo(); e.preventDefault(); return; }
  if (e.ctrlKey || e.metaKey || e.altKey) return;
  if (e.key === 'Tab') { toggleSidebar(); e.preventDefault(); return; }
  if (k === 'b') setTool('brush');
  else if (k === 'e') setTool('erase');
  else if (k === 'd') setTool('decal');
  else if (k === 'f') setTool('fill');
  else if (k === 'c') setTool('carbon');
  else if (k === 'm') { if (state.tool === 'decal') state.decalMirror = !state.decalMirror; else state.mirror = !state.mirror; syncControls(); }
  else if (k === '[') { state.size = Math.max(1, state.size - 3); syncControls(); }
  else if (k === ']') { state.size = Math.min(100, state.size + 3); syncControls(); }
});

// ------------------------------------------------------------------------------------------- car / paint setup
function applyResolution(w) {
  const h = Math.round(w * aspect);
  const tex = paint.init(w, h);
  if (car) { car.applyPaintTexture(tex); car.applyFinish(state.finish); }
  if (quad2d) quad2d.material.map = tex;
  if (quad2d) quad2d.material.needsUpdate = true;
  setStatus(pt("m_38799a7455", {p0: w, p1: h}));
}

/**
 * Exporting (install, download of the .dds / XML, saving a PNG) is only possible for cars that were built from the user's OWN game
 * files by the helper. On the demo car, on a model loaded from a file, or without a helper you can paint and try everything.
 */
let ownGame = false;
// Viewing a design from the gallery: not saved as your own work on this car (it came back as "existing colours" on the car).
let viewingShared = false;
function setOwnGame(v) {
  ownGame = v;
  const b = $('exportBtn');
  b.disabled = !v;
  b.textContent = v ? pt("m_707024f9e4", {p0: game === 'ams2' ? 'AMS2' : GAME_NAMES[game]}) : pt("m_5ccc53b7cc");
  b.title = v ? '' : pt("m_d3baee3318");
  $('savePng').disabled = !v;
}
const NEEDS_OWN_GAME = pt("m_e7a9c96fee");

/** label: what the loading screen says (a gallery model is a download that can take half a minute: its progress is shown). */
async function loadCar(source, label) {
  const overlay = $('loading');
  if (label) overlay.textContent = label;
  overlay.classList.remove('hidden');
  const mb = (n) => (n / 1048576).toFixed(1);
  const onProgress = label ? (e) => {
    overlay.textContent = e.total > 0
      ? pt("m_e11a2331e4", {p0: label, p1: mb(e.loaded), p2: mb(e.total), p3: Math.round(e.loaded / e.total * 100)})
      : pt("m_c5e79539c1", {p0: label, p1: mb(e.loaded)});
  } : undefined;
  try {
    if (car) { scene3d.remove(car.root); }
    car = await Car.load(source, cfg, onProgress);
    viewingShared = false;
    // A new car starts clean (then its own auto-save, if any): paint.init keeps the layers it has, which is right for a new
    // resolution but put the last car's colours on the next one.
    paint.reset();
    setOwnGame(false);
    scene3d.add(car.root);
    paintableSet.clear();
    car.paintMeshes.forEach((m) => paintableSet.add(m));
    if (!resTouched) $('res').value = String(cfg.texW >= 4096 ? 4096 : cfg.texW >= 2048 ? 2048 : 1024);   // paint at the game's own texture size: sharper text and edges
    applyResolution(+$('res').value);
    const restored = await restoreAutosave();
    paint.setPaintMeshes(car.paintMeshes);
    applyWindows();
    if (paint.baseFlat) paint.applyWindowColor();      // clear glass; also tidies sessions saved by older builds (whose glass area was blue)
    car.buildUVGrid();
    build2DScene();
    fit2D();
    resetBannerBase();
    setupUVChoices();
    const box = car.bounds, c = box.getCenter(new THREE.Vector3()), s = box.getSize(new THREE.Vector3());
    controls.target.copy(c);
    {
      const r = view3d.getBoundingClientRect();
      const aspect3 = Math.max(0.2, r.width / Math.max(1, r.height));
      const vfov = THREE.MathUtils.degToRad(camera3d.fov);
      const hfov = 2 * Math.atan(Math.tan(vfov / 2) * aspect3);
      const dist = (s.length() / 2) / Math.sin(Math.min(vfov, hfov) / 2) * 1.05;
      camera3d.position.copy(c).addScaledVector(new THREE.Vector3(1.1, 0.75, -1.0).normalize(), dist);
    }
    ground.position.y = box.min.y - 0.001; grid.position.y = box.min.y;
    setStatus(pt("m_807a1ab39b", {p0: cfg.name, p1: car.paintMeshes.length}));
  } catch (err) {
    console.error(err);
    setStatus(pt("m_b355aa5130", {p0: err.message}));
  } finally {
    $('loading').classList.add('hidden');
  }
}

// ------------------------------------------------------------------------------------------- export
const slug = (s) => s.trim().toLowerCase().replace(/[^a-z0-9]+/g, '_').replace(/^_|_$/g, '') || 'livery';

async function buildBodyDDS() {
  setStatus(pt("m_90c5ee34e2"));
  const px = paint.readPixelsScaled(cfg.texW, cfg.texH);       // GPU resample: keeps the alpha (carbon) channel exact
  let fmt = $('ddsFormat').value, note = '';
  const carbon = paint.hasCarbon(px.data);
  if (carbon && fmt === 'dxt1') { fmt = 'dxt5'; note = pt('carbonDxt5Note'); }
  if (!carbon) for (let i = 3; i < px.data.length; i += 4) px.data[i] = 255;
  const dds = await encodeDDS(px.data, px.width, px.height, fmt, (f) => setStatus(pt("m_17c0ba4406", {p0: Math.round(f * 100)})));
  return { dds, fmt, carbon, note };
}

/** Renders a 2048x600 3/4 view of the car (the picture AMS2 shows in its livery menu). Returns { data (top row first), w, h }. */
function renderPreviewPixels(W = 2048, H = 600) {
  const rt = new THREE.WebGLRenderTarget(W, H, { type: THREE.UnsignedByteType, format: THREE.RGBAFormat, colorSpace: THREE.SRGBColorSpace, depthBuffer: true, samples: 4 });
  const cam = new THREE.PerspectiveCamera(24, W / H, 0.1, 100);
  const box = car.bounds, c = box.getCenter(new THREE.Vector3()), s = box.getSize(new THREE.Vector3());
  const dir = new THREE.Vector3(1.15, 0.30, -1.0).normalize();               // front, from the car's right side
  const vfov = THREE.MathUtils.degToRad(cam.fov);
  const hfov = 2 * Math.atan(Math.tan(vfov / 2) * cam.aspect);
  const dist = Math.max((s.y * 1.3) / (2 * Math.tan(vfov / 2)), (Math.max(s.x, s.z) * 0.95) / (2 * Math.tan(hfov / 2)));
  cam.position.copy(c).addScaledVector(dir, dist);
  cam.lookAt(c.x, c.y - s.y * 0.14, c.z);
  const hidden = [grid, ground, ring, ringMirror, decalPreview, decalPreviewMirror];
  const vis = hidden.map((o) => o.visible);
  hidden.forEach((o) => { o.visible = false; });
  const prevTarget = renderer.getRenderTarget(), prevBg = scene3d.background;
  scene3d.background = null;
  const prevClearColor = renderer.getClearColor(new THREE.Color()), prevClearAlpha = renderer.getClearAlpha();
  renderer.setClearColor(0x000000, 0);
  const prevAuto = renderer.autoClear; renderer.autoClear = true;
  renderer.setRenderTarget(rt);
  renderer.render(scene3d, cam);
  const buf = new Uint8Array(W * H * 4);
  renderer.readRenderTargetPixels(rt, 0, 0, W, H, buf);
  renderer.setRenderTarget(prevTarget); renderer.autoClear = prevAuto; scene3d.background = prevBg; renderer.setClearColor(prevClearColor, prevClearAlpha);
  hidden.forEach((o, i) => { o.visible = vis[i]; });
  rt.dispose();
  const out = new Uint8Array(W * H * 4);
  for (let y = 0; y < H; y++) out.set(buf.subarray((H - 1 - y) * W * 4, (H - y) * W * 4), y * W * 4);   // flip: GL rows are bottom-up
  return { data: out, w: W, h: H };
}

$('previewBtn').addEventListener('click', () => showPreviewCanvas());

const esc = (s) => s.replace(/[<>&"]/g, '');
/** textures: [{ tex: 'BODY', file: 'body.dds' }, ...] */
function overrideXml(id, name, folderSlug, finish, hasPreview, textures) {
  const lines = [`<LIVERY_OVERRIDE LIVERY="${id}" NAME="${esc(name)}" BASELIVERY="${finish}">`];
  if (hasPreview) lines.push(`    <PREVIEWIMAGE PATH="${folderSlug}\\preview.dds" />`);
  for (const t of textures) lines.push(`    <TEXTURE NAME="${t.tex}" PATH="${folderSlug}\\${t.file}" />`);
  lines.push('  </LIVERY_OVERRIDE>');
  return lines.join('\n');
}

function download(name, bytes, type = 'application/octet-stream') {
  const a = document.createElement('a');
  a.href = URL.createObjectURL(new Blob([bytes], { type }));
  a.download = name; document.body.appendChild(a); a.click(); a.remove();
}

/** Extra textures (windscreen banner ...) that other tools contribute: [{ tex, file, bytes }] */
const extraTextureProviders = [];
async function collectExtras() {
  const out = [];
  for (const p of extraTextureProviders) out.push(...(await p()));
  return out;
}

/** Assetto Corsa: a skin is a folder with the replaced texture(s), a preview, a small icon and ui_skin.json. */
async function exportAc() {
  const name = $('liveryName').value || pt('mySkin');
  const folder = slug(name);
  setStatus(pt("m_90c5ee34e2"));
  const px = paint.readPixelsScaled(cfg.texW, cfg.texH);
  for (let i = 3; i < px.data.length; i += 4) px.data[i] = 255;                    // the skin texture is opaque
  const fmt = $('ddsFormat').value;
  const dds = await encodeDDS(px.data, px.width, px.height, fmt, (f) => setStatus(pt("m_c3096183c6", {p0: cfg.texture, p1: Math.round(f * 100)})));
  const files = [{ file: cfg.texture, bytes: dds }];
  if ($('withPreview').checked) {
    setStatus(pt("m_6d22323f9a"));
    const p = renderPreviewPixels(1020, 574);
    const src = document.createElement('canvas'); src.width = p.w; src.height = p.h;
    src.getContext('2d').putImageData(new ImageData(new Uint8ClampedArray(p.data.buffer), p.w, p.h), 0, 0);
    const prev = document.createElement('canvas'); prev.width = 1020; prev.height = 574;
    const pg = prev.getContext('2d'); pg.fillStyle = '#2a2d34'; pg.fillRect(0, 0, 1020, 574); pg.drawImage(src, 0, 0);
    files.push({ file: 'preview.jpg', bytes: new Uint8Array(await (await new Promise((r) => prev.toBlob(r, 'image/jpeg', 0.92))).arrayBuffer()) });
    const icon = document.createElement('canvas'); icon.width = 64; icon.height = 64;
    const ig = icon.getContext('2d'); const side = Math.min(src.width, src.height);
    ig.drawImage(src, (src.width - side) / 2, (src.height - side) / 2, side, side, 0, 0, 64, 64);
    files.push({ file: 'livery.png', bytes: new Uint8Array(await (await new Promise((r) => icon.toBlob(r, 'image/png'))).arrayBuffer()) });
  }
  if ($('exportMode').value === 'helper') {
    setStatus(pt("m_d41586093e"));
    const payload = { skin: folder, skinName: name, files: files.map((f) => ({ name: f.file, b64: bytesToBase64(f.bytes) })) };
    const r = await fetch(carApi(cfg.id, '/install'), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload) });
    const j = await r.json();
    if (!r.ok) throw new Error(j.error || r.statusText);
    setStatus(pt("m_5755573939", {p0: j.files.length, p1: j.folder, p2: j.message, p3: name}));
    return;
  }
  for (const f of files) download(f.file, f.bytes);
  setStatus(pt("m_323630a0c5", {p0: files.map((f) => f.file).join(', '), p1: cfg.folder, p2: folder}));
}

// ------------------------------------------------------------------------------------------- Le Mans Ultimate (flat template painter)
let lmu = null;                                                     // { tpl }: the template that is open

const rgbHex = ([r, g, b]) => '#' + [r, g, b].map((v) => Math.round(v).toString(16).padStart(2, '0')).join('');

function makeOverlay(bytes, w, h, order, opacity, visible) {
  const ds = downscale(bytes, w, h, 2);                             // 2048 is plenty for a guide picture
  const tex = new THREE.DataTexture(ds.data, ds.w, ds.h, THREE.RGBAFormat);
  tex.colorSpace = THREE.SRGBColorSpace; tex.minFilter = THREE.LinearFilter; tex.magFilter = THREE.LinearFilter; tex.generateMipmaps = false; tex.needsUpdate = true;
  const q = new THREE.Mesh(quad2d.geometry.clone(), new THREE.MeshBasicMaterial({ map: tex, transparent: true, opacity, toneMapped: false, depthTest: false }));
  q.renderOrder = order; q.visible = visible; q.position.z = 0.1;
  scene2d.add(q);
  return q;
}

function setupLmuOverlays(tpl) {
  for (const q of lmuQuads) { scene2d.remove(q); q.geometry.dispose(); q.material.map?.dispose(); q.material.dispose(); }
  lmuQuads = [];
  const w = tpl.width, h = tpl.height;
  const add = (key, bytes, order, opacity, checkbox) => {
    if (!bytes) return null;
    const q = makeOverlay(bytes, w, h, order, opacity, $(checkbox).checked);
    q.userData.key = key; q.userData.checkbox = checkbox;
    lmuQuads.push(q);
    return q;
  };
  add('fixed', tpl.fixed, 3, 1, 'lmuFixed');
  add('region', tpl.region, 3.5, 0.55, 'lmuRegion');
  add('mask', tpl.mask, 3.6, 0.55, 'lmuMask');
  add('guide', tpl.guide, 4, 0.9, 'lmuGuide');
  wire2d.visible = false;                                            // the flat plane has no wireframe worth showing
}
for (const id of ['lmuGuide', 'lmuFixed', 'lmuMask', 'lmuRegion'])
  $(id).addEventListener('change', () => { for (const q of lmuQuads) if (q.userData.checkbox === id) q.visible = $(id).checked; });

async function selectLmu(id) {
  const overlay = $('loading');
  overlay.textContent = pt("m_a404e227b9");
  overlay.classList.remove('hidden');
  try {
    const r = await fetch(carApi(id, '/template'));
    if (!r.ok) throw new Error((await r.json()).error || r.statusText);
    const tpl = readTemplate(await r.arrayBuffer());
    const opt = [...$('carSelect').options].find((o) => o.value === id);
    cfg = { id, game: 'lmu', name: opt ? opt.textContent : id, folder: id, texW: tpl.width, texH: tpl.height, slots: [], uvSets: [], xmlName: null, texture: null, candidates: [], skins: [] };
    setFinishList(null);
    aspect = 1;
    paint.reset();
    await loadCar(flatGlb());
    setOwnGame(true);
    if (paint.baseFlat && paint.baseColor.getHexString() === 'ffffff') paint.setBaseColor(rgbHex(tpl.baseColour));   // a fresh livery starts on the template's own base colour
    lmu = { tpl };
    setupLmuOverlays(tpl);
    setupAcTexture();
    localStorage.setItem('lastCar:lmu', id);
    setStatus(pt("m_0c252524de", {p0: cfg.name, p1: tpl.width, p2: tpl.height}));
  } catch (err) {
    console.error(err);
    setStatus(pt("m_6698e22fec", {p0: err.message}));
  } finally {
    overlay.textContent = pt("m_d1c7398250");
    overlay.classList.add('hidden');
  }
}

/** Le Mans Ultimate: customskin.tga (paint + fixed layers through Levels) and customskin_region.tga, two 32-bit uncompressed TGA files. */
async function exportLmu() {
  if (!lmu) return;
  const { tpl } = lmu;
  setStatus(pt("m_90c5ee34e2"));
  const px = paint.readPixelsScaled(tpl.width, tpl.height);
  for (let i = 3; i < px.data.length; i += 4) px.data[i] = 255;
  setStatus(pt("m_77cc07562e"));
  const live = composeLivery(px.data, tpl.fixed, tpl.levels);
  const files = [
    { name: 'customskin.tga', bytes: encodeTGA(live, tpl.width, tpl.height) },
    { name: 'customskin_region.tga', bytes: encodeTGA(tpl.region, tpl.width, tpl.height) },
  ];
  let last = null;
  for (const f of files) {                                          // one request per file: each is ~64 MB
    setStatus(pt("m_b4f4b344f6", {p0: f.name}));
    const r = await fetch(carApi(cfg.id, '/install'), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ files: [{ name: f.name, b64: bytesToBase64(f.bytes) }] }) });
    const j = await r.json();
    if (!r.ok) throw new Error(j.error || r.statusText);
    last = j;
  }
  setStatus(pt("m_1b5dc399e2", {p0: last.folder}));
}

/** BeamNG: a skin is a folder in the user folder (jbeam part + material + texture); the helper writes it. */
async function exportBng() {
  const name = $('liveryName').value || pt('mySkin');
  const folder = slug(name).slice(0, 40);
  setStatus(pt("m_90c5ee34e2"));
  const px = paint.readPixelsScaled(cfg.texW, cfg.texH);
  for (let i = 3; i < px.data.length; i += 4) px.data[i] = 255;
  const dds = await encodeDDS(px.data, px.width, px.height, $('ddsFormat').value, (f) => setStatus(pt("m_5eb636a336", {p0: Math.round(f * 100)})));
  setStatus(pt("m_50cce2c2f1"));
  const uvSet = (cfg.uvSets && cfg.uvSets[car.uvIndex || 0]) ? cfg.uvSets[car.uvIndex || 0].sidx : undefined;   // the material must read the same UV layout as the one painted on
  const payload = { skin: folder, skinName: name, material: cfg.texture, uvSet, files: [{ name: 'skin.dds', b64: bytesToBase64(dds) }] };
  const r = await fetch(carApi(cfg.id, '/install'), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload) });
  const j = await r.json();
  if (!r.ok) throw new Error(j.error || r.statusText);
  setStatus(pt("m_c0ae36981e", {p0: j.files.length, p1: j.folder, p2: j.message, p3: name}));
}

$('exportBtn').addEventListener('click', async () => {
  if (!car) return;
  if (!ownGame) { setStatus(NEEDS_OWN_GAME); return; }
  if (cfg.game === 'lmu') { try { await exportLmu(); } catch (err) { console.error(err); setStatus(pt("m_22e329232b", {p0: err.message})); } return; }
  if (cfg.game === 'beamng') { try { await exportBng(); } catch (err) { console.error(err); setStatus(pt("m_22e329232b", {p0: err.message})); } return; }
  if (cfg.game === 'ac') { try { await exportAc(); } catch (err) { console.error(err); setStatus(pt("m_22e329232b", {p0: err.message})); } return; }
  try {
    const name = $('liveryName').value || trLabel('My Livery');
    const id = +$('liveryId').value || 51;
    const folder = slug(name);
    const finish = $('finish').value;
    const body = await buildBodyDDS();
    const files = [{ file: 'body.dds', bytes: body.dds, tex: 'BODY' }];
    let hasPreview = false;
    if ($('withPreview').checked) {
      setStatus(pt("m_94db58f8a2"));
      const p = getPreviewPixels();
      files.push({ file: 'preview.dds', bytes: await encodeDDS(p.data, p.w, p.h, 'dxt5'), tex: null });
      hasPreview = true;
    }
    files.push(...await collectExtras());
    const block = overrideXml(id, name, folder, finish, hasPreview, files.filter((f) => f.tex));
    const total = files.reduce((s, f) => s + f.bytes.length, 0);
    const notes = pt('exportFinishNote', {note: body.note, finish});
    const mode = $('exportMode').value;
    if (mode === 'helper') {
      try {
        const res = await installViaHelper(files, block, folder, id);
        setStatus(pt("m_81dd552cea", {p0: res.files.length, p1: res.folder, p2: res.message, p3: notes}));
        refreshOverrides();
        return;
      } catch (err) {
        console.warn('Install via helper failed:', err);
        setStatus(pt("m_e9cfc7e16b", {p0: err.message}));
      }
    }
    if (mode === 'folder' && window.showDirectoryPicker) {
      try {
        setStatus(pt("m_eec8dfacb3", {p0: cfg.folder}));
        const dir = await window.showDirectoryPicker({ mode: 'readwrite' });
        const sub = await dir.getDirectoryHandle(folder, { create: true });
        for (const f of files) {
          const w = await (await sub.getFileHandle(f.file, { create: true })).createWritable(); await w.write(f.bytes); await w.close();
        }
        const xmlName = cfg.xmlName || `${cfg.folder}.xml`;
        let existing = null;
        try { existing = await (await (await dir.getFileHandle(xmlName)).getFile()).text(); } catch { /* not there yet */ }
        let msg;
        if (existing === null) {
          const xml = `<?xml version="1.0" encoding="utf-8" ?>\n<USER_OVERRIDES>\n\n  ${block}\n\n</USER_OVERRIDES>\n`;
          const w = await (await dir.getFileHandle(xmlName, { create: true })).createWritable(); await w.write(xml); await w.close();
          msg = pt('overrideCreated', {file: xmlName});
        } else {
          const replaced = replaceOverrideBlock(existing, id, block);
          if (replaced === null && !existing.includes('</USER_OVERRIDES>')) {
            msg = pt('overrideTagMissing', {file: xmlName, block});
          } else {
            const bak = await (await dir.getFileHandle(xmlName + '.bak-liverypaint', { create: true })).createWritable(); await bak.write(existing); await bak.close();
            const merged = replaced !== null ? replaced : existing.replace('</USER_OVERRIDES>', `  ${block}\n\n</USER_OVERRIDES>`);
            const w = await (await dir.getFileHandle(xmlName, { create: true })).createWritable(); await w.write(merged); await w.close();
            msg = replaced !== null
              ? pt('overrideReplaced', {slot: id, file: xmlName})
              : pt('overrideAdded', {slot: id, file: xmlName});
          }
        }
        setStatus(pt("m_403da6c9e1", {p0: files.length, p1: (total / 1048576).toFixed(1), p2: folder, p3: msg, p4: notes}));
        refreshOverrides();
        return;
      } catch (err) {
        if (err.name === 'AbortError') { setStatus(pt("m_8016ab2ed7")); return; }
        console.warn('Direct folder write failed, falling back to download:', err);
      }
    }
    for (const f of files) download(f.file, f.bytes);
    download(`${cfg.folder}_livery_snippet.xml`, block + '\n', 'text/xml');
    setStatus(pt("m_3d88d400dd", {p0: files.map((f) => f.file).join(', '), p1: cfg.folder, p2: folder, p3: cfg.xmlName || cfg.folder + '.xml', p4: id, p5: notes}))
  } catch (err) {
    console.error(err);
    setStatus(pt("m_22e329232b", {p0: err.message}));
  }
});

// ------------------------------------------------------------------------------------------- community gallery
function refreshGalleryAccount() {
  const localName = gallery.localAccountName();
  $('galleryLogin').hidden = gallery.hasAccount();
  $('gallerySignedIn').hidden = !localName;
  $('galleryAccountName').textContent = localName;
}
$('galleryLogin').addEventListener('submit', async (event) => {
  event.preventDefault();
  $('gallerySignIn').disabled = true;
  $('galleryLoginStatus').textContent = pt("m_c66b2adcc5");
  const password = $('galleryPassword').value;
  $('galleryPassword').value = '';
  try {
    const name = await gallery.signIn($('galleryUsername').value.trim(), password);
    $('galleryLoginStatus').textContent = name ? pt("m_aeca5e337e") : '';
  } catch (error) { $('galleryLoginStatus').textContent = pt("m_55e4a2224d", {p0: error.message}); }
  finally { $('gallerySignIn').disabled = false; refreshGalleryAccount(); }
});
$('gallerySignOut').addEventListener('click', () => {
  gallery.signOut();
  $('galleryLoginStatus').textContent = '';
  refreshGalleryAccount();
});
window.addEventListener('pagehide', () => gallery.clearLocalAuthentication());
window.addEventListener('pageshow', refreshGalleryAccount);
window.addEventListener('paintbooth-auth-changed', refreshGalleryAccount);
refreshGalleryAccount();

async function pixelsToPNGBlob(data, w, h) {
  const c = document.createElement('canvas');
  c.width = w; c.height = h;
  const opaque = new Uint8ClampedArray(data.length);
  opaque.set(data);
  for (let i = 3; i < opaque.length; i += 4) opaque[i] = 255;
  c.getContext('2d').putImageData(new ImageData(opaque, w, h), 0, 0);
  return new Promise((resolve) => c.toBlob(resolve, 'image/png'));
}

$('shareBtn').addEventListener('click', async () => {
  if (!car) return;
  if (!gallery.hasAccount()) { refreshGalleryAccount(); $('galleryUsername').focus(); $('shareStatus').textContent = pt("m_479fcfe40f"); return; }
  try {
    $('shareStatus').textContent = pt("m_ad00590996");
    const title = $('liveryName').value.trim() || trLabel('My Livery');
    const description = $('shareDescription').value.trim();
    const isPublic = $('sharePublic').checked;
    const extra = {
      style: state.style, color2: state.color2, decal: state.decal, mirror: state.mirror,
      decalMirror: state.decalMirror, windows: state.windows, finish: state.finish,
      carbonMode: state.carbonMode, uvIndex: car.uvIndex,
    };
    const projectBlob = await gallery.buildProjectBlob(paint, extra);
    const prev = renderPreviewPixels(1024, 300);
    const thumbBlob = await pixelsToPNGBlob(prev.data, prev.w, prev.h);
    let meshBlob = null;
    if (ownGame && cfg.game !== 'lmu') {
      const already = await gallery.carMeshExists(cfg.game, cfg.id);
      if (!already) {
        $('shareStatus').textContent = pt("m_dd8add8314");
        meshBlob = await (await fetch(carApi(cfg.id, '.glb'))).blob();
      }
    }
    const res = await gallery.shareLivery({
      game: cfg.game, carId: cfg.id, carName: cfg.name, uvSet: car.uvIndex,
      title, description, isPublic, projectBlob, thumbBlob, meshBlob,
    });
    $('shareStatus').textContent = res.contributed_mesh
      ? pt("m_cde7d26288")
      : pt("m_6b673d9568");
  } catch (err) {
    console.error(err);
    $('shareStatus').textContent = pt("m_fce5664e56", {p0: err.message});
  }
});

let galleryPage = 1;
/** A shared livery can be painted onto the car you have loaded from your own game files when it is that same car. */
const canApplyTo = (l) => ownGame && cfg && cfg.game === l.game && cfg.id === l.car_id;
function renderGalleryCards(rows) {
  const grid = $('galleryGrid');
  grid.innerHTML = '';
  for (const l of rows) {
    const el = document.createElement('div');
    el.className = 'galcard';
    const canOpen = l.has_mesh;
    const canApply = canOpen && canApplyTo(l);
    const image = document.createElement('img');
    try {
      const imageUrl = new URL(l.thumb_url, 'https://api.pitcrewdrive.nl');
      if (imageUrl.origin === 'https://api.pitcrewdrive.nl' && imageUrl.protocol === 'https:') image.src = imageUrl.href;
    } catch { /* A malformed thumbnail must not prevent rendering the remaining gallery cards. */ }
    image.loading = 'lazy';
    const body = document.createElement('div'); body.className = 'galbody';
    const title = document.createElement('div'); title.className = 'galtitle'; title.textContent = l.title;
    const meta = document.createElement('div'); meta.className = 'galmeta';
    meta.textContent = pt("m_b80c578da4", {p0: GAME_SHORT[l.game] || l.game, p1: l.car_name || l.car_id, p2: l.username});
    const actions = document.createElement('div'); actions.className = 'galactions';
    const view = document.createElement('button'); view.dataset.act = 'view'; view.disabled = !canOpen;
    view.title = canOpen ? pt("m_b5b6e08d8d") : pt("m_773679fc7b");
    view.textContent = pt("m_53967f92f6"); actions.appendChild(view);
    if (canApply) { const apply = document.createElement('button'); apply.dataset.act = 'apply'; apply.textContent = pt("m_26ca57c29f"); actions.appendChild(apply); }
    body.append(title, meta, actions); el.append(image, body);
    el.querySelector('[data-act="view"]')?.addEventListener('click', () => openGalleryLivery(l, false));
    el.querySelector('[data-act="apply"]')?.addEventListener('click', () => openGalleryLivery(l, true));
    grid.appendChild(el);
  }
}

async function refreshGallery() {
  $('galleryStatus').textContent = pt("m_33ce417454");
  try {
    const res = await gallery.listLiveries({ page: galleryPage });
    renderGalleryCards(res.liveries);
    $('galleryStatus').textContent = res.liveries.length ? '' : pt("m_e007041417");
    $('galleryPage').textContent = pt("m_2a41094010", {p0: res.page});
    $('galleryPrev').disabled = galleryPage <= 1;
    $('galleryNext').disabled = !res.has_more;
  } catch (err) {
    $('galleryStatus').textContent = pt("m_2d8c8c24aa", {p0: err.message});
  }
}

/** Opens a shared livery: `apply` = paint it onto the car you already have loaded (needs the same, own car); otherwise a fresh view-only load of the shared car model + paint. */
async function openGalleryLivery(l, apply) {
  $('galleryStatus').textContent = pt("m_55385b7bad");
  setStatus(pt("m_c621e50572", {p0: l.title, p1: l.username}));
  try {
    const { paint: paintState, extra } = await gallery.fetchProject(l.id);
    if (!apply) {
      game = l.game;
      applyGameUI();
      cfg = { id: l.car_id, game: l.game, name: l.car_name || l.car_id, folder: l.car_id, texW: paintState.w, texH: paintState.h, slots: [], uvSets: [], xmlName: null, texture: null, candidates: [], skins: [] };
      setFinishList(null);
      aspect = paintState.h / paintState.w;
      paint.reset();
      showSharedCar(l);
      await loadCar(gallery.carMeshUrl(l.game, l.car_id), pt("m_63d3879b1e", {p0: cfg.name}));
      viewingShared = true;
      setOwnGame(false);           // viewing someone else's shared design: no export/save
      $('exportBtn').title = pt("m_b049a049be");
    }
    await paint.restoreState(paintState);
    if (extra) {
      state.style = extra.style ?? state.style; state.color2 = extra.color2 ?? state.color2;
      state.mirror = extra.mirror ?? state.mirror; state.decalMirror = extra.decalMirror ?? state.decalMirror;
      state.windows = extra.windows ?? state.windows; state.finish = extra.finish ?? state.finish;
      if (extra.uvIndex != null && car) car.setUVSet(extra.uvIndex);
      applyWindows();
      car.applyFinish(state.finish);
    }
    $('galleryOverlay').classList.add('hidden');
    setStatus(apply ? pt("m_269428c7a2", {p0: l.title}) : pt("m_e1aff178d0", {p0: l.title, p1: l.username}));
  } catch (err) {
    console.error(err);
    $('galleryStatus').textContent = pt("m_cde368cac3", {p0: err.message});
    setStatus(pt("m_cde368cac3", {p0: err.message}));   // also when opened from outside the gallery (paintBooth.openLivery)
  }
}

/** The car list says which car is on screen: the shared one (view only), not your own car from before. */
function showSharedCar(l) {
  const sel = $('carSelect');
  sel.querySelector('option[data-shared]')?.remove();
  const o = document.createElement('option');
  o.value = ''; o.disabled = true; o.dataset.shared = '1';
  o.textContent = pt("m_6ee3c81c5c", {p0: l.car_name || l.car_id, p1: GAME_SHORT[l.game] || l.game});
  sel.prepend(o);
  sel.value = '';
  sel.parentElement.hidden = false;
}

$('openGallery').addEventListener('click', () => { $('galleryOverlay').classList.remove('hidden'); galleryPage = 1; refreshGallery(); });
$('closeGallery').addEventListener('click', () => $('galleryOverlay').classList.add('hidden'));
$('galleryPrev').addEventListener('click', () => { if (galleryPage > 1) { galleryPage--; refreshGallery(); } });
$('galleryNext').addEventListener('click', () => { galleryPage++; refreshGallery(); });

// Host API for the PitCrew app (0.8.3+), which shows this page in its dashboard and has its own gallery tab: that gallery opens
// a shared livery here. ?livery=<id> does the same when the page loads.
window.paintBooth = {
  openGallery() { $('openGallery').click(); },
  /** The car loaded now; `own` = from your own game files (then a livery for that same car can be applied to it). */
  currentCar: () => ({ game: cfg?.game ?? null, id: cfg?.id ?? null, own: ownGame }),
  /** apply: paint it onto your own loaded car (only when it is that same car); otherwise a view-only load of the shared car model. */
  async openLivery(id, apply = false) {
    const l = await gallery.getLivery(id);
    const onOwnCar = apply && canApplyTo(l);
    if (!onOwnCar && !l.has_mesh) throw new Error(pt("m_372c553011"));
    await openGalleryLivery(l, onOwnCar);
    return onOwnCar ? 'applied' : 'viewing';
  },
};

// ------------------------------------------------------------------------------------------- main loop
function renderPanel(el, scene, camera, clear) {
  const r = el.getBoundingClientRect();
  if (r.width < 2 || r.height < 2) return;
  const y = window.innerHeight - r.bottom;
  renderer.setViewport(r.left, y, r.width, r.height);
  renderer.setScissor(r.left, y, r.width, r.height);
  renderer.setClearColor(clear, 1);
  renderer.clear();
  renderer.render(scene, camera);
}

const clock = new THREE.Clock();
let lastRevision = 0;
function frame() {
  const dt = Math.min(0.1, clock.getDelta());
  if (renderer.xr.isPresenting) {
    xr.update(dt);
    paint.update();
    renderer.autoClear = true;
    renderer.setScissorTest(false);
    renderer.render(scene3d, camera3d);
  } else {
    controls.update();
    paint.update();
    const r3 = view3d.getBoundingClientRect();
    if (r3.width > 2 && r3.height > 2) { camera3d.aspect = r3.width / r3.height; camera3d.updateProjectionMatrix(); }
    update2DCamera(view2d.getBoundingClientRect());
    renderer.setScissorTest(true);
    renderer.autoClear = false;
    renderPanel(view3d, scene3d, camera3d, 0x232730);
    if (quad2d) renderPanel(view2d, scene2d, camera2d, 0x14161b);
    renderer.setScissorTest(false);
  }
  if (paint.revision !== lastRevision) { lastRevision = paint.revision; scheduleAutosave(); }
}

// ------------------------------------------------------------------------------------------- decals: shapes, pictures and text
// fonts: a long list of well-known families, filtered to the ones installed on this computer; "Add all my installed fonts" adds the rest
const FONT_CANDIDATES = ['Arial Black', 'Impact', 'Arial', 'Arial Narrow', 'Arial Rounded MT Bold', 'Haettenschweiler', 'Bahnschrift', 'Segoe UI', 'Segoe UI Black',
  'Segoe UI Semibold', 'Segoe Script', 'Segoe Print', 'Franklin Gothic Medium', 'Franklin Gothic Heavy', 'Franklin Gothic Demi', 'Franklin Gothic Book', 'Verdana',
  'Tahoma', 'Trebuchet MS', 'Calibri', 'Cambria', 'Candara', 'Consolas', 'Constantia', 'Corbel', 'Georgia', 'Palatino Linotype', 'Book Antiqua', 'Times New Roman',
  'Courier New', 'Lucida Console', 'Lucida Sans Unicode', 'Lucida Sans', 'Lucida Bright', 'Comic Sans MS', 'Century Gothic', 'Century', 'Gill Sans MT',
  'Gill Sans Ultra Bold', 'Rockwell', 'Rockwell Extra Bold', 'Eras Bold ITC', 'Eras Demi ITC', 'Agency FB', 'Bank Gothic', 'OCR A Extended', 'Stencil', 'Algerian',
  'Bauhaus 93', 'Berlin Sans FB', 'Berlin Sans FB Demi', 'Bernard MT Condensed', 'Broadway', 'Britannic Bold', 'Copperplate Gothic Bold', 'Copperplate Gothic Light',
  'Cooper Black', 'Elephant', 'Engravers MT', 'Felix Titling', 'Forte', 'Goudy Stout', 'Harlow Solid Italic', 'Imprint MT Shadow', 'Jokerman', 'Juice ITC',
  'Kristen ITC', 'Magneto', 'Matura MT Script Capitals', 'Mistral', 'Modern No. 20', 'Niagara Solid', 'Old English Text MT', 'Onyx', 'Playbill', 'Poor Richard',
  'Ravie', 'Showcard Gothic', 'Snap ITC', 'Tempus Sans ITC', 'Tw Cen MT', 'Tw Cen MT Condensed Extra Bold', 'Wide Latin', 'Blackadder ITC', 'Brush Script MT',
  'Chiller', 'Colonna MT', 'Curlz MT', 'Edwardian Script ITC', 'Freestyle Script', 'French Script MT', 'Gigi', 'Informal Roman', 'Lucida Handwriting',
  'Lucida Calligraphy', 'Monotype Corsiva', 'Papyrus', 'Pristina', 'Vivaldi', 'Vladimir Script', 'Ink Free', 'Sitka Heading', 'Sitka Banner', 'Nirmala UI',
  'Gadugi', 'Leelawadee UI', 'Microsoft Sans Serif', 'MS Gothic', 'Yu Gothic', 'Malgun Gothic', 'Helvetica', 'Helvetica Neue', 'Futura', 'Avenir', 'Avenir Next',
  'Menlo', 'Monaco', 'Optima', 'Didot', 'Baskerville', 'Hoefler Text', 'American Typewriter', 'Chalkduster', 'Marker Felt', 'Copperplate', 'Roboto',
  'Roboto Condensed', 'Open Sans', 'Montserrat', 'Oswald', 'Bebas Neue', 'Anton', 'Lato', 'Poppins', 'Orbitron', 'Rajdhani', 'Teko', 'Saira', 'Russo One',
  'Black Ops One', 'Racing Sans One', 'Audiowide', 'Play', 'Exo 2', 'Titillium Web', 'Barlow', 'Barlow Condensed', 'Michroma', 'Squada One', 'Bungee',
  'Fjalla One', 'Archivo Black', 'Ubuntu', 'Source Sans Pro', 'Noto Sans', 'Fira Sans', 'Inter', 'DIN', 'DIN Alternate', 'Eurostile', 'Microgramma',
  'Handel Gothic', 'Univers', 'Frutiger', 'Trade Gothic', 'Gotham', 'Proxima Nova'];
const knownFonts = new Set();
function fontInstalled(name) {
  const c = document.createElement('canvas').getContext('2d');
  const probe = 'mmmmmmmmmmlliWWW@#0O';
  for (const base of ['monospace', 'serif', 'sans-serif']) {
    c.font = `72px ${base}`;
    const w0 = c.measureText(probe).width;
    c.font = `72px "${name}", ${base}`;
    if (c.measureText(probe).width !== w0) return true;
  }
  return false;
}
function addFonts(names) {
  let added = 0;
  for (const name of names) {
    if (knownFonts.has(name)) continue;
    knownFonts.add(name); added++;
    for (const id of ['decalFont', 'bannerFont']) {
      const o = document.createElement('option'); o.value = name; o.textContent = name; o.style.fontFamily = `"${name}"`;
      $(id).appendChild(o);
    }
  }
  return added;
}
addFonts(FONT_CANDIDATES.filter(fontInstalled));
if (!knownFonts.size) addFonts(['Arial', 'Verdana', 'Georgia', 'Courier New']);
$('decalFont').value = knownFonts.has('Arial Black') ? 'Arial Black' : [...knownFonts][0];
$('bannerFont').value = $('decalFont').value;
$('moreFonts').addEventListener('click', async () => {
  if (!window.queryLocalFonts) { setStatus(pt("m_ad57a625ed")); return; }
  try {
    const list = await window.queryLocalFonts();
    const names = [...new Set(list.map((f) => f.family))].sort((a, b) => a.localeCompare(b));
    const n = addFonts(names);
    setStatus(pt("m_d916f7aac4", {p0: n, p1: knownFonts.size}));
  } catch (e) { setStatus(pt("m_0442f92993", {p0: e.message})); }
});

// ---- basic shapes
const SHAPES = [['circle', 'Circle', 1], ['ring', 'Ring', 1], ['square', 'Square', 1], ['rounded', 'Rounded square', 1], ['bar', 'Bar', 2], ['stripe', 'Stripe', 5],
  ['triangle', 'Triangle', 1], ['diamond', 'Diamond', 1], ['star', 'Star', 1], ['heart', 'Heart', 1], ['hexagon', 'Hexagon', 1], ['arrow', 'Arrow', 1.4],
  ['chevron', 'Chevron', 1], ['cross', 'Cross', 1], ['bolt', 'Lightning bolt', 0.8]];

function shapePath(id, g, x, y, w, h) {
  const poly = (pts) => { g.beginPath(); pts.forEach(([u, v], i) => (i ? g.lineTo(x + u * w, y + v * h) : g.moveTo(x + u * w, y + v * h))); g.closePath(); };
  switch (id) {
    case 'circle': g.beginPath(); g.ellipse(x + w / 2, y + h / 2, w / 2, h / 2, 0, 0, Math.PI * 2); break;
    case 'ring':
      g.beginPath(); g.ellipse(x + w / 2, y + h / 2, w / 2, h / 2, 0, 0, Math.PI * 2);
      g.moveTo(x + w / 2 + w * 0.28, y + h / 2); g.ellipse(x + w / 2, y + h / 2, w * 0.28, h * 0.28, 0, 0, Math.PI * 2); break;
    case 'square': case 'stripe': g.beginPath(); g.rect(x, y, w, h); break;
    case 'rounded': case 'bar': g.beginPath(); g.roundRect(x, y, w, h, Math.min(w, h) * 0.22); break;
    case 'triangle': poly([[0.5, 0], [1, 1], [0, 1]]); break;
    case 'diamond': poly([[0.5, 0], [1, 0.5], [0.5, 1], [0, 0.5]]); break;
    case 'hexagon': poly([[0.25, 0], [0.75, 0], [1, 0.5], [0.75, 1], [0.25, 1], [0, 0.5]]); break;
    case 'arrow': poly([[0, 0.3], [0.55, 0.3], [0.55, 0], [1, 0.5], [0.55, 1], [0.55, 0.7], [0, 0.7]]); break;
    case 'chevron': poly([[0, 0], [0.6, 0], [1, 0.5], [0.6, 1], [0, 1], [0.4, 0.5]]); break;
    case 'cross': poly([[0.35, 0], [0.65, 0], [0.65, 0.35], [1, 0.35], [1, 0.65], [0.65, 0.65], [0.65, 1], [0.35, 1], [0.35, 0.65], [0, 0.65], [0, 0.35], [0.35, 0.35]]); break;
    case 'bolt': poly([[0.62, 0], [0.12, 0.56], [0.45, 0.56], [0.32, 1], [0.9, 0.4], [0.56, 0.4]]); break;
    case 'star': {
      g.beginPath();
      for (let k = 0; k < 10; k++) {
        const a = -Math.PI / 2 + (k * Math.PI) / 5, r = k % 2 ? 0.42 : 1;
        const px = x + w / 2 + Math.cos(a) * r * w / 2, py = y + h / 2 + Math.sin(a) * r * h / 2;
        if (k) g.lineTo(px, py); else g.moveTo(px, py);
      }
      g.closePath(); break;
    }
    case 'heart':
      g.beginPath();
      g.moveTo(x + 0.5 * w, y + 0.92 * h);
      g.bezierCurveTo(x + 0.05 * w, y + 0.6 * h, x - 0.05 * w, y + 0.2 * h, x + 0.22 * w, y + 0.08 * h);
      g.bezierCurveTo(x + 0.38 * w, y, x + 0.5 * w, y + 0.12 * h, x + 0.5 * w, y + 0.25 * h);
      g.bezierCurveTo(x + 0.5 * w, y + 0.12 * h, x + 0.62 * w, y, x + 0.78 * w, y + 0.08 * h);
      g.bezierCurveTo(x + 1.05 * w, y + 0.2 * h, x + 0.95 * w, y + 0.6 * h, x + 0.5 * w, y + 0.92 * h);
      g.closePath(); break;
    default: g.beginPath(); g.rect(x, y, w, h);
  }
}
function shapeSize(aspect, long) { return aspect >= 1 ? [long, Math.round(long / aspect)] : [Math.round(long * aspect), long]; }
function drawShapeCanvas(id, fill, stroke, sw) {
  const aspect = SHAPES.find((s) => s[0] === id)[2];
  const [w, h] = shapeSize(aspect, aspect === 1 ? 640 : 768);
  const pad = sw * 2 + 6, cv = document.createElement('canvas');
  cv.width = w + pad * 2; cv.height = h + pad * 2;
  const g = cv.getContext('2d');
  shapePath(id, g, pad, pad, w, h);
  g.fillStyle = fill; g.fill('evenodd');
  if (sw > 0) { g.lineWidth = sw * 4; g.lineJoin = 'round'; g.strokeStyle = stroke; g.stroke(); }
  return cv;
}
function shapeThumb(id) {
  const aspect = SHAPES.find((s) => s[0] === id)[2];
  const cv = document.createElement('canvas'); cv.width = cv.height = 68;
  const [w, h] = shapeSize(aspect, 60);
  const g = cv.getContext('2d');
  shapePath(id, g, (68 - w) / 2, (68 - h) / 2, w, h);
  g.fillStyle = '#dfe3ea'; g.fill('evenodd');
  return cv;
}
{
  const grid = $('shapeGrid');
  const tile = (key, label, wide) => {
    const b = document.createElement('button'); b.dataset.decal = key; b.title = trLabel(label);
    if (wide) { b.className = 'wide'; b.textContent = trLabel(label); } else b.appendChild(shapeThumb(key));
    grid.appendChild(b); return b;
  };
  tile('@text', 'Aa  Text', true); tile('@image', 'Image…', true);
  for (const [id, name] of SHAPES) tile(id, name, false);
  grid.addEventListener('click', (e) => {
    const b = e.target.closest('button'); if (!b) return;
    const key = b.dataset.decal;
    if (key === '@image') { $('decalFile').click(); return; }
    state.decal.source = key === '@text' ? 'text' : 'shape';
    if (key !== '@text') state.decal.shape = key;
    updateDecal(true);
  });
}
$('decalFile').addEventListener('change', async (e) => {
  const f = e.target.files[0]; if (!f) return;
  const img = new Image();
  img.src = URL.createObjectURL(f);
  try { await img.decode(); } catch { setStatus(pt("m_0173a71bb8")); return; }
  state.decal.image = img; state.decal.source = 'image';
  e.target.value = '';
  updateDecal(true);
  setStatus(pt("m_73110928c7", {p0: img.width, p1: img.height}));
});

/** 1. the flat source: text, a basic shape or a picture */
function decalFlatCanvas() {
  const sw = +$('textStrokeW').value;
  if (state.decal.source === 'shape') return drawShapeCanvas(state.decal.shape, $('textFill').value, $('textStroke').value, sw);
  if (state.decal.source === 'image' && state.decal.image) {
    const img = state.decal.image, s = Math.min(1, 2048 / Math.max(img.naturalWidth, img.naturalHeight));      // keep big pictures sharp
    const cv = document.createElement('canvas'); cv.width = Math.max(1, Math.round(img.naturalWidth * s)); cv.height = Math.max(1, Math.round(img.naturalHeight * s));
    cv.getContext('2d').drawImage(img, 0, 0, cv.width, cv.height);
    return cv;
  }
  if (state.decal.source === 'image') return drawShapeCanvas('square', '#888888', '#ffffff', 6);   // no picture chosen yet
  return textFlatCanvas();
}
function textFlatCanvas() {
  const text = $('decalText').value || 'Text';
  const size = 320, sw = +$('textStrokeW').value * (320 / 240), pad = 32 + sw;      // drawn large so big decals stay sharp
  const spacing = +$('textSpacing').value / 100 * size * 0.25;
  const fontSpec = `${$('decalItalic').checked ? 'italic ' : ''}${$('decalBold').checked ? 'bold ' : ''}${size}px "${$('decalFont').value}"`;
  const flat = document.createElement('canvas');
  let g = flat.getContext('2d');
  g.font = fontSpec;
  const hasSpacing = 'letterSpacing' in g;
  if (hasSpacing) g.letterSpacing = spacing + 'px';
  const tw = g.measureText(text).width + (hasSpacing ? 0 : spacing * Math.max(0, text.length - 1));
  flat.width = Math.min(4096, Math.max(32, Math.ceil(tw) + pad * 2));
  flat.height = Math.round(size * 1.35 + pad * 2);
  g = flat.getContext('2d');
  g.font = fontSpec; g.textBaseline = 'middle'; g.lineJoin = 'round';
  if (hasSpacing) g.letterSpacing = spacing + 'px';
  const drawText = (fn) => {
    if (hasSpacing || spacing === 0) { g.textAlign = 'center'; fn(text, flat.width / 2 + (hasSpacing ? spacing / 2 : 0), flat.height / 2); return; }
    g.textAlign = 'left';                                                    // no letterSpacing support: place each letter
    let x = (flat.width - tw) / 2;
    for (const ch of text) { fn(ch, x, flat.height / 2); x += g.measureText(ch).width + spacing; }
  };
  if (sw > 0) { g.lineWidth = sw * 2; g.strokeStyle = $('textStroke').value; drawText((s, x, y) => g.strokeText(s, x, y)); }
  g.fillStyle = $('textFill').value;
  drawText((s, x, y) => g.fillText(s, x, y));
  return flat;
}

/** 2. the decal shaper: mirror / invert, stretch, slant and bend. Works on text, shapes and pictures alike. */
function shapeDecal(flat) {
  const sx = +$('textStretchX').value / 100, sy = +$('textStretchY').value / 100;
  const slant = Math.tan(THREE.MathUtils.degToRad(+$('textSlant').value));
  const bend = +$('textBend').value / 100;
  const fx = $('decalFlipX').checked, fy = $('decalFlipY').checked;
  let cv = flat;
  if (fx || fy) {                                                            // mirror (left / right) and invert (upside down)
    const c1 = document.createElement('canvas'); c1.width = cv.width; c1.height = cv.height;
    const g1 = c1.getContext('2d');
    g1.translate(fx ? cv.width : 0, fy ? cv.height : 0); g1.scale(fx ? -1 : 1, fy ? -1 : 1);
    g1.drawImage(cv, 0, 0);
    cv = c1;
  }
  if (sx !== 1 || sy !== 1 || slant !== 0) {                                 // stretch and slant
    const w0 = cv.width, h0 = cv.height;
    const shift = Math.abs(slant) * h0 * sy;
    const w = Math.min(4096, Math.max(16, Math.ceil(w0 * sx + shift))), h = Math.min(4096, Math.max(16, Math.ceil(h0 * sy)));
    const c2 = document.createElement('canvas'); c2.width = w; c2.height = h;
    const g2 = c2.getContext('2d');
    g2.imageSmoothingQuality = 'high';
    // x' = sx*x - slant*sy*y + offset   (a positive slant leans the top to the right)
    g2.setTransform(sx, 0, -slant * sy, sy, w / 2 - sx * w0 / 2 + slant * sy * h0 / 2, 0);
    g2.drawImage(cv, 0, 0);
    cv = c2;
  }
  if (Math.abs(bend) > 0.01) {                                               // bend along an arc (rainbow for positive, smile for negative)
    const W = cv.width, H = cv.height, total = bend * 2.4;                   // angle covered by the whole width (radians)
    const R = W / total;                                                      // signed radius
    const SL = 2, n = Math.ceil(W / SL);
    let minY = Infinity, maxY = -Infinity, xMin = Infinity, xMax = -Infinity;
    const rows = [];
    for (let k = 0; k < n; k++) {
      const dx = (k + 0.5) * SL - W / 2, th = dx / R;
      const oy = R * (1 - Math.cos(th)), ox = R * Math.sin(th);
      rows.push({ th, ox, oy });
      minY = Math.min(minY, oy - Math.abs(Math.sin(th)) * SL); maxY = Math.max(maxY, oy + Math.abs(Math.sin(th)) * SL);
      xMin = Math.min(xMin, ox); xMax = Math.max(xMax, ox);
    }
    const outW = Math.min(4096, Math.ceil(xMax - xMin + H * Math.abs(Math.sin(total / 2)) + 8));
    const outH = Math.min(4096, Math.ceil(H + (maxY - minY) + 8));
    const out = document.createElement('canvas'); out.width = outW; out.height = outH;
    const c3 = out.getContext('2d');
    c3.imageSmoothingQuality = 'high';
    for (let k = 0; k < n; k++) {
      const r = rows[k];
      c3.save();
      c3.translate(outW / 2 + r.ox, outH / 2 + (r.oy - (minY + maxY) / 2));
      c3.rotate(r.th);
      c3.drawImage(cv, k * SL, 0, SL, H, -SL / 2 - 0.25, -H / 2, SL + 0.5, H);   // a hair of overlap hides the seams
      c3.restore();
    }
    cv = out;
  }
  return cv;
}

function updateDecal(selectTool) {
  const cv = shapeDecal(decalFlatCanvas());
  state.decalAspect = paint.setDecalImage(cv);
  state.hasDecal = true;
  const pv = $('textPreview');
  pv.width = 320; pv.height = 110;
  const g = pv.getContext('2d');
  g.clearRect(0, 0, pv.width, pv.height);
  const k = Math.min(pv.width / cv.width, pv.height / cv.height) * 0.94;
  g.drawImage(cv, (pv.width - cv.width * k) / 2, (pv.height - cv.height * k) / 2, cv.width * k, cv.height * k);
  const key = state.decal.source === 'shape' ? state.decal.shape : state.decal.source === 'text' ? '@text' : '@image';
  document.querySelectorAll('#shapeGrid button').forEach((b) => b.classList.toggle('on', b.dataset.decal === key));
  $('decalSourceHint').textContent = state.decal.source === 'image' && !state.decal.image ? pt("m_7090da0f6d") : '';
  if (selectTool) setTool('decal');
}
function ensureDecal() { if (!state.hasDecal) updateDecal(false); }

const SHAPE_OUT = { textStretchX: (v) => v + '%', textStretchY: (v) => v + '%', textSlant: (v) => v + '°', textBend: (v) => v, textSpacing: (v) => v };
function refreshShapeOutputs() { for (const [id, f] of Object.entries(SHAPE_OUT)) $(id + 'Out').textContent = f($(id).value); }
refreshShapeOutputs();
$('textShapeReset').addEventListener('click', () => {
  for (const [id, v] of Object.entries({ textStretchX: 100, textStretchY: 100, textSlant: 0, textBend: 0, textSpacing: 0, rot: 0 })) $(id).value = v;
  $('decalFlipX').checked = false; $('decalFlipY').checked = false;
  state.rotation = 0; refreshShapeOutputs(); refreshOutputs();
  updateDecal(false);
});
$('decalText').addEventListener('input', () => { state.decal.source = 'text'; updateDecal(state.tool !== 'decal'); });
for (const id of ['decalFont', 'decalBold', 'decalItalic', 'textFill', 'textStroke', 'textStrokeW', 'decalFlipX', 'decalFlipY', ...Object.keys(SHAPE_OUT)]) {
  $(id).addEventListener('input', () => { refreshShapeOutputs(); updateDecal(state.tool !== 'decal'); });
}

// ---- windscreen banner (seen from outside): a dark strip with the text, wrapped along the top edge of the windscreen ----
/**
 * Finds the windscreen (the window mesh with the most triangles that face forward and up) and its top edge as a curve.
 * Returns { edge: Vector3[] sorted by x, up, normal, point, width } or null.
 */
function windscreenSpot() {
  if (!car) return null;
  const a = new THREE.Vector3(), b = new THREE.Vector3(), c = new THREE.Vector3(), n = new THREE.Vector3();
  const mid = car.bounds.getCenter(new THREE.Vector3());
  const byMesh = new Map();
  for (const m of car.paintMeshes) {
    if (!m.userData.isWindow) continue;
    m.updateWorldMatrix(true, false);
    const pos = m.geometry.attributes.position, idx = m.geometry.index;
    if (!idx) continue;
    const list = [];
    for (let t = 0; t < idx.count; t += 3) {
      a.fromBufferAttribute(pos, idx.getX(t)).applyMatrix4(m.matrixWorld);
      b.fromBufferAttribute(pos, idx.getX(t + 1)).applyMatrix4(m.matrixWorld);
      c.fromBufferAttribute(pos, idx.getX(t + 2)).applyMatrix4(m.matrixWorld);
      n.crossVectors(b.clone().sub(a), c.clone().sub(a)).normalize();
      const p = a.clone().add(b).add(c).multiplyScalar(1 / 3);
      if (n.dot(p.clone().sub(mid)) < 0) n.negate();                     // point away from the car's centre
      if (p.z < mid.z && n.z < -0.3 && n.y > 0.25) list.push({ p, n: n.clone(), v: [a.clone(), b.clone(), c.clone()] });   // faces forward and up
    }
    if (list.length) byMesh.set(m, list);
  }
  let cen = null;
  for (const l of byMesh.values()) if (!cen || l.length > cen.length) cen = l;
  if (!cen || cen.length < 4) return null;
  let minX = Infinity, maxX = -Infinity;
  for (const q of cen) for (const p of q.v) { minX = Math.min(minX, p.x); maxX = Math.max(maxX, p.x); }
  // the top edge of the glass: the highest vertex in each slice across the screen
  const NB = 40, top = new Array(NB).fill(null);
  for (const q of cen) for (const p of q.v) {
    const k = Math.min(NB - 1, Math.floor(((p.x - minX) / (maxX - minX || 1)) * NB));
    if (!top[k] || p.y > top[k].y) top[k] = p;
  }
  const edge = top.filter(Boolean).map((p) => p.clone());
  if (edge.length < 4) return null;
  // the glass' orientation at the centre
  let best = null, bd = Infinity;
  for (const q of cen) { const d = Math.abs(q.p.x) * 2 + (q.p.y > 0 ? -q.p.y * 0.2 : 0); if (d < bd) { bd = d; best = q; } }
  const up = new THREE.Vector3(0, 1, 0).addScaledVector(best.n, -best.n.y).normalize();     // "up" along the screen
  const centre = edge.reduce((s, p) => s.add(p), new THREE.Vector3()).multiplyScalar(1 / edge.length);
  return { edge, up, normal: best.n.clone(), point: centre, width: Math.max(0.2, (maxX - minX) * 0.92), tri: best };
}

$('build').textContent = pt("m_3ec97f9204");
if (import.meta.env.DEV) window.__pb = { get car() { return car; }, paint, THREE };   // dev only: poke at the scene from the console
$('bannerDepth').addEventListener('input', () => { $('bannerDepthOut').textContent = pt("m_915abfd6a6", {p0: $('bannerDepth').value}); });

$('windscreenBanner').addEventListener('click', () => {
  if (!car) return;
  const spot = windscreenSpot();
  if (!spot) { setStatus(pt("m_0825223993")); return; }
  const text = $('decalText').value.trim();
  if (!text) { setStatus(pt("m_998f6f139a")); return; }
  const depth = +$('bannerDepth').value / 100, width = spot.width;
  // the strip's picture: window-strip colour behind the text, in the strip's real proportions
  const w = 2048, h = Math.max(64, Math.round(w * depth / width)), cv = document.createElement('canvas');
  cv.width = w; cv.height = h;
  const g = cv.getContext('2d');
  g.fillStyle = $('stripColor').value; g.fillRect(0, 0, w, h);
  const font = `${$('decalItalic').checked ? 'italic ' : ''}${$('decalBold').checked ? 'bold ' : ''}100px "${$('decalFont').value}"`;
  g.font = font; g.textAlign = 'center'; g.textBaseline = 'middle';
  const fit = Math.min((w * 0.62) / Math.max(1, g.measureText(text).width), (h * 0.55) / 100);
  g.font = font.replace('100px', `${Math.floor(100 * fit)}px`);
  const sw = +$('textStrokeW').value;
  if (sw > 0) { g.lineJoin = 'round'; g.lineWidth = sw * 2 * fit; g.strokeStyle = $('textStroke').value; g.strokeText(text, w / 2, h / 2 + h * 0.03); }
  g.fillStyle = $('textFill').value; g.fillText(text, w / 2, h / 2 + h * 0.03);
  state.decalAspect = paint.setDecalImage(cv);
  state.hasDecal = true;
  // (s, t) of every vertex: s across the screen, t = distance along the surface from the top edge of the glass
  const E = spot.edge, ab = new THREE.Vector3(), ap = new THREE.Vector3(), q = new THREE.Vector3();
  const inside = paint.setStripCoords((p, out) => {
    let bestD = Infinity, sign = 1;
    for (let i = 0; i + 1 < E.length; i++) {
      ab.subVectors(E[i + 1], E[i]);
      const k = Math.min(1, Math.max(0, ap.subVectors(p, E[i]).dot(ab) / (ab.lengthSq() || 1)));
      q.copy(E[i]).addScaledVector(ab, k);
      const d = p.distanceTo(q);
      if (d < bestD) { bestD = d; sign = ap.subVectors(p, q).dot(spot.up) >= 0 ? 1 : -1; }
    }
    out[0] = 0.5 - p.x / width;
    out[1] = sign * bestD / depth;
    out[2] = bestD > depth * 1.6 + 0.05 || Math.abs(p.x) > width ? 1 : 0;   // too far from the strip for the interpolation to be right
  });
  if (inside < 12) { setStatus(pt("m_36cd787c41")); return; }
  setTool('decal');
  const s = { mode: 'strip', hit: spot.point.clone().addScaledVector(spot.up, depth / 2), normal: spot.normal.clone(), radius: 0.1, hardness: 1, color: new THREE.Color(1, 1, 1),
    opacity: state.opacity / 100, island: -1, size: new THREE.Vector2(width, depth * 2), thickness: 0.5 };
  ensurePaintLayer();
  paint.pushUndo('layer');
  paint.queueStamp(s);
  paint.flush();
  updateDecal(false);                                    // the strip picture was only needed for this stamp
  setStatus(pt("m_dfa630a828"));
});

// ---- cockpit banner: uses the car's own default banner texture (its size and picture) once loaded ----
let bannerBase = null;                 // { w, h, rgba, fourcc } of the game's default banner
const bannerSize = () => (bannerBase ? [bannerBase.w, bannerBase.h] : $('bannerSize').value.split('x').map(Number));

function drawBanner() {
  const [w, h] = bannerSize();
  const cv = $('bannerCanvas');
  cv.width = w; cv.height = h;
  const g = cv.getContext('2d');
  if (bannerBase && $('bannerKeep').checked) {
    const c = document.createElement('canvas'); c.width = w; c.height = h;
    c.getContext('2d').putImageData(new ImageData(new Uint8ClampedArray(bannerBase.rgba), w, h), 0, 0);
    g.drawImage(c, 0, 0);
  } else {
    g.fillStyle = $('bannerBg').value; g.fillRect(0, 0, w, h);
  }
  const text = $('bannerText').value;
  if (!text) return;
  const font = $('bannerFont').value, scale = +$('bannerScale').value / 100;
  g.textAlign = 'center'; g.textBaseline = 'middle'; g.fillStyle = $('bannerFg').value;
  g.font = `bold 100px "${font}"`;
  const fit = Math.min((w * 0.86) / Math.max(1, g.measureText(text).width), (h * 0.62) / 100) * scale;
  g.font = `bold ${Math.max(6, Math.floor(100 * fit))}px "${font}"`;
  g.fillText(text, w * (+$('bannerX').value / 100), h * (+$('bannerY').value / 100));
}
for (const id of ['bannerText', 'bannerFont', 'bannerFg', 'bannerBg', 'bannerSize', 'bannerKeep', 'bannerX', 'bannerY', 'bannerScale']) {
  $(id).addEventListener('input', () => { drawBanner(); $('bannerOn').checked = true; });
}
drawBanner();

function resetBannerBase() {
  bannerBase = null;
  $('bannerSize').disabled = false;
  $('bannerNote').textContent = '';
  drawBanner();
}

$('loadBanner').addEventListener('click', async () => {
  const note = $('bannerNote');
  if (!cfg.id || !(cfg.slots || []).length) { note.textContent = pt("m_51aeaa403c"); return; }
  try {
    note.textContent = pt("m_012ebd7c66");
    const r = await fetch(api(`/api/car/${cfg.id}/tex/BANNER`));
    if (!r.ok) throw new Error((await r.json()).error || r.statusText);
    bannerBase = decodeDDS(new Uint8Array(await r.arrayBuffer()));
    $('bannerSize').disabled = true;
    note.textContent = pt("m_9baf12f479", {p0: bannerBase.w, p1: bannerBase.h, p2: bannerBase.fourcc});
    drawBanner();
  } catch (e) { note.textContent = pt("m_3799236f3b", {p0: e.message}); }
});

extraTextureProviders.push(async () => {
  if (!$('bannerOn').checked) return [];
  const cv = $('bannerCanvas');
  const img = cv.getContext('2d').getImageData(0, 0, cv.width, cv.height);
  const fmt = bannerBase && bannerBase.fourcc === 'DXT1' ? 'dxt1' : 'dxt5';
  const bytes = await encodeDDS(new Uint8Array(img.data.buffer), cv.width, cv.height, fmt);
  return [{ tex: 'BANNER', file: 'banner.dds', bytes }];
});

// ---- which UV layout the paint uses (cars carry several; the app guesses, you can switch) ----
function applyUVSet(k) {
  car.setUVSet(k);
  paint.setPaintMeshes(car.paintMeshes);
  applyWindows();
  car.buildUVGrid();
  build2DScene();
  try { localStorage.setItem('uvset:' + cfg.id, String(k)); } catch { /* private mode */ }
}
function setupUVChoices() {
  const row = $('uvRow'), sel = $('uvSet');
  const choices = cfg.uvSets || [];
  if (!car || choices.length < 2 || (car.uvCount || 0) < 2) { row.hidden = true; return; }
  sel.innerHTML = '';
  choices.slice(0, car.uvCount).forEach((c, k) => {
    const o = document.createElement('option');
    o.value = k;
    o.textContent = pt("m_707ce7b9d1", {p0: k + 1, p1: '', p2: c.sidx, p3: Math.round(c.area * 100)});
    sel.appendChild(o);
  });
  let saved = 0;
  try { saved = parseInt(localStorage.getItem('uvset:' + cfg.id) || '0', 10) || 0; } catch { /* ignore */ }
  const k = saved >= 0 && saved < sel.options.length ? saved : 0;
  sel.value = k;
  row.hidden = false;
  if (k !== 0) applyUVSet(k);
}
$('uvSet').addEventListener('change', () => {
  applyUVSet(+$('uvSet').value);
  setStatus(pt("m_06f97279f0"));
});

// ------------------------------------------------------------------------------------------- wheels & tires (recolour)
// The game's own default textures (rim / tire lettering + their motion-blur versions) are fetched from the user's install
// through the local helper, recoloured here, and written back out as WHEELDIFF / WHEELBLURDIFF / TIREDIFF / TIREBLURDIFF.
//   Solid paint     : replace the whole (opaque part of the) texture with a colour, keeping a little shading  (rims)
//   Replace a colour: pick the colour to replace (auto-detected) and what it becomes                           (tire lettering)
//   Tint            : colour the image but keep its own brightness
const GROUPS = [
  { id: 'rim', title: pt("m_0c2b99e574"), diff: 'WHEELDIFF', blur: 'WHEELBLURDIFF', file: 'rim', mode: 'solid', colour: '#d4af37' },
  { id: 'tire', title: pt("m_5308aac571"), diff: 'TIREDIFF', blur: 'TIREBLURDIFF', file: 'tire', mode: 'replace', colour: '#ffffff' },
];
const wheelBase = {};      // slot -> { w, h, rgba, fourcc, analysis }
const groupUI = {};        // group id -> controls

const hex2rgb = (h) => [parseInt(h.slice(1, 3), 16) / 255, parseInt(h.slice(3, 5), 16) / 255, parseInt(h.slice(5, 7), 16) / 255];
const rgb2hex = (r, g, b) => '#' + [r, g, b].map((v) => Math.max(0, Math.min(255, Math.round(v * 255))).toString(16).padStart(2, '0')).join('');
const luma = (r, g, b) => 0.2126 * r + 0.7152 * g + 0.0722 * b;
const clamp01 = (v) => Math.min(1, Math.max(0, v));

function rgb2hsv(r, g, b) {
  const mx = Math.max(r, g, b), mn = Math.min(r, g, b), d = mx - mn;
  let h = 0;
  if (d > 0) {
    if (mx === r) h = ((g - b) / d) % 6; else if (mx === g) h = (b - r) / d + 2; else h = (r - g) / d + 4;
    h /= 6; if (h < 0) h += 1;
  }
  return [h, mx === 0 ? 0 : d / mx, mx];
}
function hsv2rgb(h, s, v) {
  const i = Math.floor(h * 6), f = h * 6 - i, p = v * (1 - s), q = v * (1 - f * s), t = v * (1 - (1 - f) * s);
  switch (i % 6) { case 0: return [v, t, p]; case 1: return [q, v, p]; case 2: return [p, v, t]; case 3: return [p, q, v]; case 4: return [t, p, v]; default: return [v, p, q]; }
}

/** Mean brightness of the opaque pixels + the most common strongly-coloured hue (the lettering colour on a tire). */
function analyseTexture(base) {
  const { rgba } = base;
  const hist = new Float32Array(360);
  let lumaSum = 0, n = 0;
  for (let i = 0; i < rgba.length; i += 4) {
    if (rgba[i + 3] < 128) continue;
    const r = rgba[i] / 255, g = rgba[i + 1] / 255, b = rgba[i + 2] / 255;
    lumaSum += luma(r, g, b); n++;
    const [h, s, v] = rgb2hsv(r, g, b);
    if (s > 0.45 && v > 0.45) hist[Math.floor(h * 360) % 360] += s * v;
  }
  let bestH = -1, bestScore = 0;
  for (let h = 0; h < 360; h++) {
    let sc = 0;
    for (let k = -8; k <= 8; k++) sc += hist[(h + k + 360) % 360];
    if (sc > bestScore) { bestScore = sc; bestH = h; }
  }
  let sourceHex = '#ffd400';
  if (bestH >= 0 && bestScore > 20) {
    let r = 0, g = 0, b = 0, c = 0;
    for (let i = 0; i < rgba.length; i += 4) {
      if (rgba[i + 3] < 128) continue;
      const [h, s, v] = rgb2hsv(rgba[i] / 255, rgba[i + 1] / 255, rgba[i + 2] / 255);
      const dh = Math.abs(h * 360 - bestH); if (Math.min(dh, 360 - dh) > 12 || s < 0.45 || v < 0.45) continue;
      r += rgba[i] / 255; g += rgba[i + 1] / 255; b += rgba[i + 2] / 255; c++;
    }
    if (c) sourceHex = rgb2hex(r / c, g / c, b / c);
  }
  return { meanLuma: Math.max(0.01, n ? lumaSum / n : 0.1), sourceHex, hasColour: bestScore > 20 };
}

function transformPixels(base, p) {
  const src = base.rgba, out = new Uint8ClampedArray(src.length);
  const T = hex2rgb(p.color), [ht, st, vt] = rgb2hsv(T[0], T[1], T[2]);
  const strength = p.strength / 100;
  const S = hex2rgb(p.source), [hs, , vs] = rgb2hsv(S[0], S[1], S[2]);
  const tol = Math.max(2, p.tol) / 360;
  const tl = Math.max(0.05, luma(T[0], T[1], T[2]));
  const meanL = base.analysis ? base.analysis.meanLuma : 0.1;
  for (let i = 0; i < src.length; i += 4) {
    let r = src[i] / 255, g = src[i + 1] / 255, b = src[i + 2] / 255;
    const a = src[i + 3];
    if (a > 0 || true) {
      if (p.mode === 'solid') {
        const shade = Math.min(1.15, Math.max(0.55, 0.85 + 0.6 * (luma(r, g, b) / meanL - 1) * 0.25));
        r += (T[0] * shade - r) * strength; g += (T[1] * shade - g) * strength; b += (T[2] * shade - b) * strength;
      } else if (p.mode === 'replace') {
        const [h, s, v] = rgb2hsv(r, g, b);
        let dh = Math.abs(h - hs); dh = Math.min(dh, 1 - dh);
        const wHue = dh >= tol ? 0 : 1 - (dh / tol) * (dh / tol);
        const w = wHue * clamp01((s - 0.2) / 0.3) * clamp01((v - 0.15) / 0.2) * strength;
        if (w > 0) {
          const [nr, ng, nb] = hsv2rgb(ht, st, Math.min(1, v * (vt / Math.max(vs, 0.3))));
          r += (nr - r) * w; g += (ng - g) * w; b += (nb - b) * w;
        }
      } else {                                                    // tint
        const k = luma(r, g, b) / tl;
        r += (Math.min(1, T[0] * k) - r) * strength; g += (Math.min(1, T[1] * k) - g) * strength; b += (Math.min(1, T[2] * k) - b) * strength;
      }
      if (p.hue !== 0 || p.sat !== 100 || p.bright !== 100) {
        let [h, s, v] = rgb2hsv(r, g, b);
        h = (h + p.hue / 360 + 1) % 1; s = Math.min(1, s * p.sat / 100); v = Math.min(1, v * p.bright / 100);
        [r, g, b] = hsv2rgb(h, s, v);
      }
    }
    out[i] = r * 255; out[i + 1] = g * 255; out[i + 2] = b * 255; out[i + 3] = a;
  }
  return out;
}

const groupParams = (ui) => ({
  mode: ui.mode.value, color: ui.color.value, strength: +ui.strength.value, source: ui.source.value, tol: +ui.tol.value,
  hue: +ui.hue.value, sat: +ui.sat.value, bright: +ui.bright.value,
});

function checkerCanvas(w, h) {
  const c = document.createElement('canvas'); c.width = w; c.height = h;
  const g = c.getContext('2d');
  for (let y = 0; y < h; y += 16) for (let x = 0; x < w; x += 16) { g.fillStyle = ((x + y) / 16) % 2 ? '#4a4f5c' : '#3a3f4b'; g.fillRect(x, y, 16, 16); }
  return c;
}

function drawGroupPreview(g) {
  const ui = groupUI[g.id], base = wheelBase[g.diff];
  if (!ui || !base) return;
  const cv = ui.canvas, ctx = cv.getContext('2d');
  const side = 240;
  const mk = (rgba) => { const c = document.createElement('canvas'); c.width = base.w; c.height = base.h; c.getContext('2d').putImageData(new ImageData(rgba, base.w, base.h), 0, 0); return c; };
  const bright = (rgba) => { const o = new Uint8ClampedArray(rgba); for (let i = 0; i < o.length; i += 4) { o[i] = Math.min(255, o[i] * 1.0); } return o; };
  ctx.clearRect(0, 0, cv.width, cv.height);
  const bg = checkerCanvas(side, side);
  ctx.drawImage(bg, 0, 0); ctx.drawImage(mk(bright(base.rgba)), 0, 0, side, side);
  ctx.drawImage(bg, side + 8, 0); ctx.drawImage(mk(transformPixels(base, groupParams(ui))), side + 8, 0, side, side);
}

function buildGroupUI(g) {
  const box = document.createElement('div');
  box.className = 'grp';
  box.innerHTML = `<h3>${g.title}</h3>
    <label class="row check"><input type="checkbox" class="g-on" /> Recolour and export</label>
    <label class="row">Method
      <select class="g-mode">
        <option value="solid"${g.mode === 'solid' ? ' selected' : ''}>Solid paint (whole texture)</option>
        <option value="replace"${g.mode === 'replace' ? ' selected' : ''}>Replace a colour (e.g. lettering)</option>
        <option value="tint">Tint (keep brightness)</option>
      </select></label>
    <div class="row g-srcrow">Replace <input type="color" class="g-source" value="#ffd400" /> tolerance <input type="range" class="g-tol" min="4" max="90" value="30" /></div>
    <div class="row">Becomes <input type="color" class="g-color" value="${g.colour}" /><input type="range" class="g-strength" min="0" max="100" value="100" title="strength" /></div>
    <label class="row">Hue <input type="range" class="g-hue" min="-180" max="180" value="0" /></label>
    <label class="row">Saturation <input type="range" class="g-sat" min="0" max="200" value="100" /></label>
    <label class="row">Brightness <input type="range" class="g-bright" min="20" max="200" value="100" /></label>
    <canvas class="g-prev" width="488" height="240" style="width:100%;border-radius:6px"></canvas>
    <div class="hint">Left: the game's default. Right: your version. <span class="g-detect"></span></div>`;
  localizeMarkup(box);
  const q = (s) => box.querySelector(s);
  const ui = groupUI[g.id] = {
    on: q('.g-on'), mode: q('.g-mode'), source: q('.g-source'), tol: q('.g-tol'), srcrow: q('.g-srcrow'), color: q('.g-color'),
    strength: q('.g-strength'), hue: q('.g-hue'), sat: q('.g-sat'), bright: q('.g-bright'), canvas: q('.g-prev'), detect: q('.g-detect'),
  };
  const sync = () => { ui.srcrow.style.display = ui.mode.value === 'replace' ? '' : 'none'; };
  sync();
  for (const k of ['mode', 'source', 'tol', 'color', 'strength', 'hue', 'sat', 'bright']) {
    ui[k].addEventListener('input', () => { sync(); ui.on.checked = true; drawGroupPreview(g); });
  }
  return box;
}

let wheelsFor = null;                                     // the car whose wheel textures are loaded
const wheelPick = {};                                     // group id -> colour picked before the textures were ready
function applyWheelColour(id, hex) {
  const g = groupUI[id];
  if (!g) { wheelPick[id] = hex; return; }
  g.color.value = hex; g.on.checked = true;
  drawGroupPreview(GROUPS.find((x) => x.id === id));
}
async function ensureWheels() {
  if (wheelsFor === cfg.id) return;
  if (!cfg.id || cfg.id === 'a110' || cfg.id === 'demo') { $('wheelNote').textContent = pt("m_cd46519c34"); return; }
  wheelsFor = cfg.id;
  await loadWheelTextures();
}
$('wheelRimColor').addEventListener('input', async (e) => { wheelPick.rim = e.target.value; await ensureWheels(); if (groupUI.rim) applyWheelColour('rim', wheelPick.rim); });
$('wheelTireColor').addEventListener('input', async (e) => { wheelPick.tire = e.target.value; await ensureWheels(); if (groupUI.tire) applyWheelColour('tire', wheelPick.tire); });
$('loadWheels').addEventListener('click', () => { wheelsFor = cfg.id; loadWheelTextures(); });
async function loadWheelTextures() {
  const note = $('wheelNote');
  if (!cfg.id || cfg.id === 'a110' || cfg.id === 'demo') { note.textContent = pt("m_51aeaa403c"); return; }
  note.textContent = pt("m_031d692218");
  const holder = $('wheelGroups'); holder.innerHTML = '';
  $('wheelPreview').innerHTML = ''; $('wheelPreview').classList.remove('hint');
  const problems = [];
  for (const g of GROUPS) {
    for (const slot of [g.diff, g.blur]) {
      try {
        const r = await fetch(api(`/api/car/${cfg.id}/tex/${slot}`));
        if (!r.ok) throw new Error((await r.json()).error || r.statusText);
        const base = decodeDDS(new Uint8Array(await r.arrayBuffer()));
        base.analysis = analyseTexture(base);
        wheelBase[slot] = base;
      } catch (e) { delete wheelBase[slot]; problems.push(`${slot}: ${e.message}`); }
    }
    if (wheelBase[g.diff]) {
      const box = buildGroupUI(g);
      holder.appendChild(box);
      const ui = groupUI[g.id], an = wheelBase[g.diff].analysis;
      const wrap = document.createElement('div');                                  // the preview sits at the top of the tab
      wrap.className = 'wprev';
      wrap.innerHTML = `<h3>${g.title}</h3>`;
      wrap.appendChild(ui.canvas);
      $('wheelPreview').appendChild(wrap);
      ui.source.value = an.sourceHex;
      ui.detect.textContent = an.hasColour ? pt("m_e12d1d2e75") : pt("m_7ad9455c91");
      drawGroupPreview(g);
      if (wheelPick[g.id]) applyWheelColour(g.id, wheelPick[g.id]);
    }
  }
  note.textContent = problems.length ? pt("m_3691526a07", {p0: problems.join('\n')}) : pt("m_cb578d85a2");
}

extraTextureProviders.push(async () => {
  const out = [];
  for (const g of GROUPS) {
    const ui = groupUI[g.id];
    if (!ui || !ui.on.checked) continue;
    for (const [slot, file] of [[g.diff, `${g.file}_diff.dds`], [g.blur, `${g.file}_blur_diff.dds`]]) {
      const base = wheelBase[slot];
      if (!base) continue;
      // the blur version uses the same rule, with the colour to replace taken from the sharp texture
      const rgba = transformPixels(base, groupParams(ui));
      const fmt = base.fourcc === 'DXT1' ? 'dxt1' : 'dxt5';                 // keep the game's own format (rims carry alpha)
      out.push({ tex: slot, file, bytes: await encodeDDS(new Uint8Array(rgba.buffer), base.w, base.h, fmt) });
    }
  }
  return out;
});

// ---- finishes come from the car's own list (its .rcf): e.g. the A110 also has SilverMetallic, AlpineBlueMetallic ----
function prettyFinish(n) { return n === 'Default' ? 'Gloss (default)' : n.replace(/([a-z])([A-Z])/g, '$1 $2'); }
function setFinishList(names) {
  const list = names && names.length ? names : Object.keys(FINISHES);
  const sel = $('finish');
  const keep = list.includes(state.finish) ? state.finish : (list.includes('Default') ? 'Default' : list[0]);
  sel.innerHTML = '';
  for (const n of list) { const o = document.createElement('option'); o.value = n; o.textContent = prettyFinish(n); sel.appendChild(o); }
  sel.value = keep;
  state.finish = keep;
  if (car) car.applyFinish(keep);
}

// ------------------------------------------------------------------------------------------- livery slots
// AMS2 custom liveries do not add liveries, they REPLACE one of the car's existing livery slots (by ID).
// The slots (ID + name + default finish) come from the car's own config; slots your own .xml already uses are flagged.
async function setLiverySlots() {
  const sel = $('liverySlot'), num = $('liveryId'), note = $('slotInfo');
  if (cfg.game && cfg.game !== 'ams2') {
    $('exportMode').value = 'helper'; sel.hidden = true; num.hidden = true;
    note.textContent = cfg.game === 'lmu' ? pt("m_227156e5b6") : cfg.game === 'ac' ? pt("m_cfff0a98fb") : pt("m_a0f318b0cc");
    return;
  }
  const slots = cfg.slots || [];
  $('exportMode').value = slots.length ? 'helper' : 'folder';
  if (!slots.length) { sel.hidden = true; num.hidden = false; note.textContent = ''; return; }
  let used = [];
  try { const r = await fetch(api(`/api/car/${cfg.id}/overrides`)); if (r.ok) used = await r.json(); } catch { /* no helper */ }
  const usedMap = new Map(used.map((u) => [u.id, u]));
  const keep = +num.value;
  sel.innerHTML = '';
  for (const s of slots) {
    const o = document.createElement('option');
    const u = usedMap.get(s.id);
    o.value = s.id;
    o.textContent = `${s.id} – ${s.name}${s.bannerLocked ? pt('slotOwnBanner') : ''}${u ? pt('slotYourLivery', {name: u.name}) : ''}`;
    sel.appendChild(o);
  }
  const pick = slots.find((s) => s.id === keep) || slots.find((s) => !usedMap.has(s.id)) || slots[0];
  sel.value = pick.id; num.value = pick.id;
  sel.hidden = false; num.hidden = true;
  note.textContent = pt("m_853c9e5c26", {p0: slots.length, p1: slots.length === 1 ? '' : 's', p2: slots[0].id, p3: slots[slots.length - 1].id, p4: slots.length});
  const free = slots.filter((s) => !s.bannerLocked).map((s) => s.id);
  if (slots.some((s) => s.bannerLocked) && free.length) note.textContent += pt("m_5053db73a9", {p0: slots.filter((s) => s.bannerLocked).map((s) => s.id).join(', '), p1: free.join(' or ')});
}
$('liverySlot').addEventListener('change', () => {
  const id = +$('liverySlot').value;
  $('liveryId').value = id;
  updateExportPlan();
  const s = (cfg.slots || []).find((x) => x.id === id);
  if (s && [...$('finish').options].some((o) => o.value === s.finish)) {     // start from that slot's own finish
    $('finish').value = s.finish; state.finish = s.finish;
    if (car) car.applyFinish(s.finish);
  }
});
const refreshOverrides = () => setLiverySlots();

/** Replace the (non-comment) <LIVERY_OVERRIDE LIVERY="id" ...> block in an overrides .xml text. Returns null if there is none. */
function replaceOverrideBlock(xml, id, block) {
  const comments = [...xml.matchAll(/<!--[\s\S]*?-->/g)].map((m) => [m.index, m.index + m[0].length]);
  const inComment = (i) => comments.some(([a, b]) => i >= a && i < b);
  for (const m of xml.matchAll(/<LIVERY_OVERRIDE\b[^>]*\bLIVERY\s*=\s*"(\d+)"[^>]*>[\s\S]*?<\/LIVERY_OVERRIDE>/gi)) {
    if (!inComment(m.index) && Number(m[1]) === Number(id)) return xml.slice(0, m.index) + block + xml.slice(m.index + m[0].length);
  }
  return null;
}

// ------------------------------------------------------------------------------------------- export plan + direct install
/** What will actually be exported, so nothing is silently left out (wheels / banner are opt-in). */
function updateExportPlan() {
  const el = $('exportPlan');
  if (!el) return;
  const rows = [pt('exportPlanBody')];
  rows.push($('withPreview').checked ? pt('exportPlanPreview') : pt('exportPlanNoPreview'));
  const curSlot = (cfg.slots || []).find((s) => s.id === +$('liveryId').value);
  if ($('bannerOn').checked && curSlot && curSlot.bannerLocked) rows.push(pt('exportPlanLockedBanner', {slot: curSlot.id}));
  rows.push($('bannerOn').checked ? pt(bannerBase ? 'exportPlanBannerGame' : 'exportPlanBannerUnverified', {size: bannerSize().join('×')}) : pt('exportPlanNoBanner'));
  for (const g of GROUPS) {
    const ui = groupUI[g.id];
    rows.push(!ui ? pt('exportPlanNotLoaded', {part: g.title})
      : ui.on.checked ? pt('exportPlanRecoloured', {part: g.title}) : pt('exportPlanNotIncluded', {part: g.title}));
  }
  if (state.carbonUsed || paint.maskUsed) {
    let share = 0; try { share = paint.transparentShare(); } catch { /* not ready */ }
    rows.push(share > 0.005 ? pt('exportPlanTransparent', {percent: Math.round(share * 100)}) : pt('exportPlanCarbon'));
  }
  el.textContent = pt("m_d71355dbc4", {p0: rows.join('\n')});
}
setInterval(updateExportPlan, 700);

function bytesToBase64(bytes) {
  let s = '';
  for (let i = 0; i < bytes.length; i += 0x8000) s += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
  return btoa(s);
}

/** Sends the finished files to the local helper, which writes them into the game's Overrides folder. */
async function installViaHelper(files, block, folder, id) {
  setStatus(pt("m_94ea396b03"));
  const payload = { slug: folder, liveryId: id, block, files: files.map((f) => ({ name: f.file, b64: bytesToBase64(f.bytes) })) };
  const r = await fetch(api(`/api/car/${cfg.id}/install`), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload) });
  const j = await r.json();
  if (!r.ok) throw new Error(j.error || r.statusText);
  return j;
}

// ------------------------------------------------------------------------------------------- menu preview from a screenshot
let shotImage = null;

/** Cover-fit the screenshot into 2048x600 with a zoom and a position, returns { data, w, h } (top row first). */
function shotPixels() {
  const W = 2048, H = 600;
  const cv = document.createElement('canvas'); cv.width = W; cv.height = H;
  const g = cv.getContext('2d');
  if (shotImage) {                                   // bars around a zoomed-out picture stay transparent
    const zoom = +$('shotZoom').value / 100;
    const s = Math.max(W / shotImage.width, H / shotImage.height) * zoom;
    const dw = shotImage.width * s, dh = shotImage.height * s;
    const x = -(dw - W) * (+$('shotX').value / 100), y = -(dh - H) * (+$('shotY').value / 100);
    g.imageSmoothingQuality = 'high';
    g.drawImage(shotImage, x, y, dw, dh);
  }
  const img = g.getImageData(0, 0, W, H);
  return { data: new Uint8Array(img.data.buffer), w: W, h: H };
}

/** Whichever preview source is selected. */
function getPreviewPixels() {
  return $('previewSource').value === 'shot' && shotImage ? shotPixels() : renderPreviewPixels();
}

function showPreviewCanvas() {
  if (!car) return;
  const p = getPreviewPixels();
  const cv = $('previewCanvas');
  cv.width = p.w; cv.height = p.h; cv.hidden = false;
  cv.getContext('2d').putImageData(new ImageData(new Uint8ClampedArray(p.data.buffer), p.w, p.h), 0, 0);
}

$('previewSource').addEventListener('change', () => { $('shotRow').hidden = $('previewSource').value !== 'shot'; showPreviewCanvas(); });
$('shotFile').addEventListener('change', async (e) => {
  const f = e.target.files[0]; if (!f) return;
  const img = new Image();
  img.src = URL.createObjectURL(f);
  await img.decode();
  shotImage = img;
  $('withPreview').checked = true;
  showPreviewCanvas();
});
for (const id of ['shotZoom', 'shotX', 'shotY']) $(id).addEventListener('input', showPreviewCanvas);


// ---- start from the game's own livery for the selected slot ----
$('loadBase').addEventListener('click', async () => {
  if (cfg.game === 'lmu') { setStatus(pt("m_f601a27869")); return; }
  if (cfg.game === 'beamng') { setStatus(pt("m_2c820a29dd")); return; }
  if (cfg.game === 'ac') {
    try {
      setStatus(pt("m_1af60e687d", {p0: cfg.texture}));
      const r = await fetch(carApi(cfg.id, '/texture/' + encodeURIComponent(cfg.texture)));
      if (!r.ok) throw new Error((await r.json()).error || r.statusText);
      const dds = decodeDDS(new Uint8Array(await r.arrayBuffer()));
      const cv = document.createElement('canvas'); cv.width = dds.w; cv.height = dds.h;
      cv.getContext('2d').putImageData(new ImageData(dds.rgba, dds.w, dds.h), 0, 0);
      paint.setBaseImage(cv);
      setStatus(pt("m_7ff8d67f1a", {p0: cfg.texture, p1: dds.w, p2: dds.h}));
    } catch (e) { setStatus(pt("m_9b8e2fc2aa", {p0: e.message})); }
    return;
  }
  const slotId = +$('liveryId').value;
  if (!(cfg.slots || []).length) { setStatus(pt("m_51aeaa403c")); return; }
  try {
    setStatus(pt("m_7ceaf7d0bf", {p0: slotId}));
    const r = await fetch(api(`/api/car/${cfg.id}/livery/${slotId}`));
    if (!r.ok) throw new Error((await r.json()).error || r.statusText);
    const dds = decodeDDS(new Uint8Array(await r.arrayBuffer()));
    const cv = document.createElement('canvas'); cv.width = dds.w; cv.height = dds.h;
    cv.getContext('2d').putImageData(new ImageData(dds.rgba, dds.w, dds.h), 0, 0);
    paint.setBaseImage(cv);
    state.carbonUsed = paint.maskUsed;                              // the game's own alpha channel: transparent = the game's paint / carbon
    setStatus(pt("m_5122e72f57", {p0: slotId, p1: dds.w, p2: dds.h}));
  } catch (e) { setStatus(pt("m_372ce67725", {p0: e.message})); }
});


// ---- UV template picture (for AI image tools, Photoshop ...) ----
$('saveTemplate').addEventListener('click', async () => {
  if (!car) return;
  const w = Math.max(1024, Math.round(cfg.texW / 2)), h = Math.max(1024, Math.round(cfg.texH / 2));
  const cv = car.uvTemplateCanvas(w, h);
  const blob = await new Promise((r) => cv.toBlob(r, 'image/png'));
  download(`${cfg.folder}_uv_template.png`, blob, 'image/png');
  setStatus(pt("m_7fcf5a1369", {p0: w, p1: h}));
});

// ------------------------------------------------------------------------------------------- save / open / autosave
function idb() {
  return new Promise((res, rej) => {
    const r = indexedDB.open('livery-paint', 1);
    r.onupgradeneeded = () => r.result.createObjectStore('kv');
    r.onsuccess = () => res(r.result);
    r.onerror = () => rej(r.error);
  });
}
async function idbSet(k, v) {
  const db = await idb();
  return new Promise((res, rej) => {
    const t = db.transaction('kv', 'readwrite');
    t.oncomplete = res;
    t.onerror = () => rej(t.error);
    t.onabort = () => rej(t.error || new DOMException('Autosave transaction aborted', 'AbortError'));
    t.objectStore('kv').put(v, k);
  });
}
async function idbGet(k) {
  const db = await idb();
  return new Promise((res, rej) => { const t = db.transaction('kv'); const q = t.objectStore('kv').get(k); q.onsuccess = () => res(q.result); q.onerror = () => rej(q.error); });
}
let saveTimer = null;
function scheduleAutosave() {
  clearTimeout(saveTimer);
  if (viewingShared) return;
  saveTimer = setTimeout(async () => {
    if (viewingShared) return;
    try { await idbSet('autosave2:' + cfg.id, await paint.serialize()); } catch (e) { console.warn('autosave failed', e); }
  }, 2500);
}

// New livery: a clean car, and its auto-save gone.
$('newLivery').addEventListener('click', async () => {
  if (!car) return;
  if (!confirm(pt("m_895f2f5bf1"))) return;
  clearTimeout(saveTimer);
  try { await idbSet('autosave2:' + cfg.id, null); await idbSet('autosave:' + cfg.id, null); } catch { /* private mode */ }
  paint.reset();
  applyResolution(+$('res').value);
  paint.setPaintMeshes(car.paintMeshes);
  applyWindows();
  if (paint.baseFlat) paint.applyWindowColor();
  build2DScene();
  setStatus(pt("m_3769b93e27"));
});

// Pipette: the next click on the car (3D or UV view) takes the paint colour there into the colour being picked.
let picking = false;
function setPicking(on) {
  picking = on;
  $('pipette').classList.toggle('on', on);
  document.body.classList.toggle('picking', on);
  if (on) setStatus(pt("m_1aff762f7a"));
}
$('pipette').addEventListener('click', () => setPicking(!picking));
function takeColour(u, v) {
  const hex = paint.sampleHex(u, v);
  setPicking(false);
  if (!hex) return;
  const inp = $(wheelTarget);
  if (inp.disabled) return;
  inp.value = hex;
  inp.dispatchEvent(new Event('input', { bubbles: true }));
  loadWheelFromTarget();
  setStatus(pt("m_2295e7fbe1", {p0: hex}));
}
view3d.addEventListener('pointerdown', (e) => {
  if (!picking || e.button !== 0) return;
  e.stopImmediatePropagation(); e.preventDefault();
  const hit = car ? pick3D(e) : null;
  if (hit && hit.uv) takeColour(hit.uv.x, hit.uv.y);
  else setStatus(pt("m_3875ab8fc9"));
}, { capture: true });
view2d.addEventListener('pointerdown', (e) => {
  if (!picking || e.button !== 0) return;
  e.stopImmediatePropagation(); e.preventDefault();
  const { u, v } = pointerToUV(e);
  if (u >= 0 && u <= 1 && v >= 0 && v <= 1) takeColour(u, v);
}, { capture: true });
window.addEventListener('keydown', (e) => {
  if (e.target.matches && e.target.matches('input, textarea, select')) return;
  if (e.key === 'Escape' && picking) setPicking(false);
  else if ((e.key === 'i' || e.key === 'I') && !e.ctrlKey && !e.metaKey) setPicking(!picking);
});
async function restoreAutosave() {
  try {
    const st = await idbGet('autosave2:' + cfg.id);
    if (st && await paint.restoreState(st)) { setStatus(pt("m_39a68960c9")); return true; }
    const blob = await idbGet('autosave:' + cfg.id);                 // older sessions were stored as one flat picture
    if (!blob) return false;
    const img = new Image();
    img.src = URL.createObjectURL(blob);
    await img.decode();
    paint.setBaseImage(img);
    setStatus(pt("m_de060b8451"));
    return true;
  } catch (e) { console.warn('no autosave', e); return false; }
}
$('savePng').addEventListener('click', async () => {
  if (!ownGame) { setStatus(NEEDS_OWN_GAME); return; }
  download(`${slug($('liveryName').value || 'livery')}.png`, await paint.toPNGBlob(), 'image/png');
});
$('openPng').addEventListener('click', () => $('pngFile').click());
$('pngFile').addEventListener('change', async (e) => {
  const f = e.target.files[0]; if (!f) return;
  const img = new Image();
  img.src = URL.createObjectURL(f);
  await img.decode();
  paint.addImageLayer(img, f.name.replace(/\.[^.]+$/, ''));
  setStatus(pt("m_b0da872cfe", {p0: f.name}));
  e.target.value = '';
});

// ------------------------------------------------------------------------------------------- layers panel
function renderLayerList() {
  const host = $('layerList');
  if (!host) return;
  host.innerHTML = '';
  for (const L of paint.layers.slice().reverse()) {                  // top of the stack first
    const row = document.createElement('div');
    row.className = 'layer' + (L === paint.active ? ' active' : '');
    const eye = document.createElement('input');
    eye.type = 'checkbox'; eye.checked = L.visible; eye.disabled = L.base; eye.title = pt("m_240e45e395");
    eye.addEventListener('change', () => paint.setLayerVisible(L.id, eye.checked));
    const name = document.createElement('span');
    name.className = 'lname'; name.textContent = L.name; name.title = pt("m_6752ebe760");
    name.addEventListener('click', () => paint.setActive(L.id));
    name.addEventListener('dblclick', () => { const n = prompt(pt("m_66f2d76aa4"), L.name); if (n) paint.renameLayer(L.id, n); });
    const op = document.createElement('input');
    op.type = 'range'; op.min = 0; op.max = 100; op.value = Math.round(L.opacity * 100); op.disabled = L.base; op.title = pt("m_f0fa69f38b");
    op.addEventListener('input', () => paint.setLayerOpacity(L.id, op.value / 100));
    const mk = (txt, title, fn, disabled) => { const b = document.createElement('button'); b.textContent = trLabel(txt); b.title = trLabel(title); b.disabled = !!disabled; b.addEventListener('click', fn); return b; };
    row.append(eye, name, op,
      mk('\u25b2', 'Move up', () => paint.moveLayer(L.id, 1), L.base),
      mk('\u25bc', 'Move down', () => paint.moveLayer(L.id, -1), L.base),
      mk('\u2715', 'Delete layer', () => { if (confirm(pt("m_82580c1f61", {p0: L.name}))) paint.deleteLayer(L.id); }, L.base));
    host.appendChild(row);
  }
}
$('addLayer').addEventListener('click', () => paint.addLayer());
$('mergeDown').addEventListener('click', () => {
  if (paint.active && !paint.active.base) paint.mergeDown(paint.active.id);
  else setStatus(pt("m_15a032f7b1"));
});
paint.onLayersChanged = renderLayerList;
renderLayerList();

// ------------------------------------------------------------------------------------------- VR
let xr = null;
/** keep the DOM controls and the VR panel in sync with `state` */
function stateChanged() {
  syncControls();
  if (xr) xr.markDirty();
}
let savedCamera = null;
xr = setupXR({
  renderer, scene: scene3d, camera: camera3d, state,
  pickRay, strokeTo, beginStroke, endStroke,
  stampOnce: (hit, up) => queueWithMirror(makeStamp(hit, up)),
  fill: (hit) => fillPanel(hit, false),
  undo: () => paint.undo(), redo: () => paint.redo(),
  setTool, stateChanged, updateCursors, hideCursors,
  onSessionStart(rig) {
    savedCamera = { pos: camera3d.position.clone(), quat: camera3d.quaternion.clone() };
    const box = car ? car.bounds : new THREE.Box3(new THREE.Vector3(-1, 0, -2), new THREE.Vector3(1, 1.5, 2));
    const c = box.getCenter(new THREE.Vector3());
    const p = new THREE.Vector3(c.x + 2.3, 0, c.z - 2.4);       // stand in front of the car, on its right side
    rig.position.copy(p);
    rig.rotation.set(0, Math.atan2(-(c.x - p.x), -(c.z - p.z)), 0);
    ground.position.y = 0; grid.position.y = 0.001;
  },
  onSessionEnd(rig) {
    rig.position.set(0, 0, 0); rig.rotation.set(0, 0, 0);
    if (savedCamera) { camera3d.position.copy(savedCamera.pos); camera3d.quaternion.copy(savedCamera.quat); }
    controls.update();
  },
});


// ------------------------------------------------------------------------------------------- car library
async function initLibrary() {
  if (new URLSearchParams(location.search).has('nolib') || HELPER === null) { await loadStaticCar(); return; }   // dev: skip the game-file library; website: no helper
  // which games does the helper find on this PC? (the dev server has no /api/helper: AMS2 only)
  let games = null;
  try { const r = await fetch(api('/api/helper')); if (r.ok) games = (await r.json()).games || null; } catch { /* no helper info */ }
  const found = games ? Object.keys(games).filter((g) => games[g].found) : ['ams2'];
  let last = null; try { last = localStorage.getItem('lastGame'); } catch { /* private mode */ }
  game = found.includes(last) ? last : (found[0] || 'ams2');
  const gsel = $('gameSelect');
  gsel.innerHTML = '';
  for (const g of found) { const o = document.createElement('option'); o.value = g; o.textContent = GAME_NAMES[g]; gsel.appendChild(o); }
  gsel.value = game;
  $('gameRow').hidden = found.length < 2;
  applyGameUI();
  let lib = null;
  try { const r = await fetch(api(`${API_PREFIX[game]}/library`)); if (r.ok) lib = await r.json(); } catch { /* no local API */ }
  if (!lib) { await loadStaticCar(); return; }                    // e.g. hosted without the helper
  $('carSection').hidden = false;
  $('carSelect').parentElement.hidden = false;
  $('helperRow').hidden = true; $('helperHelp').hidden = true;
  $('ams2Dir').placeholder = { ams2: 'C:\\...\\Automobilista 2', ac: 'C:\\...\\assettocorsa', beamng: 'C:\\...\\BeamNG.drive', lmu: 'C:\\...\\Le Mans Ultimate' }[game];
  if (!lib.found) {
    $('carNote').textContent = pt("m_631b022f68", {p0: GAME_NAMES[game]});
    $('dirRow').hidden = false;
    await loadStaticCar();
    return;
  }
  $('dirRow').hidden = true;
  const sel = $('carSelect');
  sel.innerHTML = '';
  for (const c of lib.cars) {
    const o = document.createElement('option');
    o.value = c.id; o.textContent = c.available ? c.name : pt("m_aa325863ee", {p0: c.name}); o.disabled = !c.available;
    sel.appendChild(o);
  }
  const keysReady = game !== 'ams2' || lib.keysReady;
  $('keysRow').hidden = keysReady || import.meta.env.DEV;
  $('carNote').textContent = keysReady ? '' : (import.meta.env.DEV
    ? pt("m_487a868499")
    : pt("m_69324aa531"));
  const usable = lib.cars.filter((c) => c.available);
  const lastKey = game === 'ams2' ? 'lastCar' : `lastCar:${game}`;
  const lastCar = localStorage.getItem(lastKey);
  const preferred = { ams2: 'alpine_a110_gt4_evo', ac: 'ks_porsche_911_gt3_r_2016', beamng: 'etk800', lmu: 'hyper_alpinea424_2026' }[game];
  const pick = usable.find((c) => c.id === lastCar) || usable.find((c) => c.id === preferred) || usable[0];
  if (!pick) { await loadStaticCar(); return; }
  sel.value = pick.id;
  await selectCar(pick.id);
}

/** Page look per game: Assetto Corsa hides the AMS2-only controls (wheels, carbon mask, banner, slots). */
const PAINT_HINT_DEFAULT = 'Click a panel to fill it with the colour. To paint just a part of a panel, switch on the spray can below. Pick the colours with the wheel above (Paint, 2nd colour, Base, Windows).';
const PAINT_HINT_LMU = "Le Mans Ultimate has no 3D model to read, so the whole car is one flat panel here: clicking it (or “Colour all panels”) paints everything at once. For anything less than the whole car, switch on the spray can below and paint just the area you want — that is not limited to one panel.";
function applyGameUI() {
  document.body.dataset.game = game;
  $('gameTag').textContent = GAME_SHORT[game];
  $('paintHint').textContent = game === 'lmu' ? trLabel(PAINT_HINT_LMU) : trLabel(PAINT_HINT_DEFAULT);
  for (const o of $('exportMode').options) {
    if (o.value === 'helper') o.textContent = pt("m_7281ba8e18", {p0: GAME_NAMES[game]});
    o.hidden = game !== 'ams2' && o.value === 'folder';
  }
  if (game !== 'ams2' && $('exportMode').value === 'folder') $('exportMode').value = 'helper';
  if (game !== 'ams2' && document.querySelector('#tabs button.on')?.dataset.tab === 'wheels') document.querySelector('#tabs button[data-tab="paint"]').click();
  // Le Mans Ultimate is painted flat: only the UV (2D) view, no mirror
  const b3 = $('btn3d'), b2 = $('btn2d');
  if (game === 'lmu') {
    if (!b2.classList.contains('on')) b2.click();
    if (b3.classList.contains('on')) b3.click();
    for (const id of ['mirror', 'mirrorQuick']) if ($(id).checked) { $(id).checked = false; $(id).dispatchEvent(new Event('change')); }
  } else if (!b3.classList.contains('on')) b3.click();
  setOwnGame(ownGame);
}
$('gameSelect').addEventListener('change', async (e) => {
  try { localStorage.setItem('lastGame', e.target.value); } catch { /* private mode */ }
  await initLibrary();
});

async function loadStaticCar() {
  setFinishList(null);
  setLiverySlots();
  if (import.meta.env.DEV) {                                       // your own machine: the A110 file you extracted
    cfg = CARS.a110; aspect = cfg.texH / cfg.texW;
    paint.reset();
    await loadCar('/local/a110_car.glb');
    setOwnGame(true);                                              // dev only: the A110 you extracted yourself
    return;
  }
  // the website: a real car (Alpine A110 GT4 Evo) as an example. You can paint it, but exporting needs your own game files (setOwnGame).
  const demo = await (await fetch(import.meta.env.BASE_URL + 'demo/paintbooth_demo_car.json')).json();
  cfg = { id: 'demo', name: demo.name, folder: demo.folder, texW: demo.texW, texH: demo.texH, slots: [], uvSets: demo.uvSets || [], xmlName: null };
  aspect = cfg.texH / cfg.texW;
  paint.reset();
  await loadCar(import.meta.env.BASE_URL + 'demo/paintbooth_demo_car.glb');
  $('carSection').hidden = false;
  $('carSelect').parentElement.hidden = true;
  $('helperRow').hidden = false; $('helperHelp').hidden = false;
  $('carNote').textContent = pt("m_ba5cf3da8f");
  setStatus(pt("m_188a77df4c"));
}

async function selectCar(id) {
  if (game === 'lmu') return selectLmu(id);
  const overlay = $('loading');
  overlay.textContent = pt("m_a5558bbf8d");
  overlay.classList.remove('hidden');
  try {
    const acTex = game !== 'ams2' ? localStorage.getItem(`actex:${game}:${id}`) : null;
    const query = acTex ? '?tex=' + encodeURIComponent(acTex) : '';
    const r = await fetch(carApi(id, '/info' + query));
    const info = await r.json();
    if (!r.ok) throw Object.assign(new Error(info.error || pt("m_4d0255e85e")), { code: info.code });
    cfg = { id, game, name: info.name, folder: info.folder, texW: info.texW, texH: info.texH, slots: info.liverySlots || [], uvSets: info.uvSets || [],
      xmlName: info.overridesFile ? info.overridesFile.split('\\').pop() : null,
      texture: info.texture ? info.texture.name : null, candidates: info.candidates || [], skins: info.skins || [] };
    setFinishList(info.baseLiveries);
    aspect = cfg.texH / cfg.texW;
    paint.reset();
    await loadCar(carApi(id, `.glb${query}`));
    setOwnGame(true);
    setupAcTexture();                                              // built from the user's own install by the helper
    await setLiverySlots();
    localStorage.setItem(game === 'ams2' ? 'lastCar' : `lastCar:${game}`, id);
    setStatus(pt("m_17f58bba8e", {p0: cfg.name, p1: car.paintMeshes.length, p2: cfg.texW, p3: cfg.texH, p4: car.uvFallbacks && car.uvFallbacks.length ? pt('carUvFallbackNote', {count: car.uvFallbacks.length}) : ''}));
  } catch (err) {
    console.error(err);
    const msg = err.code === 'KEYS_MISSING' ? err.message : pt('carBuildFailed', {car: id, error: err.message});
    setStatus(msg);
    $('carNote').textContent = msg;
    if (err.code === 'KEYS_MISSING' && !import.meta.env.DEV) $('keysRow').hidden = false;
    if (!car) await loadStaticCar();
  } finally {
    overlay.textContent = pt("m_d1c7398250");
    overlay.classList.add('hidden');
  }
}
/** Assetto Corsa: which texture of the car holds its livery? (guessed from the car's own skins; changeable) */
function setupAcTexture() {
  const row = $('acTexRow'), hint = $('acTexHint');
  if (!cfg || cfg.game === 'ams2' || cfg.game === 'lmu') { row.hidden = true; hint.hidden = true; return; }
  $('acTexRow').querySelector('label').firstChild.textContent = cfg.game === 'beamng' ? pt("m_3991aa4540") : pt("m_8158efe7d1");
  const sel = $('acTexture');
  sel.innerHTML = '';
  const names = [cfg.texture, ...(cfg.candidates || []).map((c) => c.name).filter((n) => n !== cfg.texture)];
  for (const n of names) { const o = document.createElement('option'); o.value = n; o.textContent = n; sel.appendChild(o); }
  sel.value = cfg.texture;
  row.hidden = false; hint.hidden = false;
  hint.textContent = cfg.game === 'beamng'
    ? pt("m_23cbd358d9", {p0: cfg.texture, p1: cfg.texW, p2: cfg.texH})
    : pt("m_7b7fb66615", {p0: cfg.texture, p1: cfg.texW, p2: cfg.texH});
}
$('acTexture').addEventListener('change', (e) => {
  try { localStorage.setItem(`actex:${game}:${cfg.id}`, e.target.value); } catch { /* private mode */ }
  selectCar(cfg.id);
});
$('carSelect').addEventListener('change', (e) => {
  // Back from a shared car (which may be of another game) to your own cars: the game of the list.
  e.target.querySelector('option[data-shared]')?.remove();
  const listGame = $('gameSelect').value;
  if (listGame && listGame !== game) { game = listGame; applyGameUI(); }
  selectCar(e.target.value);
});
/** Look for the helper on this PC (the browser may ask once to allow access to the local network: choose Allow). */
$('connectHelper').addEventListener('click', async () => {
  $('helperHelp').hidden = true;
  setStatus(pt("m_68525041f2"));
  try {
    const r = await fetch(DEFAULT_HELPER + '/api/helper', { signal: AbortSignal.timeout(6000) });
    const j = await r.json();
    if (!r.ok || j.name !== 'PitCrew PaintBooth helper') throw new Error(pt("m_ca051af1b8"));
  } catch {
    setStatus(pt("m_05de6742cd"));
    $('helperHelp').hidden = false;
    return;
  }
  HELPER = DEFAULT_HELPER;
  try { localStorage.setItem('paintbooth-helper', DEFAULT_HELPER); } catch { /* private mode */ }
  await initLibrary();
});
/** One-time setup: the helper downloads the archive key table (from the open-source PCarsTools project) onto this PC. */
$('setupKeys').addEventListener('click', async () => {
  setStatus(pt("m_e833837670"));
  try {
    const r = await fetch(api('/api/setup/keys'), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}' });
    const j = await r.json();
    if (!r.ok) throw new Error(j.error || pt("m_4d0255e85e"));
    $('keysRow').hidden = true;
    setStatus(pt("m_edababf683", {p0: j.count}));
    await initLibrary();
  } catch (err) { setStatus(pt("m_06798589cb", {p0: err.message})); }
});
$('setDir').addEventListener('click', async () => {
  try {
    const r = await fetch(api(`${API_PREFIX[game]}/library/dir`), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ dir: $('ams2Dir').value.trim() }) });
    const j = await r.json();
    if (!r.ok) throw new Error(j.error);
    await initLibrary();
  } catch (err) { $('carNote').textContent = err.message; }
});

installLanguageSelector(async () => {
  if (car && cfg && !viewingShared) {
    clearTimeout(saveTimer);
    await idbSet('autosave2:' + cfg.id, await paint.serialize());
  }
  sessionStorage.setItem('paintbooth-language-draft', JSON.stringify(Object.fromEntries(
    ['liveryName', 'decalText', 'bannerText', 'shareDescription'].map(id => [id, $(id).value]))));
});
try {
  const draft = JSON.parse(sessionStorage.getItem('paintbooth-language-draft') || 'null');
  sessionStorage.removeItem('paintbooth-language-draft');
  if (draft) for (const id of ['liveryName', 'decalText', 'bannerText', 'shareDescription']) {
    if (typeof draft[id] === 'string') $(id).value = draft[id];
  }
} catch { /* A blocked session store must not prevent painting. */ }
layout();
syncControls();
uiReady = true;
applyTool();
buildChips();
if (ui.tab === 'decal') ensureDecal();
if (ui.tab === 'wheels') ensureWheels();
renderer.setAnimationLoop(frame);
{
  const startLivery = Number(new URLSearchParams(location.search).get('livery'));
  initLibrary().then(() => {
    if (startLivery > 0) window.paintBooth.openLivery(startLivery).catch((err) => setStatus(pt("m_cde368cac3", {p0: err.message})));
  });
}

window.app = { setupUVChoices, applyUVSet, renderLayerList, cfgRef: () => cfg, setFinishList, setLiverySlots, xr, camera3d, controls, paint, get car() { return car; }, state, THREE, view2, pointerToUV, setTool, renderer };
