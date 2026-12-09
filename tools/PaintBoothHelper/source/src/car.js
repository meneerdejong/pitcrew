import { pt } from './i18n.js';
import * as THREE from 'three';
import { GLTFLoader } from 'three/examples/jsm/loaders/GLTFLoader.js';
import { computeBoundsTree, disposeBoundsTree, acceleratedRaycast } from 'three-mesh-bvh';

THREE.BufferGeometry.prototype.computeBoundsTree = computeBoundsTree;
THREE.BufferGeometry.prototype.disposeBoundsTree = disposeBoundsTree;
THREE.Mesh.prototype.raycast = acceleratedRaycast;

/** Per-car settings. Texture size / folder come from the AMS2 livery override docs and the PSD templates. */
export const CARS = {
  a110: { id: 'a110', name: 'Alpine A110 GT4 Evo', folder: 'alpine_a110_gt4_evo', texW: 4096, texH: 6144 },
};

/**
 * Livery alpha = AMS2's paint-FX mask (white = show paint, black = show carbon fibre). The map's alpha is therefore
 * used to blend a procedural carbon weave over the painted colour (both in the 3D car and in the 2D layout).
 */
export function carbonShaderPatch(shader) {
  shader.fragmentShader = shader.fragmentShader
    .replace('#include <common>', `#include <common>
      vec3 carbonWeave( vec2 uv ) {
        vec2 p = uv * vec2( 420.0, 630.0 );
        vec2 c = floor( p );
        vec2 f = fract( p );
        float twill = mod( c.x + c.y, 4.0 ) < 2.0 ? 1.0 : 0.0;
        float thread = 0.55 + 0.45 * ( twill > 0.5 ? f.x : f.y );
        return vec3( mix( 0.020, 0.075, twill ) * thread + 0.012 );
      }`)
    .replace('#include <map_fragment>', `
      #ifdef USE_MAP
        vec4 sampledDiffuseColor = texture2D( map, vMapUv );
        diffuseColor.rgb *= mix( sampledDiffuseColor.rgb, carbonWeave( vMapUv ), 1.0 - sampledDiffuseColor.a );
      #endif`);
}
const CARBON_KEY = () => 'livery-carbon-v1';

/** Window glass: clear where the livery texture is transparent, the livery colour where it has been painted (alpha = how much). */
const WINDOW_LIVERY = { value: 0 };     // 1 while the windows are being painted (and have room of their own in the livery texture)
export function windowShaderPatch(shader) {
  shader.uniforms.uShowLivery = WINDOW_LIVERY;
  shader.fragmentShader = shader.fragmentShader
    .replace('#include <common>', '#include <common>\n      uniform float uShowLivery;')
    .replace('#include <map_fragment>', `
      #ifdef USE_MAP
        vec4 sampledDiffuseColor = texture2D( map, vMapUv );
        float paintA = sampledDiffuseColor.a * uShowLivery;
        diffuseColor.rgb = mix( diffuseColor.rgb, sampledDiffuseColor.rgb, paintA );
        diffuseColor.a = mix( diffuseColor.a, 0.97, paintA );
      #endif`);
}
const WINDOW_KEY = () => 'livery-window-v1';

/** In-game "BASELIVERY" finishes and a rough look-alike for the 3D preview. */
export const FINISHES = {
  Default: { label: pt("m_742419b5eb"), metalness: 0.12, roughness: 0.34, clearcoat: 1.0, clearcoatRoughness: 0.06 },
  Matte: { label: pt("m_8c37becdeb"), metalness: 0.05, roughness: 0.85, clearcoat: 0.0, clearcoatRoughness: 0.5 },
  Chrome: { label: pt("m_218e75c7a9"), metalness: 1.0, roughness: 0.06, clearcoat: 0.0, clearcoatRoughness: 0.1 },
  GreenMetallic: { label: pt("m_aeb2243f13"), metalness: 0.65, roughness: 0.28, clearcoat: 1.0, clearcoatRoughness: 0.05 },
  RedMetallic: { label: pt("m_a9b3ea53ef"), metalness: 0.65, roughness: 0.28, clearcoat: 1.0, clearcoatRoughness: 0.05 },
  BlueMetallic: { label: pt("m_e9195ef864"), metalness: 0.65, roughness: 0.28, clearcoat: 1.0, clearcoatRoughness: 0.05 },
};

/** Any finish name the game defines -> the closest preview look. */
export function finishPreset(name) {
  if (FINISHES[name]) return FINISHES[name];
  if (/chrome/i.test(name)) return FINISHES.Chrome;
  if (/matte/i.test(name)) return FINISHES.Matte;
  if (/metallic/i.test(name)) return FINISHES.BlueMetallic;
  return FINISHES.Default;
}

/**
 * The finish preset to actually use for the 3D preview. AMS2 models are tuned against these clearcoat/metalness values
 * (verified: painted colour reads correctly). For the other games' meshes (AC, BeamNG, LMU has no 3D model) the same
 * clearcoat/metalness combination, under our lighting, renders the whole car as a washed-out silver sheen that hides
 * the actual paint colour entirely (found 27-09-2026, testing an Assetto Corsa car: UV layout showed the colour, the
 * 3D view stayed silver). A flatter, low-reflection look keeps the colour visible until that is understood properly.
 */
export function previewFinish(name, game) {
  const preset = finishPreset(name);
  if (!game || game === 'ams2') return preset;
  return { ...preset, metalness: 0, roughness: Math.max(preset.roughness, 0.6), clearcoat: 0, clearcoatRoughness: 0, envMapIntensity: 0.3 };
}

const isPaintMaterial = (name) => /PAINT/i.test(name);

const _uvStats = new WeakMap();   // uv attribute -> { geometry -> { inside, spread } }
function uvStats(geometry, attr) {
  let per = _uvStats.get(attr);
  if (!per) _uvStats.set(attr, (per = new WeakMap()));
  let s = per.get(geometry);
  if (s) return s;
  const idx = geometry.index, n = idx ? idx.count : attr.count;
  let inside = 0, tris = 0, minU = 9e9, maxU = -9e9, minV = 9e9, maxV = -9e9;
  for (let i = 0; i < n; i += 3) {
    let ok = true;
    for (let c = 0; c < 3; c++) {
      const v = idx ? idx.getX(i + c) : i + c, u = attr.getX(v), w = attr.getY(v);
      if (u < -0.02 || u > 1.02 || w < -0.02 || w > 1.02) ok = false;
      if (u < minU) minU = u; if (u > maxU) maxU = u; if (w < minV) minV = w; if (w > maxV) maxV = w;
    }
    tris++; if (ok) inside++;
  }
  s = { inside: tris ? inside / tris : 1, spread: Math.max(0, maxU - minU) * Math.max(0, maxV - minV) };
  per.set(geometry, s);
  return s;
}
/** Share of a mesh's triangles whose UV stays inside the 0..1 square, for the given UV attribute. */
const uvInsideFraction = (geometry, attr) => uvStats(geometry, attr).inside;
/** Area of the UV bounding box (a mesh squeezed into one point is no layout at all). */
const uvSpread = (geometry, attr) => uvStats(geometry, attr).spread;
const isWindowMaterial = (name) => /WINDOW/i.test(name);

export class Car {
  constructor(config) {
    this.config = config;
    this.root = new THREE.Group();
    this.allMeshes = [];       // everything the mouse can hit
    this.paintMeshes = [];     // meshes that show / receive the livery texture
    this.grid = null;
    this.finish = 'Default';
  }

  /** onProgress: the download's ProgressEvent (loaded / total bytes), for a model fetched by URL. */
  static async load(source, config, onProgress) {
    const car = new Car(config);
    const loader = new GLTFLoader();
    const gltf = typeof source === 'string' ? await loader.loadAsync(source, onProgress) : await loader.parseAsync(source, '');
    car.root.add(gltf.scene);
    car.root.updateMatrixWorld(true);
    gltf.scene.traverse((o) => {
      if (!o.isMesh) return;
      o.geometry.computeBoundsTree();
      o.frustumCulled = true;
      car.allMeshes.push(o);
      const mname = o.material?.name || '';
      o.userData.isWindow = isWindowMaterial(mname);
      o.userData.isCarbon = /CARBON/i.test(mname);
      o.userData.isPaint = isPaintMaterial(mname) && !o.userData.isWindow;
      const uvAll = ['uv', 'uv1', 'uv2', 'uv3'].map((n) => o.geometry.attributes[n]).filter(Boolean);   // the candidate livery layouts
      o.geometry.userData.uvAll = uvAll;
      car.uvCount = Math.max(car.uvCount || 0, uvAll.length);
      if (isPaintMaterial(mname) || isWindowMaterial(mname)) car.paintMeshes.push(o);
    });
    car.setUVSet(0);                       // best layout for every mesh, with the per-mesh fallback (see setUVSet)
    car.computeIslands();
    car.windowsLivery = car.windowsUseLivery();
    car.setPaintWindows(false);
    return car;
  }

  /**
   * A "panel" = a connected UV island: triangles that share vertices. Vertices are split at UV seams, so this matches
   * the shapes in the flat layout (hood, door, bumper ...). Gives every vertex an `aIsland` attribute for the paint shader
   * and every geometry a `userData.triIsland[triangle]` table for picking.
   */
  computeIslands() {
    let next = 0;
    const bySource = new Map();
    for (const m of this.allMeshes) {
      const key = m.geometry.attributes.position;
      if (!bySource.has(key)) bySource.set(key, []);
      bySource.get(key).push(m.geometry);
    }
    for (const [pos, geos] of bySource) {
      const n = pos.count;
      const parent = new Int32Array(n);
      for (let i = 0; i < n; i++) parent[i] = i;
      const find = (x) => { while (parent[x] !== x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; };
      const unite = (a, b) => { a = find(a); b = find(b); if (a !== b) parent[a] = b; };
      const tri = (g, i) => {
        const idx = g.index;
        return idx ? [idx.getX(i), idx.getX(i + 1), idx.getX(i + 2)] : [i, i + 1, i + 2];
      };
      const count = (g) => (g.index ? g.index.count : n);
      for (const g of geos) for (let i = 0; i < count(g); i += 3) { const [a, b, c] = tri(g, i); unite(a, b); unite(b, c); }
      const ids = new Map();
      const vIsland = new Float32Array(n).fill(-1);
      for (const g of geos) {
        const table = new Int32Array(count(g) / 3);
        for (let i = 0; i < count(g); i += 3) {
          const [a, b, c] = tri(g, i);
          const r = find(a);
          if (!ids.has(r)) ids.set(r, next++);
          const id = ids.get(r);
          table[i / 3] = id;
          vIsland[a] = vIsland[b] = vIsland[c] = id;
        }
        g.userData.triIsland = table;
      }
      const attr = new THREE.BufferAttribute(vIsland, 1);
      for (const g of geos) g.setAttribute('aIsland', attr);
    }
    this.islandCount = next;
  }

  /**
   * Switch which of the exported UV layouts is used for painting (0 = the app's best guess).
   * Per mesh, a layout is only used where it really stays inside the 0..1 square: some parts (a wing, a rear bumper) have
   * tiling or unrelated coordinates in the layout that suits the rest of the car, so they could not be painted. For those
   * the first other exported layout that does fit is used instead ("UV set fallback"). Returns the meshes that fell back.
   */
  setUVSet(k) {
    const fell = [];
    for (const m of this.allMeshes) {
      const all = m.geometry.userData.uvAll;
      if (!all || !all.length) continue;
      const want = Math.min(k, all.length - 1);
      let use = want;
      if (m.userData.isPaint && all.length > 1 && uvInsideFraction(m.geometry, all[want]) < 0.9) {
        let best = -1, bestFrac = 0.98;
        for (let j = 0; j < all.length; j++) {
          if (j === want) continue;
          const f = uvInsideFraction(m.geometry, all[j]);
          if (f >= bestFrac && uvSpread(m.geometry, all[j]) > 1e-4) { best = j; bestFrac = f; }
        }
        if (best >= 0) { use = best; fell.push(m.name || m.parent?.name || ''); }
      }
      m.geometry.setAttribute('uv', all[use]);
    }
    this.uvIndex = k;
    this.uvFallbacks = fell;
    return fell;
  }

  /**
   * Do the window meshes have room of their own in the livery texture? (A110: yes. A424: no, all its windows sample one small
   * corner of the texture that a body panel also uses, so painting "the windows" would change that panel.)
   */
  windowsUseLivery() {
    let minU = 9, maxU = -9, minV = 9, maxV = -9, n = 0, inR = 0;
    for (const m of this.paintMeshes) {
      if (!m.userData.isWindow) continue;
      const g = m.geometry, uv = g.attributes.uv, idx = g.index;
      if (!idx) continue;
      for (let i = 0; i < idx.count; i++) {
        const k = idx.getX(i), u = uv.getX(k), v = uv.getY(k);
        n++; if (u >= 0 && u <= 1 && v >= 0 && v <= 1) inR++;
        if (u < minU) minU = u; if (u > maxU) maxU = u; if (v < minV) minV = v; if (v > maxV) maxV = v;
      }
    }
    return n > 0 && inR / n > 0.8 && (maxU - minU) * (maxV - minV) > 0.1;
  }

  /** Per panel: triangle count, centroid and bounding box in world space (for finding a panel's mirror image). */
  _islandStats() {
    if (this._istats) return this._istats;
    const stats = new Map(), a = new THREE.Vector3(), b = new THREE.Vector3(), cc = new THREE.Vector3();
    for (const m of this.paintMeshes) {
      m.updateWorldMatrix(true, false);
      const g = m.geometry, pos = g.attributes.position, idx = g.index, table = g.userData.triIsland;
      if (!idx || !table) continue;
      for (let t = 0; t < idx.count; t += 3) {
        const id = table[t / 3];
        let s = stats.get(id);
        if (!s) { s = { n: 0, sum: new THREE.Vector3(), box: new THREE.Box3(), win: !!m.userData.isWindow }; stats.set(id, s); }
        a.fromBufferAttribute(pos, idx.getX(t)).applyMatrix4(m.matrixWorld);
        b.fromBufferAttribute(pos, idx.getX(t + 1)).applyMatrix4(m.matrixWorld);
        cc.fromBufferAttribute(pos, idx.getX(t + 2)).applyMatrix4(m.matrixWorld);
        s.n++; s.sum.add(a).add(b).add(cc); s.box.expandByPoint(a).expandByPoint(b).expandByPoint(cc);
      }
    }
    for (const s of stats.values()) s.c = s.sum.clone().multiplyScalar(1 / (3 * s.n));
    this._istats = stats; this._imirror = new Map();
    return stats;
  }

  /**
   * The panel that is the mirror image (across x = 0) of panel `id`: about the same size and triangle count, and centred where
   * this one's mirrored centre is. Returns the same id for a panel that is its own mirror image (on the centre line), or -1 when
   * nothing matches (an asymmetric part).
   */
  mirrorIsland(id) {
    const stats = this._islandStats();
    if (this._imirror.has(id)) return this._imirror.get(id);
    const s = stats.get(id);
    let result = -1;
    if (s) {
      const ext = s.box.getSize(new THREE.Vector3());
      const centreX = s.box.min.x + s.box.max.x;                                   // ~0 when the panel straddles the centre line
      if (Math.abs(s.c.x) < 0.05 + 0.06 * ext.x && Math.abs(centreX) < 0.06 + 0.15 * ext.x) result = id;    // straddles the centre line
      else {
        let bd = Infinity;
        const tol = 0.05 + 0.15 * Math.max(ext.x, ext.y, ext.z);
        for (const [oid, o] of stats) {
          if (oid === id || o.win !== s.win) continue;
          if (Math.abs(o.n - s.n) > Math.max(3, s.n * 0.15)) continue;
          const oe = o.box.getSize(new THREE.Vector3());
          if (Math.abs(oe.x - ext.x) > tol || Math.abs(oe.y - ext.y) > tol || Math.abs(oe.z - ext.z) > tol) continue;
          const d = Math.hypot(-s.c.x - o.c.x, s.c.y - o.c.y, s.c.z - o.c.z);
          if (d < bd) { bd = d; result = oid; }
        }
        if (bd > 0.05 + 0.3 * Math.max(ext.x, ext.y, ext.z)) result = -1;
      }
    }
    this._imirror.set(id, result);
    return result;
  }

  islandOf(mesh, faceIndex) {
    const t = mesh.geometry.userData.triIsland;
    return t && faceIndex != null ? t[faceIndex] : -1;
  }

  /** Windows can be switched in / out of painting; they are also skipped by picking when out. */
  setPaintWindows(on) {
    this.paintWindows = on;
    WINDOW_LIVERY.value = on && this.windowsLivery ? 1 : 0;              // glass stays clear in the preview unless it is being painted
    this.pickTargets = on ? this.allMeshes : this.allMeshes.filter((m) => !m.userData.isWindow);
  }

  /** Panel under a point on the surface (used to find the mirror-side panel): a short ray straight down onto it. */
  islandAtPoint(point, normal) {
    const rc = (this._rc ||= new THREE.Raycaster());
    rc.firstHitOnly = true;
    rc.near = 0; rc.far = 0.09;
    rc.set(point.clone().addScaledVector(normal, 0.04), normal.clone().negate());
    const set = new Set(this.paintMeshes);
    for (const h of rc.intersectObjects(this.pickTargets, false)) {
      if (set.has(h.object)) return this.islandOf(h.object, h.faceIndex);
    }
    return -1;
  }

  /** Give paint / glass meshes a material that displays the livery texture. */
  applyPaintTexture(texture) {
    for (const m of this.paintMeshes) {
      const name = m.material?.name || '';
      if (isWindowMaterial(name)) {
        m.material = new THREE.MeshPhysicalMaterial({
          name, map: texture, color: 0x8a97a3, transparent: true, opacity: 0.62,
          roughness: 0.05, metalness: 0.0, side: THREE.DoubleSide, depthWrite: false,
        });
        m.material.onBeforeCompile = windowShaderPatch;
        m.material.customProgramCacheKey = WINDOW_KEY;
        m.renderOrder = 2;
      } else {
        m.material = new THREE.MeshPhysicalMaterial({ name, map: texture, side: THREE.DoubleSide });
        if (m.userData.isCarbon) {                     // the mask only does something on carbon-material parts
          m.material.onBeforeCompile = carbonShaderPatch;
          m.material.customProgramCacheKey = CARBON_KEY;
        }
        Object.assign(m.material, previewFinish(this.finish, this.config?.game));
      }
    }
    for (const m of this.allMeshes) {
      if (this.paintMeshes.includes(m)) continue;
      const mat = m.material;
      if (mat && mat.isMeshStandardMaterial) { mat.roughness = 0.6; mat.metalness = 0.1; }
    }
  }

  /** A PNG-ready picture of the livery UV layout (panels filled by type + wireframe), for AI tools or an image editor. */
  uvTemplateCanvas(w, h) {
    const cv = document.createElement('canvas');
    cv.width = w; cv.height = h;
    const g = cv.getContext('2d');
    g.fillStyle = '#101216'; g.fillRect(0, 0, w, h);
    g.lineJoin = 'round';
    const tri = (geo, i, k) => { const idx = geo.index; return idx ? idx.getX(i + k) : i + k; };
    const walk = (fn) => {
      for (const m of this.paintMeshes) {
        const geo = m.geometry, uv = geo.attributes.uv, n = geo.index ? geo.index.count : uv.count;
        fn(m, geo, uv, n);
      }
    };
    walk((m, geo, uv, n) => {
      const col = m.userData.isWindow ? '#21486f' : m.userData.isCarbon ? '#54336f' : '#2f3542';
      g.fillStyle = col; g.strokeStyle = col; g.lineWidth = 1.5;
      g.beginPath();
      for (let i = 0; i < n; i += 3) {
        const a = tri(geo, i, 0), b = tri(geo, i, 1), c2 = tri(geo, i, 2);
        g.moveTo(uv.getX(a) * w, uv.getY(a) * h); g.lineTo(uv.getX(b) * w, uv.getY(b) * h); g.lineTo(uv.getX(c2) * w, uv.getY(c2) * h); g.closePath();
      }
      g.fill(); g.stroke();
    });
    g.strokeStyle = 'rgba(255,255,255,0.32)'; g.lineWidth = 1;
    g.beginPath();
    walk((m, geo, uv, n) => {
      for (let i = 0; i < n; i += 3) {
        const a = tri(geo, i, 0), b = tri(geo, i, 1), c2 = tri(geo, i, 2);
        g.moveTo(uv.getX(a) * w, uv.getY(a) * h); g.lineTo(uv.getX(b) * w, uv.getY(b) * h); g.lineTo(uv.getX(c2) * w, uv.getY(c2) * h); g.closePath();
      }
    });
    g.stroke();
    return cv;
  }

  /** Tint the carbon-capable parts while the Carbon tool is active, so it is clear where the mask works. */
  highlightCarbon(on) {
    for (const m of this.paintMeshes) {
      if (!m.userData.isCarbon || !m.material.emissive) continue;
      m.material.emissive.set(on ? 0x5a1a7a : 0x000000);
      m.material.emissiveIntensity = on ? 0.55 : 0;
    }
  }

  /** Preview one of the in-game finishes on the painted (not glass) surfaces. */
  applyFinish(name) {
    this.finish = name || 'Default';
    for (const m of this.paintMeshes) {
      if (m.userData.isWindow) continue;
      Object.assign(m.material, previewFinish(this.finish, this.config?.game));
      m.material.needsUpdate = true;
    }
  }

  get bounds() { return new THREE.Box3().setFromObject(this.root); }

  // ------------------------------------------------------------------ UV lookup (for painting in the 2D view)
  buildUVGrid(cellsX = 128, cellsY = 192) {
    const tris = [];
    const a = new THREE.Vector3(), b = new THREE.Vector3(), c = new THREE.Vector3();
    for (const mesh of this.paintMeshes) {
      const g = mesh.geometry;
      const pos = g.attributes.position, nrm = g.attributes.normal, uv = g.attributes.uv;
      const index = g.index;
      const count = index ? index.count : pos.count;
      const m = mesh.matrixWorld;
      const nm = new THREE.Matrix3().getNormalMatrix(m);
      for (let i = 0; i < count; i += 3) {
        const ia = index ? index.getX(i) : i, ib = index ? index.getX(i + 1) : i + 1, ic = index ? index.getX(i + 2) : i + 2;
        const t = { uv: [uv.getX(ia), uv.getY(ia), uv.getX(ib), uv.getY(ib), uv.getX(ic), uv.getY(ic)], p: [], n: [],
          island: g.userData.triIsland ? g.userData.triIsland[i / 3] : -1, win: !!mesh.userData.isWindow, carbon: !!mesh.userData.isCarbon };
        for (const k of [ia, ib, ic]) {
          a.fromBufferAttribute(pos, k).applyMatrix4(m);
          t.p.push(a.x, a.y, a.z);
          b.fromBufferAttribute(nrm, k).applyMatrix3(nm).normalize();
          t.n.push(b.x, b.y, b.z);
        }
        tris.push(t);
      }
    }
    const cells = new Array(cellsX * cellsY);
    for (let i = 0; i < tris.length; i++) {
      const t = tris[i].uv;
      const minU = Math.min(t[0], t[2], t[4]), maxU = Math.max(t[0], t[2], t[4]);
      const minV = Math.min(t[1], t[3], t[5]), maxV = Math.max(t[1], t[3], t[5]);
      if (maxU < 0 || minU > 1 || maxV < 0 || minV > 1) continue;
      const x0 = Math.max(0, Math.floor(minU * cellsX)), x1 = Math.min(cellsX - 1, Math.floor(maxU * cellsX));
      const y0 = Math.max(0, Math.floor(minV * cellsY)), y1 = Math.min(cellsY - 1, Math.floor(maxV * cellsY));
      for (let y = y0; y <= y1; y++) for (let x = x0; x <= x1; x++) (cells[y * cellsX + x] ||= []).push(i);
    }
    this.grid = { tris, cells, cellsX, cellsY };
  }

  /** UV (v top-down, like the texture) -> world position + normal on the car, or null. */
  surfaceAtUV(u, v, onlyCarbon = false) {
    const g = this.grid;
    if (!g || u < 0 || u > 1 || v < 0 || v > 1) return null;
    const cx = Math.min(g.cellsX - 1, Math.floor(u * g.cellsX)), cy = Math.min(g.cellsY - 1, Math.floor(v * g.cellsY));
    const list = g.cells[cy * g.cellsX + cx];
    if (!list) return null;
    for (const id of list) {
      const t = g.tris[id];
      if (t.win && !this.paintWindows) continue;
      if (onlyCarbon && !t.carbon) continue;
      const [u0, v0, u1, v1, u2, v2] = t.uv;
      const den = (v1 - v2) * (u0 - u2) + (u2 - u1) * (v0 - v2);
      if (Math.abs(den) < 1e-12) continue;
      const w0 = ((v1 - v2) * (u - u2) + (u2 - u1) * (v - v2)) / den;
      const w1 = ((v2 - v0) * (u - u2) + (u0 - u2) * (v - v2)) / den;
      const w2 = 1 - w0 - w1;
      const e = -1e-4;
      if (w0 < e || w1 < e || w2 < e) continue;
      const point = new THREE.Vector3(
        t.p[0] * w0 + t.p[3] * w1 + t.p[6] * w2, t.p[1] * w0 + t.p[4] * w1 + t.p[7] * w2, t.p[2] * w0 + t.p[5] * w1 + t.p[8] * w2);
      const normal = new THREE.Vector3(
        t.n[0] * w0 + t.n[3] * w1 + t.n[6] * w2, t.n[1] * w0 + t.n[4] * w1 + t.n[7] * w2, t.n[2] * w0 + t.n[5] * w1 + t.n[8] * w2).normalize();
      return { point, normal, island: t.island };
    }
    return null;
  }

  /** Wireframe of the livery UV layout, in 2D-view coordinates: x = u, y = (1 - v) * aspect. */
  buildWireframe(aspect) {
    const verts = [];
    for (const mesh of this.paintMeshes) {
      const g = mesh.geometry, uv = g.attributes.uv, index = g.index;
      const count = index ? index.count : uv.count;
      for (let i = 0; i < count; i += 3) {
        const idx = [0, 1, 2].map((k) => (index ? index.getX(i + k) : i + k));
        for (let k = 0; k < 3; k++) {
          const p = idx[k], q = idx[(k + 1) % 3];
          verts.push(uv.getX(p), (1 - uv.getY(p)) * aspect, 0, uv.getX(q), (1 - uv.getY(q)) * aspect, 0);
        }
      }
    }
    const geo = new THREE.BufferGeometry();
    geo.setAttribute('position', new THREE.Float32BufferAttribute(verts, 3));
    // "exclusion" blend: lines invert whatever paint is underneath, so they stay visible on white, black or any colour
    const mat = new THREE.LineBasicMaterial({
      color: 0xb4b4b4, depthTest: false, transparent: true,
      blending: THREE.CustomBlending, blendEquation: THREE.AddEquation,
      blendSrc: THREE.OneMinusDstColorFactor, blendDst: THREE.OneMinusSrcColorFactor,
    });
    return new THREE.LineSegments(geo, mat);
  }
}
