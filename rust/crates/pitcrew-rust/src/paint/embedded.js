// Only loaded by the Rust desktop's retained PaintBooth view. The editor runs
// its own animation loop and can be hidden for the entire duration of a race.
(() => {
  const request = window.requestAnimationFrame.bind(window);
  const cancel = window.cancelAnimationFrame.bind(window);
  const frames = new Map();
  let next = -1, revision = -1, paused = false;
  function schedule(id, frame) {
    if (paused || document.hidden || frame.handle !== null) return;
    frame.handle = request(time => {
      frame.handle = null;
      if (paused || document.hidden || !frames.delete(id)) return;
      frame.callback(time);
    });
  }
  function sync() {
    for (const [id, frame] of frames) {
      if (paused || document.hidden) {
        if (frame.handle !== null) cancel(frame.handle);
        frame.handle = null;
      } else {
        schedule(id, frame);
      }
    }
  }
  window.requestAnimationFrame = callback => {
    const id = next--;
    const frame = { callback, handle: null };
    frames.set(id, frame);
    schedule(id, frame);
    return id;
  };
  window.cancelAnimationFrame = id => {
    const frame = frames.get(id);
    if (!frame) return cancel(id);
    frames.delete(id);
    if (frame.handle !== null) cancel(frame.handle);
  };
  window.__pitcrewFrameGate = {
    apply(number, stop) {
      if (number < revision) return false;
      revision = number;
      paused = stop;
      sync();
      return true;
    }
  };
  document.addEventListener("visibilitychange", sync);

  // The host reads only these fixed titles. Do not copy model names, paths,
  // URLs, JS exceptions or account information into the window title.
  const messages = document.currentScript.dataset;
  const byId = id => document.getElementById(id);
  const params = new URLSearchParams(location.search);
  // Use the same transaction the editor awaits before a language switch.
  // Never write a reference project over an owned car. Do not reload on a
  // storage error: the live layers are the only remaining copy in that case.
  let saveDraft, saving;
  window.__pitcrewBindDraft = fn => (saveDraft = fn);
  window.__pitcrewSave = async reload => {
    if (document.title === "PitCrew:Ready" && !params.has("livery")) {
      document.title = "PitCrew:Saving";
      document.body.inert = true;
      saving = Promise.resolve().then(() => saveDraft());
    }
    try {
      await saving;
      if (reload) location.reload();
    } catch (error) {
      if (reload) {
        saving = null;
        document.body.inert = false;
        byId("status").textContent = messages.saveError.replace("{0}", error.name);
        document.title = "PitCrew:Ready";
      }
    } finally {
      if (!reload) document.title = "PitCrew:Flushed";
    }
  };
  document.addEventListener("DOMContentLoaded", () => {
    const loading = byId("loading");
    if (!window.app?.renderer) {
      let webgl;
      try { webgl = byId("gl").getContext("webgl2"); } catch {}
      loading.textContent = webgl ? messages.error : messages.unavailable;
      document.title = webgl ? "PitCrew:Load-failed" : "PitCrew:WebGL-unavailable";
      return;
    }

    // One scrollable tool stack keeps the palette, tabs and layer controls
    // accessible even when the dashboard is shorter than the original header.
    const shared = params.has("livery");
    const demo = params.has("nolib") && !shared;
    document.body.classList.toggle("preview", params.has("nolib"));
    document.body.classList.toggle("demo", demo);
    const body = byId("sideBody");
    body.prepend(byId("carSection"), byId("colorBox"));
    body.append(byId("sideFoot"));
    const shortcuts = document.createElement("div");
    shortcuts.id = "paintShortcuts";
    function jump(label, target) {
      const button = document.createElement("button");
      button.textContent = label;
      button.addEventListener("click", () => target.scrollIntoView({block: "start"}));
      shortcuts.append(button);
    }
    const layers = byId("layersBox");
    jump(layers.querySelector(".boxhead span").textContent, layers);
    shortcuts.append(byId("undo"), byId("redo"));
    if (!params.has("nolib")) {
      const options = byId("exportMode").closest("details");
      jump(options.querySelector("summary").textContent, byId("liveryName"));
    }
    body.after(shortcuts);

    // Normal and shared viewers first load the demo. Avoid signalling Ready
    // for the placeholder while the requested shared car is still downloading.
    const observer = new MutationObserver(loaded);
    function loaded(changes = []) {
      if (!loading.classList.contains("hidden")) return;
      const car = window.paintBooth?.currentCar();
      if (shared) {
        // The bundle mirrors a failed project import in both status fields.
        // On success the layers arrive separately, after the mesh is visible.
        const gallery = byId("galleryStatus").textContent;
        if (gallery && gallery === byId("status").textContent) return failed();
        if (!car?.game) return;
      }
      // A failed GLB load can leave the old car object detached from the scene.
      if (!window.app.car?.root.parent) return failed();
      if (shared && !changes.some(change => change.target === byId("layerList"))) return;
      if (params.has("helper") && !car?.own) return;
      observer.disconnect();
      window.removeEventListener("unhandledrejection", failed);
      if (demo) {
        // The native toolbar already explains demo limits. Use the small
        // status bar for layout shortcuts instead of the helper download.
        const model = window.app.cfgRef();
        byId("gameTag").textContent = model.name;
        byId("gameTag").title = messages.demo;
        setTimeout(() => {
          byId("status").textContent = [
            model.texW + " × " + model.texH, byId("toggleSide").title, byId("btnStack").title
          ].join(" · ");
          byId("statusbar").classList.remove("open");
        }, 0);
      }
      document.title = "PitCrew:Ready";
    }
    function failed() {
      observer.disconnect();
      const note = !shared && byId("carNote").textContent;
      loading.textContent = note || byId("status").textContent || messages.error;
      loading.classList.remove("hidden");
      document.title = "PitCrew:Load-failed";
    }
    if (shared) {
      observer.observe(byId("galleryStatus"), {childList: true});
      observer.observe(byId("layerList"), {childList: true});
    }
    observer.observe(loading, {attributes: true, attributeFilter: ["class"]});
    observer.observe(byId("exportBtn"), {attributes: true, attributeFilter: ["disabled"]});
    window.addEventListener("unhandledrejection", failed, {once: true});
    loaded();
  });
})();
