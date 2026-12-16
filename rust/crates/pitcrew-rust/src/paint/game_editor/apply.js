// Only the retained desktop tab has the receive capability. In particular,
// opening the same car in a browser must not consume a private selection.
(() => {
  const key = new URLSearchParams(location.hash.slice(1)).get("apply");
  if (!key || new URLSearchParams(location.search).get("embedded") !== "1") return;

  const matches = () => {
    const car = window.paintBooth?.currentCar();
    return document.title === "PitCrew:Ready" && car?.own &&
      car.game === paintSelection.game && car.id === paintSelection.id;
  };
  if (paintSelection.review) {
    window.__pitcrewReviewLabel = paintSelection.reviewLabel;
    window.__pitcrewReviewHint = paintSelection.reviewHint;
    window.__pitcrewReview = async zip => {
      if (!matches() || zip.type !== "application/zip" || zip.size > 150 * 1024 * 1024) throw Error();
      const result = await window.fetch("/api/gallery/review", {
        method: "POST", credentials: "omit", redirect: "error", mode: "same-origin",
        headers: {"X-PitCrew-Apply": key}, body: zip
      });
      if (!result.ok) throw Error();
    };
  }
  async function apply(reply) {
    const info = atob(reply.headers.get("X-PitCrew-Livery"));
    const livery = JSON.parse(new TextDecoder().decode(Uint8Array.from(info, c => c.charCodeAt(0))));
    if (!matches() || livery.game !== paintSelection.game || livery.car_id !== paintSelection.id)
      throw Error();
    // Reuse the bundled editor's Apply action with exactly these two local
    // responses. It rechecks currentCar before restoring layers and UVs.
    const path = "https://api.pitcrewdrive.nl/api/liveries/" + livery.id;
    const previous = window.fetch;
    try {
      window.fetch = async (input, init) => {
        const url = input instanceof Request ? input.url : String(input);
        if (url === path) return new Response(JSON.stringify({success: true, livery}));
        if (url === path + "/project" && matches()) return reply;
        return previous(input, init);
      };
      if (await window.paintBooth.openLivery(livery.id, true) !== "applied") throw Error();
    } finally {
      window.fetch = previous;
    }
  }

  let pending = false, active = false;
  async function receive() {
    if (pending || document.hidden) return;
    const ready = matches();
    if (!active && !ready) return;
    pending = true;
    try {
      const result = await window.fetch(ready ? "/api/gallery/ready" : "/api/gallery/idle", {
        method: "POST", credentials: "omit", redirect: "error", mode: "same-origin",
        headers: {"X-PitCrew-Apply": key}
      });
      if (!result.ok) throw Error();
      active = ready;
      if (result.status !== 204) await apply(result);
    } catch {
      document.getElementById("status").textContent = paintSelection.error;
    } finally {
      pending = false;
    }
  }
  // The host pauses requestAnimationFrame when the editor is behind the
  // gallery, including on platforms where hiding a webview keeps it visible
  // to the DOM. Keep at most one scheduled check until the view returns.
  document.addEventListener("DOMContentLoaded", () => {
    const tick = () => requestAnimationFrame(async () => {
      await receive();
      setTimeout(tick, 1200);
    });
    new MutationObserver(() => requestAnimationFrame(receive))
      .observe(document.querySelector("title"), {childList: true});
    tick();
  });
})();
