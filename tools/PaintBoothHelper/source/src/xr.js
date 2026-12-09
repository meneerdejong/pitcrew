import { pt, label } from './i18n.js';
import * as THREE from 'three';
import { VRButton } from 'three/examples/jsm/webxr/VRButton.js';

/*
 * VR mode (WebXR, built for Quest 3 via Link / a PC headset, or the Quest browser over https).
 *
 *   Right trigger .......... paint (or stamp a decal) where the controller ray points
 *   Left trigger / any ..... click buttons on the tool panel that floats above the other controller
 *   Left thumbstick ........ walk around the car     Right thumbstick: left/right = turn, up/down = brush size
 *   A / B (right) .......... undo / redo              X (left) hide/show panel      Y (left) mirror on/off
 *
 * It reuses the exact same stamping code as the mouse (api.strokeTo etc.), so a stroke in VR and a stroke on the
 * desktop produce the same paint.
 */

const PALETTE = [
  '#ffffff', '#d9d9d9', '#8c8c8c', '#4d4d4d', '#1a1a1a', '#000000',
  '#ff1e1e', '#d0202a', '#8f0f1f', '#ff7a1a', '#ffb000', '#ffe600',
  '#b5e61d', '#22b14c', '#0a6b3a', '#00c8b4', '#00a2e8', '#1e6fe0',
  '#123a9c', '#0a1f5c', '#6a3fd0', '#a349a4', '#ff5fa2', '#7a4a2a',
  '#c8a26a', '#e8d9b5', '#00ff88', '#ccff00', '#ff00c8', '#ffd700',
];

const PW = 512, PH = 790;

class Panel {
  constructor(api) {
    this.api = api;
    this.canvas = document.createElement('canvas');
    this.canvas.width = PW; this.canvas.height = PH;
    this.ctx = this.canvas.getContext('2d');
    this.texture = new THREE.CanvasTexture(this.canvas);
    this.texture.colorSpace = THREE.SRGBColorSpace;
    this.mesh = new THREE.Mesh(
      new THREE.PlaneGeometry(0.30, 0.30 * PH / PW),
      new THREE.MeshBasicMaterial({ map: this.texture, transparent: true, side: THREE.DoubleSide, toneMapped: false }));
    this.mesh.renderOrder = 30;
    this.items = [];
    this.hover = null;
    this.dirty = true;
    this.drag = null;
    this._layout();
  }

  _layout() {
    const a = this.api, it = this.items;
    ['brush', 'erase', 'decal', 'fill', 'carbon'].forEach((t, i) => it.push({ type: 'tool', tool: t, label: t[0].toUpperCase() + t.slice(1), rect: [16 + i * 97, 64, 91, 56] }));
    PALETTE.forEach((hex, i) => it.push({ type: 'swatch', hex, rect: [16 + (i % 6) * 82, 140 + Math.floor(i / 6) * 82, 74, 74] }));
    it.push({ type: 'slider', key: 'size', label: pt("m_b7152342a2"), rect: [16, 572, 480, 44], get: () => (a.state.size - 1) / 99, set: (t) => { a.state.size = Math.round(1 + t * 99); } });
    it.push({ type: 'slider', key: 'opacity', label: pt("m_f0fa69f38b"), rect: [16, 630, 480, 44], get: () => (a.state.opacity - 5) / 95, set: (t) => { a.state.opacity = Math.round(5 + t * 95); } });
    const bottom = [
      ['Undo', () => a.undo()], ['Redo', () => a.redo()],
      ['Mirror', () => { a.state.mirror = !a.state.mirror; }, () => a.state.mirror],
      ['Hands', () => a.swapHands()],
    ];
    bottom.forEach(([label, action, on], i) => it.push({ type: 'button', label, action, on, rect: [16 + i * 122, 696, 112, 64] }));
  }

  itemAt(x, y) {
    for (const item of this.items) {
      const [rx, ry, rw, rh] = item.rect;
      if (x >= rx && x <= rx + rw && y >= ry && y <= ry + rh) return item;
    }
    return null;
  }

  press(item, x) {
    const a = this.api;
    if (item.type === 'tool') a.setTool(item.tool);
    else if (item.type === 'swatch') a.state.color = item.hex;
    else if (item.type === 'button') item.action();
    else if (item.type === 'slider') { this.drag = item; this.dragTo(x); return; }
    a.stateChanged();
  }

  dragTo(x) {
    const it = this.drag;
    if (!it) return;
    it.set(Math.min(1, Math.max(0, (x - it.rect[0]) / it.rect[2])));
    this.api.stateChanged();
  }

  draw() {
    const g = this.ctx, s = this.api.state;
    g.clearRect(0, 0, PW, PH);
    g.fillStyle = 'rgba(24,27,34,0.94)';
    g.beginPath(); g.roundRect(0, 0, PW, PH, 28); g.fill();
    g.fillStyle = '#dfe3ea'; g.font = 'bold 30px sans-serif'; g.textBaseline = 'middle';
    g.fillText(pt("m_215991a9b6"), 20, 30);
    g.fillStyle = s.color; g.fillRect(430, 12, 66, 38);
    g.strokeStyle = '#fff'; g.lineWidth = 2; g.strokeRect(430, 12, 66, 38);
    g.textAlign = 'center';
    for (const item of this.items) {
      const [x, y, w, h] = item.rect;
      const hov = item === this.hover;
      if (item.type === 'tool' || item.type === 'button') {
        const on = item.type === 'tool' ? s.tool === item.tool : item.on && item.on();
        g.fillStyle = on ? '#e0483c' : hov ? '#3b4150' : '#2a2e38';
        g.beginPath(); g.roundRect(x, y, w, h, 12); g.fill();
        g.fillStyle = '#fff'; g.font = (item.type === 'tool' ? '21px' : '26px') + ' sans-serif'; g.fillText(label(item.label), x + w / 2, y + h / 2 + 1);
      } else if (item.type === 'swatch') {
        g.fillStyle = item.hex; g.beginPath(); g.roundRect(x, y, w, h, 10); g.fill();
        if (item.hex.toLowerCase() === s.color.toLowerCase() || hov) {
          g.strokeStyle = hov ? '#ffffff' : '#e0483c'; g.lineWidth = 6; g.beginPath(); g.roundRect(x, y, w, h, 10); g.stroke();
        }
      } else if (item.type === 'slider') {
        g.fillStyle = hov ? '#3b4150' : '#2a2e38'; g.beginPath(); g.roundRect(x, y, w, h, 12); g.fill();
        g.fillStyle = '#e0483c'; g.beginPath(); g.roundRect(x, y, Math.max(12, w * item.get()), h, 12); g.fill();
        const v = item.key === 'size' ? (0.004 * Math.pow(100, (s.size - 1) / 99) * 200).toFixed(1) + ' cm' : s.opacity + '%';
        g.fillStyle = '#fff'; g.font = '24px sans-serif'; g.textAlign = 'left'; g.fillText(label(item.label), x + 14, y + h / 2 + 1);
        g.textAlign = 'right'; g.fillText(v, x + w - 14, y + h / 2 + 1); g.textAlign = 'center';
      }
    }
    this.texture.needsUpdate = true;
    this.dirty = false;
  }
}

function rayMesh(color) {
  const geo = new THREE.CylinderGeometry(0.0025, 0.0025, 1, 6);
  geo.rotateX(-Math.PI / 2);
  geo.translate(0, 0, -0.5);
  return new THREE.Mesh(geo, new THREE.MeshBasicMaterial({ color, toneMapped: false, transparent: true, opacity: 0.85 }));
}

/**
 * api: { renderer, scene, camera, state, getBounds(), pickRay(origin, dir) -> hit|null, strokeTo(hit, upHint),
 *        beginStroke(), endStroke(), stampOnce(hit, upHint), fill(), undo(), redo(), setTool(t), stateChanged(),
 *        updateCursors(hit, upHint), hideCursors(), onSessionStart(), onSessionEnd() }
 */
export function setupXR(api) {
  const { renderer, scene, camera } = api;
  renderer.xr.enabled = true;
  renderer.xr.setReferenceSpaceType('local-floor');

  const rig = new THREE.Group();
  scene.add(rig);
  rig.add(camera);

  const panel = new Panel(api);
  let dominant = 'right';
  api.swapHands = () => { dominant = dominant === 'right' ? 'left' : 'right'; attachPanel(); };

  const controllers = [];
  for (let i = 0; i < 2; i++) {
    const obj = renderer.xr.getController(i);
    const grip = renderer.xr.getControllerGrip(i);
    rig.add(obj, grip);
    const body = new THREE.Mesh(new THREE.BoxGeometry(0.035, 0.035, 0.11), new THREE.MeshStandardMaterial({ color: 0x555a66, roughness: 0.6 }));
    grip.add(body);
    const ray = rayMesh(0xffffff);
    ray.visible = false;
    obj.add(ray);
    const c = { obj, ray, hand: null, gamepad: null, down: false, mode: null, prev: {}, targetKind: null };
    obj.addEventListener('connected', (e) => { c.hand = e.data.handedness; c.gamepad = e.data.gamepad || null; ray.visible = true; attachPanel(); });
    obj.addEventListener('disconnected', () => { c.hand = null; c.gamepad = null; ray.visible = false; });
    controllers.push(c);
  }

  function attachPanel() {
    const holder = controllers.find((c) => c.hand && c.hand !== dominant) || null;
    panel.mesh.removeFromParent();
    if (holder) {
      holder.obj.add(panel.mesh);
      panel.mesh.position.set(0, 0.11, -0.09);
      panel.mesh.rotation.set(-0.85, 0, 0);
    } else {
      // only one controller found: float the panel in front of the player
      rig.add(panel.mesh);
      panel.mesh.position.set(-0.45, 1.25, -0.6);
      panel.mesh.rotation.set(0, 0.5, 0);
    }
    panel.dirty = true;
  }

  const button = VRButton.createButton(renderer);
  const translateButton = () => {
    const text = button.textContent;
    const translated = label(text);
    if (translated !== text) button.textContent = translated;
  };
  new MutationObserver(translateButton).observe(button, { childList: true, characterData: true, subtree: true });
  translateButton();
  document.body.appendChild(button);

  renderer.xr.addEventListener('sessionstart', () => {
    api.onSessionStart(rig);
    attachPanel();
  });
  renderer.xr.addEventListener('sessionend', () => {
    api.hideCursors();
    api.endStroke();
    api.onSessionEnd(rig);
  });

  // ---- per-frame ---------------------------------------------------------------------------------------
  const v1 = new THREE.Vector3(), v2 = new THREE.Vector3(), dir = new THREE.Vector3(), q = new THREE.Quaternion();
  const ray = new THREE.Raycaster();
  let snapCooldown = 0, activeStroke = null;

  const btn = (c, i) => !!(c.gamepad && c.gamepad.buttons[i] && c.gamepad.buttons[i].pressed);
  const edge = (c, key, now) => { const was = c.prev[key]; c.prev[key] = now; return now && !was; };

  function update(dt) {
    let cursorHit = null, cursorUp = null, hoverSeen = null;

    for (const c of controllers) {
      if (!c.hand) continue;
      c.gamepad = c.gamepad || null;
      const isDominant = c.hand === dominant;
      c.obj.getWorldPosition(v1);
      c.obj.getWorldQuaternion(q);
      dir.set(0, 0, -1).applyQuaternion(q);
      const up = v2.set(0, 1, 0).applyQuaternion(q).clone();

      // what is the ray pointing at: the panel, or the car?
      let target = null, dist = 6;
      const carHit = api.pickRay(v1.clone(), dir.clone());
      if (carHit) { dist = v1.distanceTo(carHit.point); target = { kind: 'car', hit: carHit }; }
      if (panel.mesh.visible) {
        ray.set(v1, dir);
        const ph = ray.intersectObject(panel.mesh, false)[0];
        if (ph && ph.distance < dist) { dist = ph.distance; target = { kind: 'panel', uv: ph.uv }; }
      }
      c.ray.scale.z = Math.min(dist, 6);
      c.ray.material.color.set(!target ? 0xffffff : target.kind === 'panel' ? 0x5aa9ff : target.hit.paintable ? 0x59e07a : 0xe05a5a);

      const trigger = btn(c, 0);
      const pressedNow = edge(c, 'trigger', trigger);
      if (target && target.kind === 'panel') {
        const item = panel.itemAt(target.uv.x * PW, (1 - target.uv.y) * PH);
        hoverSeen = item;
        if (pressedNow && item) { c.mode = 'ui'; panel.press(item, target.uv.x * PW); pulse(c, 0.25, 15); }
        else if (trigger && c.mode === 'ui' && panel.drag) { panel.dragTo(target.uv.x * PW); }
      }

      if (!trigger) { if (c.mode === 'ui') panel.drag = null; if (c.mode === 'paint' && activeStroke === c) { api.endStroke(); activeStroke = null; } c.mode = null; }

      if (target && target.kind === 'car' && target.hit.paintable) {
        if (isDominant || !cursorHit) { cursorHit = target.hit; cursorUp = up; }
        if (pressedNow && !activeStroke) {
          if (api.state.tool === 'fill') { api.fill(target.hit); c.mode = 'ui'; pulse(c, 0.4, 30); }
          else {
            c.mode = 'paint';
            api.beginStroke();
            if (api.state.tool === 'decal') { api.stampOnce(target.hit, up); pulse(c, 0.5, 30); api.endStroke(); }
            else { activeStroke = c; pulse(c, 0.2, 10); }
          }
        }
        if (trigger && c.mode === 'paint' && activeStroke === c) api.strokeTo(target.hit, up);
      }

      // thumbsticks + face buttons
      const gp = c.gamepad;
      if (gp) {
        const ax = gp.axes.length >= 4 ? gp.axes[2] : 0, ay = gp.axes.length >= 4 ? gp.axes[3] : 0;
        if (c.hand === 'left') moveRig(rig, ax, ay, dt);
        else {
          if (Math.abs(ax) > 0.7 && snapCooldown <= 0) { turnRig(rig, ax > 0 ? -30 : 30); snapCooldown = 0.3; }
          if (Math.abs(ay) > 0.15) { api.state.size = Math.min(100, Math.max(1, api.state.size - ay * dt * 45)); panel.dirty = true; api.stateChanged(true); }
        }
        if (edge(c, 'b4', btn(c, 4))) { if (c.hand === 'right') api.undo(); else { panel.mesh.visible = !panel.mesh.visible; } }
        if (edge(c, 'b5', btn(c, 5))) { if (c.hand === 'right') api.redo(); else { api.state.mirror = !api.state.mirror; api.stateChanged(); } }
      }
    }
    snapCooldown -= dt;
    if (hoverSeen !== panel.hover) { panel.hover = hoverSeen; panel.dirty = true; }
    if (cursorHit) api.updateCursors(cursorHit, cursorUp); else api.hideCursors();
    if (panel.dirty) panel.draw();
  }

  function pulse(c, intensity, ms) {
    const h = c.gamepad && c.gamepad.hapticActuators && c.gamepad.hapticActuators[0];
    if (h && h.pulse) h.pulse(intensity, ms);
  }

  return { update, panel, controllers, rig, get presenting() { return renderer.xr.isPresenting; }, markDirty() { panel.dirty = true; } };
}

const tmpF = new THREE.Vector3();
function moveRig(rig, ax, ay, dt) {
  const dead = 0.15;
  if (Math.abs(ax) < dead && Math.abs(ay) < dead) return;
  const cam = rig.children.find((o) => o.isCamera);
  if (!cam) return;
  cam.getWorldDirection(tmpF);
  tmpF.y = 0; tmpF.normalize();
  const right = new THREE.Vector3().crossVectors(tmpF, new THREE.Vector3(0, 1, 0)).normalize();
  const speed = 1.8;
  rig.position.addScaledVector(tmpF, -ay * speed * dt).addScaledVector(right, ax * speed * dt);
}

function turnRig(rig, deg) {
  const cam = rig.children.find((o) => o.isCamera);
  const head = new THREE.Vector3();
  (cam || rig).getWorldPosition(head);
  const a = THREE.MathUtils.degToRad(deg);
  const off = rig.position.clone().sub(head);
  off.applyAxisAngle(new THREE.Vector3(0, 1, 0), a);
  rig.position.copy(head).add(off);
  rig.rotation.y += a;
}
