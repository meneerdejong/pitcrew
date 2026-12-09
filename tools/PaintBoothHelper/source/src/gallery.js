import { pt } from './i18n.js';
// Community gallery: save a livery to the user's PitCrew account and browse/open what others shared.
//
// Two very different kinds of data travel here (see Server/routes/livery_routes.py for the full
// reasoning): the PAINT WORK (paint.serialize() + a bit of extra tool state) is always the
// uploader's own creation and is freely shared. The CAR MODEL is licensed game content - it is
// shown to everyone (the gallery's live 3D view), but there is no "download this model" action,
// exactly like the existing Alpine A110 demo car. A model is contributed to the shared library at
// most once per (game, car): whoever shares a car first (who by definition already had it loaded
// from their own game files - see ownGame in main.js) donates it; later shares for the same car
// just reuse it.
const PITCREW_API = 'https://api.pitcrewdrive.nl/api';
let pageToken = null;
let pageUsername = '';
let authGeneration = 0;
const authChanged = () => { if (globalThis.dispatchEvent && globalThis.Event) globalThis.dispatchEvent(new Event('paintbooth-auth-changed')); };
const inheritedToken = () => { try { return localStorage.getItem('pitcrew_token'); } catch { return null; } };
let lastInheritedToken = inheritedToken();
let suppressedInheritedToken = null;

function observeHostToken() {
  const value = inheritedToken();
  if (value !== lastInheritedToken) {
    lastInheritedToken = value;
    suppressedInheritedToken = null;
    ++authGeneration;
    pageToken = null;
    pageUsername = '';
  }
  return value;
}

function token() {
  const inherited = observeHostToken();
  if (pageToken) return pageToken;
  return inherited && inherited !== suppressedInheritedToken ? inherited : null;
}

export function hasAccount() {
  return !!token();
}
async function accountFetch(url, options = {}) {
  const value = token(), generation = authGeneration;
  const response = await fetch(url, { ...options, headers: { ...options.headers, ...(value ? { Authorization: `Bearer ${value}` } : {}) } });
  // A response for an old identity must never sign out a more recent host/local login.
  if (response.status === 401 && generation === authGeneration && value === token()) signOut();
  return response;
}

/** The standalone helper has its own origin. Sign in here; credentials and JWT never enter URLs or durable storage. */
export async function signIn(username, password) {
  observeHostToken();
  const generation = ++authGeneration;
  pageToken = null;
  const response = await fetch(`${PITCREW_API}/login`, {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ username, password }), credentials: 'omit', redirect: 'error',
  });
  const data = await response.json();
  observeHostToken();
  if (generation !== authGeneration) return null;
  if (!response.ok || !data.token) throw new Error(data.error || pt("m_bf6119e46d"));
  pageToken = data.token;
  pageUsername = data.username || username;
  authChanged();
  return pageUsername;
}

export function signOut() {
  suppressedInheritedToken = observeHostToken();
  clearLocalAuthentication();
  authChanged();
}

/** Page lifecycle cleanup never edits or logs out the containing website's account. */
export function clearLocalAuthentication() {
  ++authGeneration;
  pageToken = null;
  pageUsername = '';
}

export function localAccountName() {
  if (!token()) return '';
  if (pageUsername) return pageUsername;
  try { return localStorage.getItem('pitcrew_username') || pt('m_aeca5e337e'); } catch { return pt('m_aeca5e337e'); }
}

globalThis.addEventListener?.('paintbooth-host-auth-changed', () => { observeHostToken(); authChanged(); });
globalThis.addEventListener?.('storage', event => { if (event.key === 'pitcrew_token') { observeHostToken(); authChanged(); } });

function bytesToBase64(bytes) {
  let s = '';
  for (let i = 0; i < bytes.length; i += 0x8000) s += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
  return btoa(s);
}
function base64ToBytes(b64) {
  const s = atob(b64);
  const out = new Uint8Array(s.length);
  for (let i = 0; i < s.length; i++) out[i] = s.charCodeAt(i);
  return out;
}

/** Packs paint.serialize()'s output (Uint8Array fields) into a JSON-safe (base64) object. */
function packPaintState(st) {
  return {
    v: st.v, w: st.w, h: st.h, activeId: st.activeId, baseFlat: st.baseFlat, maskUsed: st.maskUsed,
    baseColor: st.baseColor, mask: bytesToBase64(st.mask),
    layers: st.layers.map((L) => ({ ...L, data: bytesToBase64(L.data) })),
  };
}
function unpackPaintState(p) {
  return {
    ...p, mask: base64ToBytes(p.mask),
    layers: p.layers.map((L) => ({ ...L, data: base64ToBytes(L.data) })),
  };
}

/**
 * Builds the "project" file: the paint layers plus the tool state that paint.serialize() does not
 * cover (style/finish/decal/mirror/windows - see main.js's `state` object - and the UV layout).
 */
export async function buildProjectBlob(paint, extra) {
  const envelope = { v: 1, paint: packPaintState(await paint.serialize()), extra };
  return new Blob([JSON.stringify(envelope)], { type: 'application/json' });
}

/** Reverses buildProjectBlob: returns { paint, extra } ready for paint.restoreState(paint). */
export async function readProjectBlob(blob) {
  const envelope = JSON.parse(await blob.text());
  return { paint: unpackPaintState(envelope.paint), extra: envelope.extra || {} };
}

/** Uploads a livery. `mesh` (Blob, optional) is only sent when the car came from the user's own game files. */
export async function shareLivery({ game, carId, carName, uvSet, title, description, isPublic, projectBlob, thumbBlob, meshBlob }) {
  if (!hasAccount()) throw new Error(pt("m_388e98b4a5"));
  const form = new FormData();
  form.set('game', game); form.set('car_id', carId); form.set('car_name', carName || '');
  if (uvSet != null) form.set('uv_set', String(uvSet));
  form.set('title', title); form.set('description', description || ''); form.set('is_public', isPublic ? 'true' : 'false');
  form.set('project', projectBlob, 'project.bin');
  form.set('thumb', thumbBlob, 'thumb.png');
  if (meshBlob) form.set('mesh', meshBlob, 'mesh.glb');
  const r = await accountFetch(`${PITCREW_API}/liveries`, { method: 'POST', body: form });
  const j = await r.json();

  if (!r.ok || !j.success) throw new Error(j.error || r.statusText);
  return j;
}

export async function listLiveries({ page = 1, game, carId } = {}) {
  const q = new URLSearchParams({ page: String(page) });
  if (game) q.set('game', game);
  if (carId) q.set('car_id', carId);
  const r = await accountFetch(`${PITCREW_API}/liveries?${q}`);
  const j = await r.json();

  if (!r.ok || !j.success) throw new Error(j.error || r.statusText);
  return j;
}

/** One livery's card (as in the list), by id: public ones, or your own. */
export async function getLivery(id) {
  const r = await accountFetch(`${PITCREW_API}/liveries/${id}`);
  const j = await r.json();

  if (!r.ok || !j.success) throw new Error(j.error || r.statusText);
  return j.livery;
}

export async function myLiveries({ page = 1 } = {}) {
  const r = await accountFetch(`${PITCREW_API}/liveries/mine?page=${page}`);
  const j = await r.json();

  if (!r.ok || !j.success) throw new Error(j.error || r.statusText);
  return j;
}

export async function deleteLivery(id) {
  const r = await accountFetch(`${PITCREW_API}/liveries/${id}`, { method: 'DELETE' });
  const j = await r.json();

  if (!r.ok || !j.success) throw new Error(j.error || r.statusText);
}

/** Fetches and unpacks a shared livery's paint data, ready for paint.restoreState(). */
export async function fetchProject(id) {
  const r = await accountFetch(`${PITCREW_API}/liveries/${id}/project`);
  if (!r.ok) throw new Error(pt("m_ed03b6bb1b"));
  return readProjectBlob(await r.blob());
}

export function carMeshUrl(game, carId) {
  return `${PITCREW_API}/car-library/${game}/${carId}.glb`;
}

export async function carMeshExists(game, carId) {
  try {
    const r = await fetch(`${PITCREW_API}/car-library/${game}/${carId}/exists`);
    const j = await r.json();

    return !!j.exists;
  } catch { return false; }
}
