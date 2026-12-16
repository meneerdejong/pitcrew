// The local game editor can prepare a livery without giving a browser the
// desktop login. The driver reviews the package in the native gallery.
(() => {
  const hints = {
    en: "Save a paint package, then select it in PitCrew’s community gallery to share it.",
    nl: "Sla het verfpakket op en kies het daarna in de communitygalerij van PitCrew om het te delen.",
    de: "Speichere das Lackierungspaket und wähle es zum Teilen in der PitCrew-Community-Galerie aus.",
    fr: "Enregistrez le pack de livrée, puis sélectionnez-le dans la galerie communautaire de PitCrew pour le partager.",
    es: "Guarda el paquete de pintura y selecciónalo en la galería de PitCrew para compartirlo.",
    it: "Salva il pacchetto della livrea e selezionalo nella galleria di PitCrew per condividerlo.",
    pl: "Zapisz pakiet malowania i wybierz go w galerii społeczności PitCrew, aby go udostępnić.",
    pt: "Salve o pacote de pintura e selecione-o na galeria da comunidade PitCrew para compartilhá-lo.",
    ru: "Сохраните пакет раскраски и выберите его в галерее сообщества PitCrew для публикации.",
    ko: "도색 패키지를 저장한 후 PitCrew 커뮤니티 갤러리에서 선택해 공유하세요.",
    ja: "塗装パッケージを保存し、PitCrew のコミュニティギャラリーで選んで共有します。"
  };
  const modelLabels={en:"Include this car’s 3D model",nl:"3D-model van deze auto bijvoegen",de:"3D-Modell dieses Autos beilegen",fr:"Inclure le modèle 3D de cette voiture",es:"Incluir el modelo 3D de este coche",it:"Includi il modello 3D di questa auto",pl:"Dołącz model 3D tego samochodu",pt:"Incluir o modelo 3D deste carro",ru:"Добавить 3D-модель этого автомобиля",ko:"이 차량의 3D 모델 포함",ja:"この車の3Dモデルを含める"};
  async function localMesh(car,limit){
    const prefix={ac:"/api/ac",ams2:"/api",beamng:"/api/bng"}[car.game];
    if(!prefix||!car.own||!/^[a-z0-9._-]{1,120}$/i.test(car.id))throw Error("GLB");
    const result=await fetch(prefix+"/car/"+encodeURIComponent(car.id)+".glb",{credentials:"omit",redirect:"error"});
    if(!result.ok||!result.body)throw Error("GLB");
    const reader=result.body.getReader(), chunks=[];let size=0;
    try{for(;;){const {done,value}=await reader.read();if(done)break;size+=value.length;
      if(size>limit){await reader.cancel();throw RangeError("150 MiB");}chunks.push(value);}}
    finally{reader.releaseLock();}
    return new Uint8Array(await new Blob(chunks).arrayBuffer());
  }
  const enc = new TextEncoder();
  const crcTable = Uint32Array.from({length: 256}, (_, n) => {
    for (let k=0;k<8;k++) n=(n>>>1)^((n&1)?0xedb88320:0);
    return n>>>0;
  });
  const put16=(view,offset,value)=>view.setUint16(offset,value,true);
  const put32=(view,offset,value)=>view.setUint32(offset,value,true);
  // Stored ZIP members with standard local headers and a central directory.
  function pack(files) {
    const data=[], directory=[]; let offset=0, directorySize=0;
    for (const [name,bytes] of files) {
      let crc=0xffffffff;
      for(const b of bytes) crc=(crc>>>8)^crcTable[(crc^b)&255];
      crc=(~crc)>>>0;
      const filename=enc.encode(name), local=new Uint8Array(30), central=new Uint8Array(46);
      const l=new DataView(local.buffer), c=new DataView(central.buffer);
      put32(l,0,0x04034b50);put16(l,4,20);put32(l,14,crc);put32(l,18,bytes.length);put32(l,22,bytes.length);put16(l,26,filename.length);
      put32(c,0,0x02014b50);put16(c,4,20);put16(c,6,20);put32(c,16,crc);put32(c,20,bytes.length);put32(c,24,bytes.length);put16(c,28,filename.length);put32(c,42,offset);
      data.push(local,filename,bytes);directory.push(central,filename);
      offset+=local.length+filename.length+bytes.length;directorySize+=central.length+filename.length;
    }
    const end=new Uint8Array(22), e=new DataView(end.buffer);
    put32(e,0,0x06054b50);put16(e,8,files.length);put16(e,10,files.length);put32(e,12,directorySize);put32(e,16,offset);
    return new Blob([...data,...directory,end],{type:"application/zip"});
  }
  function base64(bytes) {
    let binary="";
    for(let i=0;i<bytes.length;i+=32768)binary+=String.fromCharCode(...bytes.subarray(i,i+32768));
    return btoa(binary);
  }
  const packageLimit = 150 * 1024 * 1024;
  async function save(button,status,hint,review=false) {
    const app=window.app, car=window.paintBooth?.currentCar(), cfg=app?.cfgRef();
    if(button.disabled || !car?.own || !cfg?.id || !app.car)return;
    const reviewButton = document.getElementById("rustReview");
    button.disabled=true;
    if (reviewButton) reviewButton.disabled=true;
    if (review) status.textContent="…";
    try {
      const state=await app.paint.serialize();
      const rawBytes=state.layers.reduce((n,layer)=>n+layer.data.length,state.mask.length);
      if(!Number.isSafeInteger(rawBytes)||rawBytes>95*1024*1024)throw new RangeError("95 MiB");
      const paint={...state,mask:base64(state.mask),layers:state.layers.map(layer=>({...layer,data:base64(layer.data)}))};
      const extra={uvIndex:app.car.uvIndex};
      for(const k of ["style","color2","decal","mirror","decalMirror","windows","finish","carbonMode"])extra[k]=app.state[k];
      const title=document.getElementById("liveryName").value.trim()||cfg.name||cfg.id;
      const manifest={game:car.game,car_id:car.id,car_name:cfg.name||car.id,title,description:document.getElementById("shareDescription").value,is_public:document.getElementById("sharePublic").checked,uv_set:app.car.uvIndex};
      document.getElementById("previewBtn").click();
      const preview=document.getElementById("previewCanvas");
      const blob=await new Promise((ok,fail)=>preview.toBlob(result=>result?ok(result):fail(new Error("PNG")),"image/png"));
      const files=[["manifest.json",enc.encode(JSON.stringify(manifest))],["project.json",enc.encode(JSON.stringify({v:1,paint,extra}))],["thumb.png",new Uint8Array(await blob.arrayBuffer())]];
      if(document.getElementById("rustIncludeModel")?.checked && car.game!=="lmu"){
        const room=packageLimit-8192-files.reduce((n,entry)=>n+entry[1].length,0);
        files.push(["mesh.glb",await localMesh(car,Math.min(100*1024*1024,room))]);
      }
      const zip=pack(files);
      if (zip.size > packageLimit) throw new RangeError("150 MiB");
      if (review) {
        // The signed-in desktop opens a local draft. Publishing is a separate
        // action in the gallery, and a failed transfer never triggers a download.
        await window.__pitcrewReview(zip);
        status.textContent=hint;
        return;
      }
      const url=URL.createObjectURL(zip),a=document.createElement("a");a.href=url;a.download="pitcrew-livery.zip";a.click();
      setTimeout(()=>URL.revokeObjectURL(url),2000);status.textContent=hint;
    } catch (e) {
      status.textContent = review ? paintSelection.error : String(e.message||e);
      if (review && e instanceof RangeError) status.textContent += " (" + e.message + ")";
    } finally {
      button.disabled=false;
      if (reviewButton) reviewButton.disabled=false;
    }
  }
  document.addEventListener("DOMContentLoaded",()=>{
    const button=document.getElementById("shareBtn"), status=document.getElementById("shareStatus");
    if(!button||!status)return;
    const hint=hints[localStorage.getItem("pitcrew_lang")]||hints.en;
    const details=button.closest("details");
    if(details)details.style.setProperty("display","block","important");
    const account=document.getElementById("galleryAccount");if(account)account.hidden=true;
    const model=document.createElement("label"),include=document.createElement("input");
    include.type="checkbox";include.id="rustIncludeModel";model.className="row check";
    model.append(include,document.createTextNode(modelLabels[localStorage.getItem("pitcrew_lang")]||modelLabels.en));
    button.parentElement.before(model);
    const updateModel=()=>{const car=window.paintBooth?.currentCar();model.hidden=!car?.own||car.game==="lmu";};
    details?.addEventListener("toggle",updateModel);updateModel();
    status.textContent=hint;
    if (new URLSearchParams(location.search).get("embedded") === "1"
        && typeof window.__pitcrewReview === "function") {
      const review = document.createElement("button");
      review.id = "rustReview";
      review.type = "button";
      review.className = "primary";
      review.textContent = window.__pitcrewReviewLabel;
      review.title = window.__pitcrewReviewHint;
      // Replace the standalone editor's model-sharing note. The desktop
      // offers a separate opt-in for including the model in the draft.
      const note = details?.querySelector("#galleryAccount + .hint");
      if (note) note.textContent = review.title;
      button.textContent += " (.zip)";
      button.before(review);
      review.addEventListener("click", () => save(button,status,hint,true));
    }
    button.addEventListener("click",event=>{event.preventDefault();event.stopImmediatePropagation();save(button,status,hint);},true);
  });
})();
