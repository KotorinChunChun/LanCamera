// LanCamera browser page: controller and camera. No external resources, no alert/confirm/prompt.
// Used twice: by the page of the PC itself (last lines) and by the SharePoint page, which carries the same requests over
// WebRTC. Everything that differs comes in through env.
"use strict";
function lanCameraPage(env) {
  const { fetch, EventSource, WebSocket, root } = env;
  const $ = (id) => root.getElementById(id);
  const LONG = 1280, SHORT = 720; // what the camera sends; upright when the device is held upright
  let state = null;       // last /api/state
  let busy = false;       // an operation is in flight
  let es = null;          // EventSource
  let retryTimer = 0;
  let logoutArmed = 0;
  let connLost = false;   // operations are disabled while disconnected
  let tab = null;         // "ctl", "cam", or null: not chosen yet
  let mode = "medium";    // the list of cameras: "list" (names only), "small", "medium", "large"

  // How this device likes the page.
  const kept = {
    get(key) { try { return localStorage.getItem("lancamera." + key); } catch { return null; } },
    set(key, value) { try { localStorage.setItem("lancamera." + key, value); } catch { /* private browsing */ } },
  };
  if (["ctl", "cam"].includes(kept.get("view"))) tab = kept.get("view");
  let control = false; // コントロール: allowed here after opening the controller, until the camera screen or another PC is chosen. Never kept.

  // The QR code carries the one-time code in the fragment. Take it out of the address at once.
  let linkCode = null;
  function readLinkCode() {
    const m = /^#c=(\d{6}|[\w-]{22})$/.exec(location.hash);
    if (!location.hash) return;
    history.replaceState(null, "", location.pathname);
    if (m) linkCode = m[1];
  }
  if (env.pairing) {
    readLinkCode();
    addEventListener("hashchange", () => { readLinkCode(); if (linkCode && !state) load(); });
  }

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
      lock();
      camera.stop();
      closeZoom();
      viewer.update();
      if (linkCode) {
        const code = linkCode;
        linkCode = null;
        return register(code);
      }
      show(env.pairing ? "pair" : "loading");
      return false;
    }
    if (!r.ok) { setConn(true); scheduleReconnect(); return false; }
    const incoming = await r.json();
    if (generation !== latestLoad) return false;
    const first = !state;
    state = incoming;
    linkCode = null;
    setConn(false);
    show("app");
    render();
    openEvents();
    if (first && state.canControl && !control && (tab === "ctl" || !state.canCamera)) ask(true);
    return true;
  }

  function selectTab(name) {
    tab = name;
    kept.set("view", name);
    if (state) { msg(""); render(); }
  }
  /** The controller opens only after a yes; without it the screen stays as it was. */
  function openControl() { if (!control) ask(true); else if (tab !== "ctl") selectTab("ctl"); }
  function openCamera() { lock(); selectTab("cam"); camera.prepareIfAllowed(true); }
  function ask(on) {
    $("ask").hidden = !on;
    if (on) $("askYes").focus();
  }
  function answer(yes) {
    if ($("ask").hidden) return;
    ask(false);
    if (yes && state && state.canControl) { control = true; selectTab("ctl"); }
    else if (tab === "ctl") { tab = null; kept.set("view", ""); if (state) render(); }
  }
  /** Also leaves no old picture behind. */
  function lock() {
    ask(false);
    control = false;
    closeZoom();
    wipe(true, true);
  }

  function render() {
    const s = state;
    if (!s.canControl) { lock(); if (s.canCamera) tab = "cam"; }
    const view = tab === "ctl" ? (control ? "ctl" : null) : tab === "cam" && s.canCamera ? "cam" : null;
    $("choose").hidden = !!view;
    $("asCtl").hidden = !s.canControl;
    $("asCam").hidden = !s.canCamera;
    if (!s.canCamera) camera.stop();
    if (view === "cam") { camera.controls(); camera.prepareIfAllowed(); }
    $("tabs").hidden = !(view && s.canControl && s.canCamera);
    $("tabCtl").className = view === "ctl" ? "on" : "";
    $("tabCam").className = view === "cam" ? "on" : "";
    $("ctl").hidden = view !== "ctl" || !s.canControl;
    $("cam").hidden = view !== "cam" || !s.canCamera;
    if (!s.canControl && !s.canCamera) msg("この端末はPC側で使用を止められています");
    if (!s.transitioning && !busy && $("msg").className === "msg ok") msg("");

    const names = (scene) => scene.inputs.map((i) => i.name).join("・");
    $("pg").textContent = names(s.program) || "カメラが選ばれていません";
    $("pv").textContent = names(s.preview) || "なし";
    $("tr").hidden = !s.transitioning;
    $("confirm").hidden = s.instant;
    const planned = !s.instant && s.canPreview === true && s.hasVideo;
    $("planned").hidden = $("cancel").hidden = !planned;
    $("main").classList.toggle("studio", planned);
    $("qr").hidden = typeof s.programQr !== "boolean"; // a PC of an older version does not tell
    $("qr").className = s.programQr ? "on" : "";
    $("qr").setAttribute("aria-pressed", String(!!s.programQr));
    $("saveScene").hidden = !s.canSaveScene; // the same
    // Told also to a device that is only a camera and sees nothing of the program.
    const air = !!s.selfOnAir;
    $("selfAir").hidden = !air;
    $("displayAir").hidden = !air || !camera.sharing();
    $("selfFrame").classList.toggle("pg", air);
    renderLayouts(s);
    renderTiles(s);
    lensResult(s);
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

  // The same choices as in the window of the PC, which tells them; a PC of an older version does not.
  function renderLayouts(s) {
    const box = $("layouts"), choices = s.layouts || [], key = JSON.stringify(choices);
    box.hidden = !choices.length;
    if (box.dataset.key !== key) {
      box.dataset.key = key;
      box.replaceChildren(...choices.map((c) => {
        const b = document.createElement("button");
        b.type = "button";
        b.textContent = c.name;
        b.dataset.layout = c.id;
        b.addEventListener("click", () => send("/api/layout", { layout: c.id }));
        return b;
      }));
    }
    for (const b of box.children) {
      b.className = b.dataset.layout === s.layout ? "on" : "";
      b.setAttribute("aria-pressed", String(b.dataset.layout === s.layout));
    }
  }

  // Lenses of a sending phone. The list is rebuilt only when it changed, so an open one stays open.
  let askedLens = null; // { ref, id }
  function lensList(ref, element) {
    const e = element || document.createElement("select");
    e.className = "lens";
    e.hidden = true;
    e.setAttribute("aria-label", "レンズ");
    e.addEventListener("change", async () => {
      const id = e.value;
      askedLens = { ref: ref(), id };
      if (zoom) zoom.quiet = performance.now() + 6000; // no picture while the phone changes over
      await send("/api/lens", { input: ref(), lens: id });
      if (state) render(); // shows the real choice if it was refused
    });
    return e;
  }
  function showLenses(e, i) {
    const lenses = (i && i.lenses) || [];
    e.hidden = lenses.length < 2;
    const key = JSON.stringify(lenses);
    if (e.dataset.key !== key) {
      e.dataset.key = key;
      e.replaceChildren(...lenses.map((l) => { const o = document.createElement("option"); o.value = l.id; o.textContent = l.name; return o; }));
    }
    if (e.value !== (i && i.lens)) e.value = (i && i.lens) || "";
  }
  function lensResult(s) {
    if (!askedLens) return;
    const i = s.inputs.find((x) => x.inputRef === askedLens.ref);
    if (!i || i.lensFailed !== askedLens.id) return;
    askedLens = null;
    msg("レンズを切り替えられませんでした");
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
    const t = { root: el("div", "tile"), name: el("div", "name"), canvas: el("canvas"), none: el("span", "none"), last: 0,
      label: el("button", "pickname"), pick: el("button", "pick", "単一"), use: el("button", "use", "追加"), lens: lensList(() => ref), frame: el("button", "frame") };
    t.canvas.width = 320; t.canvas.height = 180;
    const row = el("div", "row");
    t.frame.append(t.canvas, t.none);
    row.append(t.pick, t.use);
    t.root.append(t.name, t.label, t.frame, row, t.lens);
    t.pick.addEventListener("click", () => send("/api/select", { input: ref }));
    t.use.addEventListener("click", () => send("/api/use", { input: ref, use: !t.info.used }));
    for (const b of [t.frame, t.label]) b.addEventListener("click", () => openZoom(ref));
    draggable(t, ref);
    return t;
  }

  // A tile is dragged onto another one and takes its place: at once with a mouse, after a long press with a finger,
  // because a finger that moves at once scrolls the page.
  let drag = null; // { ref, t, id, x, y, left, top, on, over, timer }
  function draggable(t, ref) {
    t.root.addEventListener("pointerdown", (e) => {
      if (drag || e.button || !state || !state.layouts || e.target.closest(".row, select")) return;
      const box = $("inputs").getBoundingClientRect();
      drag = { ref, t, id: e.pointerId, x: e.clientX, y: e.clientY, left: box.left, top: box.top, on: false, over: null, mouse: e.pointerType === "mouse", timer: 0 };
      if (!drag.mouse) drag.timer = setTimeout(startDrag, 400);
    });
    t.root.addEventListener("touchmove", (e) => { if (drag && drag.on) e.preventDefault(); }, { passive: false });
    t.root.addEventListener("contextmenu", (e) => { if (drag && !drag.mouse) e.preventDefault(); });
    t.root.addEventListener("dragstart", (e) => e.preventDefault());
    t.root.addEventListener("click", (e) => { if (t.dragged) { e.stopPropagation(); e.preventDefault(); } }, true);
  }
  function startDrag() {
    if (!drag) return;
    drag.on = true;
    drag.t.root.classList.add("drag");
  }
  function endDrag() {
    if (!drag) return;
    const { t, over, on, timer } = drag;
    clearTimeout(timer);
    drag = null;
    t.root.classList.remove("drag");
    t.root.style.transform = "";
    if (over) over.root.classList.remove("drop");
    if (!on) return;
    t.dragged = true; // the click that follows is not meant for the picture
    setTimeout(() => { t.dragged = false; }, 50);
  }
  addEventListener("pointermove", (e) => {
    if (!drag || e.pointerId !== drag.id) return;
    if (!drag.on) {
      if (Math.hypot(e.clientX - drag.x, e.clientY - drag.y) < 8) return;
      if (!drag.mouse) return endDrag();
      startDrag();
    }
    const box = $("inputs").getBoundingClientRect(); // may have scrolled meanwhile
    drag.t.root.style.transform = `translate(${e.clientX - drag.x - box.left + drag.left}px, ${e.clientY - drag.y - box.top + drag.top}px)`;
    let over = null;
    for (const t of tiles.values()) {
      const r = t.root.getBoundingClientRect();
      if (t !== drag.t && e.clientX >= r.left && e.clientX < r.right && e.clientY >= r.top && e.clientY < r.bottom) over = t;
    }
    if (over === drag.over) return;
    if (drag.over) drag.over.root.classList.remove("drop");
    drag.over = over;
    if (over) { over.root.classList.add("drop"); over.root.scrollIntoView({ block: "nearest" }); }
  });
  addEventListener("pointerup", (e) => {
    if (!drag || e.pointerId !== drag.id) return;
    const { ref, t, over, on } = drag;
    endDrag();
    if (!on || !over || !over.root.isConnected || !t.root.isConnected) return;
    const roots = [...$("inputs").children], to = roots.indexOf(over.root);
    const next = roots.indexOf(t.root) < to ? roots[to + 1] : over.root;
    const before = [...tiles].find(([, x]) => x.root === next);
    send("/api/move", { input: ref, before: before ? before[0] : null });
  });
  addEventListener("pointercancel", (e) => { if (drag && e.pointerId === drag.id) endDrag(); });

  function renderTiles(s) {
    const order = s.preview.inputs.map((i) => i.inputRef);
    const seen = new Set();
    s.inputs.forEach((i, index) => {
      seen.add(i.inputRef);
      let t = tiles.get(i.inputRef);
      if (!t) tiles.set(i.inputRef, t = makeTile(i.inputRef));
      t.info = i;
      const at = order.indexOf(i.inputRef);
      t.name.textContent = (at >= 0 ? `[${at + 1}] ` : "") + (i.inputRef === s.selfInput ? i.name.replace(/（ブラウザー）$/, "") + "（この端末）" : i.name);
      if (i.state === "復帰確認中") t.name.textContent += "（復帰確認中）";
      t.name.title = i.name;
      t.label.textContent = t.name.textContent + (i.pcNotReceiving ? "（PCの受信がオフ）" : "");
      t.label.setAttribute("aria-label", `${i.name} を拡大`);
      showLenses(t.lens, i);
      t.frame.setAttribute("aria-label", `${i.name} を拡大`);
      t.use.textContent = i.used ? "除外" : "追加";
      t.pick.classList.toggle("on", i.used && order.length === 1);
      t.root.classList.toggle("air", i.onAir);
      const box = $("inputs");
      if (box.children[index] !== t.root) box.insertBefore(t.root, box.children[index] || null);
    });
    for (const [ref, t] of tiles) if (!seen.has(ref)) { if (drag && (drag.t === t || drag.over === t)) endDrag(); t.root.remove(); tiles.delete(ref); }
    $("count").textContent = `　${s.inputs.length}台`;
    updateMissing();
  }
  function updateMissing() {
    const now = performance.now();
    for (const t of tiles.values()) {
      const none = t.info.pcNotReceiving || now - t.last > 2500;
      t.none.hidden = !none;
      if (none) t.none.textContent = t.info.pcNotReceiving ? "PCの受信がオフ" : t.info.state;
    }
  }
  setInterval(updateMissing, 1000);

  function setBusy(v) {
    busy = v;
    for (const b of root.querySelectorAll("#ctl button:not(.fold):not(.mode):not(#pin), .lens")) b.disabled = v || connLost;
    // Nothing would be seen of it; one that is used can still be taken out.
    for (const t of tiles.values()) if (t.info.pcNotReceiving) { t.pick.disabled = true; if (!t.info.used) t.use.disabled = true; }
    if (state && state.transitioning) $("take").disabled = $("cut").disabled = $("cancel").disabled = true;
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
      if (r.ok) {
        pm.textContent = ""; $("code").value = "";
        // Registered: nothing is sent or received until it is chosen here.
        tab = null;
        kept.set("view", "");
        return await load();
      }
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
    const open_ = (group) => !$(group).classList.contains("folded");
    /** Only what is on the screen is asked for. */
    function wish() {
      const on = !!state && state.canControl && state.hasVideo && control && !camera.sharing() && !document.hidden && !$("ctl").hidden;
      const program = on && open_("main") && !zoom;
      return { program, preview: program && !$("planned").hidden, tiles: on && mode !== "list" && open_("cameras"), large: on && zoom ? zoom.ref : "" };
    }
    let told = "";
    const clocks = { program: {}, preview: {} };
    function checkSignal() {
      const w = wish(), now = performance.now();
      for (const key of ["program", "preview"]) {
        const c = clocks[key], label = $(key === "program" ? "pgLost" : "pvLost");
        const id = key === "preview" ? state?.stateVersion : 0;
        if (!w[key] || c.version !== id) {
          if (c.start) $(key).getContext("2d").clearRect(0, 0, 640, 360);
          c.start = c.last = 0;
          c.version = id;
        }
        if (!w[key]) { label.hidden = true; continue; }
        if (!c.start) c.start = now;
        const age = Math.floor((now - (c.last || c.start)) / 1000);
        label.hidden = !!c.last && age < 3;
        label.textContent = age >= 3 ? "映像更新停止・" + age + "秒経過" : "映像を待っています";
      }
    }
    setInterval(checkSignal, 500);
    const text = new TextDecoder();

    function paint(canvas, image) {
      if (canvas.width !== image.width || canvas.height !== image.height) { canvas.width = image.width; canvas.height = image.height; }
      canvas.getContext("2d").drawImage(image, 0, 0);
    }
    async function picture(from, data) {
      const head = new Uint8Array(data, 0, 2);
      if (from !== ws) return;
      const ref = text.decode(new Uint8Array(data, 2, head[1]));
      try {
        const image = await createImageBitmap(new Blob([new Uint8Array(data, 2 + head[1])], { type: "image/jpeg" }));
        if (from !== ws) { image.close(); return; } // switched off meanwhile
        const w = wish(); // one that was on its way when it was switched off is not shown
        if (head[0] === 0) {
          if (!w.program) { image.close(); if (from.readyState === 1) from.send('{"ack":true}'); return; }
          programShape = image.width / image.height;
          $("program").getContext("2d").drawImage(image, 0, 0, 640, 360);
          clocks.program.last = performance.now();
          $("pgLost").hidden = true;
        } else if (head[0] === 3) {
          if (w.preview && ref === String(state.stateVersion)) {
            $("preview").getContext("2d").drawImage(image, 0, 0, 640, 360);
            clocks.preview.last = performance.now();
            $("pvLost").hidden = true;
          }
        }
        else if (head[0] === 1) {
          const t = tiles.get(ref);
          if (t && w.tiles) { paint(t.canvas, image); t.last = performance.now(); t.none.hidden = true; }
        } else if (zoom && zoom.ref === ref) {
          if (zoom.image) zoom.image.close();
          zoom.image = image;
          zoom.last = performance.now();
          if ((zoom.lost || !$("lost").hidden) && known()) watchZoom();
          drawZoom();
          image.keep = true;
        }
        if (!image.keep) image.close();
      } catch { /* a damaged picture is skipped */ }
      if (from !== ws) return;
      if (from.readyState === 1) from.send('{"ack":true}'); // the next one may come
    }
    function open() {
      const s = ws = new WebSocket(socketUrl("/ws/view"));
      s.binaryType = "arraybuffer";
      s.onopen = () => { told = ""; tell(); };
      s.onmessage = (e) => { if (e.data instanceof ArrayBuffer) picture(s, e.data); };
      s.onclose = () => {
        if (ws !== s) return;
        ws = null;
        if (!retry) retry = setTimeout(() => { retry = 0; if (state) load(); }, 1500); // the permission may have changed
      };
    }
    function tell() {
      const w = JSON.stringify(wish());
      if (!ws || ws.readyState !== 1 || w === told) return;
      told = w;
      ws.send(w);
    }
    const api = {
      update() {
        checkSignal();
        const w = wish();
        if (w.program || w.tiles || w.large) { if (ws) tell(); else if (!retry) open(); }
        else if (ws) { const s = ws; ws = null; s.close(); }
      },
    };
    document.addEventListener("visibilitychange", api.update);
    return api;
  })();

  /** What is no longer received leaves no old picture behind. */
  function wipe(program, list) {
    const clear = (c) => c.getContext("2d").clearRect(0, 0, c.width, c.height);
    if (program) { clear($("program")); clear($("preview")); }
    if (list) for (const t of tiles.values()) { clear(t.canvas); t.last = 0; t.none.hidden = false; }
  }

  // ---- folding and the look of the list ----------------------------------------------------------------------------------------

  for (const b of root.querySelectorAll(".fold")) {
    const set = (open) => { b.setAttribute("aria-expanded", String(open)); $(b.dataset.fold).classList.toggle("folded", !open); };
    set(kept.get("fold." + b.dataset.fold) !== "1");
    b.addEventListener("click", () => {
      const open = b.getAttribute("aria-expanded") !== "true";
      set(open);
      kept.set("fold." + b.dataset.fold, open ? "0" : "1");
      if (!open) wipe(b.dataset.fold === "main", b.dataset.fold === "cameras");
      viewer.update();
    });
  }
  function setPinned(on) {
    $("ctl").classList.toggle("pinned", on);
    $("pin").classList.toggle("on", on);
    $("pin").setAttribute("aria-pressed", String(on));
  }
  setPinned(kept.get("pin") !== "0");
  $("pin").addEventListener("click", () => {
    const on = $("pin").getAttribute("aria-pressed") !== "true";
    kept.set("pin", on ? "1" : "0");
    setPinned(on);
  });
  function setListMode(m) {
    mode = m;
    $("inputs").dataset.mode = m;
    for (const b of $("modes").children) {
      b.classList.toggle("on", b.dataset.mode === m);
      b.setAttribute("aria-pressed", String(b.dataset.mode === m));
    }
    if (m === "list") wipe(false, true); // names only: no pictures of the list are received
    viewer.update();
  }
  for (const b of $("modes").children) b.addEventListener("click", () => { kept.set("list", b.dataset.mode); setListMode(b.dataset.mode); });

  // ---- zoom and crop --------------------------------------------------------------------------------------------

  const MIN = 1 / 8;
  let zoom = null; // { ref, name, crop: {x, y, w, h}, image, dirty, last: time of the last picture, lost: since when, or 0 }
  let programShape = 16 / 9;
  setListMode(["list", "small", "medium", "large"].includes(kept.get("list")) ? kept.get("list") : "medium");
  const clamp = (v, lo, hi) => Math.min(hi, Math.max(lo, v));

  function cropOf(ref) {
    const i = state && state.inputs.find((x) => x.inputRef === ref);
    return fit((i && i.crop) || { x: 0, y: 0, w: 1, h: 1 });
  }
  function fit(c) {
    const w = clamp(c.w, MIN, 1), h = clamp(c.h, MIN, 1);
    return { w, h, x: clamp(c.x, 0, 1 - w), y: clamp(c.y, 0, 1 - h) };
  }
  function openZoom(ref) {
    const t = tiles.get(ref);
    if (t && t.info.pcNotReceiving) {
      msg("PCの「映像を受信」がオフのため、拡大できません");
      env.toTop();
      return;
    }
    zoom = { ref, name: t ? t.name.textContent : "", crop: cropOf(ref), image: null, dirty: false, last: performance.now(), lost: 0, quiet: 0, opened: performance.now() };
    showLenses($("zoomLens"), t && t.info);
    $("lost").hidden = true;
    $("zoomName").textContent = zoom.name;
    $("large").getContext("2d").clearRect(0, 0, $("large").width, $("large").height);
    $("zoom").hidden = false;
    drawZoom();
    viewer.update();
  }
  function closeZoom() {
    if (!zoom) return;
    commitZoom();
    if (zoom.image) zoom.image.close();
    zoom = null;
    pointers.clear();
    $("zoom").hidden = true;
    viewer.update();
  }
  function zoomSync() {
    if (!zoom) return;
    watchZoom();
    if (!zoom || !known()) return;
    showLenses($("zoomLens"), state.inputs.find((i) => i.inputRef === zoom.ref));
    if (!pointers.size && !zoom.dirty && !cropBusy) { zoom.crop = cropOf(zoom.ref); drawZoom(); }
  }
  const known = () => !!state && state.inputs.some((i) => i.inputRef === zoom.ref);
  /** The camera went away: says so, waits ten seconds for it and goes back. */
  function watchZoom() {
    if (!zoom) return;
    const now = performance.now();
    if (document.hidden || connLost) { // nothing is known about the camera meanwhile
      zoom.last = now;
      zoom.lost = 0;
      $("lost").textContent = "再接続中…";
      $("lost").hidden = !connLost;
      return;
    }
    if (known() && !zoom.image && now - zoom.opened < 8000) { // chosen from the names: its picture has to be fetched first
      $("lost").textContent = "映像を待っています…";
      $("lost").hidden = now - zoom.opened < 400;
      return;
    }
    if (known() && (now - zoom.last < 2000 || now < zoom.quiet)) { zoom.lost = 0; $("lost").hidden = true; return; }
    if (!zoom.lost) {
      zoom.lost = now;
      zoom.dirty = false;
      pointers.clear();
    }
    const left = Math.ceil(10 - (now - zoom.lost) / 1000);
    if (left > 0) {
      $("lost").textContent = `カメラが切断されました\n復帰を待っています（${left}秒）`;
      $("lost").hidden = false;
      return;
    }
    const name = zoom.name;
    closeZoom();
    msg(`${name} が切断されたため、拡大を終了しました`);
  }
  setInterval(watchZoom, 500);
  let framing = kept.get("zoomMode") === "frame"; // the whole picture with a red frame around the sent part
  function setMode(frame) {
    framing = frame;
    kept.set("zoomMode", frame ? "frame" : "zoom");
    $("modeZoom").className = frame ? "" : "on";
    $("modeFrame").className = frame ? "on" : "";
    pointers.clear();
    if (zoom) { commitZoom(); drawZoom(); }
  }
  function drawZoom() {
    const c = zoom.crop, percent = (v) => Math.round(v * 100);
    $("zoomRate").textContent = framing ? `幅${percent(c.w)}% 高さ${percent(c.h)}%` : `${(1 / Math.max(c.w, c.h)).toFixed(1)}倍`;
    const i = zoom.image, large = $("large");
    // A picture as wide as 本番 fills the width anyway.
    $("zoomFit").hidden = !i || i.width / i.height > programShape * 0.99;
    if (!i) return;
    const part = framing ? { x: 0, y: 0, w: 1, h: 1 } : c;
    const shape = (part.w * i.width) / (part.h * i.height);
    const w = Math.round(shape >= 1 ? 960 : 960 * shape), h = Math.round(shape >= 1 ? 960 / shape : 960);
    if (large.width !== w || large.height !== h) {
      large.width = w; large.height = h;
      large.style.setProperty("--shape", String(shape));
    }
    const g = large.getContext("2d");
    g.drawImage(i, part.x * i.width, part.y * i.height, part.w * i.width, part.h * i.height, 0, 0, w, h);
    if (!framing) return;
    const x = c.x * w, y = c.y * h, cw = c.w * w, ch = c.h * h, px = w / (large.clientWidth || w); // px: one pixel on screen
    g.fillStyle = "#000a";
    g.fillRect(0, 0, w, y); g.fillRect(0, y + ch, w, h - y - ch); g.fillRect(0, y, x, ch); g.fillRect(x + cw, y, w - x - cw, ch);
    g.strokeStyle = "#ef4444";
    g.lineWidth = 3 * px;
    g.strokeRect(x + 1.5 * px, y + 1.5 * px, cw - 3 * px, ch - 3 * px);
    // Grips at the corners and in the middle of the sides.
    g.fillStyle = "#ef4444";
    const s = 14 * px;
    for (const u of [0, 0.5, 1]) for (const v of [0, 0.5, 1]) if (u !== 0.5 || v !== 0.5) g.fillRect(x + u * (cw - s), y + v * (ch - s), s, s);
  }
  /** Keeps the whole width of an upright picture and cuts above and below, so that it fills 本番. */
  function fitWidth() {
    if (!zoom || !zoom.image) return;
    const h = zoom.image.width / zoom.image.height / programShape;
    moveZoom({ x: 0, y: (1 - h) / 2, w: 1, h });
    commitZoom();
  }
  function moveZoom(crop) {
    if (zoom.lost || connLost) return;
    zoom.crop = fit(crop);
    zoom.dirty = true;
    drawZoom();
  }
  /** Zooms by a factor keeping the shape, and the point (u, v) of the picture on screen in place. */
  function zoomAt(base, factor, u, v, toU = u, toV = v) {
    const f = clamp(factor, Math.max(base.w, base.h), Math.min(base.w, base.h) / MIN);
    const w = base.w / f, h = base.h / f;
    return { w, h, x: base.x + u * base.w - toU * w, y: base.y + v * base.h - toV * h };
  }

  /** The red frame made larger or smaller around its middle, keeping its shape. */
  function scaleFrame(base, factor, du = 0, dv = 0) {
    const f = clamp(factor, MIN / Math.min(base.w, base.h), 1 / Math.max(base.w, base.h));
    const w = base.w * f, h = base.h * f;
    return { w, h, x: base.x + (base.w - w) / 2 + du, y: base.y + (base.h - h) / 2 + dv };
  }
  /** What a finger or the mouse takes hold of: sides (l, r, t, b), or nothing for the frame itself. */
  function hold(p, reach) {
    const c = zoom.crop, r = $("large").getBoundingClientRect();
    const near = (at, from, size, all) => {
      const inside = Math.min(reach, size * all / 3); // a small frame can still be moved
      const a = (at - from) * all, b = (at - from - size) * all;
      if (a > -reach && a < inside) return -1;
      return b < reach && b > -inside ? 1 : a >= 0 && b <= 0 ? 0 : null;
    };
    const x = near(p.u, c.x, c.w, r.width), y = near(p.v, c.y, c.h, r.height);
    return x === null || y === null ? { x: 0, y: 0 } : { x, y };
  }
  function pull(base, side, du, dv) {
    const right = base.x + base.w, bottom = base.y + base.h;
    if (side.x && side.y) { // corner: the opposite one stays
      const grown = Math.max(1 + side.x * du / base.w, 1 + side.y * dv / base.h);
      const f = clamp(grown, MIN / Math.min(base.w, base.h), Math.min((side.x < 0 ? right : 1 - base.x) / base.w, (side.y < 0 ? bottom : 1 - base.y) / base.h));
      const w = base.w * f, h = base.h * f;
      return { w, h, x: side.x < 0 ? right - w : base.x, y: side.y < 0 ? bottom - h : base.y };
    }
    const c = { ...base };
    if (side.x < 0) { c.x = clamp(base.x + du, 0, right - MIN); c.w = right - c.x; }
    if (side.x > 0) c.w = clamp(base.w + du, MIN, 1 - base.x);
    if (side.y < 0) { c.y = clamp(base.y + dv, 0, bottom - MIN); c.h = bottom - c.y; }
    if (side.y > 0) c.h = clamp(base.h + dv, MIN, 1 - base.y);
    if (!side.x && !side.y) { c.x = base.x + du; c.y = base.y + dv; }
    return c;
  }

  // Only the newest crop is worth sending: while one is under way, later ones replace each other.
  let cropBusy = false, cropNext = null;
  function commitZoom() {
    if (!zoom || !zoom.dirty) return;
    zoom.dirty = false;
    const c = zoom.crop;
    cropNext = { input: zoom.ref, crop: { x: c.x, y: c.y, w: c.w, h: c.h } };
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
    return { u: (p[0].u + p[1].u) / 2, v: (p[0].v + p[1].v) / 2, d: Math.hypot((p[0].u - p[1].u) * $("large").clientWidth, (p[0].v - p[1].v) * $("large").clientHeight) };
  }
  function restart(side) { const g = grip(); gesture = g && zoom ? { from: g, base: zoom.crop, side: side || { x: 0, y: 0 } } : null; }
  const stage = $("stage");
  stage.addEventListener("pointerdown", (e) => {
    if (!zoom || pointers.size >= 2 || e.button > 0) return;
    stage.setPointerCapture(e.pointerId);
    pointers.set(e.pointerId, at(e));
    restart(framing && pointers.size === 1 && hold(at(e), e.pointerType === "mouse" ? 12 : 28));
  });
  stage.addEventListener("pointermove", (e) => {
    if (zoom && framing && !pointers.size && e.pointerType === "mouse") {
      const s = hold(at(e), 12);
      stage.style.cursor = s.x && s.y ? (s.x === s.y ? "nwse-resize" : "nesw-resize") : s.x ? "ew-resize" : s.y ? "ns-resize" : "move";
    } else if (!framing) stage.style.cursor = "";
    if (!zoom || !pointers.has(e.pointerId)) return;
    pointers.set(e.pointerId, at(e));
    const g = grip(), s = gesture;
    if (!g || !s) return;
    const factor = s.from.d > 0 && g.d > 0 ? g.d / s.from.d : 1;
    if (!framing) moveZoom(zoomAt(s.base, factor, s.from.u, s.from.v, g.u, g.v));
    else if (s.from.d > 0) moveZoom(scaleFrame(s.base, factor, g.u - s.from.u, g.v - s.from.v));
    else moveZoom(pull(s.base, s.side, g.u - s.from.u, g.v - s.from.v));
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
    const factor = Math.exp(-clamp(step, -200, 200) * 0.0016);
    moveZoom(framing ? scaleFrame(zoom.crop, factor) : zoomAt(zoom.crop, factor, clamp(p.u, 0, 1), clamp(p.v, 0, 1)));
    commitLater();
  }, { passive: false });
  function commitLater() {
    clearTimeout(wheelTimer);
    wheelTimer = setTimeout(() => { if (!pointers.size) commitZoom(); }, 250);
  }
  function stepZoom(factor) { if (zoom) { moveZoom(framing ? scaleFrame(zoom.crop, factor) : zoomAt(zoom.crop, factor, 0.5, 0.5)); commitLater(); } }

  // ---- camera of this device ------------------------------------------------------------------------------------

  const camera = (() => {
    const KEY = 1, DELTA = 2, JPEG = 3;
    const video = $("self");
    const canvas = document.createElement("canvas");
    canvas.width = LONG; canvas.height = SHORT;
    const ctx = canvas.getContext("2d", { alpha: false });
    let stream = null, session = 0, ws = null, encoder = null, reader = null, wake = null;
    let wantKey = true, lastKey = 0, lastFrame = 0, jpegBusy = false, h264 = false, devices = [], delivery;
    let live = false, changing = false, queued = null; // live: from start to stop, also while the lens changes
    let display = false, picking = false, heartbeat = 0;
    const canDisplay = () => window.isSecureContext && typeof navigator.mediaDevices?.getDisplayMedia === "function";
    const displayHint = $("displayHelp").textContent;

    let errorUntil = 0;
    function say(text, ok) {
      errorUntil = text && !ok ? performance.now() + 4000 : 0;
      $("camMsg").textContent = text || "";
      $("camMsg").className = ok ? "msg ok" : "msg";
    }
    function clearDelivery() {
      resetEncoding();
      delivery?.stop();
      delivery = null;
      $("camDelivery").hidden = true;
      $("live").removeAttribute("data-stage");
      $("live").textContent = "接続待ち";
    }
    function progress({ stage }, text, details) {
      const waiting = stage === "waiting" || stage === "unconfirmed";
      $("live").dataset.stage = stage;
      $("live").textContent = waiting ? (stage === "waiting" ? "送信待ち" : "未確認") :
        display ? "画面共有中" : stage === "starting" ? "準備中" : "送信中";
      const message = display && !waiting ? "画面共有中（音声なし）・" + text : text;
      if (performance.now() >= errorUntil && $("camMsg").textContent !== message) {
        $("camMsg").textContent = message;
        $("camMsg").className = waiting ? "msg" : stage === "confirmed" ? "msg confirmed" : "msg ok";
      }
      $("camDelivery").hidden = false;
      $("camDelivery").textContent = details;
    }
    function controls() {
      const on = !!stream;
      $("start").hidden = on || picking;
      $("displayChoice").hidden = on;
      $("shareDisplay").disabled = opening || picking || !canDisplay();
      $("shareDisplay").textContent = picking ? "共有する画面を選択中…" : "画面・ウィンドウを共有";
      $("displayHelp").textContent = !window.isSecureContext ? "画面共有には HTTPS で接続してください。" :
        canDisplay() ? displayHint : "このブラウザーでは画面を共有できません。対応する Safari または PC のブラウザーで開いてください。";
      $("stop").textContent = display ? "画面共有を停止" : picking ? "選択を取り消す" : "送信を停止";
      if (!delivery) $("live").textContent = display ? "画面共有中" : "接続待ち";
      $("endDisplay").hidden = !display;
      $("displayAir").hidden = !display || !state?.selfOnAir;
      $("start").textContent = known ? "送信を開始" : "カメラを許可する";
      $("start").disabled = opening || (known && usable().length === 0);
      $("stop").hidden = !on && !picking;
      $("live").hidden = !on;
      $("selfFrame").hidden = !on || display;
      $("offer").hidden = !known || display || picking;
      $("cam").classList.toggle("sending", on);
      ticks();
      if (known && !live && !opening && !picking) {
        if (!usable().length) say(NONE);
        else if ($("camMsg").textContent === NONE) say("");
      }
      $("deviceRow").hidden = display || picking || usable().length < 2 || (!on && !known);
      $("flip").hidden = display || !on || usable().length < 2 || !/iPhone|iPad|Android/.test(deviceName());
    }
    // Sending this app's own output back would make a picture-in-picture loop.
    const ours = (label) => /LanCamera/i.test(label || "");

    // The cameras that may be chosen, here and by the other side. Before sending: all but the ones unticked on this device.
    // While sending: what was ticked at the start and is changed in the list since; one that is plugged in later stays
    // unticked until then.
    const NONE = "使うカメラを1つ以上選んでください";
    let known = false, opening = false, offered = [], home = null; // known: allowed by the browser and listed; home: the one it prefers
    let out = [];
    try { const o = JSON.parse(kept.get("notOffered") || "[]"); if (Array.isArray(o)) out = o.filter((x) => x && typeof x.id === "string"); } catch { /* start anew */ }
    // Some browsers give a camera a new number later: then its name counts.
    const among = (kept_, d) => kept_.some((o) => o.id === d.deviceId || (!!d.label && o.name === d.label && !devices.some((x) => x.deviceId === o.id)));
    const isOut = (d) => among(out, d);
    const mayUse = (d) => live ? among(offered, d) : !isOut(d);
    const usable = () => devices.filter(mayUse);
    const entry = (d) => ({ id: d.deviceId, name: d.label });
    const nameOf = (d) => d.label || `カメラ${devices.indexOf(d) + 1}`;

    async function list() {
      devices = (await navigator.mediaDevices.enumerateDevices()).filter((d) => d.kind === "videoinput" && !ours(d.label))
        .sort((a, b) => (a.label || "").localeCompare(b.label || "", "ja", { numeric: true }));
      const box = $("lenses"), key = JSON.stringify(devices.map((d) => [d.deviceId, d.label]));
      if (box.dataset.key !== key) {
        box.dataset.key = key;
        box.replaceChildren(...devices.map((d) => {
          const row = document.createElement("label"), tick = document.createElement("input");
          tick.type = "checkbox";
          tick.dataset.id = d.deviceId;
          tick.addEventListener("change", () => allow(d.deviceId, tick.checked));
          row.append(tick, nameOf(d));
          return row;
        }));
      }
      choices();
    }
    /** The list is read anew now and then, so a camera is told by its number, never by the object of an older list. */
    function allow(id, on) {
      const chosen = (d, before) => d.deviceId === id ? on : before;
      const left = devices.filter((d) => !chosen(d, !isOut(d))), use = devices.filter((d) => chosen(d, mayUse(d)));
      if (live && (!use.length || (!on && id === sending()))) { ticks(); return; }
      out = [...out.filter((o) => !devices.some((x) => x.deviceId === o.id || x.label === o.name)), ...left.map(entry)];
      kept.set("notOffered", JSON.stringify(out));
      if (live) offered = use.map(entry);
      choices();
      controls();
      tell();
    }
    /** The number of the camera that is sent now; some browsers do not tell it with the picture. */
    function sending() {
      const now = currentId();
      if (!stream || devices.some((d) => d.deviceId === now)) return now;
      const d = devices.find((x) => x.label && x.label === stream.getVideoTracks()[0].label);
      return d && d.deviceId;
    }
    /** What is sent now, and the last one left, cannot be taken away while sending. */
    function ticks() {
      const now = sending(), can = usable();
      for (const t of $("lenses").querySelectorAll("input")) {
        const d = devices.find((x) => x.deviceId === t.dataset.id);
        t.checked = !!d && can.includes(d);
        t.disabled = live && t.checked && (can.length === 1 || t.dataset.id === now);
      }
    }
    function choices() {
      const select = $("device"), can = usable(), now = currentId() || select.value;
      select.replaceChildren(...can.map((d) => { const o = document.createElement("option"); o.value = d.deviceId; o.textContent = nameOf(d); return o; }));
      const at = can.find((d) => d.deviceId === now) || can.find((d) => d.deviceId === home) || can[0];
      if (at) select.value = at.deviceId;
    }

    /** Asks the browser for the cameras once, so that their names can be listed. Nothing stays open and nothing is sent. */
    async function prepare() {
      if (live || opening) return;
      if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) { say("この接続ではカメラを使えません。httpsで始まるアドレスを開いてください"); return; }
      opening = true;
      controls();
      const mine = session;
      try {
        if (!known) {
          say("カメラを確認しています…", true);
          const s = await navigator.mediaDevices.getUserMedia({ audio: false, video: { facingMode: "environment" } });
          home = s.getVideoTracks()[0].getSettings().deviceId || null;
          s.getTracks().forEach((t) => t.stop());
        }
        await list();
        known = devices.length > 0;
        if (mine === session) say(known ? "" : "使えるカメラがありません");
      } catch (e) {
        if (mine === session) say(reason(e));
      } finally {
        opening = false;
        controls();
      }
    }
    let looked = false;
    /** The camera screen came up without a press: the browser must not ask out of the blue. */
    async function prepareIfAllowed(refresh = false) {
      if ((!refresh && looked) || live || picking || opening) return;
      looked = true;
      const mine = session;
      try {
        if ((await navigator.permissions.query({ name: "camera" })).state !== "granted" || mine !== session || opening) return;
        await list(); // Do not open the physical camera just to offer screen sharing.
        if (mine !== session) return;
        known = devices.some((d) => d.deviceId);
        controls();
      } catch { /* the permission button is there */ }
    }
    if (navigator.mediaDevices && navigator.mediaDevices.addEventListener) navigator.mediaDevices.addEventListener("devicechange", () => { if (known && !opening) list().then(controls).catch(() => { }); });
    const size = { width: { ideal: 1920 }, height: { ideal: 1080 }, // more than is sent, so that zooming stays sharp
      frameRate: { ideal: 30, max: 30 } };
    async function capture(choice) {
      const s = await navigator.mediaDevices.getUserMedia({ audio: false, video: { ...choice, ...size } });
      if (!ours(s.getVideoTracks()[0].label)) return s;
      s.getTracks().forEach((t) => t.stop());
      throw new DOMException("", "NotFoundError");
    }
    function reason(e) {
      switch (e.name) {
        case "NotAllowedError": case "SecurityError": return "カメラの使用が許可されていません。ブラウザーの設定で許可してください";
        case "NotFoundError": case "OverconstrainedError": return "使えるカメラがありません";
        case "NotReadableError": return "カメラを開けません。ほかのアプリが使用中の可能性があります";
        default: return "カメラを開けませんでした";
      }
    }

    // Zoom before sending: by the camera itself where the browser offers it, otherwise by cutting out the middle.
    const lens = (() => {
      let track = null, own = null, level = 1, applying = false, first = 1;
      const range = $("selfRange"), fingers = new Map();
      function draw() {
        range.value = String(level);
        $("selfRate").textContent = `${level.toFixed(1)}倍`;
        video.style.transform = own ? "" : `scale(${level})`;
      }
      function limits(min, max) { range.min = String(min); range.max = String(max); }
      function open(t) {
        track = t;
        own = null;
        level = 1;
        limits(1, 5);
        try {
          const z = track.getCapabilities && track.getCapabilities().zoom;
          if (z && z.max > z.min) {
            own = z;
            limits(z.min, Math.min(z.max, 10));
            level = track.getSettings().zoom || z.min;
          }
        } catch { /* no such ability */ }
        $("selfZoom").hidden = false;
        draw();
      }
      function close() { track = own = null; level = 1; fingers.clear(); $("selfZoom").hidden = true; video.style.transform = ""; }
      function set(v) {
        if (!track) return;
        level = clamp(v, Number(range.min), Number(range.max));
        draw();
        if (own) apply();
      }
      async function apply() {
        if (applying) return;
        applying = true;
        const mine = track;
        try {
          for (let done = NaN; mine === track && done !== level;) {
            const next = level;
            await mine.applyConstraints({ advanced: [{ zoom: next }] });
            done = next;
          }
        } catch {
          if (mine === track) { own = null; limits(1, 5); level = clamp(level, 1, 5); draw(); }
        } finally { applying = false; }
      }
      range.addEventListener("input", () => set(Number(range.value)));
      const apart = () => { const [a, b] = [...fingers.values()]; return Math.hypot(a.x - b.x, a.y - b.y); };
      const frame = $("selfFrame");
      frame.addEventListener("touchstart", (e) => { if (e.touches.length > 1) e.preventDefault(); }, { passive: false });
      frame.addEventListener("pointerdown", (e) => {
        if (!track || fingers.size > 1) return;
        fingers.set(e.pointerId, { x: e.clientX, y: e.clientY });
        if (fingers.size === 2) first = level / Math.max(apart(), 1);
      });
      frame.addEventListener("pointermove", (e) => {
        if (!fingers.has(e.pointerId)) return;
        fingers.set(e.pointerId, { x: e.clientX, y: e.clientY });
        if (fingers.size === 2) set(first * apart());
      });
      for (const end of ["pointerup", "pointercancel", "pointerleave"]) frame.addEventListener(end, (e) => fingers.delete(e.pointerId));
      return { open, close, cut: () => own ? 1 : level };
    })();

    async function shareDisplay() {
      if (!canDisplay() || !state?.canCamera || live || picking || opening) return;
      const mine = ++session;
      picking = true;
      controls();
      say("");
      try {
        // Keep the user gesture. The browser always selects and authorizes the surface.
        const s = await navigator.mediaDevices.getDisplayMedia({
          video: { frameRate: { ideal: 30, max: 30 } }, audio: false,
          selfBrowserSurface: "exclude", surfaceSwitching: "exclude",
        });
        const track = s.getVideoTracks()[0];
        if (mine !== session || !state?.canCamera || !track || track.readyState !== "live" || ours(track.label)) {
          s.getTracks().forEach((t) => t.stop());
          if (mine === session) say("LanCamera 以外のウィンドウまたは画面を選んでください。");
          return;
        }
        picking = false;
        display = true;
        viewer.update();
        offered = [];
        stream = s;
        await attach();
      } catch (e) {
        if (mine !== session) return;
        stop();
        say(e.name === "NotAllowedError" || e.name === "AbortError" ? "画面は共有されていません。共有するにはもう一度選択してください。" :
          "画面を取得できません。ブラウザーやOSの画面共有の許可を確認してください。");
      } finally {
        if (mine === session) { picking = false; controls(); }
      }
    }
    async function start() {
      if (picking || opening || live || !state?.canCamera) return;
      if (!known) return prepare();
      const id = $("device").value;
      stop();
      if (!usable().some((d) => d.deviceId === id)) { controls(); return; }
      const choice = { deviceId: { exact: id } };
      const mine = ++session;
      opening = true;
      controls();
      say("カメラを開いています…", true);
      try {
        const s = await capture(choice);
        if (mine !== session) { s.getTracks().forEach((t) => t.stop()); return; }
        if (!usable().some((d) => d.deviceId === id)) { s.getTracks().forEach((t) => t.stop()); say(""); return; } // unticked meanwhile
        offered = usable().map(entry);
        stream = s;
      } catch (e) {
        if (mine === session) say(reason(e));
        return;
      } finally {
        opening = false;
        controls();
      }
      await attach();
    }
    async function attach() {
      const mine = session, track = stream.getVideoTracks()[0];
      live = true;
      track.addEventListener("ended", () => {
        if (mine !== session || (!display && changing)) return;
        const message = display ? "画面共有を終了しました" : "カメラが切断されました";
        stop(); say(message);
      });
      video.srcObject = stream;
      video.play().catch(() => { });
      if (!display) {
        lens.open(track);
        await list().catch(() => { });
      }
      if (mine !== session) return;
      controls();
      tell();
      h264 = await supportsH264();
      if (mine !== session) return;
      keepAwake();
      connect();
      clock(mine, track);
      if (display) {
        // Static slides can stop producing frame events. Refresh at low rate, even after reconnect.
        heartbeat = setInterval(() => {
          if (mine !== session) return;
          if (track.readyState !== "live") { stop(); return; }
          if (performance.now() - lastFrame > 300 && video.readyState >= 2) frame(video, video.videoWidth, video.videoHeight);
        }, 350);
      }
    }

    // The PC learns numbers and names only, not the browser's device ids.
    const numbers = new Map();
    const numberOf = (id) => { if (!numbers.has(id)) numbers.set(id, String(numbers.size + 1)); return numbers.get(id); };
    const currentId = () => stream ? stream.getVideoTracks()[0].getSettings().deviceId : undefined;
    function tell(failed) {
      if (!ws || ws.readyState !== 1 || !stream) return;
      if (display) {
        ws.send(JSON.stringify({ feedback: true, lenses: [{ id: "0", name: "画面共有" }], lens: "0" }));
        return;
      }
      const now = currentId();
      ws.send(JSON.stringify({ lenses: usable().slice(0, 16).map((d) => ({ id: numberOf(d.deviceId), name: nameOf(d) })),
        lens: now ? numberOf(now) : null, failed: failed || null, feedback: true }));
    }

    /** Another lens without ending the connection. The new one is opened first; where only one can be open, the old one is closed and tried again. */
    async function change(choice, number) {
      if (!live || display) return;
      if (changing) { queued = [choice, number]; return; }
      const mine = session, old = stream.getVideoTracks()[0], back = currentId();
      if (choice.deviceId.exact === back) { tell(); return; }
      const allowed = () => usable().some((d) => d.deviceId === choice.deviceId.exact);
      if (!allowed()) { tell(number); return; }
      changing = true;
      let next = null, problem = null;
      try {
        try { next = await capture(choice); }
        catch (e) {
          problem = e;
          if (mine === session && e.name !== "NotAllowedError" && e.name !== "SecurityError") {
            old.stop();
            try { next = await capture(choice); } catch (again) { problem = again; }
          }
        }
        if (next && !allowed()) { next.getTracks().forEach((t) => t.stop()); next = null; } // unticked meanwhile
        const failed = !next;
        if (failed && mine === session && old.readyState !== "live") {
          try { if (back) next = await capture({ deviceId: { exact: back } }); } catch { /* neither can be opened */ }
        }
        if (mine !== session) { if (next) next.getTracks().forEach((t) => t.stop()); return; }
        if (!next && old.readyState !== "live") { stop(); say(reason(problem)); return; }
        if (next) {
          release();
          stream = next;
          attach().then(() => { if (failed) tell(number); });
        } else {
          list().catch(() => { }); // the list on this page shows the real choice again
          tell(number);
        }
        if (failed) say("カメラを切り替えられませんでした");
      } finally {
        changing = false;
        const q = queued;
        queued = null;
        if (q && live) change(...q);
      }
    }
    function changeTo(number) {
      if (display) return;
      const d = usable().find((x) => numbers.get(x.deviceId) === number);
      if (d) change({ deviceId: { exact: d.deviceId } }, number); else tell(number);
    }

    const config = () => ({
      codec: "avc1.42E01F", width: canvas.width, height: canvas.height, bitrate: 3_000_000, framerate: 30,
      latencyMode: "realtime", avc: { format: "annexb" },
    });
    async function supportsH264() {
      if (typeof VideoEncoder === "undefined") return false;
      try { return (await VideoEncoder.isConfigSupported(config())).supported === true; } catch { return false; }
    }

    function connect() {
      if (ws) return;
      const s = ws = new WebSocket(socketUrl("/ws/camera"));
      s.binaryType = "arraybuffer";
      let opened = false;
      s.onopen = () => {
        if (ws !== s) return;
        opened = true;
        wantKey = true;
        delivery = cameraDelivery(progress);
        say("接続しました", true);
        tell();
      };
      s.onmessage = (e) => {
        if (ws !== s) return;
        if (e.data === "keyframe") wantKey = true;
        else if (typeof e.data === "string" && e.data.startsWith("lens:")) changeTo(e.data.slice(5));
        else delivery?.receipt(e.data);
      };
      s.onclose = async (e) => {
        if (ws !== s) return;
        ws = null;
        clearDelivery();
        if (e.code === 4001) { stop(); say("別の画面で送信を始めたため、ここでは停止しました"); return; }
        if (e.code === 4002) { stop(); say("受信PCの映像枠が満杯です。不要な送信を停止し、本番・プレビューから外してから再度開始してください。"); return; }
        say("再接続中…");
        const generation = session;
        if (!opened) await load(); // registration or permission may have changed
        setTimeout(() => { if (live && generation === session) connect(); }, 1500);
      };
    }

    // One tick per camera frame. The frame reader also runs in a background tab of a PC, the video callback does not.
    async function clock(mine, track) {
      if (typeof MediaStreamTrackProcessor !== "undefined") {
        try {
          const r = reader = new MediaStreamTrackProcessor({ track }).readable.getReader();
          while (mine === session) {
            const { value, done } = await r.read();
            if (done) return;
            try {
              if (mine === session) {
                if (display || document.hidden) frame(value, value.displayWidth, value.displayHeight);
                else frame(video, video.videoWidth, video.videoHeight);
              }
            } finally { value.close(); }
          }
        } catch { /* cancelled or unsupported: fall back to video below */ }
        if (mine !== session) return;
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
      if (display && stream.getVideoTracks()[0].muted) return;
      if (!w || !h || !ws || ws.readyState !== 1 || !delivery) return;
      delivery.input();
      if (ws.bufferedAmount > 256 * 1024) { wantKey = true; return; }
      if (now - lastFrame < (h264 ? 28 : 66)) return;
      if (h264 ? encoder && encoder.encodeQueueSize > 2 : jpegBusy) return;
      lastFrame = now;
      const width = h > w ? SHORT : LONG, height = h > w ? LONG : SHORT;
      const shape = String(w / h);
      if ($("selfFrame").dataset.shape !== shape) {
        $("selfFrame").dataset.shape = shape;
        $("selfFrame").style.setProperty("--shape", shape);
      }
      if (canvas.width !== width) { // the device was turned: the picture turns with it
        canvas.width = width; canvas.height = height;
        if (encoder && encoder.state !== "closed") encoder.close();
        encoder = null;
      }
      const scale = Math.min(width / w, height / h);
      const dw = Math.round(w * scale), dh = Math.round(h * scale);
      if (dw < width || dh < height) { ctx.fillStyle = "#000"; ctx.fillRect(0, 0, width, height); }
      const cw = w / lens.cut(), ch = h / lens.cut();
      ctx.drawImage(source, (w - cw) / 2, (h - ch) / 2, cw, ch, (width - dw) / 2, (height - dh) / 2, dw, dh);
      if (h264) encode(now); else picture();
    }
    function push(type, bytes) {
      if (!ws || ws.readyState !== 1 || !delivery) return;
      if (bytes.byteLength >= 1048576 || ws.bufferedAmount > 256 * 1024) { wantKey = true; return; }
      const m = new Uint8Array(bytes.byteLength + 1);
      m[0] = type;
      m.set(bytes, 1);
      ws.send(m);
      delivery.sent();
    }
    function encode(now) {
      try {
        if (!encoder || encoder.state === "closed") {
          const active = encoder = new VideoEncoder({
            output: (chunk) => {
              if (encoder !== active) return;
              const data = new Uint8Array(chunk.byteLength);
              chunk.copyTo(data);
              push(chunk.type === "key" ? KEY : DELTA, data);
            },
            error: () => { if (encoder === active) { h264 = false; encoder = null; } }, // go on with pictures
          });
          encoder.configure(config());
          wantKey = true;
        }
        const keyFrame = wantKey || now - lastKey > 2000;
        if (keyFrame) { wantKey = false; lastKey = now; }
        const f = new VideoFrame(canvas, { timestamp: Math.round(now * 1000) });
        try { encoder.encode(f, { keyFrame }); } finally { f.close(); }
      } catch {
        h264 = false;
        resetEncoding();
      }
    }
    // Camera changes and WebSocket reconnects are independent. Neither may inherit in-flight frames.
    function resetEncoding() {
      if (encoder && encoder.state !== "closed") encoder.close();
      encoder = null;
      jpegBusy = false;
    }
    function picture() {
      const mine = session, channel = ws;
      const current = () => channel === ws && mine === session;
      jpegBusy = true;
      canvas.toBlob(async (blob) => {
        try {
          if (blob && current()) {
            const bytes = new Uint8Array(await blob.arrayBuffer());
            if (current()) push(JPEG, bytes);
          }
        }
        finally { if (current()) jpegBusy = false; }
      }, "image/jpeg", 0.75);
    }

    async function keepAwake() {
      try { if (navigator.wakeLock && !document.hidden) wake = await navigator.wakeLock.request("screen"); } catch { /* battery saver etc. */ }
      if (!stream) sleep();
    }
    function sleep() { if (wake) wake.release().catch(() => { }); wake = null; }
    document.addEventListener("visibilitychange", () => { if (stream && !document.hidden) keepAwake(); });

    function release() {
      session++;
      clearInterval(heartbeat);
      display = picking = false;
      if (reader) reader.cancel().catch(() => { });
      reader = null;
      resetEncoding();
      if (stream) stream.getTracks().forEach((t) => t.stop());
      stream = null;
      lens.close();
    }
    function stop() {
      const wasDisplay = display;
      live = false;
      queued = null;
      release();
      if (ws) { const s = ws; ws = null; s.close(); }
      clearDelivery();
      video.srcObject = null;
      sleep();
      say("");
      choices();
      controls();
      if (wasDisplay) viewer.update();
    }
    /** To the other side of the device, among the offered cameras only: by what the browser tells, else by the name, else the next one. */
    function flip() {
      const can = usable(), now = currentId(), at = can.findIndex((d) => d.deviceId === now);
      const side = (d) => {
        if (d.deviceId === now) { const f = stream.getVideoTracks()[0].getSettings().facingMode; if (f) return f; }
        try { const f = d.getCapabilities && d.getCapabilities().facingMode; if (f && f.length) return f[0]; } catch { /* not told */ }
        return /前面|フロント|内側|front|user/i.test(d.label) ? "user" : /背面|外側|back|rear|environment/i.test(d.label) ? "environment" : "";
      };
      const from = at >= 0 ? side(can[at]) : "", others = can.filter((d) => d.deviceId !== now && side(d) && side(d) !== from);
      const to = others.find((d) => d.deviceId === home) || others[0] || (from ? null : can[(at + 1) % can.length]);
      if (to) change({ deviceId: { exact: to.deviceId } }); else say("反対側のカメラは選べません");
    }
    controls();
    const stopDisplay = () => { if (display || picking) stop(); };
    window.addEventListener("pagehide", stopDisplay);
    return { start, stop, flip, change, controls, prepareIfAllowed, shareDisplay, stopDisplay, sharing: () => display, active: () => !!stream };
  })();

  // ---- wiring ---------------------------------------------------------------------------------------------------

  $("pairBtn").addEventListener("click", pair);
  $("code").addEventListener("keydown", (e) => { if (e.key === "Enter") pair(); });
  $("asCtl").addEventListener("click", openControl);
  $("asCam").addEventListener("click", openCamera);
  $("tabCtl").addEventListener("click", openControl);
  $("tabCam").addEventListener("click", openCamera);
  $("take").addEventListener("click", () => send("/api/take"));
  $("cut").addEventListener("click", () => send("/api/cut"));
  $("cancel").addEventListener("click", () => send("/api/cancel"));
  $("qr").addEventListener("click", () => send("/api/qr", { show: !state.programQr }));
  $("saveScene").addEventListener("click", () => send("/api/save"));
  $("logout").addEventListener("click", logout);
  $("logout").hidden = !env.pairing;
  $("start").addEventListener("click", () => camera.start());
  $("shareDisplay").addEventListener("click", () => camera.shareDisplay());
  $("endDisplay").addEventListener("click", () => camera.stop());
  $("askYes").addEventListener("click", () => answer(true));
  $("askNo").addEventListener("click", () => answer(false));
  $("stop").addEventListener("click", () => camera.stop());
  $("flip").addEventListener("click", () => camera.flip());
  $("device").addEventListener("change", () => { if (camera.active()) camera.change({ deviceId: { exact: $("device").value } }); });
  lensList(() => zoom && zoom.ref, $("zoomLens"));
  $("modeZoom").addEventListener("click", () => setMode(false));
  $("modeFrame").addEventListener("click", () => setMode(true));
  setMode(framing);
  $("zoomClose").addEventListener("click", closeZoom);
  $("zoomReset").addEventListener("click", () => { if (zoom) { moveZoom({ x: 0, y: 0, w: 1, h: 1 }); commitZoom(); } });
  $("zoomFit").addEventListener("click", fitWidth);
  $("zoomIn").addEventListener("click", () => stepZoom(1.25));
  $("zoomOut").addEventListener("click", () => stepZoom(0.8));
  addEventListener("keydown", (e) => { if (e.key === "Escape") { answer(false); closeZoom(); } });
  if (env.pairing) load();
  return {
    load,
    /** Another PC was chosen: nothing of the older one stays. A camera that is being sent goes on to the new one. */
    reset() {
      camera.stopDisplay();
      latestLoad++;
      closeEvents();
      if (zoom) zoom.dirty = false;
      cropNext = null;
      lock();
      state = null;
      msg("");
      setConn(false);
      show("loading");
      viewer.update();
    },
    stop() { camera.stop(); closeEvents(); state = null; viewer.update(); },
    sending: () => camera.active(),
  };
}

lanCameraPage({
  fetch: (...a) => window.fetch(...a), EventSource: window.EventSource, WebSocket: window.WebSocket, root: document,
  pairing: true, toTop: () => scrollTo(0, 0),
});
