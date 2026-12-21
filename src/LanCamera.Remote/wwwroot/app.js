// LanCamera browser page: controller and camera. No external resources, no alert/confirm/prompt.
"use strict";
(() => {
  const $ = (id) => document.getElementById(id);
  const WIDTH = 1280, HEIGHT = 720; // what the camera sends, whatever the orientation of the device
  let state = null;       // last /api/state
  let busy = false;       // an operation is in flight
  let es = null;          // EventSource
  let retryTimer = 0;
  let logoutArmed = 0;
  let connLost = false;   // operations are disabled while disconnected
  let tab = "ctl";

  // The QR code carries the one-time code in the fragment. Take it out of the address at once.
  let linkCode = null;
  function readLinkCode() {
    const m = /^#c=(\d{6})$/.exec(location.hash);
    if (!location.hash) return;
    history.replaceState(null, "", location.pathname);
    if (m) linkCode = m[1];
  }
  readLinkCode();
  addEventListener("hashchange", () => { readLinkCode(); if (linkCode && !state) load(); });

  function deviceName() {
    const ua = navigator.userAgent;
    if (/iPhone/.test(ua)) return "iPhone";
    if (/iPad/.test(ua) || (/Macintosh/.test(ua) && navigator.maxTouchPoints > 1)) return "iPad";
    if (/Android/.test(ua)) return "Android";
    if (/Windows/.test(ua)) return "Windows PC";
    if (/Macintosh/.test(ua)) return "Mac";
    return "ブラウザー";
  }
  $("label").value = deviceName();

  // ---- state and operations -------------------------------------------------------------------------------------

  function show(view) {
    for (const v of ["loading", "pair", "app"]) $(v).hidden = v !== view;
  }
  function setConn(lost) { connLost = lost; $("conn").hidden = !lost; setBusy(busy); }
  function msg(text, ok) {
    $("msg").textContent = text || "";
    $("msg").className = ok ? "msg ok" : "msg";
  }

  function newRequestId() {
    if (crypto.randomUUID) return crypto.randomUUID();
    const b = crypto.getRandomValues(new Uint8Array(16));
    b[6] = (b[6] & 0x0f) | 0x40; b[8] = (b[8] & 0x3f) | 0x80;
    const h = [...b].map((x) => x.toString(16).padStart(2, "0")).join("");
    return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
  }

  let latestLoad = 0;
  async function load() {
    const generation = ++latestLoad;
    let r;
    try {
      r = await fetch("/api/state", { credentials: "same-origin", cache: "no-store" });
    } catch {
      setConn(true);
      scheduleReconnect();
      return false;
    }
    if (generation !== latestLoad) return false;
    if (r.status === 401) {
      closeEvents();
      setConn(false);
      state = null;
      camera.stop();
      closeZoom();
      viewer.update();
      if (linkCode) {
        const code = linkCode;
        linkCode = null;
        return register(code);
      }
      show("pair");
      return false;
    }
    if (!r.ok) { setConn(true); scheduleReconnect(); return false; }
    const incoming = await r.json();
    if (generation !== latestLoad) return false;
    state = incoming;
    linkCode = null;
    setConn(false);
    show("app");
    render();
    openEvents();
    return true;
  }

  function selectTab(name) {
    tab = name;
    if (state) { msg(""); render(); }
  }

  function render() {
    const s = state;
    if (!s.canControl && tab === "ctl") tab = "cam";
    if (!s.canCamera && tab === "cam") tab = "ctl";
    if (!s.canCamera) camera.stop();
    if (!s.canControl) closeZoom();
    $("tabs").hidden = !(s.canControl && s.canCamera);
    $("tabCtl").className = tab === "ctl" ? "on" : "";
    $("tabCam").className = tab === "cam" ? "on" : "";
    $("ctl").hidden = tab !== "ctl" || !s.canControl;
    $("cam").hidden = tab !== "cam" || !s.canCamera;
    if (!s.canControl && !s.canCamera) msg("この端末はPC側で使用を止められています");
    if (!s.transitioning && !busy && $("msg").className === "msg ok") msg("");

    const names = (scene) => scene.inputs.map((i) => i.name).join("・");
    $("pg").textContent = names(s.program) || "カメラが選ばれていません";
    $("pv").textContent = names(s.preview) || "なし";
    $("tr").hidden = !s.transitioning;
    $("confirm").hidden = s.instant;
    renderTiles(s);
    $("scenes").replaceChildren(...s.scenes.map((sc) => {
      const b = document.createElement("button");
      b.type = "button";
      b.className = s.preview.id === sc.id ? "on" : "";
      b.textContent = sc.name;
      b.addEventListener("click", () => send("/api/recall", { sceneId: sc.id }));
      return b;
    }));
    zoomSync();
    setBusy(busy);
    viewer.update();
  }

  // Tiles are kept between updates so that their pictures do not flicker.
  const tiles = new Map();
  function makeTile(ref) {
    const el = (tag, cls, text) => {
      const e = document.createElement(tag);
      if (cls) e.className = cls;
      if (text) e.textContent = text;
      if (tag === "button") e.type = "button";
      return e;
    };
    const t = { root: el("div", "tile"), name: el("div", "name"), canvas: el("canvas"), none: el("div", "none"), last: 0,
      pick: el("button", "wide", "切り替え"), use: el("button", "", "使用"), zoom: el("button", "", "拡大") };
    t.canvas.width = 320; t.canvas.height = 180;
    const frame = el("div", "frame"), row = el("div", "row");
    frame.append(t.canvas, t.none);
    row.append(t.pick, t.use, t.zoom);
    t.root.append(t.name, frame, row);
    t.pick.addEventListener("click", () => send("/api/select", { input: ref }));
    t.use.addEventListener("click", () => send("/api/use", { input: ref, use: !t.info.used }));
    t.zoom.addEventListener("click", () => openZoom(ref));
    return t;
  }
  function renderTiles(s) {
    const order = s.preview.inputs.map((i) => i.inputRef);
    const seen = new Set();
    s.inputs.forEach((i, index) => {
      seen.add(i.inputRef);
      let t = tiles.get(i.inputRef);
      if (!t) tiles.set(i.inputRef, t = makeTile(i.inputRef));
      t.info = i;
      const at = order.indexOf(i.inputRef);
      t.name.textContent = (at >= 0 ? `[${at + 1}] ` : "") + (i.inputRef === s.selfInput ? "この端末" : i.name);
      t.name.title = i.name;
      t.use.className = i.used ? "on" : "";
      t.use.setAttribute("aria-pressed", String(i.used));
      t.root.className = i.onAir ? "tile air" : "tile";
      const box = $("inputs");
      if (box.children[index] !== t.root) box.insertBefore(t.root, box.children[index] || null);
    });
    for (const [ref, t] of tiles) if (!seen.has(ref)) { t.root.remove(); tiles.delete(ref); }
    updateMissing();
  }
  function updateMissing() {
    const now = performance.now();
    for (const t of tiles.values()) {
      const none = now - t.last > 2500;
      t.none.hidden = !none;
      if (none) t.none.textContent = t.info.state;
    }
  }
  setInterval(updateMissing, 1000);

  function setBusy(v) {
    busy = v;
    for (const b of document.querySelectorAll("#ctl button")) b.disabled = v || connLost;
    if (state && state.transitioning) { $("take").disabled = true; $("cut").disabled = true; }
  }

  async function post(path, body) {
    return fetch(path, {
      method: "POST",
      credentials: "same-origin",
      cache: "no-store",
      headers: { "Content-Type": "application/json", "X-LanCamera-CSRF": state.csrf },
      body: JSON.stringify(body),
    });
  }

  // A network failure is retried once with the same requestId: the switcher ignores duplicates.
  async function request(path, extra) {
    const body = { requestId: newRequestId(), deviceId: state.deviceId, expectedStateVersion: state.stateVersion, ...extra };
    for (let attempt = 0; ; attempt++) {
      try { return await post(path, body); }
      catch { if (attempt === 1) return null; }
      await new Promise((res) => setTimeout(res, 800));
    }
  }

  async function send(path, extra) {
    if (busy || connLost || !state) return;
    setBusy(true);
    try {
      const r = await request(path, extra);
      if (!r) { msg("送信できませんでした。接続を確認してください"); setConn(true); scheduleReconnect(); return; }
      const res = await r.json().catch(() => ({}));
      await load();
      if (r.status !== 401) report(res);
    } finally {
      setBusy(false);
    }
  }

  function report(res) {
    switch (res.status) {
      case "Done": case "Duplicate": msg(res.message || "", true); break;
      case "StaleVersion": msg("状態が更新されたため再確認してください"); break;
      case "NotReady": msg(`映像が届いていない入力があります: ${(res.missing || []).map((m) => m.name).join("・")}`); break;
      case "Busy": msg("切替中です。終わってから操作してください"); break;
      case "WrongTarget": msg("接続先のPCが変わりました。画面を確認してください"); break;
      case "Forbidden": msg("操作が拒否されました。もう一度操作してください"); break;
      default: msg(res.message || "操作できませんでした"); break;
    }
  }

  function closeEvents() { if (es) { es.close(); es = null; } }
  function openEvents() {
    if (es) return;
    es = new EventSource("/api/events");
    es.addEventListener("state", (ev) => {
      setConn(false);
      let d; try { d = JSON.parse(ev.data); } catch { return; }
      if (!state || d.stateVersion !== state.stateVersion || d.listVersion !== state.listVersion) {
        if (!busy) load();
      }
    });
    es.onerror = () => {
      // Own reconnect loop: re-check registration (401) before opening a new stream.
      closeEvents();
      setConn(true);
      scheduleReconnect();
    };
  }
  function scheduleReconnect() {
    if (retryTimer) return;
    retryTimer = setTimeout(async () => { retryTimer = 0; await load(); }, 2000);
  }

  // ---- registration ---------------------------------------------------------------------------------------------

  async function register(code) {
    const pm = $("pairMsg");
    $("pairBtn").disabled = true;
    pm.textContent = "確認中…";
    try {
      const r = await fetch("/api/pair", {
        method: "POST", credentials: "same-origin", cache: "no-store",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ code, label: $("label").value }),
      });
      const res = await r.json().catch(() => ({}));
      if (r.ok) { pm.textContent = ""; $("code").value = ""; return await load(); }
      pm.textContent = res.message || "登録できませんでした";
    } catch {
      pm.textContent = "接続できませんでした";
    } finally {
      $("pairBtn").disabled = false;
    }
    show("pair");
    return false;
  }
  function pair() {
    const code = $("code").value.trim();
    if (/^\d{6}$/.test(code)) register(code);
    else $("pairMsg").textContent = "6桁の数字を入力してください";
  }

  async function logout() {
    if (!logoutArmed) {
      // Two-step instead of a native dialog: the first tap arms the button for 4 seconds.
      $("logout").textContent = "もう一度押すと登録を解除します";
      $("logout").classList.add("armed");
      logoutArmed = setTimeout(disarm, 4000);
      return;
    }
    disarm();
    if (!state) return;
    camera.stop();
    try { await post("/api/logout", { deviceId: state.deviceId }); } catch { /* ignored */ }
    await load();
  }
  function disarm() {
    clearTimeout(logoutArmed); logoutArmed = 0;
    $("logout").textContent = "この端末の登録を解除";
    $("logout").classList.remove("armed");
  }

  // ---- pictures from the PC --------------------------------------------------------------------------------------

  function socketUrl(path) { return `${location.protocol === "https:" ? "wss" : "ws"}://${location.host}${path}`; }

  const viewer = (() => {
    let ws = null, retry = 0;
    const wanted = () => !!state && state.canControl && state.hasVideo && !document.hidden && !$("ctl").hidden;
    const text = new TextDecoder();

    function paint(canvas, image) {
      if (canvas.width !== image.width || canvas.height !== image.height) { canvas.width = image.width; canvas.height = image.height; }
      canvas.getContext("2d").drawImage(image, 0, 0);
    }
    async function picture(from, data) {
      const head = new Uint8Array(data, 0, 2);
      const ref = text.decode(new Uint8Array(data, 2, head[1]));
      try {
        const image = await createImageBitmap(new Blob([new Uint8Array(data, 2 + head[1])], { type: "image/jpeg" }));
        if (head[0] === 0) $("program").getContext("2d").drawImage(image, 0, 0, 640, 360);
        else if (head[0] === 1) {
          const t = tiles.get(ref);
          if (t) { paint(t.canvas, image); t.last = performance.now(); t.none.hidden = true; }
        } else if (zoom && zoom.ref === ref) {
          if (zoom.image) zoom.image.close();
          zoom.image = image;
          drawZoom();
          image.keep = true;
        }
        if (!image.keep) image.close();
      } catch { /* a damaged picture is skipped */ }
      if (from.readyState === 1) from.send('{"ack":true}'); // the next one may come
    }
    function open() {
      const s = ws = new WebSocket(socketUrl("/ws/view"));
      s.binaryType = "arraybuffer";
      s.onopen = () => large();
      s.onmessage = (e) => { if (e.data instanceof ArrayBuffer) picture(s, e.data); };
      s.onclose = () => {
        if (ws !== s) return;
        ws = null;
        if (!retry) retry = setTimeout(() => { retry = 0; if (state) load(); }, 1500); // the permission may have changed
      };
    }
    function large() { if (ws && ws.readyState === 1) ws.send(JSON.stringify({ large: zoom ? zoom.ref : "" })); }
    const api = {
      large,
      update() {
        if (wanted()) { if (!ws && !retry) open(); }
        else if (ws) { const s = ws; ws = null; s.close(); }
      },
    };
    document.addEventListener("visibilitychange", api.update);
    return api;
  })();

  // ---- zoom and crop --------------------------------------------------------------------------------------------

  const MIN = 1 / 8;
  let zoom = null; // { ref, crop: {x, y, w}, image, touching, dirty }
  const clamp = (v, lo, hi) => Math.min(hi, Math.max(lo, v));

  function cropOf(ref) {
    const i = state && state.inputs.find((x) => x.inputRef === ref);
    const c = i && i.crop;
    // Width and height share one factor here; other shapes (made on the PC) are taken by their larger side.
    return c ? fit({ x: c.x, y: c.y, w: Math.max(c.w, c.h) }) : { x: 0, y: 0, w: 1 };
  }
  function fit(c) {
    const w = clamp(c.w, MIN, 1);
    return { w, x: clamp(c.x, 0, 1 - w), y: clamp(c.y, 0, 1 - w) };
  }
  function openZoom(ref) {
    const t = tiles.get(ref);
    zoom = { ref, crop: cropOf(ref), image: null, dirty: false };
    $("zoomName").textContent = t ? t.name.textContent : "";
    $("large").getContext("2d").clearRect(0, 0, $("large").width, $("large").height);
    $("zoom").hidden = false;
    drawZoom();
    viewer.large();
  }
  function closeZoom() {
    if (!zoom) return;
    commitZoom();
    if (zoom.image) zoom.image.close();
    zoom = null;
    pointers.clear();
    $("zoom").hidden = true;
    viewer.large();
  }
  function zoomSync() {
    if (!zoom) return;
    if (!state.inputs.some((i) => i.inputRef === zoom.ref)) { closeZoom(); return; }
    if (!pointers.size && !zoom.dirty && !cropBusy) { zoom.crop = cropOf(zoom.ref); drawZoom(); }
  }
  function drawZoom() {
    const c = zoom.crop;
    $("zoomRate").textContent = `${(1 / c.w).toFixed(1)}倍`;
    const i = zoom.image, large = $("large");
    if (!i) return;
    if (large.width !== i.width || large.height !== i.height) {
      large.width = i.width; large.height = i.height;
      large.style.setProperty("--shape", String(i.width / i.height));
    }
    large.getContext("2d").drawImage(i, c.x * i.width, c.y * i.height, c.w * i.width, c.w * i.height, 0, 0, i.width, i.height);
  }
  function moveZoom(crop) {
    zoom.crop = fit(crop);
    zoom.dirty = true;
    drawZoom();
  }
  /** Zooms by a factor keeping the point (u, v) of the picture on screen in place. */
  function zoomAt(base, factor, u, v, toU = u, toV = v) {
    const w = clamp(base.w / factor, MIN, 1);
    return { w, x: base.x + u * base.w - toU * w, y: base.y + v * base.w - toV * w };
  }

  // Only the newest crop is worth sending: while one is under way, later ones replace each other.
  let cropBusy = false, cropNext = null;
  function commitZoom() {
    if (!zoom || !zoom.dirty) return;
    zoom.dirty = false;
    const c = zoom.crop;
    cropNext = { input: zoom.ref, crop: { x: c.x, y: c.y, w: c.w, h: c.w } };
    sendCrops();
  }
  async function sendCrops() {
    if (cropBusy) return;
    cropBusy = true;
    try {
      while (cropNext && state) {
        const body = cropNext;
        cropNext = null;
        const r = await request("/api/crop", body);
        if (!r) { msg("送信できませんでした。接続を確認してください"); setConn(true); scheduleReconnect(); break; }
        const res = await r.json().catch(() => ({}));
        if (res.status !== "Done" && res.status !== "Duplicate") { report(res); break; }
      }
    } finally {
      cropBusy = false;
    }
    await load();
  }

  const pointers = new Map();
  let gesture = null; // start of the current one- or two-finger movement
  function at(e) {
    const r = $("large").getBoundingClientRect();
    return { u: (e.clientX - r.left) / r.width, v: (e.clientY - r.top) / r.height };
  }
  function grip() {
    const p = [...pointers.values()];
    if (!p.length) return null;
    if (p.length === 1) return { u: p[0].u, v: p[0].v, d: 0 };
    return { u: (p[0].u + p[1].u) / 2, v: (p[0].v + p[1].v) / 2, d: Math.hypot((p[0].u - p[1].u) * 16, (p[0].v - p[1].v) * 9) };
  }
  function restart() { const g = grip(); gesture = g && zoom ? { from: g, base: zoom.crop } : null; }
  const stage = $("stage");
  stage.addEventListener("pointerdown", (e) => {
    if (!zoom || pointers.size >= 2 || e.button > 0) return;
    stage.setPointerCapture(e.pointerId);
    pointers.set(e.pointerId, at(e));
    restart();
  });
  stage.addEventListener("pointermove", (e) => {
    if (!zoom || !pointers.has(e.pointerId)) return;
    pointers.set(e.pointerId, at(e));
    const g = grip(), s = gesture;
    const factor = s.from.d > 0 && g.d > 0 ? g.d / s.from.d : 1;
    moveZoom(zoomAt(s.base, factor, s.from.u, s.from.v, g.u, g.v));
  });
  function release(e) {
    if (!pointers.delete(e.pointerId)) return;
    restart();
    if (!pointers.size) commitZoom();
  }
  stage.addEventListener("pointerup", release);
  stage.addEventListener("pointercancel", release);
  let wheelTimer = 0;
  stage.addEventListener("wheel", (e) => {
    if (!zoom) return;
    e.preventDefault();
    const p = at(e);
    const step = e.deltaMode === 1 ? e.deltaY * 33 : e.deltaY;
    moveZoom(zoomAt(zoom.crop, Math.exp(-clamp(step, -200, 200) * 0.0016), clamp(p.u, 0, 1), clamp(p.v, 0, 1)));
    commitLater();
  }, { passive: false });
  function commitLater() {
    clearTimeout(wheelTimer);
    wheelTimer = setTimeout(() => { if (!pointers.size) commitZoom(); }, 250);
  }
  function stepZoom(factor) { if (zoom) { moveZoom(zoomAt(zoom.crop, factor, 0.5, 0.5)); commitLater(); } }

  // ---- camera of this device ------------------------------------------------------------------------------------

  const camera = (() => {
    const KEY = 1, DELTA = 2, JPEG = 3;
    const video = $("self");
    const canvas = document.createElement("canvas");
    canvas.width = WIDTH; canvas.height = HEIGHT;
    const ctx = canvas.getContext("2d", { alpha: false });
    let stream = null, session = 0, ws = null, encoder = null, reader = null, wake = null;
    let wantKey = true, lastKey = 0, lastFrame = 0, jpegBusy = false, h264 = false, devices = [], sent = 0;

    function say(text, ok) { $("camMsg").textContent = text || ""; $("camMsg").className = ok ? "msg ok" : "msg"; }
    function controls() {
      const on = !!stream;
      $("start").hidden = on;
      $("stop").hidden = !on;
      $("live").hidden = !on;
      $("device").hidden = devices.length < 2;
      $("flip").hidden = !on || devices.length < 2 || !/iPhone|iPad|Android/.test(deviceName());
    }
    // Sending this app's own output back would make a picture-in-picture loop.
    const ours = (label) => /LanCamera/i.test(label || "");

    async function list() {
      devices = (await navigator.mediaDevices.enumerateDevices()).filter((d) => d.kind === "videoinput" && !ours(d.label));
      const select = $("device"), current = stream && stream.getVideoTracks()[0].getSettings().deviceId;
      select.replaceChildren(...devices.map((d, i) => {
        const o = document.createElement("option");
        o.value = d.deviceId;
        o.textContent = d.label || `カメラ${i + 1}`;
        o.selected = d.deviceId === current;
        return o;
      }));
    }
    const size = { width: { ideal: WIDTH }, height: { ideal: HEIGHT }, frameRate: { ideal: 30, max: 30 } };
    async function capture(choice) {
      let s = await navigator.mediaDevices.getUserMedia({ audio: false, video: { ...choice, ...size } });
      if (!ours(s.getVideoTracks()[0].label)) return s;
      s.getTracks().forEach((t) => t.stop());
      await list();
      if (!devices.length) throw new DOMException("", "NotFoundError");
      s = await navigator.mediaDevices.getUserMedia({ audio: false, video: { deviceId: { exact: devices[0].deviceId }, ...size } });
      return s;
    }
    function reason(e) {
      switch (e.name) {
        case "NotAllowedError": case "SecurityError": return "カメラの使用が許可されていません。ブラウザーの設定で許可してください";
        case "NotFoundError": case "OverconstrainedError": return "使えるカメラがありません";
        case "NotReadableError": return "カメラを開けません。ほかのアプリが使用中の可能性があります";
        default: return "カメラを開けませんでした";
      }
    }

    async function start(choice) {
      if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) { say("この接続ではカメラを使えません。httpsで始まるアドレスを開いてください"); return; }
      stop();
      const mine = ++session;
      $("start").disabled = true;
      say("カメラを開いています…", true);
      try {
        const s = await capture(choice);
        if (mine !== session) { s.getTracks().forEach((t) => t.stop()); return; }
        stream = s;
      } catch (e) {
        if (mine === session) { say(reason(e)); controls(); }
        return;
      } finally {
        $("start").disabled = false;
      }
      const track = stream.getVideoTracks()[0];
      track.addEventListener("ended", () => { if (mine === session) { stop(); say("カメラが切断されました"); } });
      video.srcObject = stream;
      video.play().catch(() => { });
      await list().catch(() => { });
      if (mine !== session) return;
      controls();
      h264 = await supportsH264();
      if (mine !== session) return;
      keepAwake();
      connect(mine);
      clock(mine, track);
    }

    const config = {
      codec: "avc1.42E01F", width: WIDTH, height: HEIGHT, bitrate: 3_000_000, framerate: 30,
      latencyMode: "realtime", avc: { format: "annexb" },
    };
    async function supportsH264() {
      if (typeof VideoEncoder === "undefined") return false;
      try { return (await VideoEncoder.isConfigSupported(config)).supported === true; } catch { return false; }
    }

    function connect(mine) {
      const s = ws = new WebSocket(socketUrl("/ws/camera"));
      s.binaryType = "arraybuffer";
      let opened = false;
      s.onopen = () => { opened = true; wantKey = true; sent = 0; say("接続しました", true); };
      s.onmessage = (e) => { if (e.data === "keyframe") wantKey = true; };
      s.onclose = async (e) => {
        if (mine !== session || ws !== s) return;
        ws = null;
        if (e.code === 4001) { stop(); say("別の画面で送信を始めたため、ここでは停止しました"); return; }
        if (e.code === 4002) { stop(); say("PCで受け取れるブラウザーのカメラが上限に達しています"); return; }
        say("再接続中…");
        if (!opened) await load(); // registration or permission may have changed
        setTimeout(() => { if (mine === session && !ws && stream) connect(mine); }, 1500);
      };
    }

    // One tick per camera frame. The frame reader also runs in a background tab of a PC, the video callback does not.
    async function clock(mine, track) {
      if (typeof MediaStreamTrackProcessor !== "undefined") {
        const r = reader = new MediaStreamTrackProcessor({ track }).readable.getReader();
        try {
          while (mine === session) {
            const { value, done } = await r.read();
            if (done) return;
            if (mine === session) frame(document.hidden ? value : video, document.hidden ? value.displayWidth : video.videoWidth, document.hidden ? value.displayHeight : video.videoHeight);
            value.close();
          }
        } catch { /* reader was cancelled */ }
        return;
      }
      const tick = () => {
        if (mine !== session) return;
        frame(video, video.videoWidth, video.videoHeight);
        next();
      };
      const next = () => video.requestVideoFrameCallback ? video.requestVideoFrameCallback(tick) : setTimeout(tick, 33);
      next();
    }

    function frame(source, w, h) {
      const now = performance.now();
      if (!w || !h || !ws || ws.readyState !== 1 || ws.bufferedAmount > 256 * 1024) return;
      if (now - lastFrame < (h264 ? 28 : 66)) return;
      if (h264 ? encoder && encoder.encodeQueueSize > 2 : jpegBusy) return;
      lastFrame = now;
      const scale = Math.min(WIDTH / w, HEIGHT / h);
      const dw = Math.round(w * scale), dh = Math.round(h * scale);
      if (dw < WIDTH || dh < HEIGHT) { ctx.fillStyle = "#000"; ctx.fillRect(0, 0, WIDTH, HEIGHT); }
      ctx.drawImage(source, (WIDTH - dw) / 2, (HEIGHT - dh) / 2, dw, dh);
      if (h264) encode(now); else picture();
    }
    function push(type, bytes) {
      if (!ws || ws.readyState !== 1) return;
      const m = new Uint8Array(bytes.byteLength + 1);
      m[0] = type;
      m.set(bytes, 1);
      ws.send(m);
      if (sent++ === 0) say("送信中", true);
    }
    function encode(now) {
      try {
        if (!encoder || encoder.state === "closed") {
          const mine = session;
          encoder = new VideoEncoder({
            output: (chunk) => {
              if (mine !== session) return;
              const data = new Uint8Array(chunk.byteLength);
              chunk.copyTo(data);
              push(chunk.type === "key" ? KEY : DELTA, data);
            },
            error: () => { if (mine === session) { h264 = false; encoder = null; } }, // go on with pictures
          });
          encoder.configure(config);
          wantKey = true;
        }
        const keyFrame = wantKey || now - lastKey > 2000;
        if (keyFrame) { wantKey = false; lastKey = now; }
        const f = new VideoFrame(canvas, { timestamp: Math.round(now * 1000) });
        try { encoder.encode(f, { keyFrame }); } finally { f.close(); }
      } catch {
        h264 = false;
        encoder = null;
      }
    }
    function picture() {
      const mine = session;
      jpegBusy = true;
      canvas.toBlob(async (blob) => {
        try { if (blob && mine === session) push(JPEG, new Uint8Array(await blob.arrayBuffer())); }
        finally { jpegBusy = false; }
      }, "image/jpeg", 0.75);
    }

    async function keepAwake() {
      try { if (navigator.wakeLock && !document.hidden) wake = await navigator.wakeLock.request("screen"); } catch { /* battery saver etc. */ }
      if (!stream) sleep();
    }
    function sleep() { if (wake) wake.release().catch(() => { }); wake = null; }
    document.addEventListener("visibilitychange", () => { if (stream && !document.hidden) keepAwake(); });

    function stop() {
      session++;
      if (reader) reader.cancel().catch(() => { });
      reader = null;
      if (encoder && encoder.state !== "closed") encoder.close();
      encoder = null;
      if (ws) { const s = ws; ws = null; s.close(); }
      if (stream) stream.getTracks().forEach((t) => t.stop());
      stream = null;
      video.srcObject = null;
      sleep();
      say("");
      controls();
    }
    function flip() {
      const facing = stream && stream.getVideoTracks()[0].getSettings().facingMode;
      start({ facingMode: facing === "environment" ? "user" : "environment" });
    }
    controls();
    return { start, stop, flip, active: () => !!stream };
  })();

  // ---- wiring ---------------------------------------------------------------------------------------------------

  $("pairBtn").addEventListener("click", pair);
  $("code").addEventListener("keydown", (e) => { if (e.key === "Enter") pair(); });
  $("tabCtl").addEventListener("click", () => selectTab("ctl"));
  $("tabCam").addEventListener("click", () => selectTab("cam"));
  $("take").addEventListener("click", () => send("/api/take"));
  $("cut").addEventListener("click", () => send("/api/cut"));
  $("logout").addEventListener("click", logout);
  $("start").addEventListener("click", () => camera.start($("device").value ? { deviceId: { exact: $("device").value } } : { facingMode: "environment" }));
  $("stop").addEventListener("click", () => camera.stop());
  $("flip").addEventListener("click", () => camera.flip());
  $("device").addEventListener("change", () => { if (camera.active()) camera.start({ deviceId: { exact: $("device").value } }); });
  $("zoomClose").addEventListener("click", closeZoom);
  $("zoomReset").addEventListener("click", () => { if (zoom) { moveZoom({ x: 0, y: 0, w: 1 }); commitZoom(); } });
  $("zoomIn").addEventListener("click", () => stepZoom(1.25));
  $("zoomOut").addEventListener("click", () => stepZoom(0.8));
  addEventListener("keydown", (e) => { if (e.key === "Escape") closeZoom(); });
  load();
})();
