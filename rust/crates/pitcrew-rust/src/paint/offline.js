// Pick the desktop's language before the bundled editor initializes.
const language = new URL(document.currentScript.src).searchParams.get("lang");
try { localStorage.setItem("pitcrew_lang", language); } catch {}

// This host only serves the demo and shared references. The game editor has
// its own host and export controls. The bundle otherwise allows saving the UV
// template even on the demo, revealing the layout of its reference model.
const outputs = "#exportBtn, #savePng, #saveTemplate, #shareBtn";
document.addEventListener("DOMContentLoaded", () => {
  for (const button of document.querySelectorAll(outputs)) button.disabled = true;
});
document.addEventListener("click", event => {
  if (event.target instanceof Element && event.target.closest(outputs)) {
    event.preventDefault();
    event.stopImmediatePropagation();
  }
}, true);

// Let the bundled viewer read the three public assets staged by the desktop.
// The loopback server only recognizes this livery's metadata, paint and mesh.
if (new URL(location.href).searchParams.has("livery")) {
  const originalFetch = window.fetch.bind(window);
  window.fetch = (input, options) => {
    const url = new URL(input instanceof Request ? input.url : input, location.href);
    if (url.origin === "https://api.pitcrewdrive.nl" && url.pathname.startsWith("/api/")) {
      return originalFetch(url.pathname, {method: "GET", credentials: "omit", redirect: "error", signal: options?.signal});
    }
    return originalFetch(input, options);
  };
}
