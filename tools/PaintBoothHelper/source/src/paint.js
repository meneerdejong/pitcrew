import * as THREE from 'three';
import { label, pt } from './i18n.js';

/*
 * GPU paint engine.
 *
 * The livery is a render target in UV space. To "paint on the car", we draw the car's mesh into that
 * target using each vertex's UV as its screen position, and in the fragment shader we decide how much paint a
 * pixel gets from its *3D world position* relative to the brush hit point. Doing it this way means:
 *   - strokes are continuous across separate UV islands / seams (a sphere in 3D, not a blob in UV space)
 *   - decals are projected onto the surface like a real sticker
 *   - the same stamp() call works from a mouse, the 2D view, or a VR controller ray.
 *
 * The RGB channels are the livery colour. The ALPHA channel is the "paint FX" mask that AMS2 reads from the body
 * texture: 1 (white) = show the painted colour, 0 (black) = show carbon fibre. Colour stamps never touch alpha and
 * carbon stamps never touch colour.
 *
 * After painting settles, "padding" extends every panel's colour a few pixels beyond its edge, so texture filtering
 * and the game's mipmaps do not pull in the empty background at seams.
 */

const PAINT_VERT = /* glsl */ `
  attribute float aIsland;
  attribute vec3 aStrip;        // (across, along, far) of the wrapped windscreen strip, see setStripCoords()
  varying vec3 vPos;
  varying vec3 vNrm;
  varying vec3 vStrip;
  flat varying float vIsland;
  void main() {
    vIsland = aIsland;
    vStrip = aStrip;
    vPos = (modelMatrix * vec4(position, 1.0)).xyz;
    vNrm = normalize(mat3(modelMatrix) * normal);
    gl_Position = vec4(uv * 2.0 - 1.0, 0.0, 1.0);
  }
`;

const PAINT_FRAG = /* glsl */ `
  precision highp float;
  uniform vec3 uHit;
  uniform vec3 uNormal;
  uniform vec3 uRight;
  uniform vec3 uUp;
  uniform vec3 uColor;
  uniform float uRadius;
  uniform float uHardness;
  uniform float uOpacity;
  uniform float uThickness;
  uniform vec2 uSize;
  uniform int uMode;            // 0 = round brush, 1 = decal, 2 = fill a whole panel, 3 = strip wrapped along the surface
  uniform float uWeave;         // 1 = paint a carbon-fibre weave (tinted by uColor) instead of a flat colour
  uniform float uCell;          // weave cell size in texels
  uniform float uIsland;        // >= 0: only paint the panel (UV island) with this id
  uniform sampler2D uDecal;
  uniform vec3 uColor2;         // second colour (colour shift)
  uniform int uStyle;           // 0 = plain colour, 1 = colour shift, 2 = pearl, 3 = chrome
  uniform int uShape;           // spray shape: 0 round, 1 square, 2 diamond, 3 wide bar, 4 tall bar, 5 star, 6 cross, 7 hexagon
  uniform int uEffect;          // spray effect: 0 soft, 1 grainy spray, 2 speckle dots, 3 splatter, 4 stripes
  uniform float uAmount;        // spray amount / density 0..1
  varying vec3 vPos;
  varying vec3 vNrm;
  varying vec3 vStrip;
  flat varying float vIsland;

  vec3 weaveColor(vec3 tint, vec2 fragXY, float cell) {
    vec2 q = fragXY / cell;
    vec2 c = floor(q);
    vec2 f = fract(q);
    float twill = mod(c.x + c.y, 4.0) < 2.0 ? 1.0 : 0.0;          // 2x2 twill
    float thread = 0.62 + 0.38 * (twill > 0.5 ? f.x : f.y);      // shading across each fibre bundle
    return tint * mix(0.55, 1.35, twill) * thread;
  }

  float hash13(vec3 p) {
    p = fract(p * 0.1031);
    p += dot(p, p.zyx + 31.32);
    return fract((p.x + p.y) * p.z);
  }

  // the "paint styles": the game has no such shaders, so these are painted looks that depend on where the surface is
  vec3 styleColor(vec3 c1, vec3 c2, vec3 P, vec3 N) {
    if (uStyle == 1) {                                             // colour shift: the colour drifts between two colours over the body
      float f = 0.5 + 0.5 * sin(dot(P, vec3(0.55, 0.75, 0.9)) * 2.0 + N.y * 1.5);
      return mix(c1, c2, smoothstep(0.1, 0.9, f));
    }
    if (uStyle == 2) {                                             // pearl: soft white sheen, a slight hue drift and fine sparkle
      float sheen = 0.5 + 0.5 * sin(dot(P, vec3(0.6, 0.5, 0.8)) * 3.0 + N.x * 2.0);
      vec3 tint = 0.5 + 0.5 * sin(sheen * 6.2832 + vec3(0.0, 2.1, 4.2));
      vec3 col = mix(c1, vec3(1.0), 0.22 * sheen);
      col = mix(col, col * tint * 1.5, 0.2);
      float sp = step(0.985, hash13(floor(P * 260.0)));
      return col + sp * 0.35;
    }
    if (uStyle == 3) {                                             // chrome: bright sky over a very dark ground, streaky reflections
      float t = N.y * 0.5 + 0.5 + (P.y - 0.55) * 0.75;             // higher and upward-facing parts reflect the sky
      float horizon = smoothstep(0.42, 0.58, t + 0.07 * sin(N.x * 5.0 + P.z * 2.0));
      float streak = 0.5 + 0.5 * sin(P.z * 7.0 + N.x * 5.0 + P.y * 3.0);
      float sky = mix(0.55, 1.0, clamp(t, 0.0, 1.0)) * (0.85 + 0.15 * streak);
      float ground = mix(0.004, 0.04, streak * streak);
      float refl = mix(ground, sky, horizon);
      refl += 0.5 * smoothstep(0.9, 0.98, sin(P.z * 4.0 + N.x * 3.0 + P.y * 2.0)) * horizon;   // bright reflection strips
      vec3 hue = c1 / max(max(c1.r, max(c1.g, c1.b)), 0.001);     // the colour's hue at full brightness
      return clamp(vec3(refl) * mix(vec3(1.0), hue, 0.5), 0.0, 1.0);
    }
    return c1;
  }

  // distance-like measure of the spray shape: 0 at the centre, 1 at the edge
  float shapeDist(vec2 p) {
    vec2 a = abs(p);
    if (uShape == 1) return max(a.x, a.y);
    if (uShape == 2) return a.x + a.y;
    if (uShape == 3) return max(a.x, a.y * 3.5);
    if (uShape == 4) return max(a.x * 3.5, a.y);
    if (uShape == 5) return length(p) / (0.45 + 0.55 * abs(cos(2.5 * atan(p.y, p.x))));
    if (uShape == 6) return min(max(a.x * 3.0, a.y), max(a.x, a.y * 3.0));
    if (uShape == 7) return max(a.x * 0.866 + a.y * 0.5, a.y);
    return length(p);
  }

  float sprayEffect(float a, vec3 P) {
    if (uEffect == 0) return a;
    float cell = max(uRadius / (uEffect == 2 ? 4.0 : 14.0), 0.0007);
    vec3 q = P / cell;
    if (uEffect == 1) return a * step(hash13(floor(q)), a * (0.35 + 1.4 * uAmount));            // grainy: thins out toward the edge
    if (uEffect == 2) {                                                                          // speckle: separate dots
      vec3 f = fract(q) - 0.5;
      float rad = 0.15 + 0.3 * hash13(floor(q) + 7.3);
      float dotA = 1.0 - smoothstep(rad - 0.08, rad, length(f));
      return dotA * step(hash13(floor(q)), uAmount * a * 1.6);
    }
    if (uEffect == 3) {                                                                          // splatter: a few big drops and fine dust
      vec3 q2 = P / (uRadius / 2.5);
      vec3 f2 = fract(q2) - 0.5;
      float h = hash13(floor(q2) + 3.1);
      float rad = 0.08 + 0.34 * h * h;
      float blob = (1.0 - smoothstep(rad - 0.05, rad, length(f2))) * step(hash13(floor(q2) + 11.7), uAmount * a * 1.3);
      float dust = a * step(hash13(floor(q)), a * uAmount * 0.5);
      return max(blob, dust);
    }
    return a * step(fract(dot(P, uRight) / (cell * 2.0)), 0.2 + 0.6 * uAmount);                // stripes
  }

  void main() {
    if (uIsland >= 0.0 && abs(vIsland - uIsland) > 0.5) discard;
    vec3 n = normalize(vNrm);
    vec3 rgb = uWeave > 0.5 ? weaveColor(uColor, gl_FragCoord.xy, uCell) : styleColor(uColor, uColor2, vPos, n);
    if (uMode == 2) { gl_FragColor = vec4(rgb, uOpacity); return; }
    vec3 d = vPos - uHit;
    float nd = dot(d, uNormal);
    vec4 col;
    if (uMode == 0) {
      if (dot(n, uNormal) < 0.05) discard;         // surface faces away (other side of a thin panel)
      if (length(d) > uRadius * 1.5) discard;
      if (abs(nd) > uRadius * 0.8) discard;        // too far off the brush plane
      float sd = shapeDist(vec2(dot(d, uRight), dot(d, uUp)) / uRadius);
      if (sd > 1.0) discard;
      float a = sprayEffect(1.0 - smoothstep(uHardness, 1.0, sd), vPos);
      col = vec4(rgb, a * uOpacity);
    } else if (uMode == 3) {
      if (dot(n, uNormal) < 0.1) discard;
      if (vStrip.z > 0.001) discard;                 // a triangle that reaches far from the strip: its coordinates are meaningless
      if (vStrip.x < 0.0 || vStrip.x > 1.0 || vStrip.y < 0.0 || vStrip.y > 1.0) discard;
      vec4 t = texture2D(uDecal, vec2(vStrip.x, 1.0 - vStrip.y));
      col = vec4(t.rgb, t.a * uOpacity);
    } else {
      if (dot(n, uNormal) < 0.3) discard;
      vec2 st = vec2(dot(d, uRight) / uSize.x, dot(d, uUp) / uSize.y) + 0.5;
      if (st.x < 0.0 || st.x > 1.0 || st.y < 0.0 || st.y > 1.0) discard;
      if (abs(nd) > uThickness) discard;
      vec4 t = texture2D(uDecal, vec2(st.x, 1.0 - st.y));
      col = vec4(t.rgb, t.a * uOpacity);
    }
    gl_FragColor = col;
  }
`;

const QUAD_VERT = /* glsl */ `
  varying vec2 vUv;
  void main() { vUv = uv; gl_Position = vec4(position.xy, 0.0, 1.0); }
`;
const COPY_FRAG = /* glsl */ `
  uniform sampler2D uTex;
  varying vec2 vUv;
  void main() { gl_FragColor = texture2D(uTex, vUv); }
`;

// coverage mask: every pixel that a panel's triangles touch
const MASK_VERT = /* glsl */ `void main() { gl_Position = vec4(uv * 2.0 - 1.0, 0.0, 1.0); }`;
const MASK_FRAG = /* glsl */ `void main() { gl_FragColor = vec4(1.0); }`;

// padding: colour in rgb, "covered" flag in alpha. Uncovered pixels next to covered ones copy their average.
const COMPOSE_FRAG = /* glsl */ `
  uniform sampler2D uColor;
  uniform sampler2D uMask;
  varying vec2 vUv;
  void main() { gl_FragColor = vec4(texture2D(uColor, vUv).rgb, texture2D(uMask, vUv).r); }
`;
const PAD_FRAG = /* glsl */ `
  uniform sampler2D uTex;
  uniform vec2 uTexel;
  varying vec2 vUv;
  void main() {
    vec4 c = texture2D(uTex, vUv);
    if (c.a > 0.5) { gl_FragColor = c; return; }
    vec3 sum = vec3(0.0);
    float n = 0.0;
    for (int j = -1; j <= 1; j++) {
      for (int i = -1; i <= 1; i++) {
        if (i == 0 && j == 0) continue;
        vec4 s = texture2D(uTex, vUv + vec2(float(i), float(j)) * uTexel);
        if (s.a > 0.5) { sum += s.rgb; n += 1.0; }
      }
    }
    gl_FragColor = n > 0.0 ? vec4(sum / n, 1.0) : c;
  }
`;
// padded colour + the original alpha (carbon mask)
const FINAL_FRAG = /* glsl */ `
  uniform sampler2D uPad;
  uniform sampler2D uOrig;
  varying vec2 vUv;
  void main() { gl_FragColor = vec4(texture2D(uPad, vUv).rgb, texture2D(uOrig, vUv).a); }
`;

function makeTarget(w, h) {
  const rt = new THREE.WebGLRenderTarget(w, h, {
    type: THREE.UnsignedByteType,
    format: THREE.RGBAFormat,
    depthBuffer: false,
    stencilBuffer: false,
    minFilter: THREE.LinearMipmapLinearFilter,
    magFilter: THREE.LinearFilter,
    generateMipmaps: true,
    colorSpace: THREE.SRGBColorSpace,
  });
  rt.texture.anisotropy = 8;
  return rt;
}

function makeWorkTarget(w, h, srgb = true) {
  return new THREE.WebGLRenderTarget(w, h, {
    type: THREE.UnsignedByteType, format: THREE.RGBAFormat, depthBuffer: false, stencilBuffer: false,
    minFilter: THREE.NearestFilter, magFilter: THREE.NearestFilter, generateMipmaps: false,
    ...(srgb ? { colorSpace: THREE.SRGBColorSpace } : {}),
  });
}

const sharedPaintBlend = {
  depthTest: false, depthWrite: false, side: THREE.DoubleSide, blending: THREE.CustomBlending, blendEquation: THREE.AddEquation,
};

// ---- layer compositing shaders --------------------------------------------------------------------------
// layers hold premultiplied colour + coverage alpha; the composite is opaque colour with the carbon mask in its alpha
const LAYER_FRAG = /* glsl */ `
  uniform sampler2D uTex;
  uniform float uOpacity;
  varying vec2 vUv;
  void main() { vec4 c = texture2D(uTex, vUv); gl_FragColor = vec4(c.rgb * uOpacity, c.a * uOpacity); }
`;
const MASKAPPLY_FRAG = /* glsl */ `
  uniform sampler2D uMask;
  varying vec2 vUv;
  void main() { gl_FragColor = vec4(0.0, 0.0, 0.0, texture2D(uMask, vUv).a); }
`;
const OPAQUE_FRAG = /* glsl */ `
  uniform sampler2D uTex;
  varying vec2 vUv;
  void main() { gl_FragColor = vec4(texture2D(uTex, vUv).rgb, 1.0); }
`;
const PREMULT_FRAG = /* glsl */ `
  uniform sampler2D uTex;
  varying vec2 vUv;
  void main() { vec4 c = texture2D(uTex, vUv); gl_FragColor = vec4(c.rgb * c.a, c.a); }
`;

// alpha of a picture pulled toward 1 in the target's alpha (used to make covered areas opaque again)
const COVERALPHA_FRAG = /* glsl */ `
  uniform sampler2D uTex;
  uniform float uOpacity;
  varying vec2 vUv;
  void main() { gl_FragColor = vec4(0.0, 0.0, 0.0, texture2D(uTex, vUv).a * uOpacity); }
`;

function makeLayerTarget(w, h) {
  return new THREE.WebGLRenderTarget(w, h, {
    type: THREE.UnsignedByteType, format: THREE.RGBAFormat, depthBuffer: false, stencilBuffer: false,
    minFilter: THREE.LinearFilter, magFilter: THREE.LinearFilter, generateMipmaps: false, colorSpace: THREE.SRGBColorSpace,
  });
}

async function gzip(bytes) {
  const cs = new CompressionStream('gzip');
  const w = cs.writable.getWriter(); w.write(bytes); w.close();
  return new Uint8Array(await new Response(cs.readable).arrayBuffer());
}
async function gunzip(bytes) {
  const ds = new DecompressionStream('gzip');
  const w = ds.writable.getWriter(); w.write(bytes); w.close();
  return new Uint8Array(await new Response(ds.readable).arrayBuffer());
}

export class PaintSystem {
  constructor(renderer) {
    this.renderer = renderer;
    this.width = 0;
    this.height = 0;
    this.rt = null;                       // the flattened livery (what the 3D car, the 2D view and the export use)
    this.layers = [];                     // bottom first; layers[0] is the opaque Base
    this.active = null;
    this.maskRT = null;                   // carbon mask (alpha channel), separate from the layers
    this.nextLayerId = 1;
    this.baseFlat = true;                 // the base is still a single flat colour
    this.maskUsed = false;                // some of the livery is transparent (the game's own paint / carbon shows through)
    this.onLayersChanged = null;
    this.baseColor = new THREE.Color(1, 1, 1);
    this.windowColor = new THREE.Color('#1a4fd0');   // what the windows get while they are painted
    this.windowsOn = false;                          // Paint windows ticked: the windows take this colour, otherwise they stay clear glass
    this.windowOpacity = 1;
    this.scene = new THREE.Scene();
    this.camera = new THREE.OrthographicCamera(-1, 1, 1, -1, 0, 1);
    this.paintMeshes = [];
    this.queue = [];
    this.mipsDirty = false;
    this.compositeDirty = true;
    this.revision = 0;
    this.undoStack = [];
    this.redoStack = [];
    this.pool = [];
    this.maxUndo = 10;
    this.padDirty = false;
    this.maskDirty = true;
    this.lastChange = 0;
    this._dirtyFull = false;   // true = the next composite() must redo the whole canvas (a layer/base-wide change, not a stamp)
    this._dirtyBox = null;     // pixel-space [x0,y0,x1,y1] of what a batch of stamps actually touched (see flush())
    this.pad = { a: null, b: null, out: null, mask: null };

    this.decalTexture = new THREE.DataTexture(new Uint8Array([255, 255, 255, 255]), 1, 1);
    this.decalTexture.needsUpdate = true;

    const uniforms = {
      uHit: { value: new THREE.Vector3() },
      uNormal: { value: new THREE.Vector3(0, 1, 0) },
      uRight: { value: new THREE.Vector3(1, 0, 0) },
      uUp: { value: new THREE.Vector3(0, 1, 0) },
      uColor: { value: new THREE.Color() },
      uRadius: { value: 0.1 },
      uHardness: { value: 0.3 },
      uOpacity: { value: 1 },
      uThickness: { value: 0.1 },
      uSize: { value: new THREE.Vector2(0.3, 0.3) },
      uMode: { value: 0 },
      uWeave: { value: 0 },
      uCell: { value: 4 },
      uIsland: { value: -1 },
      uDecal: { value: this.decalTexture },
      uColor2: { value: new THREE.Color(0, 0, 0) },
      uStyle: { value: 0 },
      uShape: { value: 0 },
      uEffect: { value: 0 },
      uAmount: { value: 0.6 },
    };
    const paintMat = (blend) => new THREE.ShaderMaterial({ vertexShader: PAINT_VERT, fragmentShader: PAINT_FRAG, uniforms, ...sharedPaintBlend, ...blend });
    // paint onto a layer: "over" on premultiplied colour + coverage alpha
    this.material = paintMat({
      blendSrc: THREE.SrcAlphaFactor, blendDst: THREE.OneMinusSrcAlphaFactor, blendSrcAlpha: THREE.OneFactor, blendDstAlpha: THREE.OneMinusSrcAlphaFactor,
    });
    // erase on a layer: remove colour and coverage where the brush is
    this.materialErase = paintMat({
      blendSrc: THREE.ZeroFactor, blendDst: THREE.OneMinusSrcAlphaFactor, blendSrcAlpha: THREE.ZeroFactor, blendDstAlpha: THREE.OneMinusSrcAlphaFactor,
    });
    // carbon mask: rgb left alone; alpha pulled toward 0 (reveal carbon) or toward 1 (cover with paint)
    this.materialReveal = paintMat({
      blendSrc: THREE.ZeroFactor, blendDst: THREE.OneFactor, blendSrcAlpha: THREE.ZeroFactor, blendDstAlpha: THREE.OneMinusSrcAlphaFactor,
    });
    this.materialCover = paintMat({
      blendSrc: THREE.ZeroFactor, blendDst: THREE.OneFactor, blendSrcAlpha: THREE.OneFactor, blendDstAlpha: THREE.OneMinusSrcAlphaFactor,
    });

    const quadMat = (frag, uniformsObj, blend = {}) => new THREE.ShaderMaterial({
      vertexShader: QUAD_VERT, fragmentShader: frag, uniforms: uniformsObj, depthTest: false, depthWrite: false, blending: THREE.NoBlending, ...blend,
    });
    this.copyMaterial = quadMat(COPY_FRAG, { uTex: { value: null } });
    this.opaqueCopyMaterial = quadMat(OPAQUE_FRAG, { uTex: { value: null } });
    this.premultMaterial = quadMat(PREMULT_FRAG, { uTex: { value: null } });
    this.composeMaterial = quadMat(COMPOSE_FRAG, { uColor: { value: null }, uMask: { value: null } });
    this.padMaterial = quadMat(PAD_FRAG, { uTex: { value: null }, uTexel: { value: new THREE.Vector2() } });
    this.finalMaterial = quadMat(FINAL_FRAG, { uPad: { value: null }, uOrig: { value: null } });
    this.layerMaterial = quadMat(LAYER_FRAG, { uTex: { value: null }, uOpacity: { value: 1 } }, {
      blending: THREE.CustomBlending, blendEquation: THREE.AddEquation,
      blendSrc: THREE.OneFactor, blendDst: THREE.OneMinusSrcAlphaFactor, blendSrcAlpha: THREE.OneFactor, blendDstAlpha: THREE.OneMinusSrcAlphaFactor,
    });
    // replaces only the alpha channel of the target with the alpha of the source (carbon mask in / out)
    this.alphaCopyMaterial = quadMat(MASKAPPLY_FRAG, { uMask: { value: null } }, {
      blending: THREE.CustomBlending, blendEquation: THREE.AddEquation,
      blendSrc: THREE.ZeroFactor, blendDst: THREE.OneFactor, blendSrcAlpha: THREE.OneFactor, blendDstAlpha: THREE.ZeroFactor,
    });
    // covers the mask (alpha -> opaque) wherever a picture has coverage
    this.coverAlphaMaterial = quadMat(COVERALPHA_FRAG, { uTex: { value: null }, uOpacity: { value: 1 } }, {
      blending: THREE.CustomBlending, blendEquation: THREE.AddEquation,
      blendSrc: THREE.ZeroFactor, blendDst: THREE.OneFactor, blendSrcAlpha: THREE.OneFactor, blendDstAlpha: THREE.OneMinusSrcAlphaFactor,
    });
    this.maskMaterial = new THREE.ShaderMaterial({
      vertexShader: MASK_VERT, fragmentShader: MASK_FRAG, depthTest: false, depthWrite: false, side: THREE.DoubleSide, blending: THREE.NoBlending,
    });

    this.copyScene = new THREE.Scene();
    this.copyQuad = new THREE.Mesh(new THREE.PlaneGeometry(2, 2), this.copyMaterial);
    this.copyQuad.frustumCulled = false;
    this.copyScene.add(this.copyQuad);
    this.emptyScene = new THREE.Scene();
  }

  get texture() { return this.rt.texture; }
  get activeIsBase() { return !!this.active && this.active.base; }

  /** box: pixel-space [x0,y0,x1,y1] this change actually touched, or omit/null for "everywhere" (a layer-wide change). */
  _changed(box = null) {
    this.mipsDirty = true;
    this.padDirty = true;
    this.compositeDirty = true;
    this.revision++;
    this.lastChange = performance.now();
    if (!box) this._dirtyFull = true;
    else if (!this._dirtyFull) {
      if (!this._dirtyBox) this._dirtyBox = box.slice();
      else {
        this._dirtyBox[0] = Math.min(this._dirtyBox[0], box[0]); this._dirtyBox[1] = Math.min(this._dirtyBox[1], box[1]);
        this._dirtyBox[2] = Math.max(this._dirtyBox[2], box[2]); this._dirtyBox[3] = Math.max(this._dirtyBox[3], box[3]);
      }
    }
  }
  _layersChanged() { if (this.onLayersChanged) this.onLayersChanged(); }

  _clear(rt, r, g, b, a) {
    const rd = this.renderer;
    const prevTarget = rd.getRenderTarget();
    const prevClear = rd.getClearColor(new THREE.Color());
    const prevAlpha = rd.getClearAlpha();
    rd.setRenderTarget(rt);
    rd.setClearColor(new THREE.Color(r, g, b), a);
    rd.clear(true, false, false);
    rd.setClearColor(prevClear, prevAlpha);
    rd.setRenderTarget(prevTarget);
  }

  _newLayer(name, base = false) {
    return { id: this.nextLayerId++, name, visible: true, opacity: 1, base, rt: makeLayerTarget(this.width, this.height) };
  }

  /** (Re)create the paint surface. Existing layers and the carbon mask are kept (scaled) when the size changes. */
  init(width, height) {
    const oldLayers = this.layers, oldMask = this.maskRT, oldRt = this.rt;
    this.width = width;
    this.height = height;
    this.maxUndo = width >= 4096 ? 4 : 10;
    this.rt = makeTarget(width, height);
    this.maskRT = makeLayerTarget(width, height);
    if (oldLayers.length) {
      for (const L of oldLayers) {
        const rt = makeLayerTarget(width, height);
        this._blit(L.rt.texture, rt);
        L.rt.dispose(); L.rt = rt;
      }
      this._blit(oldMask.texture, this.maskRT);
      oldMask.dispose();
    } else {
      const base = this._newLayer(label('Base'), true);
      this.layers = [base];
      this.active = base;
      this._clear(base.rt, this.baseColor.r, this.baseColor.g, this.baseColor.b, 1);
      this._clear(this.maskRT, 0, 0, 0, 1);              // alpha 1 = show the paint everywhere
    }
    if (oldRt) oldRt.dispose();
    for (const e of [...this.undoStack, ...this.redoStack]) { e.snap.dispose(); if (e.snap2) e.snap2.dispose(); }
    for (const rt of this.pool) rt.dispose();
    this.pool = []; this.undoStack = []; this.redoStack = [];
    this._disposePad();
    this.maskDirty = true;
    this.padDirty = true;
    this.compositeDirty = true;
    this.composite();
    this._refreshMips();
    this._layersChanged();
    return this.rt.texture;
  }

  _disposePad() {
    for (const k of Object.keys(this.pad)) { if (this.pad[k]) this.pad[k].dispose(); this.pad[k] = null; }
  }

  /** Drop the current livery entirely (used when switching to a different car). */
  reset() {
    for (const L of this.layers) L.rt.dispose();
    if (this.maskRT) this.maskRT.dispose();
    if (this.rt) this.rt.dispose();
    for (const e of [...this.undoStack, ...this.redoStack]) { e.snap.dispose(); if (e.snap2) e.snap2.dispose(); }
    for (const rt of this.pool) rt.dispose();
    this._disposePad();
    this.layers = []; this.active = null; this.maskRT = null; this.rt = null;
    this.pool = []; this.undoStack = []; this.redoStack = []; this.queue.length = 0;
    this.maskDirty = true; this.baseFlat = true;
    this._layersChanged();
  }

  /** The colour of the finished paint at (u, v) as '#rrggbb' (the pipette), or null before there is paint. */
  sampleHex(u, v) {
    if (!this.rt) return null;
    if (this.compositeDirty) this.composite();
    const x = Math.min(this.width - 1, Math.max(0, Math.floor(u * this.width)));
    const y = Math.min(this.height - 1, Math.max(0, Math.floor(v * this.height)));
    const buf = new Uint8Array(4);
    this.renderer.readRenderTargetPixels(this.rt, x, y, 1, 1, buf);
    return '#' + [buf[0], buf[1], buf[2]].map((c) => c.toString(16).padStart(2, '0')).join('');
  }

  /** meshes: Three meshes whose geometry has the livery UVs in `uv`. */
  setPaintMeshes(meshes) {
    for (const m of this.paintMeshes) { this.scene.remove(m); m.geometry.dispose(); }
    this.paintMeshes = [];
    const v = new THREE.Vector3();
    for (const src of meshes) {
      src.updateWorldMatrix(true, false);
      const g = src.geometry, table = g.userData.triIsland, srcIndex = g.index, pos = g.attributes.position;
      const triCount = table ? table.length : (srcIndex ? srcIndex.count : pos.count) / 3;
      // split into one small mesh per panel (UV island): a stamp then only draws the panels it can reach
      const byIsland = new Map();
      for (let t = 0; t < triCount; t++) {
        const id = table ? table[t] : -1;
        let arr = byIsland.get(id);
        if (!arr) byIsland.set(id, (arr = []));
        if (srcIndex) arr.push(srcIndex.getX(3 * t), srcIndex.getX(3 * t + 1), srcIndex.getX(3 * t + 2));
        else arr.push(3 * t, 3 * t + 1, 3 * t + 2);
      }
      const uv = g.attributes.uv;
      for (const [id, arr] of byIsland) {
        const geo = new THREE.BufferGeometry();
        for (const name of Object.keys(g.attributes)) geo.setAttribute(name, g.attributes[name]);
        geo.setIndex(new THREE.BufferAttribute(new Uint32Array(arr), 1));
        const box = new THREE.Box3();
        for (const i of arr) box.expandByPoint(v.fromBufferAttribute(pos, i).applyMatrix4(src.matrixWorld));
        // this panel's footprint in the texture, in pixels - so a stamp only has to recomposite the area it can actually reach
        let uMin = Infinity, uMax = -Infinity, vMin = Infinity, vMax = -Infinity;
        for (const i of arr) { const u = uv.getX(i), w = uv.getY(i); if (u < uMin) uMin = u; if (u > uMax) uMax = u; if (w < vMin) vMin = w; if (w > vMax) vMax = w; }
        const m = new THREE.Mesh(geo, this.material);
        m.matrixAutoUpdate = false;
        m.matrix.copy(src.matrixWorld);
        m.matrixWorld.copy(src.matrixWorld);
        m.frustumCulled = false;
        m.userData = { isWindow: !!src.userData.isWindow, island: id, box, enabled: true,
          uvBox: [uMin, vMin, uMax, vMax],   // normalised (0..1): stays correct across a resolution change, unlike pixels
          carbon: /CARBON/i.test((src.material && src.material.name) || '') };   // only carbon-material parts show the mask
        this.scene.add(m);
        this.paintMeshes.push(m);
      }
    }
    this.maskDirty = true;
    this.padDirty = true;
  }

  /** Window meshes only take paint when enabled. */
  setWindowsEnabled(on) {
    for (const m of this.paintMeshes) { m.userData.enabled = !m.userData.isWindow || on; m.visible = m.userData.enabled; }
  }

  /** Show only the panels a stamp can touch (its 3D reach), so painting stays cheap. */
  _cullFor(s) {
    if (s.windowsOnly) { for (const m of this.paintMeshes) m.visible = !!m.userData.isWindow; return; }
    let reach = s.radius ?? 0.1;
    if (s.mode === 'decal' || s.mode === 'strip') reach = (s.size ? Math.hypot(s.size.x, s.size.y) / 2 : reach) + (s.thickness ?? 0.1);
    else if (s.mode === 'fillIsland') reach = Infinity;
    const island = s.island ?? -1;
    for (const m of this.paintMeshes) {
      const d = m.userData;
      m.visible = d.enabled && (s.mode !== 'strip' || !d.isWindow) && (!s.carbonOnly || d.carbon) && (island < 0 || d.island === island) && (reach === Infinity || d.box.distanceToPoint(s.hit) <= reach);
    }
  }

  /**
   * Per-vertex (s, t) coordinates for a 'strip' stamp: fn(worldPosition: Vector3, out: [s, t, far]) fills them in (0..1 = inside
   * the strip). The picture is then wrapped along the surface instead of being projected flat, so it follows curved glass.
   * Returns how many vertices fall inside the strip.
   */
  setStripCoords(fn) {
    const cache = new Map();
    const v = new THREE.Vector3(), out = [0, 0, 0];
    let inside = 0;
    for (const m of this.paintMeshes) {
      const pos = m.geometry.attributes.position;
      let attr = cache.get(pos);
      if (!attr) {
        const arr = new Float32Array(pos.count * 3);
        for (let i = 0; i < pos.count; i++) {
          v.fromBufferAttribute(pos, i).applyMatrix4(m.matrixWorld);
          fn(v, out);
          arr[3 * i] = out[0]; arr[3 * i + 1] = out[1]; arr[3 * i + 2] = out[2] || 0;
          if (out[0] >= 0 && out[0] <= 1 && out[1] >= 0 && out[1] <= 1) inside++;
        }
        attr = new THREE.BufferAttribute(arr, 3);
        cache.set(pos, attr);
      }
      m.geometry.setAttribute('aStrip', attr);
    }
    return inside;
  }

  setDecalImage(image) {
    const tex = new THREE.Texture(image);
    tex.colorSpace = THREE.SRGBColorSpace;
    tex.flipY = false;
    tex.generateMipmaps = true;
    tex.minFilter = THREE.LinearMipmapLinearFilter;
    tex.needsUpdate = true;
    this.decalTexture.dispose();
    this.decalTexture = tex;
    this.material.uniforms.uDecal.value = tex;
    return image.width / image.height;
  }

  // ---- layers -------------------------------------------------------------------------------------------
  layerById(id) { return this.layers.find((l) => l.id === id) || null; }

  setActive(id) {
    this.flush();
    const l = this.layerById(id);
    if (l) { this.active = l; this._layersChanged(); }
  }

  addLayer(name = null) {
    this.flush();
    const L = this._newLayer(name || pt('layerNumber', { number: this.nextLayerId - 1 }));
    this._clear(L.rt, 0, 0, 0, 0);
    const i = this.layers.indexOf(this.active);
    this.layers.splice(i + 1, 0, L);
    this.active = L;
    this._changed(); this._layersChanged();
    return L;
  }

  deleteLayer(id) {
    const L = this.layerById(id);
    if (!L || L.base) return false;
    this.flush();
    const i = this.layers.indexOf(L);
    this.layers.splice(i, 1);
    if (this.active === L) this.active = this.layers[Math.min(i, this.layers.length - 1)];
    for (const stack of [this.undoStack, this.redoStack]) {
      for (let k = stack.length - 1; k >= 0; k--) if (stack[k].layerId === id) { this._release(stack[k]); stack.splice(k, 1); }
    }
    L.rt.dispose();
    this._changed(); this._layersChanged();
    return true;
  }

  /** dir: +1 = up (toward the top of the stack), -1 = down. The Base always stays at the bottom. */
  moveLayer(id, dir) {
    const L = this.layerById(id);
    if (!L || L.base) return;
    const i = this.layers.indexOf(L), j = i + dir;
    if (j < 1 || j >= this.layers.length) return;
    this.flush();
    [this.layers[i], this.layers[j]] = [this.layers[j], this.layers[i]];
    this._changed(); this._layersChanged();
  }

  setLayerVisible(id, v) { const L = this.layerById(id); if (L && !L.base) { L.visible = !!v; this._changed(); this._layersChanged(); } }
  setLayerOpacity(id, o) { const L = this.layerById(id); if (L && !L.base) { L.opacity = Math.min(1, Math.max(0, o)); this._changed(); } }
  renameLayer(id, name) { const L = this.layerById(id); if (L && name) { L.name = name; this._layersChanged(); } }

  /** Merge a layer into the one below it. */
  mergeDown(id) {
    const L = this.layerById(id);
    if (!L || L.base) return false;
    this.flush();
    const i = this.layers.indexOf(L), below = this.layers[i - 1];
    const r = this.renderer, prev = r.getRenderTarget(), prevAuto = r.autoClear;
    r.autoClear = false;
    this.layerMaterial.uniforms.uTex.value = L.rt.texture;
    this.layerMaterial.uniforms.uOpacity.value = L.opacity;
    this._drawQuad(this.layerMaterial, below.rt);
    r.autoClear = prevAuto; r.setRenderTarget(prev);
    this.deleteLayer(id);
    this.active = below;
    this._changed(); this._layersChanged();
    return true;
  }

  // ---- filling / images ---------------------------------------------------------------------------------
  /** Fill the active layer with a solid colour. */
  fill(color) {
    this.flush();
    this._clear(this.active.rt, color.r, color.g, color.b, 1);
    this._clear(this.maskRT, 0, 0, 0, 1);                       // a solid fill is opaque
    if (this.active.base) { this.baseFlat = true; this.applyWindowColor(); }
    this._changed();
  }

  /** Empty the active layer (the Base goes back to its flat colour). */
  clearActiveLayer() {
    this.flush();
    if (this.active.base) { this._clear(this.active.rt, this.baseColor.r, this.baseColor.g, this.baseColor.b, 1); this._clear(this.maskRT, 0, 0, 0, 1); this.baseFlat = true; this.applyWindowColor(); }
    else this._clear(this.active.rt, 0, 0, 0, 0);
    this._changed();
  }

  /** Change the flat base colour (ignored while the base is a picture). Returns false if the base is not flat. */
  setBaseColor(hex) {
    this.baseColor.set(hex);
    if (!this.baseFlat) return false;
    this._clear(this.layers[0].rt, this.baseColor.r, this.baseColor.g, this.baseColor.b, 1);
    this.applyWindowColor();
    this._changed();
    return true;
  }

  /** Colour the windows get while Paint windows is on. */
  setWindowColor(hex) {
    this.windowColor.set(hex);
    if (this.windowsOn) this.applyWindowColor(true);
  }
  setWindowOpacity(o) {
    this.windowOpacity = Math.min(1, Math.max(0.05, o));
    if (this.windowsOn) this.applyWindowColor(true);
  }
  /** Paint windows ticked / unticked: unticked returns the glass to clear (unless the base is a picture with its own windows). */
  setWindowsPainted(on) {
    this.windowsOn = on;
    if (!on && this.baseFlat) this.applyWindowColor(true);
  }

  /**
   * The window areas of the Base: clear glass (transparent) while Paint windows is off; with it on, the window colour at the
   * window opacity. Fills and base changes leave painted windows alone (force = the user just changed the window settings).
   */
  applyWindowColor(force = false) {
    if (!this.paintMeshes.length || !this.layers.length) return;
    if (this.windowsOn && !force) return;
    const one = { mode: 'fillIsland', island: -1, hit: new THREE.Vector3(), normal: new THREE.Vector3(0, 1, 0), opacity: 1, windowsOnly: true };
    // Glass that is not painted only needs to be transparent. Its RGB must then match the base colour: on cars whose glass shares texture space
    // with body panels (A110: the engine cover, roof and nose) the window colour would otherwise show up as blue patches on those panels.
    this.queue.push({ ...one, color: this.windowsOn ? this.windowColor : this.baseColor, target: 'base' });
    this.queue.push({ ...one, color: new THREE.Color(1, 1, 1), fx: 'reveal' });                  // clear glass first
    if (this.windowsOn) this.queue.push({ ...one, color: new THREE.Color(1, 1, 1), fx: 'cover', opacity: this.windowOpacity });
    this.flush();
    this._changed();
  }

  _imageTexture(image) {
    const tex = new THREE.Texture(image);
    tex.colorSpace = THREE.SRGBColorSpace;
    tex.flipY = false;
    tex.needsUpdate = true;
    return tex;
  }

  /** Use a picture as the opaque Base. Its alpha channel (if any) becomes the carbon mask. */
  setBaseImage(image) {
    this.flush();
    const tex = this._imageTexture(image);
    const r = this.renderer, prev = r.getRenderTarget(), prevAuto = r.autoClear;
    r.autoClear = false;
    this.opaqueCopyMaterial.uniforms.uTex.value = tex;
    this._drawQuad(this.opaqueCopyMaterial, this.layers[0].rt);
    this.alphaCopyMaterial.uniforms.uMask.value = tex;
    this._clear(this.maskRT, 0, 0, 0, 1);
    this._drawQuad(this.alphaCopyMaterial, this.maskRT);
    r.autoClear = prevAuto; r.setRenderTarget(prev);
    tex.dispose();
    this.baseFlat = false;
    this.maskUsed = this._hasTransparency(image);
    this._changed();
  }

  /** Does a picture have transparent parts? (checked on a small copy) */
  _hasTransparency(image) {
    const c = document.createElement('canvas'); c.width = 256; c.height = 256;
    const g = c.getContext('2d', { willReadFrequently: true });
    g.drawImage(image, 0, 0, 256, 256);
    const d = g.getImageData(0, 0, 256, 256).data;
    for (let i = 3; i < d.length; i += 4) if (d[i] < 250) return true;
    return false;
  }
  loadImage(image) { this.setBaseImage(image); }

  /** A new layer from a picture (transparent parts stay transparent). */
  addImageLayer(image, name = label('Image')) {
    const L = this.addLayer(name);
    const tex = this._imageTexture(image);
    const r = this.renderer, prev = r.getRenderTarget(), prevAuto = r.autoClear;
    r.autoClear = false;
    this.premultMaterial.uniforms.uTex.value = tex;
    this._drawQuad(this.premultMaterial, L.rt);
    if (this.maskUsed) { this.coverAlphaMaterial.uniforms.uTex.value = tex; this.coverAlphaMaterial.uniforms.uOpacity.value = 1; this._drawQuad(this.coverAlphaMaterial, this.maskRT); }
    r.autoClear = prevAuto; r.setRenderTarget(prev);
    tex.dispose();
    this._changed();
    return L;
  }

  // ---- stamps -------------------------------------------------------------------------------------------
  /**
   * stamp = { mode: 'brush'|'decal'|'fillIsland', hit: Vector3, normal: Vector3, right?: Vector3, up?: Vector3,
   *           color: THREE.Color (linear), radius, hardness(0..1), opacity(0..1), size?: Vector2, thickness?, island?,
   *           fx?: 'reveal' | 'cover'   (paint the carbon mask instead of the active layer), erase?: true }
   */
  queueStamp(stamp) { this.queue.push(stamp); }

  flush() {
    if (!this.queue.length) return false;
    const r = this.renderer;
    const prevTarget = r.getRenderTarget();
    const prevAuto = r.autoClear;
    r.autoClear = false;
    const u = this.material.uniforms;
    let uMin = Infinity, vMin = Infinity, uMax = -Infinity, vMax = -Infinity;
    for (const s of this.queue) {
      u.uMode.value = s.mode === 'decal' ? 1 : s.mode === 'fillIsland' ? 2 : s.mode === 'strip' ? 3 : 0;
      u.uIsland.value = s.island ?? -1;
      u.uWeave.value = s.weave ? 1 : 0;
      u.uCell.value = Math.max(3, this.width / 512);
      u.uHit.value.copy(s.hit);
      u.uNormal.value.copy(s.normal);
      if (s.right) u.uRight.value.copy(s.right);
      if (s.up) u.uUp.value.copy(s.up);
      u.uColor.value.copy(s.color);
      u.uColor2.value.copy(s.color2 || s.color);
      u.uStyle.value = s.style || 0;
      u.uShape.value = s.shape || 0;
      u.uEffect.value = s.effect || 0;
      u.uAmount.value = s.amount ?? 0.6;
      u.uRadius.value = s.radius ?? 0.1;
      u.uHardness.value = s.hardness ?? 1;
      u.uOpacity.value = s.opacity;
      if (s.size) u.uSize.value.copy(s.size);
      u.uThickness.value = s.thickness ?? s.radius ?? 0.1;
      this._cullFor(s);
      for (const m of this.paintMeshes) {
        if (!m.visible) continue;
        const b = m.userData.uvBox;
        if (b[0] < uMin) uMin = b[0]; if (b[1] < vMin) vMin = b[1]; if (b[2] > uMax) uMax = b[2]; if (b[3] > vMax) vMax = b[3];
      }
      r.setRenderTarget(s.fx ? this.maskRT : s.target === 'base' ? this.layers[0].rt : this.active.rt);
      this.scene.overrideMaterial = s.fx === 'reveal' ? this.materialReveal : s.fx === 'cover' ? this.materialCover
        : s.erase ? this.materialErase : null;
      r.render(this.scene, this.camera);
      if (s.fx === 'reveal') this.maskUsed = true;
      else if (!s.fx && !s.erase && !s.windowsOnly && this.maskUsed) {                 // your colour replaces the game's paint here
        r.setRenderTarget(this.maskRT);
        this.scene.overrideMaterial = this.materialCover;
        r.render(this.scene, this.camera);
      }
    }
    this.scene.overrideMaterial = null;
    for (const m of this.paintMeshes) m.visible = m.userData.enabled;
    this.queue.length = 0;
    r.autoClear = prevAuto;
    r.setRenderTarget(prevTarget);
    // pixels, with a small margin: brush softness/spray can spill a couple of texels past a panel's exact UV edge
    const box = uMax > uMin ? [
      Math.max(0, Math.floor(uMin * this.width) - 2), Math.max(0, Math.floor(vMin * this.height) - 2),
      Math.min(this.width, Math.ceil(uMax * this.width) + 2), Math.min(this.height, Math.ceil(vMax * this.height) + 2),
    ] : null;
    this._changed(box);
    return true;
  }

  /** call once per frame */
  update() {
    const painted = this.flush();
    if (this.compositeDirty) this.composite();
    const settled = !this.queue.length && performance.now() - this.lastChange > 150;
    // generateMipmap() always processes the whole texture (there is no scissored/partial version) - like padding,
    // it only needs to happen once painting settles, not on every frame of an active stroke.
    if (this.mipsDirty && settled) this._refreshMips();
    if (this.padDirty && !this.queue.length && performance.now() - this.lastChange > 200) this.runPadding();
    return painted;
  }

  /**
   * Flatten the layers (bottom to top) into the livery texture; the carbon mask goes into its alpha.
   * A stamp only touches the panels it can reach (flush()), so most frames only need to redo that small
   * area instead of the whole 4096x4096 canvas - a real cost on a mobile/VR GPU with N layers redrawn full-screen
   * on every frame you are actively painting. `this._dirtyBox` (from flush()) scissors the work down to that area;
   * anything that changes a whole layer at once (fill, visibility, opacity, a new base picture, ...) calls
   * _changed() with no box, which falls back to the full canvas here - correct, just not narrowed.
   */
  composite() {
    if (!this.rt) return;
    const r = this.renderer;
    const prev = r.getRenderTarget(), prevAuto = r.autoClear;
    const prevClear = r.getClearColor(new THREE.Color()), prevAlpha = r.getClearAlpha();
    const scoped = !this._dirtyFull && this._dirtyBox;
    r.autoClear = false;
    if (scoped) {
      const [x0, y0, x1, y1] = this._dirtyBox;                 // pixels, top-origin V (see setPaintMeshes)
      r.setScissorTest(true);
      r.setScissor(x0, this.height - y1, x1 - x0, y1 - y0);
    }
    this._dirtyFull = false; this._dirtyBox = null;
    r.setRenderTarget(this.rt);
    r.setClearColor(0x000000, 0);
    r.clear(true, false, false);
    for (const L of this.layers) {
      if (!L.visible || L.opacity <= 0) continue;
      this.layerMaterial.uniforms.uTex.value = L.rt.texture;
      this.layerMaterial.uniforms.uOpacity.value = L.opacity;
      this._drawQuad(this.layerMaterial, this.rt);
    }
    this.alphaCopyMaterial.uniforms.uMask.value = this.maskRT.texture;
    this._drawQuad(this.alphaCopyMaterial, this.rt);
    r.setClearColor(prevClear, prevAlpha);
    r.autoClear = prevAuto;
    r.setRenderTarget(prev);
    this.compositeDirty = false;
    this.mipsDirty = true;
  }

  _refreshMips() {
    if (!this.rt) return;          // between reset() and the next car: nothing to refresh (this threw on every frame)
    const r = this.renderer;
    const prev = r.getRenderTarget();
    const prevAuto = r.autoClear;
    r.autoClear = false;
    r.setRenderTarget(this.rt);
    this.rt.texture.generateMipmaps = true;
    r.render(this.emptyScene, this.camera);   // three regenerates mipmaps at the end of a render into a target
    r.autoClear = prevAuto;
    r.setRenderTarget(prev);
    this.mipsDirty = false;
  }

  _drawQuad(material, target) {
    const r = this.renderer;
    this.copyQuad.material = material;
    r.setRenderTarget(target);
    r.render(this.copyScene, this.camera);
    this.copyQuad.material = this.copyMaterial;
  }

  _blit(srcTexture, dstTarget) {
    const r = this.renderer;
    const prev = r.getRenderTarget();
    const prevAuto = r.autoClear;
    r.autoClear = false;
    this.copyMaterial.uniforms.uTex.value = srcTexture;
    this._drawQuad(this.copyMaterial, dstTarget);
    r.autoClear = prevAuto;
    r.setRenderTarget(prev);
  }

  // ---- padding ------------------------------------------------------------------------------------------
  _buildMask() {
    const r = this.renderer;
    if (!this.pad.mask) this.pad.mask = makeWorkTarget(this.width, this.height, false);
    const prev = r.getRenderTarget();
    const prevAuto = r.autoClear;
    const prevClear = r.getClearColor(new THREE.Color());
    const prevAlpha = r.getClearAlpha();
    this.paintMeshes.forEach((m) => { m.visible = true; });      // windows share the texture, so they count too
    r.autoClear = true;
    r.setRenderTarget(this.pad.mask);
    r.setClearColor(0x000000, 1);
    this.scene.overrideMaterial = this.maskMaterial;
    r.render(this.scene, this.camera);
    this.scene.overrideMaterial = null;
    this.paintMeshes.forEach((m) => { m.visible = m.userData.enabled; });
    r.setClearColor(prevClear, prevAlpha);
    r.autoClear = prevAuto;
    r.setRenderTarget(prev);
    this.maskDirty = false;
  }

  /** Extend each panel's colour beyond its edge so seams do not show the empty background. Safe to call any time. */
  runPadding() {
    this.padDirty = false;
    if (!this.rt || !this.paintMeshes.length) return;
    if (this.compositeDirty) this.composite();
    const { width: w, height: h } = this;
    if (!this.pad.a) { this.pad.a = makeWorkTarget(w, h); this.pad.b = makeWorkTarget(w, h); this.pad.out = makeWorkTarget(w, h); }
    if (this.maskDirty || !this.pad.mask) this._buildMask();
    const r = this.renderer;
    const prev = r.getRenderTarget();
    const prevAuto = r.autoClear;
    r.autoClear = false;
    this.composeMaterial.uniforms.uColor.value = this.rt.texture;
    this.composeMaterial.uniforms.uMask.value = this.pad.mask.texture;
    this._drawQuad(this.composeMaterial, this.pad.a);
    this.padMaterial.uniforms.uTexel.value.set(1 / w, 1 / h);
    let src = this.pad.a, dst = this.pad.b;
    const passes = Math.max(4, Math.ceil(Math.max(w, h) / 256));     // ~ 8 px at 2048, 16 px at 4096
    for (let i = 0; i < passes; i++) {
      this.padMaterial.uniforms.uTex.value = src.texture;
      this._drawQuad(this.padMaterial, dst);
      [src, dst] = [dst, src];
    }
    this.finalMaterial.uniforms.uPad.value = src.texture;
    this.finalMaterial.uniforms.uOrig.value = this.rt.texture;
    this._drawQuad(this.finalMaterial, this.pad.out);
    this.copyMaterial.uniforms.uTex.value = this.pad.out.texture;
    this._drawQuad(this.copyMaterial, this.rt);
    r.autoClear = prevAuto;
    r.setRenderTarget(prev);
    this.mipsDirty = true;
  }

  // ---- undo / redo (per active layer, or the carbon mask) -----------------------------------------------
  _takeSnapshotTarget() {
    return this.pool.pop() || makeLayerTarget(this.width, this.height);
  }

  _entryTarget(e) { return e.kind === 'fx' ? this.maskRT : (this.layerById(e.layerId) || {}).rt || null; }

  /** Save the current state so the next stroke can be undone. kind: 'layer' (active layer) or 'fx' (carbon mask). */
  pushUndo(kind = 'layer') {
    this.flush();
    const target = kind === 'fx' ? this.maskRT : this.active.rt;
    const snap = this._takeSnapshotTarget();
    this._blit(target.texture, snap);
    const entry = { kind, layerId: this.active.id, snap };
    if (kind === 'layer' && this.maskUsed) { entry.snap2 = this._takeSnapshotTarget(); this._blit(this.maskRT.texture, entry.snap2); }   // painting also changes the mask
    this.undoStack.push(entry);
    if (this.undoStack.length > this.maxUndo) this._release(this.undoStack.shift());
    for (const e of this.redoStack.splice(0)) this._release(e);
  }

  _release(e) { this.pool.push(e.snap); if (e.snap2) this.pool.push(e.snap2); }

  _swap(from, to) {
    while (from.length) {
      const e = from.pop();
      const target = this._entryTarget(e);
      if (!target) { this._release(e); continue; }        // that layer no longer exists
      const other = this._takeSnapshotTarget();
      this._blit(target.texture, other);
      const moved = { kind: e.kind, layerId: e.layerId, snap: other };
      this._blit(e.snap.texture, target);
      if (e.snap2) {
        moved.snap2 = this._takeSnapshotTarget();
        this._blit(this.maskRT.texture, moved.snap2);
        this._blit(e.snap2.texture, this.maskRT);
      }
      to.push(moved);
      this._release(e);
      this._changed();
      return true;
    }
    return false;
  }
  undo() { this.flush(); return this._swap(this.undoStack, this.redoStack); }
  redo() { this.flush(); return this._swap(this.redoStack, this.undoStack); }

  // ---- readback for export / save -----------------------------------------------------------------------
  _ready() {
    this.flush();
    if (this.compositeDirty) this.composite();
    if (this.padDirty) this.runPadding();
  }

  /** Returns { data: Uint8Array RGBA (row 0 = top of the UV layout, sRGB-encoded), width, height }. Alpha = carbon mask. */
  readPixels() {
    this._ready();
    const buf = new Uint8Array(this.width * this.height * 4);
    this.renderer.readRenderTargetPixels(this.rt, 0, 0, this.width, this.height, buf);
    return { data: buf, width: this.width, height: this.height };
  }

  /** Same, resampled on the GPU to w x h (keeps the alpha channel exact, unlike a canvas resize). */
  readPixelsScaled(w, h) {
    if (w === this.width && h === this.height) return this.readPixels();
    this._ready();
    const tmp = makeWorkTarget(w, h);
    tmp.texture.magFilter = THREE.LinearFilter;
    this._blit(this.rt.texture, tmp);
    const buf = new Uint8Array(w * h * 4);
    this.renderer.readRenderTargetPixels(tmp, 0, 0, w, h, buf);
    tmp.dispose();
    return { data: buf, width: w, height: h };
  }

  /** Make the whole livery opaque: no game paint / carbon shows through anywhere. */
  makeOpaque() {
    this._clear(this.maskRT, 0, 0, 0, 1);
    this.maskUsed = false;
    this._changed();
  }

  /** Fraction (0..1) of the livery whose alpha is transparent (checked on a small copy of the mask). */
  transparentShare() {
    this._ready();
    const w = 256, h = 256, tmp = makeWorkTarget(w, h);
    tmp.texture.magFilter = THREE.LinearFilter;
    this._blit(this.rt.texture, tmp);
    const buf = new Uint8Array(w * h * 4);
    this.renderer.readRenderTargetPixels(tmp, 0, 0, w, h, buf);
    tmp.dispose();
    let n = 0, all = 0;
    for (let i = 3; i < buf.length; i += 4) { all++; if (buf[i] < 128) n++; }
    return n / all;
  }

  /** true if any part of the livery shows carbon (alpha < 255) */
  hasCarbon(data) {
    for (let i = 3; i < data.length; i += 4) if (data[i] < 250) return true;
    return false;
  }

  /** Lossless PNG of the flattened livery colours (top row = top of the UV layout). */
  async toPNGBlob() {
    const { data, width, height } = this.readPixels();
    const c = document.createElement('canvas');
    c.width = width; c.height = height;
    const opaque = new Uint8ClampedArray(data.length);
    opaque.set(data);
    for (let i = 3; i < opaque.length; i += 4) opaque[i] = 255;
    c.getContext('2d').putImageData(new ImageData(opaque, width, height), 0, 0);
    return new Promise((resolve) => c.toBlob(resolve, 'image/png'));
  }

  // ---- saving / restoring all layers (autosave) ---------------------------------------------------------
  _readTarget(rt) {
    const buf = new Uint8Array(this.width * this.height * 4);
    this.renderer.readRenderTargetPixels(rt, 0, 0, this.width, this.height, buf);
    return buf;
  }

  _upload(bytes, w, h, target, srgb) {
    const t = new THREE.DataTexture(bytes, w, h, THREE.RGBAFormat, THREE.UnsignedByteType);
    t.colorSpace = srgb ? THREE.SRGBColorSpace : THREE.NoColorSpace;
    t.minFilter = THREE.LinearFilter; t.magFilter = THREE.LinearFilter; t.generateMipmaps = false;
    t.needsUpdate = true;
    this._blit(t, target);
    t.dispose();
  }

  /** Everything needed to restore the livery: layer pixels (gzip), mask, order, names, opacity ... */
  async serialize() {
    this.flush();
    const layers = [];
    for (const L of this.layers) {
      layers.push({ id: L.id, name: L.name, visible: L.visible, opacity: L.opacity, base: L.base, data: await gzip(this._readTarget(L.rt)) });
    }
    return {
      v: 2, w: this.width, h: this.height, activeId: this.active.id, baseFlat: this.baseFlat, maskUsed: this.maskUsed,
      baseColor: [this.baseColor.r, this.baseColor.g, this.baseColor.b], mask: await gzip(this._readTarget(this.maskRT)), layers,
    };
  }

  async restoreState(st) {
    if (!st || st.v !== 2 || !st.layers || !st.layers.length) return false;
    this.flush();
    for (const L of this.layers) L.rt.dispose();
    const layers = [];
    for (const s of st.layers) {
      const L = { id: s.id, name: s.name, visible: s.visible, opacity: s.opacity, base: s.base, rt: makeLayerTarget(this.width, this.height) };
      this._upload(await gunzip(s.data), st.w, st.h, L.rt, true);
      layers.push(L);
    }
    this.layers = layers;
    this.nextLayerId = Math.max(...layers.map((l) => l.id)) + 1;
    this.active = this.layerById(st.activeId) || layers[layers.length - 1];
    this.baseFlat = !!st.baseFlat;
    if (st.baseColor) this.baseColor.setRGB(st.baseColor[0], st.baseColor[1], st.baseColor[2]);
    this._upload(await gunzip(st.mask), st.w, st.h, this.maskRT, false);
    for (const e of [...this.undoStack, ...this.redoStack]) this._release(e);
    this.undoStack = []; this.redoStack = [];
    this.maskUsed = st.maskUsed !== undefined ? !!st.maskUsed : true;
    this._changed(); this._layersChanged();
    return true;
  }
}
