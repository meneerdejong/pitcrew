// Synthetic local AC model and a one-pixel project. The browser has no
// account or network access. No game installation takes place.
const {chromium} = require(process.env.PITCREW_PAINT_PLAYWRIGHT || "playwright");
(async () => {
  const browser = await chromium.launch({
    executablePath: process.env.PITCREW_PAINT_CHROMIUM || undefined,
    headless: true,
    args: ["--use-angle=swiftshader", "--enable-unsafe-swiftshader", "--disable-dev-shm-usage"]
  });
  try {
    const target = new URL(process.env.PITCREW_PAINT_FIXTURE_URL);
    target.searchParams.set("embedded", "1");
    const page = await browser.newPage();
    let received = 0, forbidden = 0, checks = 0;
    await page.route("**/*", async route => {
      const url = new URL(route.request().url());
      if (url.origin !== target.origin || url.pathname.endsWith("/install") ||
          url.pathname.startsWith("/api/car-library/")) {
        forbidden++;
        return route.abort();
      }
      if (url.pathname === "/api/gallery/ready" && ++checks === 1)
        await page.evaluate(() => window.__pitcrewFrameGate.apply(1, true));
      return route.continue();
    });
    page.on("response", r => {
      if (new URL(r.url()).pathname === "/api/gallery/ready" && r.status() === 200) received++;
    });
    const ready = page.waitForResponse(r => new URL(r.url()).pathname === "/api/gallery/ready");
    await page.goto(target.href, {waitUntil:"domcontentloaded"});
    await ready;
    await page.waitForTimeout(1600);
    if (checks !== 1 || received !== 0) throw Error("Hidden editor checked for incoming projects.");
    await page.evaluate(() => window.__pitcrewFrameGate.apply(2, false));
    await page.waitForFunction(() => window.app?.paint?.active?.name === "Fixture layer",
      null, {timeout: 30000}).catch(async () => {
        throw Error("Paint did not arrive. " + await page.locator("#status").innerText());
      });
    const car = await page.evaluate(() => window.paintBooth.currentCar());
    if (!car.own || car.game !== "ac" || car.id !== "racer" || received !== 1 || forbidden !== 0)
      throw Error("The project must apply once to the local geometry.");
    await page.locator("#colorAll").click({timeout: 5000});
    if (await page.locator("#exportBtn").isDisabled()) throw Error("Editing is disabled.");
  } finally { await browser.close(); }
})().catch(err => { console.error(err.message); process.exitCode = 1; });
