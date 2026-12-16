// Test the controls on the bundled reference model, even when a click is dispatched directly.
const {chromium} = require(process.env.PITCREW_PAINT_PLAYWRIGHT || "playwright");
const assert = require("node:assert/strict");
(async () => {
  const browser = await chromium.launch({
    executablePath: process.env.PITCREW_PAINT_CHROMIUM || undefined,
    args: ["--use-angle=swiftshader", "--enable-unsafe-swiftshader", "--disable-dev-shm-usage"]
  });
  try {
    const page = await browser.newPage();
    const target = new URL(process.env.PITCREW_PAINT_FIXTURE_URL);
    let writes = 0, downloads = 0;
    page.on("download", () => downloads++);
    await page.route("**/*", route => {
      if (route.request().method() !== "GET") writes++;
      return new URL(route.request().url()).origin === target.origin ? route.continue() : route.abort();
    });
    await page.goto(target.href);
    await page.waitForFunction(() => window.paintBooth?.currentCar()?.id === "demo"
      && window.app?.car && document.querySelector("#loading").classList.contains("hidden"));
    await page.locator("#colorAll").click();
    for (const id of ["exportBtn", "savePng", "saveTemplate", "shareBtn"]) {
      const button = page.locator("#" + id);
      assert(await button.isDisabled(), id + " is enabled");
      assert(await button.evaluate(el => !el.dispatchEvent(new MouseEvent("click", {
        bubbles: true, cancelable: true
      }))), id + " click was accepted");
    }
    assert.equal(await page.title(), "PaintBooth");
    assert.equal(await page.evaluate(() => typeof window.__pitcrewFrameGate), "undefined");

    target.searchParams.set("embedded", "1");
    await page.setViewportSize({width: 1040, height: 510});
    await page.goto(target.href);
    await page.waitForFunction(() => document.title === "PitCrew:Ready");
    await page.locator("#colorAll").click();
    await page.locator("#paintShortcuts button").first().click();
    const layers = page.locator("#layerList .layer");
    const count = await layers.count();
    await page.locator("#addLayer").click();
    assert.equal(await layers.count(), count + 1);
    await page.evaluate(() => {
      const gate = window.__pitcrewFrameGate;
      if (!gate.apply(2, true) || gate.apply(1, false)) throw Error("stale visibility change");
      window.renderCount = 0;
      requestAnimationFrame(() => window.renderCount++);
      cancelAnimationFrame(requestAnimationFrame(() => window.renderCount += 100));
    });
    await page.setViewportSize({width: 576, height: 320});
    await page.waitForTimeout(100);
    assert.equal(await page.evaluate(() => window.renderCount), 0);
    await page.evaluate(() => window.__pitcrewFrameGate.apply(3, false));
    await page.waitForFunction(() => window.renderCount === 1);
    assert.equal(await layers.count(), count + 1);
    await page.locator('#tabs [data-tab="decal"]').click();
    await page.locator('#tabs [data-tab="paint"]').click();
    await page.locator("#colorAll").click();
    assert(await page.locator("#sideBody").evaluate(el =>
      el.scrollWidth <= el.clientWidth && el.clientHeight > 100));
    assert(await page.locator("#saveTemplate").isDisabled());

    // Reload on the same tick as a new layer, without waiting for autosave.
    await Promise.all([
      page.waitForEvent("domcontentloaded", {timeout: 30000}),
      page.evaluate(() => {
        document.querySelector("#addLayer").click();
        window.app.paint.active.name = "Last change";
        window.__pitcrewSave(true);
      })
    ]);
    await page.waitForFunction(() => document.title === "PitCrew:Ready");
    assert.equal(await layers.count(), count + 2);
    assert.equal(await page.evaluate(() => window.app.paint.active.name), "Last change");
    // A failed save must leave the live page editable.
    await page.evaluate(async () => {
      window.__pitcrewBindDraft(async () => { throw new DOMException("full", "QuotaExceededError"); });
      await window.__pitcrewSave(true);
    });
    assert.equal(await page.title(), "PitCrew:Ready");
    assert.equal(await page.evaluate(() => document.body.inert), false);
    assert.match(await page.locator("#status").textContent(), /QuotaExceededError/);
    assert.equal(await layers.count(), count + 2);

    // Simulate only the three staged gallery files. Keep the actual local
    // renderer, reference GLB and decompression path for both imports.
    const pixels = require("node:zlib").gzipSync(Buffer.alloc(256 * 256 * 4, 255)).toString("base64");
    const layer = {id: 1, name: "Preview", visible: true, opacity: 1, base: true, data: pixels};
    const paint = {v: 2, w: 256, h: 256, activeId: 1, mask: pixels, layers: [layer]};
    const livery = {id: 35, game: "ac", car_id: "fixture", car_name: "Fixture",
      title: "Test", username: "Test", has_mesh: true};
    await page.route(target.origin + "/demo/paintbooth_demo_car.json", route =>
      route.fulfill({json: {name: "Demo", texW: 1024, texH: 1024}}));
    await page.route(target.origin + "/api/liveries/35", route =>
      route.fulfill({json: {success: true, livery}}));
    await page.route(target.origin + "/api/liveries/35/project", route =>
      route.fulfill({json: {v: 1, paint}}));
    let broken = false;
    await page.route(target.origin + "/api/car-library/ac/fixture.glb", route =>
      broken ? route.fulfill({body: "invalid mesh"}) :
        route.continue({url: target.origin + "/demo/paintbooth_demo_car.glb"}));
    target.searchParams.set("livery", "35");
    await page.goto(target.href);
    await page.waitForFunction(() => document.title === "PitCrew:Ready");
    assert.equal(await page.evaluate(() => window.app.paint.layers[0].name), layer.name);
    assert(await page.locator("#exportBtn").isDisabled());
    broken = true;
    await page.reload();
    await page.waitForFunction(() => document.title === "PitCrew:Load-failed");
    assert(await page.locator("#loading").isVisible());

    // A renderer without WebGL must signal the host instead of keeping a
    // permanent loading overlay. Intercept only this document's canvas.
    await page.addInitScript(() => {
      const get = HTMLCanvasElement.prototype.getContext;
      HTMLCanvasElement.prototype.getContext = function(kind, ...args) {
        return kind === "webgl2" ? null : get.call(this, kind, ...args);
      };
    });
    await page.reload();
    await page.waitForFunction(() => document.title === "PitCrew:WebGL-unavailable");
    assert.equal(await page.locator("#loading").textContent(),
      await page.locator('script[src="/embedded.js"]').getAttribute("data-unavailable"));
    assert.equal(downloads, 0);
    assert.equal(writes, 0);
  } finally { await browser.close(); }
})().catch(err => { console.error(err); process.exitCode = 1; });
