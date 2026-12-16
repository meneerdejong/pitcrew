// Test harness for the opt-in WebGL test in game_tests.rs.
const {chromium}=require(process.env.PITCREW_PAINT_PLAYWRIGHT || "playwright");
(async()=>{
  const browser=await chromium.launch({
      executablePath:process.env.PITCREW_PAINT_CHROMIUM || undefined,
      headless:true,args:["--use-angle=swiftshader","--enable-unsafe-swiftshader","--disable-dev-shm-usage"]});
  try {
    const page=await browser.newPage();
    const target=new URL(process.env.PITCREW_PAINT_FIXTURE_URL),game=process.env.PITCREW_PAINT_GAME;
    const embedded=process.env.PITCREW_PAINT_EMBEDDED==="1";
    if(embedded){
      target.searchParams.set("embedded","1");
      await page.setViewportSize({width:1040,height:510});
    }
    const errors=[];
    page.on("pageerror",error=>errors.push(String(error)));
    page.on("console",msg=>{if(msg.type()==="error")errors.push(msg.text().slice(0,200));});
    await page.route("**/*",route=>new URL(route.request().url()).origin===target.origin?route.continue():route.abort());
    await page.goto(target.href,{waitUntil:"domcontentloaded"});
    await page.waitForFunction(g=>window.paintBooth?.currentCar()?.game===g && window.paintBooth?.currentCar()?.own && document.querySelector("#loading").classList.contains("hidden"),game,{timeout:20000})
        .catch(async()=>{throw Error("Car did not load. "+await page.locator("#status").innerText()+" "+errors.join(" / "));});
    if(embedded) await page.waitForFunction(()=>document.title==="PitCrew:Ready");
    await page.locator("#colorAll").click();
    await page.locator('#tabs button[data-tab="more"]').click();
    await page.evaluate(()=>{
       document.getElementById("liveryName").value="Test skin";
       document.getElementById("exportMode").value="helper";
       document.getElementById("withPreview").checked=false;
    });
    if (game === "ac") {
      const share = page.locator("#shareBtn");
      const model = page.locator("#rustIncludeModel");
      if (await model.isChecked()) throw Error("Car geometry must be opt-in");
      for (const includeModel of [false, true]) {
        await model.evaluate((control, checked) => { control.checked = checked; }, includeModel);
        const [download] = await Promise.all([
          page.waitForEvent("download", {timeout: 20000}),
          share.evaluate(button => button.click())
        ]);
        await download.saveAs(process.env.PITCREW_PAINT_PACKAGE + (includeModel ? "-model.zip" : ".zip"));
      }
    }
    const review = page.locator("#rustReview");
    if (embedded && game === "ac") {
      let downloads = 0;
      page.on("download", () => downloads++);
      await page.evaluate(() => {
        document.querySelector("#rustIncludeModel").checked = false;
        document.querySelector("#liveryName").value = "Review only";
        document.querySelector("#sharePublic").checked = false;
      });
      const [reply] = await Promise.all([
        page.waitForResponse(r => r.url() === target.origin + "/api/gallery/review", {timeout: 30000}),
        review.evaluate(el => el.click())
      ]);
      if (!reply.ok() || downloads !== 0) throw Error("Failed to submit the local review");
      await page.evaluate(() => {document.querySelector("#liveryName").value="Test skin";});
    } else if (!embedded && await review.count()) {
      throw Error("Browser offered a desktop-only action");
    }
    const expected=game==="lmu"?2:1,results=[];
    page.on("response",response=>{if(new URL(response.url()).pathname.endsWith("/install"))results.push(response);});
    await page.locator("#exportBtn").click();
    for(let i=0;i<160 && results.length<expected;i++)await page.waitForTimeout(100);
    if(results.length!==expected)throw Error("Missing installation. "+await page.locator("#status").innerText()+" "+errors.join(" / "));
    for(const result of results){const body=await result.json();if(!result.ok())throw Error("Install failed: "+body.error);}
    console.log("WebGL "+game+" loaded and installed.");
  }finally{await browser.close();}
})().catch(err=>{console.error(err.message);process.exitCode=1;});
