// LanCamera phone control page. No external resources, no alert/confirm/prompt.
"use strict";
(() => {
  const $ = (id) => document.getElementById(id);
  let state = null;       // last /api/state
  let busy = false;       // an operation is in flight
  let es = null;          // EventSource
  let retryTimer = 0;
  let logoutArmed = 0;
  let connLost = false;  // operations are disabled while disconnected

  function show(view) {
    for (const v of ["loading", "pair", "ctl"]) $(v).hidden = v !== view;
  }
  function setConn(lost) { connLost = lost; $("conn").hidden = !lost; setBusy(busy); }
  function msg(text, ok) {
    const m = $("msg");
    m.textContent = text || "";
    m.className = ok ? "msg ok" : "msg";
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
      show("pair");
      return false;
    }
    if (!r.ok) { setConn(true); scheduleReconnect(); return false; }
    const incoming = await r.json();
    if (generation !== latestLoad) return false;
    state = incoming;
    setConn(false);
    render();
    show("ctl");
    openEvents();
    return true;
  }

  function sceneText(s) {
    const names = s.inputs.map((i) => i.name).join("・");
    return names ? `${s.name} / ${names}` : s.name;
  }

  function render() {
    const s = state;
    $("node").textContent = s.nodeName;
    $("pv").textContent = sceneText(s.preview);
    $("pg").textContent = sceneText(s.program);
    $("tr").hidden = !s.transitioning;
    // Drop a stale success note (e.g. "crossfading") once the switch has finished.
    if (!s.transitioning && !busy && $("msg").className === "msg ok") msg("");
    const pvInputs = new Set(s.preview.inputs.map((i) => i.inputRef));
    const pgInputs = new Set(s.program.inputs.map((i) => i.inputRef));

    const inputs = $("inputs");
    inputs.replaceChildren(...s.inputs.map((i) => {
      const b = document.createElement("button");
      b.type = "button";
      b.className = pvInputs.has(i.inputRef) && s.preview.id.startsWith("camera:") ? "inpv" : "";
      const n = document.createElement("span"); n.textContent = i.name;
      const st = document.createElement("span");
      if (pgInputs.has(i.inputRef)) { st.textContent = "本番"; st.className = "st pg"; }
      else { st.textContent = i.ready ? i.state : `${i.state}（未受信）`; st.className = i.ready ? "st" : "st ng"; }
      b.append(n, st);
      b.addEventListener("click", () => send("/api/select", { input: i.inputRef }));
      return b;
    }));
    if (!s.inputs.length) inputs.textContent = "入力がありません";

    const scenes = $("scenes");
    scenes.replaceChildren(...s.scenes.map((sc) => {
      const b = document.createElement("button");
      b.type = "button";
      b.className = s.preview.id === sc.id ? "inpv" : "";
      const n = document.createElement("span"); n.textContent = sc.name;
      b.append(n);
      if (s.program.id === sc.id) {
        const st = document.createElement("span"); st.textContent = "本番"; st.className = "st pg"; b.append(st);
      }
      b.addEventListener("click", () => send("/api/recall", { sceneId: sc.id }));
      return b;
    }));
    if (!s.scenes.length) scenes.textContent = "保存されたシーンがありません";
    setBusy(busy);
  }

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

  async function send(path, extra) {
    if (busy || connLost || !state) return;
    setBusy(true);
    msg("送信中…", true);
    const body = { requestId: newRequestId(), deviceId: state.deviceId, expectedStateVersion: state.stateVersion, ...extra };
    let r = null;
    // A network failure is retried once with the same requestId: the switcher ignores duplicates.
    for (let attempt = 0; attempt < 2 && !r; attempt++) {
      try { r = await post(path, body); }
      catch { if (attempt === 0) await new Promise((res) => setTimeout(res, 800)); }
    }
    try {
      if (!r) { msg("送信できませんでした。接続を確認してください"); setConn(true); scheduleReconnect(); return; }
      const res = await r.json().catch(() => ({}));
      if (r.status === 401) { await load(); return; }
      await load();
      switch (res.status) {
        case "Done": case "Duplicate": msg(res.message || "", true); break;
        case "StaleVersion": msg("状態が更新されたため再確認してください"); break;
        case "NotReady": msg(`映像が届いていない入力があります: ${(res.missing || []).map((m) => m.name).join("・")}`); break;
        case "Busy": msg("切替中です。終わってから操作してください"); break;
        case "WrongTarget": msg("接続先のPCが変わりました。画面を確認してください"); break;
        case "Forbidden": msg("操作が拒否されました。もう一度操作してください"); break;
        default: msg(res.message || "操作できませんでした"); break;
      }
    } finally {
      setBusy(false);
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

  async function pair() {
    const code = $("code").value.trim();
    const pm = $("pairMsg");
    if (!/^\d{6}$/.test(code)) { pm.textContent = "6桁の数字を入力してください"; return; }
    $("pairBtn").disabled = true;
    pm.textContent = "確認中…";
    try {
      const r = await fetch("/api/pair", {
        method: "POST", credentials: "same-origin", cache: "no-store",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ code, label: $("label").value }),
      });
      const res = await r.json().catch(() => ({}));
      if (r.ok) { pm.textContent = ""; $("code").value = ""; await load(); return; }
      pm.textContent = res.message || "登録できませんでした";
    } catch {
      pm.textContent = "接続できませんでした";
    } finally {
      $("pairBtn").disabled = false;
    }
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
    try { await post("/api/logout", { deviceId: state.deviceId }); } catch { /* ignored */ }
    await load();
  }
  function disarm() {
    clearTimeout(logoutArmed); logoutArmed = 0;
    $("logout").textContent = "この端末の登録を解除";
    $("logout").classList.remove("armed");
  }

  $("pairBtn").addEventListener("click", pair);
  $("code").addEventListener("keydown", (e) => { if (e.key === "Enter") pair(); });
  $("take").addEventListener("click", () => send("/api/take", { expectedStateVersion: state.stateVersion }));
  $("cut").addEventListener("click", () => send("/api/cut", { expectedStateVersion: state.stateVersion }));
  $("logout").addEventListener("click", logout);
  load();
})();
