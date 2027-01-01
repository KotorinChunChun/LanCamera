// Browser page end to end on this PC (v0.1.19): two test nodes on loopback, headless Edge with its built-in fake camera.
// Usage: node tools/Test-Browser.mjs [--keep-images DIR] [--part 1|2|sdk|screen]
// Needs a Release build. Uses no external connection, no physical camera and no saved profile.
import { spawn } from "node:child_process";
import { mkdtempSync, rmSync, writeFileSync, mkdirSync, existsSync, readFileSync, realpathSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, dirname } from "node:path";
import { fileURLToPath } from "node:url";
import { createInterface } from "node:readline";

const root = join(dirname(fileURLToPath(import.meta.url)), "..");
const exe = join(root, "src/LanCamera.Cli/bin/Release/net10.0-windows/lancam.exe");
const edge = ["C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe", "C:/Program Files/Microsoft/Edge/Application/msedge.exe"].find(existsSync);
const at = process.argv.indexOf("--keep-images");
const images = at > 0 ? process.argv[at + 1] : null;
if (images) mkdirSync(images, { recursive: true });
const only = process.argv.indexOf("--part");
const part = only > 0 ? process.argv[only + 1] : null;
if (!part) {
  const codes = await Promise.all(["1", "2"].map((n) => new Promise((done) => {
    const p = spawn(process.execPath, [fileURLToPath(import.meta.url), "--part", n, ...(images ? ["--keep-images", images] : [])], { stdio: ["ignore", "pipe", "inherit"] });
    createInterface({ input: p.stdout }).on("line", (l) => console.log(n + " " + l));
    p.once("exit", (code) => done(code));
  })));
  console.log(codes.every((c) => c === 0) ? "すべて合格" : "不合格あり");
  process.exit(codes.every((c) => c === 0) ? 0 : 1);
}
if (!["1", "2", "sdk", "screen"].includes(part)) throw new Error("--part 1|2|sdk|screen");
const work = realpathSync.native(mkdtempSync(join(tmpdir(), "lancamera-browser-")));
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const children = [];
const results = [];
const began = Date.now();
function check(name, ok, detail = "") {
  results.push({ name, ok: !!ok });
  console.log(`${((Date.now() - began) / 1000).toFixed(0).padStart(3)}s ${ok ? "OK  " : "NG  "} ${name}${detail === "" ? "" : "  " + detail}`);
}
async function until(what, fn, ms = 15000) {
  const end = Date.now() + ms;
  let last;
  while (Date.now() < end) {
    last = await fn();
    if (last) return last;
    await sleep(100);
  }
  throw new Error("timeout: " + what);
}

class Node {
  constructor(name, role, args) {
    this.name = name;
    this.pending = new Map();
    this.next = 0;
    this.p = spawn(exe, ["node", "--data", join(work, name), "--name", name, "--role", role, "--test", "--no-cameras", ...args], { stdio: ["pipe", "pipe", "inherit"] });
    children.push(this.p);
    this.started = new Promise((res, rej) => { this.onStart = res; this.p.once("exit", () => rej(new Error(name + " ended"))); });
    createInterface({ input: this.p.stdout }).on("line", (line) => {
      let m;
      try { m = JSON.parse(line); } catch { return; }
      if (m.event === "started") this.onStart(m);
      else if (m.event === "result") { this.pending.get(m.Id)?.res(m.Result); this.pending.delete(m.Id); }
      else if (m.event === "error") { for (const x of this.pending.values()) x.rej(new Error(name + ": " + m.Message)); this.pending.clear(); }
    });
  }
  async start() { const s = await this.started; this.id = s.DeviceId; this.control = s.Control; this.remote = s.Remote; return this; }
  cmd(cmd, extra = {}) {
    const id = String(++this.next);
    return new Promise((res, rej) => { this.pending.set(id, { res, rej }); setTimeout(() => rej(new Error(`${this.name}: no answer to ${cmd}`)), 20000).unref(); this.p.stdin.write(JSON.stringify({ id, cmd, ...extra }) + "\n"); });
  }
}

class Browser {
  static async launch() {
    const b = new Browser();
    b.p = spawn(edge, ["--headless=new", "--remote-debugging-port=0", `--user-data-dir=${join(work, "edge")}`, "--no-first-run", "--no-default-browser-check",
      "--disable-background-networking", "--disable-component-update", "--disable-sync", "--disable-extensions", "--ignore-certificate-errors", // the page's certificate is self-signed by design
      "--host-resolver-rules=MAP * ~NOTFOUND , EXCLUDE 127.0.0.1 , EXCLUDE localhost", "--no-proxy-server",
      "--use-fake-device-for-media-stream=fps=30", "--use-fake-ui-for-media-stream", "about:blank"], { stdio: "ignore" });
    // Edge may hand over to another process and end the first one, so the port is read from its profile folder.
    const file = join(work, "edge", "DevToolsActivePort");
    const url = await until("Edge", () => existsSync(file) && (([port, path]) => path && `ws://127.0.0.1:${port}${path.trim()}`)(readFileSync(file, "utf8").split("\n")), 20000);
    b.ws = new WebSocket(url);
    await new Promise((res, rej) => { b.ws.onopen = res; b.ws.onerror = rej; });
    b.next = 0;
    b.pending = new Map();
    b.errors = [];
    b.ws.onmessage = (e) => {
      const m = JSON.parse(e.data);
      if (m.id) { const x = b.pending.get(m.id); b.pending.delete(m.id); m.error ? x.rej(new Error(m.error.message)) : x.res(m.result); }
      else if (m.method === "Runtime.exceptionThrown") b.errors.push(m.params.exceptionDetails.exception?.description || m.params.exceptionDetails.text);
      else if (m.method === "Log.entryAdded" && m.params.entry.level === "error") b.errors.push(m.params.entry.text + " " + (m.params.entry.url || ""));
    };
    return b;
  }
  send(method, params = {}, sessionId) {
    const id = ++this.next;
    return new Promise((res, rej) => { this.pending.set(id, { res, rej }); setTimeout(() => rej(new Error("Edge: no answer to " + method + " " + (params.expression || "").slice(0, 80))), 20000).unref(); this.ws.send(JSON.stringify({ id, method, params, sessionId })); });
  }
  async page(url, { width = 390, height = 844, mobile = true, context } = {}) {
    const { targetId } = await this.send("Target.createTarget", { url: "about:blank", browserContextId: context });
    const { sessionId } = await this.send("Target.attachToTarget", { targetId, flatten: true });
    const p = {
      targetId,
      cdp: (m, a) => this.send(m, a, sessionId),
      eval: async (expression) => {
        const r = await p.cdp("Runtime.evaluate", { expression, awaitPromise: true, returnByValue: true });
        if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description || r.exceptionDetails.text);
        return r.result.value;
      },
      shot: async (name) => {
        if (!images) return;
        const r = await p.cdp("Page.captureScreenshot", { format: "png" });
        writeFileSync(join(images, name + ".png"), Buffer.from(r.data, "base64"));
      },
      close: () => this.send("Target.closeTarget", { targetId }),
    };
    await p.cdp("Runtime.enable");
    await p.cdp("Log.enable");
    await p.cdp("Page.enable");
    await p.cdp("Emulation.setDeviceMetricsOverride", { width, height, deviceScaleFactor: 1, mobile });
    if (mobile) await p.cdp("Emulation.setTouchEmulationEnabled", { enabled: true, maxTouchPoints: 5 });
    // Counts the connections that carry pictures from the PC.
    await p.cdp("Page.addScriptToEvaluateOnNewDocument", { source: `{ const S = window.WebSocket; window.views = 0; window.made = 0;
      window.WebSocket = class extends S { constructor(u) { super(u); if (String(u).includes("/ws/camera")) window.sockets = (window.sockets || 0) + 1; if (String(u).includes("/ws/view")) { window.views++; window.made++; window.kinds = [0, 0, 0]; this.addEventListener("message", (e) => { if (e.data instanceof ArrayBuffer) window.kinds[new Uint8Array(e.data, 0, 1)[0]]++; }); this.addEventListener("close", () => window.views--); } } }; }` });
    await p.cdp("Page.navigate", { url });
    return p;
  }
}

// Average colour and a checksum of a part of a canvas in the page.
const sample = (id, x, y, w, h) => `(() => { const c = document.querySelector(${JSON.stringify(id)}); const d = c.getContext("2d").getImageData(${x}*c.width, ${y}*c.height, ${w}*c.width, ${h}*c.height).data;
  let r = 0, g = 0, b = 0, s = 0; for (let i = 0; i < d.length; i += 4) { r += d[i]; g += d[i+1]; b += d[i+2]; s = (s * 31 + d[i] + d[i+1] * 3 + d[i+2] * 7) >>> 0; }
  const n = d.length / 4; return { r: r / n, g: g / n, b: b / n, s }; })()`;
const click = (id) => `document.querySelector(${JSON.stringify(id)}).click()`;
// The page starts at the top, the tabs stay at the bottom at every scroll position and hide nothing at the end of the page.
const placed = async (p, name) => {
  const r = await p.eval(`(() => { const out = [], tabs = document.getElementById("tabs"), view = ["ctl", "cam"].map((v) => document.getElementById(v)).find((v) => !v.hidden);
    scrollTo(0, 0); const first = Math.round(view.getBoundingClientRect().top); if (first > 40) out.push("top " + first);
    const end = document.documentElement.scrollHeight;
    for (let y = 0; y <= end; y += 90) { scrollTo(0, y); const b = tabs.getBoundingClientRect();
      if (Math.abs(b.bottom - innerHeight) > 1) out.push(scrollY + ": bottom " + b.bottom);
      for (const t of tabs.querySelectorAll("button")) { const q = t.getBoundingClientRect(); if (!t.contains(document.elementFromPoint(q.x + 20, q.y + q.height / 2))) out.push(scrollY + ": covered"); } }
    if (view.getBoundingClientRect().bottom > tabs.getBoundingClientRect().top + 1) out.push("end hidden"); scrollTo(0, 0); return out.slice(0, 4); })()`);
  return { ok: r.length === 0, detail: name + " " + JSON.stringify(r) };
};
const bothWays = async (p, name) => {
  const first = await placed(p, name + "・縦");
  await p.cdp("Emulation.setDeviceMetricsOverride", { width: 844, height: 390, deviceScaleFactor: 1, mobile: true });
  await sleep(300);
  await p.shot("phone-" + name + "-lying");
  const second = await placed(p, name + "・横");
  await p.cdp("Emulation.setDeviceMetricsOverride", { width: 390, height: 844, deviceScaleFactor: 1, mobile: true });
  await sleep(300);
  check(`上に余白がなく、タブは最下部に固定：${name}`, first.ok && second.ok, first.detail + " " + second.detail);
};
const tile = (name) => `[...document.querySelectorAll(".tile")].find((t) => t.querySelector(".name").title.includes(${JSON.stringify(name)}))`;

function inspect(channel, seconds, regions) {
  const p = spawn(exe, ["inspect", "--channel", channel, "--seconds", String(seconds), ...regions.flatMap((r) => ["--region", r])], { stdio: ["ignore", "pipe", "inherit"] });
  children.push(p);
  return new Promise((res, rej) => {
    createInterface({ input: p.stdout }).on("line", (l) => { try { const m = JSON.parse(l); if (m.event === "inspect-result") res(m); } catch { /* other output */ } });
    p.once("exit", () => rej(new Error("inspect ended")));
  });
}

let failed = false;
let browser;
try {
  if (!edge) throw new Error("Microsoft Edge was not found");
  const channel = "LanCamera.Browser." + process.pid;
  const [A, B] = await Promise.all([
    new Node("A", "sender", ["--test-source", "1920:1080:30:A1", "--test-source", "1920:1080:30:A2", "--output", "none"]).start(),
    new Node("B", "both", ["--test-source", "1920:1080:30:B1", "--output", channel, "--instant", "--auto-use", "--remote", "--remote-port", "0"]).start(),
  ]);
  const open = await A.cmd("pair-open", { seconds: 60 });
  await B.cmd("pair", { host: "127.0.0.1", port: Number(A.control.split(":")[1]), pin: open.pin });
  const status = () => B.cmd("status");
  await until("A offers", async () => (await status()).Peers[0]?.Inputs.length === 2);
  await sleep(700);
  const quiet = async () => (await A.cmd("status")).Sources.every((s) => s.Users === 0);
  check("PCを登録しただけでは受信せず、送る側も撮影しない", (await status()).Program.length === 0 && await quiet());
  await B.cmd("receive", { deviceId: A.id });
  await until("A1+A2 on program", async () => (await status()).Program?.length === 2);
  check("届いたカメラが自動で本番に入る", true);

  browser = await Browser.launch();

  // --- registration by the link of the QR code
  const code = await B.cmd("remote-pair", { seconds: 120 });
  const phone = await browser.page(code.link);
  await until("registered", () => phone.eval(`!document.getElementById("app").hidden`));
  check("QRのリンクで自動登録される", true);
  check("アドレスからコードが消える", await phone.eval(`location.hash === "" && !location.href.includes("${code.code}")`));

  // --- helpers of both parts
  const box = {};
  let b2;
  const shown = (id) => `!document.getElementById("${id}").hidden`;
  const columns = () => phone.eval(`new Set([...document.querySelectorAll(".tile")].map((t) => Math.round(t.getBoundingClientRect().x))).size`);
  const look = (mode) => phone.eval(`document.querySelector('[data-mode="${mode}"].mode').click()`);
  // Back to the controller, which asks every time after the camera screen.
  const toControl = async (p = phone) => { await p.eval(click("#tabCtl")); if (await p.eval(shown("ask"))) await p.eval(click("#askYes")); };
  const fitSmall = async (label) => {
    const found = [];
    for (const width of [320, 375, 390, 430]) {
      await phone.cdp("Emulation.setDeviceMetricsOverride", { width, height: 844, deviceScaleFactor: 1, mobile: true });
      await sleep(150);
      await look("small");
      const r = await phone.eval(`(() => { const all = [...document.querySelectorAll(".tile")], bad = [];
        if (document.documentElement.scrollWidth > innerWidth) bad.push("page");
        for (const t of all) { const box = t.getBoundingClientRect();
          for (const e of t.querySelectorAll("button, select, .name")) { if (!e.offsetParent) continue; const q = e.getBoundingClientRect();
            if (q.left < box.left || q.right > box.right || parseFloat(getComputedStyle(e).fontSize) < 16) bad.push(e.className);
            if (e.matches(".row button") && (e.scrollWidth > e.clientWidth || q.height < 44 || q.height > 46)) bad.push(e.textContent + q.width + "x" + q.height);
            if (e.matches("select") && q.height < 44) bad.push("select"); } }
        return { columns: new Set(all.map((t) => Math.round(t.getBoundingClientRect().x))).size, bad }; })()`);
      found.push(width + ":" + r.columns + (r.bad.length ? " " + r.bad.join() : ""));
      if (width === 320 || width === 390) await phone.shot("phone-small-" + label + "-" + width);
    }
    await phone.cdp("Emulation.setDeviceMetricsOverride", { width: 390, height: 844, deviceScaleFactor: 1, mobile: true });
    await look("medium");
    return { ok: found.every((f) => /^\d+:[3-9]$/.test(f)), found: found.join(" ") };
  };
  const touch = (type, ...pts) => phone.cdp("Input.dispatchTouchEvent", { type, touchPoints: pts.map(([u, v], id) => ({ x: box.x + u * box.w, y: box.y + v * box.h, id })) });
  const crop = async (name) => (await phone.eval(`fetch("/api/state").then((r) => r.json())`)).inputs.find((i) => i.name.includes(name)).crop;
  const largeBox = (p) => p.eval(`(() => { const r = document.getElementById("large").getBoundingClientRect(); return { x: r.x, y: r.y, w: r.width, h: r.height }; })()`);
  const like = (c, x, y, w, h) => Math.abs(c.x - x) < 0.012 && Math.abs(c.y - y) < 0.012 && Math.abs(c.w - w) < 0.012 && Math.abs(c.h - h) < 0.012;
  const becomes = (what, name, ...want) => until(what, async () => like(await crop(name), ...want), 4000).catch(async () => { console.log("  " + what + " " + JSON.stringify(await crop(name))); return false; });

  if (part === "screen") {
    // The system picker is the only simulated boundary. Do not acquire the real desktop.
    await phone.eval(`(() => {
      window.cameraCalls = 0;
      navigator.mediaDevices.getUserMedia = async () => { cameraCalls++; throw new Error('physical camera'); };
      navigator.mediaDevices.getDisplayMedia = undefined;
      document.getElementById('asCam').click();
    })()`);
    check("非対応時は共有不可の理由を表示", await phone.eval(`document.getElementById("shareDisplay").disabled && document.getElementById("displayHelp").textContent.includes("共有できません")`));
    await phone.eval(`(() => {
      window.makeScreen = () => {
        const c = document.createElement("canvas"); c.width = 390; c.height = 844;
        const g = c.getContext("2d");
        clearInterval(window.redraw);
        window.redraw = setInterval(() => {g.fillStyle = "green"; g.fillRect(0,0,390,844); g.fillStyle="white"; g.fillText(String(performance.now()), 30, 90);}, 50);
        window.shared = c.captureStream(20);
        return shared;
      };
      navigator.mediaDevices.getDisplayMedia = async opts => { window.opts = opts; throw new DOMException("", "NotAllowedError"); };
      document.getElementById("tabCam").click();
      document.getElementById("shareDisplay").click();
    })()`);
    await until("cancelled", () => phone.eval(`document.getElementById("camMsg").textContent.includes("共有されていません")`));
    check("選択を取り消してもカメラを開かず送信しない", (await status()).Browsers.length === 0 && await phone.eval("cameraCalls === 0 && !opts.audio && opts.selfBrowserSurface === 'exclude'"));
    await phone.eval(`navigator.mediaDevices.getDisplayMedia = () => new Promise(r => window.finish = r); document.getElementById('shareDisplay').click(); document.getElementById('stop').click(); finish(makeScreen())`);
    await until("late picker result", () => phone.eval("shared.getVideoTracks()[0].readyState === 'ended'"));
    check("取り消し後の遅延応答も破棄", (await status()).Browsers.length === 0);
    await phone.eval(`navigator.mediaDevices.getDisplayMedia = async () => makeScreen(); document.getElementById('shareDisplay').click()`);
    const s = await until("screen on receiver", async () => (await status()).Browsers.find(b => b.Receiving && b.Camera === "画面共有" && b.Frames > 6), 15000);
    check("縦長の共有画面を復号し、カメラ選択と自己プレビューを隠す", s.Receiving && await phone.eval(`!${shown("offer")} && !${shown("deviceRow")} && !${shown("selfFrame")} && ${shown("stop")} && cameraCalls === 0`));
    await until("screen receipt", () => phone.eval("document.getElementById('camMsg').textContent.includes('受信PCで確認済み')"));
    check("共有画面の送信端末でも復号を確認", await phone.eval("document.getElementById('live').dataset.stage === 'confirmed'"));
    await phone.shot("screen-live");
    await phone.eval("clearInterval(redraw)");
    await sleep(1550);
    check("静止画面も更新を維持", (await status()).Browsers[0].Frames >= s.Frames + 2);
    await toControl();
    await sleep(450);
    check("コントローラーでも共有停止ができ、自分の映像を受信しない", await phone.eval(`${shown("ctl")} && ${shown("endDisplay")} && views === 0 && made === 0`));
    await phone.eval(click("#tabCam"));
    await phone.eval(`shared.getVideoTracks()[0].dispatchEvent(new Event("ended"))`);
    await until("track ended", async () => !(await status()).Browsers[0].Connected);
    check("OS側での終了で解放", await phone.eval(`shared.getVideoTracks()[0].readyState === 'ended' && !${shown("live")}`));
    await phone.eval(`(() => {
      window.VideoEncoder = undefined;
      window.MediaStreamTrackProcessor = undefined;
      const send = WebSocket.prototype.send;
      WebSocket.prototype.send = function(data) {
        if (this.url.includes("/ws/camera")) {
          window.testCamera = this;
          this.pictures = (this.pictures || 0) + Number(typeof data !== "string");
        }
        return send.call(this, data);
      };
      document.getElementById("shareDisplay").click();
    })()`);
    await until("screen on JPEG", async () => (await status()).Browsers[0].Receiving && await phone.eval(`document.getElementById('camMsg').textContent.includes('画面共有中')`));
    // Deliver an old JPEG late, after the replacement camera socket has opened but before any new picture.
    await phone.eval(`(() => {
      window.oldCamera = testCamera;
      window.held = [];
      window.toBlobOriginal = HTMLCanvasElement.prototype.toBlob;
      HTMLCanvasElement.prototype.toBlob = function (callback, ...args) {
        return toBlobOriginal.call(this, blob => {
          if (held === null) { callback(blob); return; }
          held.push(() => callback(blob));
          if (testCamera === oldCamera) oldCamera.close();
        }, ...args);
      };
    })()`);
    await until("JPEG reconnect", () => phone.eval("held.length > 0 && oldCamera !== testCamera && testCamera.readyState === 1"), 10000);
    await phone.eval("held.shift()()");
    await sleep(300);
    const late = await phone.eval("({ pictures: testCamera.pictures, stage: document.getElementById('live').dataset.stage })");
    check("再接続前のJPEGを新接続へ送らず受信済みにしない", late.pictures === 0 && late.stage !== "confirmed", JSON.stringify(late));
    await phone.eval("HTMLCanvasElement.prototype.toBlob = toBlobOriginal; held.forEach(deliver => deliver()); held = null");
    await until("fresh receipt", () => phone.eval("testCamera.pictures > 0 && document.getElementById('live').dataset.stage === 'confirmed'"));
    check("再接続後の新しい映像を受信PCで復号", (await status()).Browsers[0].Receiving);
    await phone.eval(click("#stop"));
    await until("screen stopped", async () => !(await status()).Browsers[0].Connected);
    check("JPEG代替経路と明示停止", await phone.eval("shared.getVideoTracks()[0].readyState === 'ended' && cameraCalls === 0"));
    await phone.shot("screen-ready");
    await phone.eval(click("#shareDisplay"));
    await until("resumed", async () => (await status()).Browsers[0].Receiving);
    await phone.eval(`window.dispatchEvent(new Event("pagehide"))`);
    await until("page hidden", async () => !(await status()).Browsers[0].Connected);
    check("ページを離れると画面取得と送信を終了", await phone.eval("shared.getVideoTracks()[0].readyState === 'ended' && cameraCalls === 0"));
  } else if (part === "sdk") {
    const { testPublisher } = await import("./Test-Publisher.mjs");
    await testPublisher({ B, browser, status, until, check, sleep, images });
  } else if (part === "1") {
  // --- nothing is sent or received until it is chosen on the device
  await sleep(500);
  check("登録直後は選ぶ画面だけで、送信も受信もしない", await phone.eval(`${shown("choose")} && !${shown("ctl")} && !${shown("cam")} && window.made === 0`) && (await status()).Browsers.length === 0);
  await phone.shot("phone-choose");
  await phone.eval(click("#asCtl"));
  await until("asked", () => phone.eval(`${shown("ask")} && document.activeElement && window.made === 0`));
  await phone.shot("phone-ask");
  await phone.eval(click("#askNo"));
  await sleep(300);
  check("コントロールを認めないと画面を移らず、映像の通信もない", await phone.eval(`!${shown("ask")} && ${shown("choose")} && !${shown("ctl")} && window.made === 0`));
  await phone.eval(click("#asCtl"));
  await phone.eval(click("#askYes"));
  await until("pictures", () => phone.eval(`window.views === 1 && [...document.querySelectorAll(".tile .none")].every((n) => n.hidden)`));
  check("認めると、コントローラー画面に移って映像が見える", await phone.eval(`${shown("ctl")} && !document.getElementById("receive")`));
  await phone.eval(click("#tabCam"));
  await until("closed", () => phone.eval(`window.views === 0`));
  await phone.eval(click("#tabCtl"));
  const again1 = await phone.eval(`${shown("ask")} && ${shown("cam")} && !${shown("ctl")}`);
  await phone.eval(click("#askNo"));
  check("カメラの画面に移ると再びロックし、認めなければカメラの画面のまま", again1 && await phone.eval(`${shown("cam")} && !${shown("ctl")} && window.views === 0`));
  await toControl();
  await until("pictures", () => phone.eval(`window.views === 1 && [...document.querySelectorAll(".tile .none")].every((n) => n.hidden)`));

  // --- names only: nothing of the list is received, and the sending PC rests
  const program = async (...names) => { const want = names.map((n) => (n[0] === "A" ? A : B).id + "/test-" + n[1]).join(); return until(want, async () => (await status()).Program.join() === want); };
  const press = async (name, what) => { await until("idle", () => phone.eval(`!document.getElementById("take").disabled`)); await phone.eval(`${tile(name)}.querySelector("${what}").click()`); };
  const users = async () => (await A.cmd("status")).Sources.map((s) => s.Users).join();
  const during1 = async (ms) => { await phone.eval(`window.kinds.fill(0)`); await sleep(ms); return phone.eval(`window.kinds.join()`); };
  await press("B1", ".pick"); await program("B1");
  await until("both captured for the tiles", async () => (await users()) === "1,1");
  await look("list");
  await until("sender rests", quiet);
  await sleep(300);
  const listed = await during1(1000);
  check("リスト表示では一覧の映像を受信せず、送る側のPCも撮影しない", /^[1-9]\d*,0,0$/.test(listed), listed);
  await phone.shot("phone-list");
  const lines = [];
  for (const width of [320, 390]) {
    await phone.cdp("Emulation.setDeviceMetricsOverride", { width, height: 844, deviceScaleFactor: 1, mobile: true });
    await sleep(150);
    lines.push(await phone.eval(`[...document.querySelectorAll(".tile")].every((t) => { const b = [...t.querySelectorAll("button, canvas, select, .name")].filter((e) => e.offsetParent);
      return b.map((e) => e.textContent).join().match(/^(\\[\\d\\] )?[AB].+,単一,(追加|除外)$/) && b.every((e) => { const q = e.getBoundingClientRect(); return q.right <= innerWidth && q.height >= 44 && e.scrollWidth <= e.clientWidth + (e.className === "pickname" ? 999 : 0) && parseFloat(getComputedStyle(e).fontSize) >= 16; }) && t.getBoundingClientRect().height < 56; }) && document.documentElement.scrollWidth <= innerWidth`));
  }
  check("リストは名前と「単一」「追加／除外」だけで、幅320pxでも収まる", lines.every(Boolean), lines.join());
  await phone.eval(`${tile("A1")}.querySelector(".pickname").click()`);
  await until("large picture", () => phone.eval(`${shown("zoom")} && (() => { const s = ${sample("#large", 0, 0, 1, 1)}; return s.r + s.g + s.b > 30; })()`));
  const alone = await users(), waits = await phone.eval(`document.getElementById("lost").hidden`);
  await phone.eval(click("#zoomIn"));
  const near = await until("crop", async () => { const c = await crop("A1"); return c.w < 0.9 ? c : null; });
  await phone.eval(click("#zoomReset"));
  await until("whole", async () => (await crop("A1")).w === 1);
  await phone.eval(click("#zoomClose"));
  await until("sender rests again", quiet);
  check("リストから選ぶとその1台だけを受信して操作でき、閉じると止まる", /^[1-9],0$/.test(alone) && waits && near.w > 0.7, alone);
  await phone.eval(click('[data-fold="main"]'));
  await until("closed", () => phone.eval(`window.views === 0`));
  await press("A1", ".use"); await program("B1", "A1");
  await press("B1", ".use"); await program("A1");
  await press("A2", ".use"); await program("A1", "A2");
  check("本番も折りたたむと映像の通信が0本になり、「単一」「追加／除外」は効く", await phone.eval(`window.views === 0`));
  await look("medium");
  await until("tiles", () => phone.eval(`window.views === 1 && [...document.querySelectorAll(".tile .none")].every((n) => n.hidden)`));
  const closedMain = await during1(1000);
  check("本番を折りたたんでいる間は、本番の映像を受信しない", /^0,[1-9]\d*,0$/.test(closedMain), closedMain);
  await phone.eval(click('[data-fold="main"]'));
  await until("program again", async () => /^[1-9]/.test(await phone.eval(`window.kinds.join()`)));
  await phone.eval(`location.reload()`);
  await until("reloaded", () => phone.eval(`!!document.querySelector(".tile")`));
  await sleep(700);
  check("ページを開き直すと、もう一度コントロールを認めるか聞く", await phone.eval(`${shown("ask")} && ${shown("choose")} && !${shown("ctl")} && !window.made`));
  await phone.eval(click("#askYes"));

  // --- controller pictures
  await until("pictures", () => phone.eval(`document.querySelectorAll(".tile").length === 3 && [...document.querySelectorAll(".tile .none")].every((n) => n.hidden)`));
  await until("program", () => phone.eval(`${sample("#program", 0, 0, 1, 1)}.s !== 0`));
  const p1 = await phone.eval(sample("#program", 0, 0, 1, 1));
  await sleep(700);
  const p2 = await phone.eval(sample("#program", 0, 0, 1, 1));
  check("本番と全カメラの映像が動いて見える", p1.s !== p2.s && p1.r + p1.g + p1.b > 30, JSON.stringify([p1, p2]));
  const layout = await phone.eval(`({ over: document.documentElement.scrollWidth > innerWidth, small: [...document.querySelectorAll("button, p, span, .name")].filter((e) => e.offsetParent && parseFloat(getComputedStyle(e).fontSize) < 16).length })`);
  check("スマホの幅で横にはみ出さず、文字が16px以上", !layout.over && layout.small === 0, JSON.stringify(layout));
  await phone.shot("phone-controller");
  await bothWays(phone, "コントローラー");

  // --- groups, size and buttons of the list
  const buttons = await phone.eval(`[...${tile("A1")}.querySelectorAll(".row button")].map((b) => b.textContent).join()`);
  const free = await phone.eval(`[...${tile("B1")}.querySelectorAll(".row button")].map((b) => b.textContent).join()`);
  check("ボタンは「単一」と「追加／除外」の2つ", buttons === "単一,除外" && free === "単一,追加", buttons + " " + free);
  const seen = [await columns()];
  await look("small"); seen.push(await columns()); await look("large"); seen.push(await columns());
  await phone.shot("phone-large-tiles");
  // The program stays in sight while the list is scrolled, upright and lying, until that is switched off here.
  const heldAt = async (width, height) => {
    await phone.cdp("Emulation.setDeviceMetricsOverride", { width, height, deviceScaleFactor: 1, mobile: true });
    await sleep(200);
    return phone.eval(`(() => { scrollTo(0, 0); const e = document.querySelector("#main > .frame"); const top = () => Math.round(e.getBoundingClientRect().top); const a = top(); scrollTo(0, 99999); const r = { scrolled: Math.round(scrollY), first: a, last: top() }; return r; })()`);
  };
  const pinned = [await heldAt(390, 600), await heldAt(844, 390)];
  await phone.shot("phone-pinned-lying");
  await phone.eval(click("#pin"));
  const loose = [await heldAt(390, 600), await heldAt(844, 390)];
  await phone.eval(click("#pin"));
  await phone.cdp("Emulation.setDeviceMetricsOverride", { width: 390, height: 844, deviceScaleFactor: 1, mobile: true });
  await phone.eval(`scrollTo(0, 0)`);
  check("本番は縦でも横でも上に固定でき、固定を外せる", pinned.every((r) => r.scrolled > 100 && r.last >= 0 && r.last <= r.first) && loose.every((r) => r.last < 0), JSON.stringify({ pinned, loose }));
  await phone.eval(`document.querySelectorAll(".fold").forEach((b) => b.click())`);
  const closed = `[document.getElementById("program"), document.getElementById("inputs"), document.getElementById("modes")].every((e) => e.offsetParent === null)`;
  const folded = await phone.eval(closed);
  await phone.shot("phone-folded");
  await until("closed", () => phone.eval(`window.views === 0`));
  await phone.eval(`location.reload()`);
  await until("reloaded", () => phone.eval(`!!document.querySelector(".tile") && ${shown("ask")}`));
  await phone.eval(click("#askYes"));
  check("本番とカメラの一覧を折りたため、開き直しても残る", folded && await phone.eval(closed) && await phone.eval(`document.getElementById("count").textContent.includes("3台")`));
  await phone.eval(`document.querySelectorAll(".fold").forEach((b) => b.click())`);
  seen.push(await columns());
  await look("medium");
  check("サムネイルを小・中・大に切り替えられ、開き直しても残る", seen.join() === "2,3,1,1" && await columns() === 2, seen.join());
  const small = await fitSmall("tiles");
  check("「小」は幅320・375・390・430pxで3つ以上並び、はみ出さない", small.ok, small.found);

  // --- switching own / PC cameras, use
  await phone.eval(`${tile("B1")}.querySelector(".pick").click()`);
  await until("B1 alone", async () => { const s = await status(); return s.Program.length === 1 && s.Program[0].startsWith(B.id); });
  check("単一：このPCのカメラだけになる", true);
  for (const n of ["A1", "A2"]) {
    await until("idle", () => phone.eval(`!document.getElementById("take").disabled`));
    await phone.eval(`${tile(n)}.querySelector(".use").click()`);
    await until(n + " used", async () => (await status()).Program.some((i) => i === `${A.id}/test-${n[1]}`));
  }
  check("追加：他のPCのカメラを加える", (await status()).Program.length === 3);

  // --- the arrangement is the same choice here and on the PC
  const lit = () => phone.eval(`[...document.querySelectorAll("#layouts .on")].map((b) => b.textContent).join()`);
  const pickLayout = async (name) => { await until("idle", () => phone.eval(`!document.getElementById("take").disabled`)); await phone.eval(`[...document.querySelectorAll("#layouts button")].find((b) => b.textContent === "${name}").click()`); };
  const names7 = await phone.eval(`[...document.querySelectorAll("#layouts button")].map((b) => b.textContent).join()`);
  const auto = await lit();
  await pickLayout("メイン＋サブ");
  await until("page to PC", async () => (await status()).Layout === "MainPlusSub");
  await until("lit", async () => (await lit()) === "メイン＋サブ");
  await B.cmd("layout", { layout: "PictureInPicture" });
  await until("PC to page", async () => (await lit()) === "小窓");
  await B.cmd("layout", { layout: "auto" });
  await until("PC to page: auto", async () => (await lit()) === "自動");
  await until("three again", async () => (await status()).Program.length === 3);
  check("並べ方を、ページとPCのどちらで選んでも両方が変わる", names7 === "自動,単一,左右,上下,2×2,小窓,メイン＋サブ" && auto === "自動", names7);
  await until("idle", () => phone.eval(`!document.getElementById("saveScene").disabled && !document.getElementById("saveScene").hidden`));
  await phone.eval(click("#saveScene"));
  const kept1 = await until("scene saved", async () => (await status()).Scenes[0]);
  await until("scene on the page", () => phone.eval(`document.querySelectorAll("#scenes button").length === 1 && document.querySelector("#scenes .on") !== null`));
  check("スマホから今の配置をシーンとして保存できる", /^2×2　.*＋.*＋/.test(kept1), kept1);
  const fit7 = [];
  for (const width of [320, 390]) {
    await phone.cdp("Emulation.setDeviceMetricsOverride", { width, height: 844, deviceScaleFactor: 1, mobile: true });
    await sleep(150);
    fit7.push(await phone.eval(`[...document.querySelectorAll("#layouts button")].every((b) => b.scrollWidth <= b.clientWidth && b.getBoundingClientRect().right <= innerWidth && b.getBoundingClientRect().height >= 44)`));
  }
  check("並べ方のボタンは幅320pxでも収まる", fit7.every(Boolean));
  await phone.shot("phone-layouts");

  // --- order of the list: finger (long press) and mouse; the used cameras follow in the output
  const listOrder = () => phone.eval(`[...document.querySelectorAll(".tile .name")].map((n) => n.title.match(/[AB]\\d/)[0]).join()`);
  const middle = (name) => phone.eval(`(() => { const t = ${tile(name)}; t.scrollIntoView({ block: "center" }); const r = t.querySelector(document.getElementById("inputs").dataset.mode === "list" ? ".pickname" : ".frame").getBoundingClientRect(); return [r.x + r.width / 2, r.y + r.height / 2]; })()`);
  const finger = (type, ...at) => phone.cdp("Input.dispatchTouchEvent", { type, touchPoints: at.map(([x, y]) => ({ x, y, id: 0 })) });
  const drawTo = async (from, to, hold) => {
    await until("idle", () => phone.eval(`!document.getElementById("take").disabled`));
    await middle(from); const b = await middle(to), a = await phone.eval(`(() => { const r = ${tile(from)}.querySelector(".frame").getBoundingClientRect(); return [r.x + r.width / 2, r.y + r.height / 2]; })()`);
    await finger("touchStart", a); await sleep(hold);
    for (let i = 1; i <= 5; i++) await finger("touchMove", [a[0] + (b[0] - a[0]) * i / 5, a[1] + (b[1] - a[1]) * i / 5]);
    if (hold > 400) await phone.shot("phone-dragging");
    await finger("touchEnd");
  };
  const output = async () => (await status()).Program.map((i) => (i.startsWith(A.id) ? "A" : "B") + i.slice(-1)).join();
  const order1 = await listOrder(), out1 = await until("fades are over", async () => (await output()) === "B1,A1,A2");
  await drawTo("A2", "B1", 60);
  await sleep(500);
  check("すぐに動かした指では並べ替わらない", (await listOrder()) === order1 && order1 === "B1,A1,A2", order1);
  await drawTo("A2", "B1", 600);
  await until("moved to the front", async () => (await listOrder()) === "A2,B1,A1");
  await until("output follows", async () => (await output()) === "A2,B1,A1");
  check("長押しのドラッグで並べ替えると、番号と本番の位置も変わり、拡大は開かない", out1 && await phone.eval(`${tile("A2")}.querySelector(".name").textContent.startsWith("[1] ") && document.getElementById("zoom").hidden && !document.querySelector(".tile.drag, .tile.drop")`));
  await look("list");
  await until("idle", () => phone.eval(`!document.getElementById("take").disabled`));
  await phone.cdp("Emulation.setTouchEmulationEnabled", { enabled: false });
  const m1 = await middle("A1"), m2 = await phone.eval(`(() => { const r = ${tile("A2")}.querySelector(".pickname").getBoundingClientRect(); return [r.x + r.width / 2, r.y + r.height / 2]; })()`);
  const mouse = (type, [x, y], buttons) => phone.cdp("Input.dispatchMouseEvent", { type, x, y, button: "left", buttons, clickCount: 1 });
  await mouse("mousePressed", m2, 1);
  for (let i = 1; i <= 5; i++) await mouse("mouseMoved", [m2[0], m2[1] + (m1[1] - m2[1]) * i / 5], 1);
  await mouse("mouseReleased", m1, 0);
  await until("moved to the end", async () => (await listOrder()) === "B1,A1,A2");
  check("リストでもマウスのドラッグで並べ替えられる", await phone.eval(`document.getElementById("zoom").hidden`));
  await phone.cdp("Emulation.setTouchEmulationEnabled", { enabled: true, maxTouchPoints: 5 });
  await look("medium");
  await until("output is back", async () => (await output()) === "B1,A1,A2");
  await until("tiles", () => phone.eval(`[...document.querySelectorAll(".tile .none")].every((n) => n.hidden)`));

  // --- crop by touch: pinch, one drag, release
  await until("idle", () => phone.eval(`!document.getElementById("take").disabled`));
  await phone.eval(`${tile("B1")}.querySelector(".frame").click()`);
  Object.assign(box, await phone.eval(`(() => { const r = document.getElementById("large").getBoundingClientRect(); return { x: r.x, y: r.y, w: r.width, h: r.height }; })()`));
  await until("large picture", () => phone.eval(`(() => { const s = ${sample("#large", 0, 0, 1, 1)}; return s.r + s.g + s.b > 30; })()`));
  await touch("touchStart", [0.4, 0.5], [0.6, 0.5]);
  for (let i = 1; i <= 5; i++) await touch("touchMove", [0.4 - i * 0.02, 0.5], [0.6 + i * 0.02, 0.5]);
  const during = await crop("B1");
  await touch("touchEnd");
  const c1 = await until("crop applied", async () => { const c = await crop("B1"); return c.w < 0.6 ? c : null; });
  check("2本指で拡大し、離したときに反映される", during.w === 1 && Math.abs(c1.w - 0.5) < 0.03, `x${(1 / c1.w).toFixed(2)}`);
  await touch("touchStart", [0.5, 0.5]);
  for (let i = 1; i <= 5; i++) await touch("touchMove", [0.5 - i * 0.04, 0.5]);
  await touch("touchEnd");
  const c2 = await until("pan applied", async () => { const c = await crop("B1"); return Math.abs(c.x - c1.x) > 0.01 ? c : null; });
  check("1本指で位置を動かせる", c2.x > c1.x && Math.abs(c2.w - c1.w) < 0.001);
  await phone.shot("phone-zoom");
  check("横長の映像には「横幅に合わせる」を出さない", await phone.eval(`document.getElementById("zoomFit").hidden`));
  await phone.eval(click("#zoomClose"));

  // --- the red frame, by touch
  const swipe = async (from, to) => { await touch("touchStart", from); for (let i = 1; i <= 5; i++) await touch("touchMove", [from[0] + (to[0] - from[0]) * i / 5, from[1] + (to[1] - from[1]) * i / 5]); await touch("touchEnd"); };
  await phone.eval(`${tile("B1")}.querySelector(".frame").click()`);
  await until("large picture", () => phone.eval(`document.getElementById("large").width === 960 && !document.getElementById("zoom").hidden`));
  await phone.eval(click("#zoomReset"));
  await phone.eval(click("#modeFrame"));
  await sleep(400);
  Object.assign(box, await largeBox(phone));
  await swipe([0.995, 0.5], [0.6, 0.5]); // the right side
  const byWidth = await becomes("width", "B1", 0, 0, 0.605, 1);
  await swipe([0.3, 0.99], [0.3, 0.5]); // the lower side
  const byHeight = await becomes("height", "B1", 0, 0, 0.605, 0.51);
  check("枠：辺のドラッグで幅と高さを別々に変えられる", byWidth && byHeight);
  await swipe([0.3, 0.25], [0.5, 0.45]);
  check("枠：中のドラッグで動かせる", await becomes("moved", "B1", 0.2, 0.2, 0.605, 0.51));
  await touch("touchStart", [0.45, 0.45], [0.55, 0.45]);
  for (let i = 1; i <= 5; i++) await touch("touchMove", [0.45 + i * 0.005, 0.45], [0.55 - i * 0.005, 0.45]);
  await touch("touchEnd");
  check("枠：2本指で形を保って大きさを変えられる", await becomes("pinched", "B1", 0.351, 0.3275, 0.3025, 0.255));
  await phone.eval(click("#zoomIn"));
  check("枠：＋で枠が大きくなる", await becomes("larger", "B1", 0.3133, 0.2956, 0.378, 0.319));
  const paint = await phone.eval(`(() => { const c = document.getElementById("large"), g = c.getContext("2d"), at = (u, v) => [...g.getImageData(u * c.width, v * c.height, 1, 1).data];
    const line = at(0.3133 + 0.1, 0.2956 + 0.319 - 0.006); return { line, whole: c.width / c.height, text: document.getElementById("zoomRate").textContent }; })()`);
  check("枠：映像全体に赤枠を出す", paint.line[0] > 200 && paint.line[1] < 110 && Math.abs(paint.whole - 16 / 9) < 0.01, JSON.stringify(paint));
  await phone.shot("phone-frame");
  const fits = await phone.eval(`[...document.querySelectorAll("#zoom button, #zoomName")].filter((e) => e.offsetParent).every((e) => { const r = e.getBoundingClientRect(); return r.left >= 0 && r.right <= innerWidth && r.bottom <= innerHeight; }) && document.getElementById("modeFrame").getBoundingClientRect().top > innerHeight / 2`);
  check("拡大画面のボタンは下にまとまり、画面に収まる", fits);
  await phone.eval(click("#zoomClose"));
  // The tile shows the same part as was cut out: compare it with the large picture.
  await sleep(700);
  const cutTile = await phone.eval(`(() => { const c = ${tile("B1")}.querySelector("canvas"); return c.width / c.height; })()`);
  check("サムネイルは切り出した後の映像", Math.abs(cutTile - (0.378 * 16) / (0.319 * 9)) < 0.04, cutTile.toFixed(3));
  await phone.shot("phone-cut-tiles");
  await phone.eval(`${tile("B1")}.querySelector(".frame").click()`);
  check("枠のモードは開き直しても残る", await phone.eval(`document.getElementById("modeFrame").className === "on"`));
  await phone.eval(click("#zoomReset"));
  await phone.eval(click("#modeZoom"));
  await until("whole", async () => (await crop("B1")).w === 1);
  await phone.eval(click("#zoomClose"));

  // --- the camera of the "phone"
  await phone.eval(click("#tabCam"));
  await until("camera list", () => phone.eval(`${shown("offer")} && document.getElementById("start").textContent === "送信を開始"`));
  check("カメラの一覧を出すだけでは、開いたままにも送信にもならない", await phone.eval(`document.getElementById("live").hidden && !document.getElementById("self").srcObject`) && (await status()).Browsers.length === 0);
  await phone.shot("phone-camera");
  await bothWays(phone, "カメラ");
  await phone.eval(click("#start"));
  const live = await until("browser camera received", async () => (await status()).Browsers.find((b) => b.Receiving && b.Frames > 20), 20000);
  check("ブラウザーのカメラが届く", true);
  const f1 = (await status()).Browsers[0].Frames, t1 = Date.now();
  await sleep(4000);
  b2 = (await status()).Browsers[0];
  check("ブラウザーの映像が20fps以上で復号できる", (b2.Frames - f1) / ((Date.now() - t1) / 1000) >= 20 && b2.Refused === 0, `${((b2.Frames - f1) / ((Date.now() - t1) / 1000)).toFixed(1)}fps 拒否${b2.Refused}`);
  await until("four on program", async () => (await status()).Program.length === 4);
  await until("told that it is on air", () => phone.eval(`${shown("selfAir")} && ${shown("selfFrame")}`));
  await phone.shot("phone-camera-on-air");
  check("カメラの画面に「本番に出ています」と出る", await phone.eval(`document.getElementById("selfAir").textContent === "本番に出ています" && document.getElementById("selfFrame").classList.contains("pg")`));
  await toControl();
  await sleep(1200);
  const cell = await phone.eval(sample("#program", 0.55, 0.55, 0.4, 0.4));
  check("PCのカメラと並んで本番に映る", (await status()).Program.some((i) => i.startsWith("browser-")) && cell.g > 60, JSON.stringify(cell));
  await phone.shot("phone-controller-4");
  const offered = await A.cmd("status");
  check("ブラウザーの映像は他のPCへ案内されない", offered.Peers[0].Inputs.every((i) => i.Key === "test-1"));

  // --- the page is opened again while it was sending
  await phone.eval(`location.reload()`);
  await until("ended", async () => !(await status()).Browsers[0].Connected);
  await until("page again", () => phone.eval(`!!document.querySelector(".tile")`));
  await sleep(1500);
  check("開き直してもカメラの送信は自動で始まらない", !(await status()).Browsers[0].Connected && await phone.eval(`document.getElementById("live").hidden && window.views === 0`));
  await phone.eval(`document.getElementById("tabCam").click()`);
  await until("camera list", () => phone.eval(`document.getElementById("start").textContent === "送信を開始"`));
  await phone.eval(`document.getElementById("start").click()`);
  await toControl();
  await until("sent again", async () => (await status()).Browsers.find((b) => b.Receiving));

  // --- disconnect and reconnect while the other cameras are measured (cells: B1, A1, A2, browser)
  const measuring = inspect(channel, 9, ["0.5,0,0.5,0.5", "0,0.5,0.5,0.5"]);
  await sleep(1000);
  await phone.eval(`document.getElementById("stop").click()`);
  await until("waiting", async () => !(await status()).Browsers[0].Connected);
  await sleep(1500);
  const waiting = await status();
  check("切断しても並びを保つ", waiting.Program.length === 4);
  await phone.eval(`document.getElementById("start").click()`);
  await until("back", async () => (await status()).Browsers.find((b) => b.Receiving), 15000);
  const m = await measuring;
  const bad = m.regions.map((r) => r.invalid ?? r.Invalid);
  check("切断・再接続中も他の映像が止まらない", m.fps > 28 && bad.every((x) => x === 0), JSON.stringify({ fps: m.fps, maxGapMs: m.maxGapMs, bad }));
  await phone.eval(`document.getElementById("stop").click()`);
  const left = await until("room for the others", async () => { const s = await status(); return s.Shown.length === 3 && s; }, 14000);
  await phone.eval(`document.getElementById("start").click()`);
  await until("back in its place", async () => { const s = await status(); return s.Shown.join() === s.Program.join() && s.Shown.length === 4; });
  check("10秒戻らないカメラは本番から外れ、戻ると元の位置に出る", left.Program.length === 4 && left.Preview.length === 4);

  } else {
  // --- where the first part ends: the phone is a controller and its camera is the fourth on the program
  await phone.eval(click("#asCtl"));
  await phone.eval(click("#askYes"));
  await until("tiles", () => phone.eval(`document.querySelectorAll(".tile").length === 3`));
  await phone.eval(`${tile("B1")}.querySelector(".use").click()`);
  await until("B1 used", async () => (await status()).Program.length === 3);
  await phone.eval(click("#tabCam"));
  await until("camera list", () => phone.eval(`document.getElementById("start").textContent === "送信を開始"`));
  await phone.eval(click("#start"));
  await until("browser camera received", async () => (await status()).Browsers.find((b) => b.Receiving), 20000);
  b2 = (await status()).Browsers[0];
  await until("four on program", async () => (await status()).Program.length === 4);
  await toControl();

  // --- the phone is held upright: a drawn camera of 720x1280, turned while it is sending
  await phone.eval(`document.getElementById("stop").click()`);
  await until("stopped", async () => !(await status()).Browsers[0].Connected);
  await phone.eval(`(() => { const c = window.fake = document.createElement("canvas"); c.width = 720; c.height = 1280; let n = 0;
    setInterval(() => { const g = c.getContext("2d"), h = c.height / 3; ["#c00", "#0c0", "#00c"].forEach((k, i) => { g.fillStyle = k; g.fillRect(0, i * h, c.width, h + 1); }); g.fillStyle = "#fff"; g.fillRect(n++ * 7 % c.width, c.height / 2, 9, 9); }, 33);
    navigator.mediaDevices.getUserMedia = async () => c.captureStream(30); document.getElementById("start").click(); })()`);
  await until("upright", async () => (await status()).Browsers.find((b) => b.Receiving), 15000);
  await toControl();
  const ref = b2.Input.DeviceId + "/" + b2.Input.CameraKey;
  const own = `[...document.querySelectorAll(".tile")].find((t) => t.querySelector(".name").title.includes("ブラウザー"))`;
  const own3 = async (what) => { await until("idle", () => phone.eval(`!document.getElementById("take").disabled`)); await phone.eval(`${own}.querySelector("${what}").click()`); };
  await own3(".pick");
  await until("upright alone", async () => { const s = await status(); return s.Program.length === 1 && s.Program[0] === ref; });
  const upright = await until("upright tile", () => phone.eval(`(() => { const c = ${own}.querySelector("canvas"); return c.height > c.width && { w: c.width, h: c.height }; })()`));
  check("縦に持ったスマホの映像は縦長で届く", Math.abs(upright.w / upright.h - 9 / 16) < 0.02, JSON.stringify(upright));
  const edges = async () => { const l = await phone.eval(sample("#program", 0.01, 0.1, 0.05, 0.8)), r = await phone.eval(sample("#program", 0.94, 0.1, 0.05, 0.8)); return Math.min(l.r + l.g + l.b, r.r + r.g + r.b); };
  await until("black at the sides", async () => (await edges()) < 15);
  await own3(".frame");
  await until("fit button", () => phone.eval(`!document.getElementById("zoomFit").hidden`));
  await phone.shot("phone-zoom-upright");
  await phone.eval(click("#zoomFit"));
  const fitted = await until("fitted", async () => { const c = await crop("ブラウザー"); return c.h < 0.5 ? c : null; });
  await phone.shot("phone-zoom-fitted");
  await phone.eval(click("#zoomClose")); // while zoomed only the large picture is sent
  await until("no black at the sides", async () => (await edges()) > 60);
  const middle = await phone.eval(sample("#program", 0.3, 0.3, 0.4, 0.4));
  check("「横幅に合わせる」で本番の左右の余白がなくなり、中央が残る", fitted.w === 1 && Math.abs(fitted.h - 81 / 256) < 0.01 && Math.abs(fitted.y - (1 - fitted.h) / 2) < 0.01 && middle.g > 100, JSON.stringify(fitted));
  await until("cut tile", () => phone.eval(`(() => { const c = ${own}.querySelector("canvas"); return Math.abs(c.width / c.height - 16 / 9) < 0.03; })()`));
  check("縦長の映像も、サムネイルは合わせた後の形になる", true);
  await phone.shot("phone-controller-fitted");
  await own3(".frame");
  await until("large again", () => phone.eval(`!document.getElementById("zoomFit").hidden`));
  Object.assign(box, await phone.eval(`(() => { const r = document.getElementById("large").getBoundingClientRect(); return { x: r.x, y: r.y, w: r.width, h: r.height }; })()`));
  await touch("touchStart", [0.5, 0.2]);
  for (let i = 1; i <= 5; i++) await touch("touchMove", [0.5, 0.2 + i * 0.12]);
  await touch("touchEnd");
  const moved = await until("moved", async () => { const c = await crop("ブラウザー"); return c.y < fitted.y - 0.05 ? c : null; });
  check("上下のドラッグで見せる位置を変えられ、形は変わらない", moved.w === 1 && Math.abs(moved.h - fitted.h) < 0.001);
  await phone.eval(click("#zoomIn"));
  const nearer = await until("nearer", async () => { const c = await crop("ブラウザー"); return c.w < 0.9 ? c : null; });
  check("合わせた後も形を保って拡大できる", Math.abs(nearer.h / nearer.w - fitted.h) < 0.001, JSON.stringify(nearer));
  await phone.eval(click("#zoomClose"));
  await own3(".frame");
  await sleep(600);
  const shape = await phone.eval(`(() => { const c = document.getElementById("large"); return c.width / c.height; })()`);
  check("開き直しても形が残る", Math.abs(shape - 16 / 9) < 0.02, shape.toFixed(3));
  await phone.eval(click("#zoomReset"));
  await until("whole again", async () => { const c = await crop("ブラウザー"); return c.w === 1 && c.h === 1; });
  check("「全体」で切り出す前に戻る", true);
  await phone.eval(click("#zoomFit"));
  await until("fitted again", async () => (await crop("ブラウザー")).h < 0.5);
  await phone.eval(click("#zoomClose"));
  await phone.eval(`{ window.fake.width = 1280; window.fake.height = 720; }`);
  await until("lying", () => phone.eval(`(() => { const c = ${own}.querySelector("canvas"); return c.width > c.height; })()`));
  await until("whole after turning", async () => (await crop("ブラウザー")).h === 1);
  await until("lying on program", async () => (await edges()) > 60);
  check("送信中に横へ持ち替えると、横長の全体に切り替わる", true);

  // --- zoom before sending: the middle band fills the picture
  const zoomBy = (v) => phone.eval(`{ const r = document.getElementById("selfRange"); r.value = ${v}; r.dispatchEvent(new Event("input")); }`);
  const corner = () => phone.eval(sample("#program", 0.1, 0.05, 0.8, 0.1));
  const wide = await until("steady", async () => { const c = await corner(); return c.r > 150 && c.g < 60 ? c : null; });
  await zoomBy(4);
  await until("zoomed picture", async () => { const c = await corner(); return c.g > 100 && c.r < 80; });
  await phone.eval(click("#tabCam"));
  await sleep(300);
  await phone.shot("phone-camera-zoomed");
  const at2 = await phone.eval(`(() => { const r = document.getElementById("selfFrame").getBoundingClientRect(); return { x: r.x + r.width / 2, y: r.y + r.height / 2 }; })()`);
  await zoomBy(1);
  const pinch = (type, d) => phone.cdp("Input.dispatchTouchEvent", { type, touchPoints: d ? [{ x: at2.x - d, y: at2.y, id: 0 }, { x: at2.x + d, y: at2.y, id: 1 }] : [] });
  await pinch("touchStart", 30);
  for (let i = 1; i <= 5; i++) await pinch("touchMove", 30 + i * 6);
  await pinch("touchEnd");
  const pinched = await phone.eval(`Number(document.getElementById("selfRange").value)`);
  check("送信側で、スライダーでも2本指でもズームしてから送れる", wide.r > 100 && Math.abs(pinched - 2) < 0.15, `${pinched}倍`);
  await zoomBy(1);
  await toControl();

  // --- a controller changes the lens of the phone; the connection stays
  await phone.eval(`(() => {
    const lens = (id, label, color) => ({ id, label, color });
    window.lenses = [lens("wide", "背面カメラ", "#00c000"), lens("tele", "背面望遠カメラ", "#0000d0"), lens("broken", "使用中のカメラ", null), lens("secret", "会議用カメラ", "#d00000")];
    window.opened = [];
    navigator.mediaDevices.enumerateDevices = async () => window.lenses.map((l) => ({ kind: "videoinput", deviceId: l.id, label: l.label }));
    navigator.mediaDevices.getUserMedia = async (c) => {
      const l = window.lenses.find((x) => x.id === (c.video.deviceId ? c.video.deviceId.exact : "wide")) || window.lenses[0];
      window.opened.push(l.id);
      await new Promise((r) => setTimeout(r, 300));
      if (!l.color) throw new DOMException("", "NotReadableError");
      const canvas = document.createElement("canvas"); canvas.width = 1280; canvas.height = 720;
      const g = canvas.getContext("2d"); let n = 0;
      setInterval(() => { g.fillStyle = l.color; g.fillRect(0, 0, 1280, 720); g.fillStyle = "#fff"; g.fillRect((n++ * 8) % 1200, 340, 40, 40); }, 33);
      const s = canvas.captureStream(30), t = s.getVideoTracks()[0], settings = t.getSettings.bind(t);
      t.getSettings = () => ({ ...settings(), deviceId: l.id });
      return s;
    };
    window.sockets = 0;
    document.getElementById("stop").click(); document.getElementById("tabCam").click(); })()`);
  await until("four cameras", () => phone.eval(`document.querySelectorAll("#lenses label").length === 4`));
  const rows = await phone.eval(`[...document.querySelectorAll("#lenses label")].map((l) => l.textContent)`);
  check("カメラの一覧は名前順", rows.join() === [...rows].sort((a, b) => a.localeCompare(b, "ja", { numeric: true })).join(), rows.join("、"));
  // The list is read anew: by opening the screen again and by the browser telling of a change.
  await phone.eval(`document.getElementById("tabCam").click()`);
  await sleep(200);
  await phone.eval(`navigator.mediaDevices.dispatchEvent(new Event("devicechange"))`);
  await sleep(200);
  const choose = (on) => phone.eval(`[...document.querySelectorAll("#lenses input")].filter((i) => ${on ? "!" : ""}i.checked).forEach((i) => i.click())`);
  await choose(false);
  await phone.eval(`window.opened.length = 0; document.getElementById("start").click()`);
  await sleep(500);
  check("一覧を読み直した後でも、すべて外すと送信を始められない", await phone.eval(`document.getElementById("start").disabled && document.getElementById("deviceRow").hidden && document.getElementById("live").hidden && window.opened.length === 0 && document.getElementById("camMsg").textContent.includes("1つ以上")`));
  await phone.shot("phone-camera-none");
  await choose(true);
  await phone.eval(`[...document.querySelectorAll("#lenses label")].find((l) => l.textContent === "会議用カメラ").querySelector("input").click()`);
  await phone.shot("phone-camera-list");
  check("外したカメラは、この端末の一覧からも消える", await phone.eval(`[...document.getElementById("device").options].map((o) => o.textContent).join() === "使用中のカメラ,背面カメラ,背面望遠カメラ"`));
  await phone.eval(`document.getElementById("device").value = "wide"; document.getElementById("start").click();`);
  await toControl();
  const lensOf = `${own}.querySelector(".lens")`;
  await until("lens list", () => phone.eval(`!${lensOf}.hidden && ${lensOf}.options.length === 3 && ${lensOf}.selectedOptions[0].textContent === "背面カメラ"`));
  await until("wide lens", async () => { const c = await corner(); return c.g > 100 && c.b < 60; });
  const pick = (list, name) => phone.eval(`(() => { const e = ${list}; e.value = [...e.options].find((o) => o.textContent === "${name}").value; e.dispatchEvent(new Event("change")); })()`);
  const zoomList = `document.getElementById("zoomLens")`;
  await phone.shot("phone-lens-tile");
  const smallLens = await fitSmall("lens");
  check("レンズの一覧があっても、最小のサムネイルからはみ出さない", smallLens.ok, smallLens.found);
  await pick(lensOf, "背面望遠カメラ");
  await until("tele lens", async () => { const c = await corner(); return c.b > 100 && c.g < 60; });
  await sleep(500);
  check("コントローラーからスマホのレンズを切り替えられ、接続は切れない", await phone.eval(`window.sockets === 1 && ${lensOf}.selectedOptions[0].textContent === "背面望遠カメラ" && document.getElementById("device").value === "tele"`));
  await own3(".frame");
  await until("lens list while zoomed", () => phone.eval(`!${zoomList}.hidden && !${zoomList}.disabled`));
  await phone.shot("phone-lens-zoom");
  await pick(zoomList, "背面カメラ");
  await until("wide lens again", async () => { const c = await phone.eval(sample("#large", 0.1, 0.05, 0.8, 0.1)); return c.g > 100 && c.b < 60; });
  check("拡大画面からもレンズを切り替えられる", await phone.eval(`document.getElementById("lost").hidden && window.sockets === 1`));
  await phone.eval(click("#zoomClose"));
  await until("idle", () => phone.eval(`!${lensOf}.disabled`));
  await phone.eval(`window.opened.length = 0`);
  await pick(lensOf, "使用中のカメラ");
  await until("told that it failed", () => phone.eval(`document.getElementById("msg").textContent.includes("切り替えられませんでした")`));
  await until("old lens is back", async () => { const c = await corner(); return c.g > 100 && c.b < 60; });
  const tried = await phone.eval(`window.opened.join()`);
  check("開けないレンズを選ぶと、知らせて元のレンズに戻る", tried === "broken,broken,wide" && await phone.eval(`window.sockets === 1 && ${lensOf}.selectedOptions[0].textContent === "背面カメラ"`), tried);
  await phone.shot("phone-lens-failed");
  const told = await phone.eval(`fetch("/api/state").then((r) => r.json()).then((s) => JSON.stringify(s))`);
  await phone.eval(`window.lenses.push({ id: "late", label: "後のカメラ", color: "#00c0c0" }); navigator.mediaDevices.dispatchEvent(new Event("devicechange"))`);
  await sleep(500);
  check("外したカメラと、始めた後につないだカメラは、相手に知らせず開きもしない", !told.includes("会議用カメラ") && told.includes("背面望遠カメラ") && await phone.eval(`!window.opened.includes("secret") && ${lensOf}.options.length === 3 && document.getElementById("device").options.length === 3`));

  // --- the choice is changed while sending
  await phone.eval(click("#tabCam"));
  const row = (name) => `[...document.querySelectorAll("#lenses label")].find((l) => l.textContent === "${name}").querySelector("input")`;
  const lensNames = async () => (await phone.eval(`fetch("/api/state").then((r) => r.json())`)).inputs.find((i) => i.lenses).lenses.map((l) => l.name).join();
  const start1 = await phone.eval(`${shown("offer")} && ${shown("stop")} && ${row("背面カメラ")}.checked && ${row("背面カメラ")}.disabled && !${row("後のカメラ")}.checked && !${row("会議用カメラ")}.checked`);
  await phone.shot("phone-camera-sending");
  await phone.eval(`${row("背面望遠カメラ")}.click()`);
  const fewer = await until("fewer", async () => { const n = await lensNames(); return n === "使用中のカメラ,背面カメラ" && n; });
  await phone.eval(`${row("会議用カメラ")}.click(); ${row("後のカメラ")}.click()`);
  const more = await until("more", async () => { const n = await lensNames(); return n.includes("会議用カメラ") && n.includes("後のカメラ") && n; });
  await phone.eval(`${row("使用中のカメラ")}.click(); ${row("会議用カメラ")}.click(); ${row("後のカメラ")}.click()`);
  await until("one left", async () => (await lensNames()) === "背面カメラ");
  check("送信を止めずに、切り替えを許可するカメラを変えられる", start1 && await phone.eval(`window.sockets === 1 && !document.getElementById("live").hidden && ${row("背面カメラ")}.disabled && !window.opened.includes("secret")`), fewer + " / " + more);
  await phone.eval(`${row("使用中のカメラ")}.click(); ${row("背面望遠カメラ")}.click()`);
  await toControl();
  await until("lens list", () => phone.eval(`${lensOf}.options.length === 3`));
  await until("idle", () => phone.eval(`!${lensOf}.disabled`));
  await pick(lensOf, "背面望遠カメラ");
  await until("idle", () => phone.eval(`!${lensOf}.disabled`));
  await pick(lensOf, "背面カメラ");
  await sleep(1800);
  const last = await corner();
  check("続けて選ぶと、最後に選んだレンズになる", last.g > 100 && last.b < 60 && await phone.eval(`${lensOf}.selectedOptions[0].textContent === "背面カメラ"`));

  // --- the zoomed camera goes away: comes back in time, then stays away
  const lost = `!document.getElementById("lost").hidden && document.getElementById("lost").textContent.includes("切断")`;
  await own3(".frame");
  await until("large", () => phone.eval(`document.getElementById("zoomRate").textContent !== "" && !document.getElementById("zoom").hidden`));
  await phone.eval(`document.getElementById("stop").click()`);
  await until("told", () => phone.eval(lost), 5000);
  await phone.shot("phone-zoom-lost");
  await phone.eval(`document.getElementById("start").click()`);
  await until("goes on", () => phone.eval(`document.getElementById("lost").hidden`), 9000);
  check("拡大中に切断を知らせ、戻れば続ける", await phone.eval(`!document.getElementById("zoom").hidden`));
  await sleep(500);
  await phone.eval(`document.getElementById("stop").click()`);
  await until("told again", () => phone.eval(lost), 5000);
  const from = Date.now();
  await until("given up", () => phone.eval(`document.getElementById("zoom").hidden`), 13000);
  const waited = (Date.now() - from) / 1000;
  check("10秒戻らなければ、理由を出して前の画面に戻る", waited > 9 && waited < 11.5 && await phone.eval(`!document.getElementById("ctl").hidden && document.getElementById("msg").textContent.includes("切断された")`), waited.toFixed(1) + "秒");
  await phone.shot("phone-after-lost");
  await phone.eval(`document.getElementById("start").click()`);
  await until("sending again", async () => (await status()).Browsers.find((b) => b.Receiving), 15000);
  for (const n of ["B1", "A1", "A2"]) {
    await until("idle", () => phone.eval(`!document.getElementById("take").disabled`));
    await phone.eval(`${tile(n)}.querySelector(".use").click()`);
    await sleep(300);
  }

  // --- a PC browser as a second controller: wheel and drag, wide layout
  const context = (await browser.send("Target.createBrowserContext")).browserContextId;
  const code2 = await B.cmd("remote-pair", { seconds: 120 });
  const pc = await browser.page(B.remote, { width: 1366, height: 768, mobile: false, context });
  await until("pair page", () => pc.eval(`!document.getElementById("pair").hidden`));
  await pc.eval(`document.getElementById("code").value = "${code2.code}"; document.getElementById("pairBtn").click()`);
  await until("registered by code", () => pc.eval(`!document.getElementById("app").hidden`));
  check("6桁のコードでも登録できる", await pc.eval(shown("choose")));
  await pc.eval(click("#asCtl"));
  await pc.eval(click("#askYes"));
  const again = await browser.page(code2.link, { context: (await browser.send("Target.createBrowserContext")).browserContextId });
  await until("used code refused", () => again.eval(`document.getElementById("pairMsg").textContent.includes("期限")`));
  check("使ったコードは二度使えない", true);
  await until("tiles", () => pc.eval(`document.querySelectorAll(".tile").length === 4 && [...document.querySelectorAll(".tile .none")].every((n) => n.hidden)`));
  await pc.shot("pc-controller");
  await pc.eval(`${tile("A1")}.querySelector(".frame").click()`);
  await sleep(600);
  const lb = await pc.eval(`(() => { const r = document.getElementById("large").getBoundingClientRect(); return { x: r.x, y: r.y, w: r.width, h: r.height }; })()`);
  const mouse = (type, u, v, extra = {}) => pc.cdp("Input.dispatchMouseEvent", { type, x: lb.x + u * lb.w, y: lb.y + v * lb.h, ...extra });
  for (let i = 0; i < 4; i++) await mouse("mouseWheel", 0.25, 0.25, { deltaX: 0, deltaY: -120 });
  const w1 = await until("wheel crop", async () => { const c = await crop("A1"); return c.w < 0.6 ? c : null; });
  await mouse("mousePressed", 0.5, 0.5, { button: "left", clickCount: 1 });
  await mouse("mouseMoved", 0.3, 0.4, { button: "left", buttons: 1 });
  await mouse("mouseReleased", 0.3, 0.4, { button: "left", clickCount: 1 });
  const w2 = await until("drag crop", async () => { const c = await crop("A1"); return Math.abs(c.x - w1.x) > 0.01 ? c : null; });
  check("PCのブラウザーはホイールとドラッグで切り出せる", Math.abs(w1.x + 0.25 * w1.w - 0.25) < 0.01 && w2.x > w1.x && w2.y > w1.y);
  await pc.shot("pc-zoom");
  await pc.eval(click("#zoomReset"));
  await pc.eval(click("#modeFrame"));
  await sleep(400);
  Object.assign(lb, await largeBox(pc));
  await mouse("mouseWheel", 0.5, 0.5, { deltaX: 0, deltaY: 200 });
  await mouse("mouseWheel", 0.5, 0.5, { deltaX: 0, deltaY: 200 });
  const byWheel = await becomes("wheel", "A1", 0.2364, 0.2364, 0.5273, 0.5273);
  const pull = async (from, to) => { await mouse("mousePressed", ...from, { button: "left", clickCount: 1 }); await mouse("mouseMoved", ...to, { button: "left", buttons: 1 }); await mouse("mouseReleased", ...to, { button: "left", clickCount: 1 }); };
  await pull([0.7637, 0.7637], [0.8637, 0.8637]); // the lower right corner; the upper left one stays
  const byCorner = await becomes("corner", "A1", 0.2364, 0.2364, 0.6273, 0.6273);
  await pull([0.2364, 0.5], [0.1364, 0.5]); // the left side
  const byLeft = await becomes("left side", "A1", 0.1364, 0.2364, 0.7273, 0.6273);
  await pull([0.5, 0.5], [2, 2]); // never outside the picture
  check("枠：PCではホイール・角・辺・移動で変えられ、映像の外へ出ない", byWheel && byCorner && byLeft && await becomes("edge", "A1", 0.2727, 0.3727, 0.7273, 0.6273));
  await pc.shot("pc-frame");
  await pc.eval(click("#modeZoom"));
  await pc.eval(click("#zoomClose"));

  // --- roles and revocation
  const devices = await B.cmd("remote-devices");
  const phoneId = b2.Input.DeviceId.replace("browser-", "");
  const pcId = devices.find((d) => d.Id !== phoneId).Id;
  await B.cmd("remote-roles", { browser: pcId, roles: "Camera" });
  await until("controller hidden", () => pc.eval(`document.getElementById("ctl").hidden && !document.getElementById("cam").hidden`));
  const refused = await pc.eval(`(async () => { const s = await (await fetch("/api/state")).json(); const r = await fetch("/api/select", { method: "POST", headers: { "Content-Type": "application/json", "X-LanCamera-CSRF": s.csrf },
    body: JSON.stringify({ requestId: crypto.randomUUID(), deviceId: s.deviceId, input: "x/y" }) }); return { status: r.status, inputs: s.inputs.length }; })()`);
  check("カメラだけに制限すると操作も一覧も使えない", refused.status === 403 && refused.inputs === 0);
  await B.cmd("remote-roles", { browser: phoneId, roles: "Control" });
  await until("camera stopped", async () => (await status()).Browsers.length === 0 && phone.eval(`document.getElementById("live").hidden`));
  check("コントローラーだけに制限すると送信が止まる", (await status()).Program.every((i) => !i.startsWith("browser-")) || (await status()).Preview.every((i) => !i.startsWith("browser-")));
  await B.cmd("remote-revoke", { browser: phoneId });
  await until("back to registration", () => phone.eval(`!document.getElementById("pair").hidden`));
  check("登録の解除ですぐ登録画面に戻る", true);

  // --- confirm mode: program waits for 本番に反映
  await B.cmd("remote-roles", { browser: pcId, roles: "Both" });
  // Finish the preceding camera removal before measuring the effect of a preview edit.
  await until("previous transition completed", async () => {
    const s = await status();
    return !s.Transition && !s.Pending && s.Program.length > 1 &&
      s.Program.every((id) => !id.startsWith("browser-")) && JSON.stringify(s.Program) === JSON.stringify(s.Preview);
  });
  await B.cmd("confirm", { on: true });
  await until("tabs", () => pc.eval(`!document.getElementById("tabs").hidden`));
  await toControl(pc);
  await until("confirm row", () => pc.eval(`!document.getElementById("confirm").hidden && !document.getElementById("ctl").hidden`));
  const before = (await status()).Program;
  await until("idle", () => pc.eval(`!document.getElementById("take").disabled`));
  await pc.eval(`${tile("A2")}.querySelector(".pick").click()`);
  const selected = await until("preview changed", async () => {
    const s = await status();
    return s.Preview.length === 1 && s.Preview[0] === A.id + "/test-2" ? s.Preview[0] : null;
  });
  let held = true;
  for (let i = 0; i < 10; i++) {
    const s = await status();
    if (s.Instant || s.Transition || JSON.stringify(s.Program) !== JSON.stringify(before)) held = false;
    await sleep(150);
  }
  const studioReady = `!document.getElementById("planned").hidden && !document.getElementById("preview").hidden &&
    document.getElementById("pvLost").hidden && document.getElementById("pgLost").hidden &&
    document.getElementById("preview").getBoundingClientRect().width > 0`;
  await until("studio images", () => pc.eval(studioReady));
  check("合成プレビューを本番の隣に受信", await pc.eval(`document.getElementById("preview").getBoundingClientRect().left > document.getElementById("program").getBoundingClientRect().left`));
  await pc.shot("pc-confirm");
  await pc.cdp("Emulation.setDeviceMetricsOverride", { width: 390, height: 844, deviceScaleFactor: 1, mobile: true });
  await sleep(350);
  check("スマホ縦でプレビューが本番の下に収まる", await pc.eval(`document.getElementById("preview").getBoundingClientRect().top >= document.getElementById("program").getBoundingClientRect().bottom && document.documentElement.scrollWidth <= innerWidth`));
  await pc.shot("mobile-studio");
  await pc.cdp("Emulation.setDeviceMetricsOverride", { width: 1366, height: 768, deviceScaleFactor: 1, mobile: false });
  await pc.eval(click("#cancel"));
  await until("cancel preview", async () => JSON.stringify((await status()).Preview) === JSON.stringify(before));
  check("取消で本番を変えずに構図を戻す", JSON.stringify((await status()).Program) === JSON.stringify(before));
  await until("can select again", () => pc.eval(`!${tile("A2")}.querySelector(".pick").disabled`));
  await pc.eval(`${tile("A2")}.querySelector(".pick").click()`);
  await until("edited", async () => (await status()).Preview[0] === selected && (await status()).Preview.length === 1);
  await B.cmd("stop-sending");
  await until("monitor paused", () => pc.eval(`!document.getElementById("pgLost").hidden && document.getElementById("pgLost").textContent.includes("更新停止")`));
  check("映像の停止中も操作は接続中でプレビューも停止", await pc.eval(`document.getElementById("conn").hidden && !document.getElementById("pvLost").hidden`));
  await pc.shot("pc-stopped");
  await B.cmd("resume-sending");
  await until("monitor back", () => pc.eval(studioReady));
  check("再開後は映像の警告が消える", await pc.eval(studioReady));
  await pc.eval(click("#take"));
  await until("take", async () => {
    const s = await status();
    return !s.Transition && s.Program.length === 1 && s.Program[0] === selected;
  });
  check("本番前に確認する：反映を押すまで本番が変わらない", held);

  // --- the PC itself stops receiving another PC
  await B.cmd("receive", { deviceId: A.id, on: false });
  await until("sender at rest", quiet);
  const pcOff = `(() => { const t = ${tile("A1")}; return t.querySelector(".none").textContent === "PCの受信がオフ" && !t.querySelector(".none").hidden && t.querySelector(".pick").disabled; })()`;
  await until("told on the page", () => pc.eval(pcOff));
  await pc.shot("pc-peer-off");
  const gone = (await status()).Program.length;
  await B.cmd("receive", { deviceId: A.id });
  await until("back on the page", () => pc.eval(`${tile("A1")}.querySelector(".none").hidden && ${tile("A2")}.querySelector(".none").hidden`));
  check("PCが受信を切ると本番から外れて送る側の撮影も止まり、戻すと映る", gone === 0);

  }

  const errors = browser.errors.filter((e) => !/401|403/.test(e));
  check("ページのエラーがない", errors.length === 0, errors.slice(0, 5).join(" | "));
} catch (e) {
  failed = true;
  console.log("NG   " + e.message);
} finally {
  if (browser) await Promise.race([browser.send("Browser.close").catch(() => { }), sleep(2000)]);
  for (const p of children) if (p.exitCode === null) { p.removeAllListeners("exit"); p.stdin?.end(); }
  await sleep(1500);
  for (const p of children) if (p.exitCode === null) p.kill();
  await sleep(500);
  try { rmSync(work, { recursive: true, force: true, maxRetries: 5, retryDelay: 300 }); } catch { console.log("work folder left: " + work); }
}
const ng = results.filter((r) => !r.ok).length;
console.log(`${results.length - ng} OK, ${ng + (failed ? 1 : 0)} NG`);
process.exit(ng || failed ? 1 : 0);
