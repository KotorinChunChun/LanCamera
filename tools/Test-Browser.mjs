// Browser page end to end on this PC (v0.1.0): two test nodes on loopback, headless Edge with its built-in fake camera.
// Usage: node tools/Test-Browser.mjs [--keep-images DIR]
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
    await p.cdp("Page.navigate", { url });
    return p;
  }
}

// Average colour and a checksum of a part of a canvas in the page.
const sample = (id, x, y, w, h) => `(() => { const c = document.querySelector(${JSON.stringify(id)}); const d = c.getContext("2d").getImageData(${x}*c.width, ${y}*c.height, ${w}*c.width, ${h}*c.height).data;
  let r = 0, g = 0, b = 0, s = 0; for (let i = 0; i < d.length; i += 4) { r += d[i]; g += d[i+1]; b += d[i+2]; s = (s * 31 + d[i] + d[i+1] * 3 + d[i+2] * 7) >>> 0; }
  const n = d.length / 4; return { r: r / n, g: g / n, b: b / n, s }; })()`;
const click = (id) => `document.querySelector(${JSON.stringify(id)}).click()`;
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
  await until("A1+A2 on program", async () => (await status()).Program?.length === 2);
  check("届いたカメラが自動で本番に入る", true);

  browser = await Browser.launch();

  // --- registration by the link of the QR code
  const code = await B.cmd("remote-pair", { seconds: 120 });
  const phone = await browser.page(code.link);
  await until("registered", () => phone.eval(`!document.getElementById("app").hidden`));
  check("QRのリンクで自動登録される", true);
  check("アドレスからコードが消える", await phone.eval(`location.hash === "" && !location.href.includes("${code.code}")`));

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

  // --- switching own / PC cameras, use
  await phone.eval(`${tile("B1")}.querySelectorAll("button")[0].click()`);
  await until("B1 alone", async () => { const s = await status(); return s.Program.length === 1 && s.Program[0].startsWith(B.id); });
  check("切り替え：このPCのカメラ", true);
  for (const n of ["A1", "A2"]) {
    await until("idle", () => phone.eval(`!document.getElementById("take").disabled`));
    await phone.eval(`${tile(n)}.querySelectorAll("button")[1].click()`);
    await until(n + " used", async () => (await status()).Program.some((i) => i === `${A.id}/test-${n[1]}`));
  }
  check("使用：他のPCのカメラを加える", (await status()).Program.length === 3);

  // --- crop by touch: pinch, one drag, release
  await until("idle", () => phone.eval(`!document.getElementById("take").disabled`));
  await phone.eval(`${tile("B1")}.querySelectorAll("button")[2].click()`);
  const box = await phone.eval(`(() => { const r = document.getElementById("large").getBoundingClientRect(); return { x: r.x, y: r.y, w: r.width, h: r.height }; })()`);
  const touch = (type, ...pts) => phone.cdp("Input.dispatchTouchEvent", { type, touchPoints: pts.map(([u, v], id) => ({ x: box.x + u * box.w, y: box.y + v * box.h, id })) });
  await until("large picture", () => phone.eval(`(() => { const s = ${sample("#large", 0, 0, 1, 1)}; return s.r + s.g + s.b > 30; })()`));
  const crop = async (name) => (await phone.eval(`fetch("/api/state").then((r) => r.json())`)).inputs.find((i) => i.name.includes(name)).crop;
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
  await phone.eval(click("#zoomClose"));

  // --- the camera of the "phone"
  await phone.eval(click("#tabCam"));
  await phone.shot("phone-camera");
  await phone.eval(click("#start"));
  const live = await until("browser camera received", async () => (await status()).Browsers.find((b) => b.Receiving && b.Frames > 20), 20000);
  check("ブラウザーのカメラが届く", true);
  const f1 = (await status()).Browsers[0].Frames, t1 = Date.now();
  await sleep(4000);
  const b2 = (await status()).Browsers[0];
  check("ブラウザーの映像が20fps以上で復号できる", (b2.Frames - f1) / ((Date.now() - t1) / 1000) >= 20 && b2.Refused === 0, `${((b2.Frames - f1) / ((Date.now() - t1) / 1000)).toFixed(1)}fps 拒否${b2.Refused}`);
  await until("four on program", async () => (await status()).Program.length === 4);
  await phone.eval(click("#tabCtl"));
  await sleep(1200);
  const cell = await phone.eval(sample("#program", 0.55, 0.55, 0.4, 0.4));
  check("PCのカメラと並んで本番に映る", (await status()).Program.some((i) => i.startsWith("browser-")) && cell.g > 60, JSON.stringify(cell));
  await phone.shot("phone-controller-4");
  const offered = await A.cmd("status");
  check("ブラウザーの映像は他のPCへ案内されない", offered.Peers[0].Inputs.every((i) => i.Key === "test-1"));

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

  // --- a PC browser as a second controller: wheel and drag, wide layout
  const context = (await browser.send("Target.createBrowserContext")).browserContextId;
  const code2 = await B.cmd("remote-pair", { seconds: 120 });
  const pc = await browser.page(B.remote, { width: 1366, height: 768, mobile: false, context });
  await until("pair page", () => pc.eval(`!document.getElementById("pair").hidden`));
  await pc.eval(`document.getElementById("code").value = "${code2.code}"; document.getElementById("pairBtn").click()`);
  await until("registered by code", () => pc.eval(`!document.getElementById("app").hidden`));
  check("6桁のコードでも登録できる", true);
  const again = await browser.page(code2.link, { context: (await browser.send("Target.createBrowserContext")).browserContextId });
  await until("used code refused", () => again.eval(`document.getElementById("pairMsg").textContent.includes("期限")`));
  check("使ったコードは二度使えない", true);
  await until("tiles", () => pc.eval(`document.querySelectorAll(".tile").length === 4 && [...document.querySelectorAll(".tile .none")].every((n) => n.hidden)`));
  await pc.shot("pc-controller");
  await pc.eval(`${tile("A1")}.querySelectorAll("button")[2].click()`);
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
  await B.cmd("confirm", { on: true });
  await until("tabs", () => pc.eval(`!document.getElementById("tabs").hidden`));
  await pc.eval(click("#tabCtl"));
  await until("confirm row", () => pc.eval(`!document.getElementById("confirm").hidden && !document.getElementById("ctl").hidden`));
  const before = (await status()).Program;
  await until("idle", () => pc.eval(`!document.getElementById("take").disabled`));
  await pc.eval(`${tile("A2")}.querySelectorAll("button")[0].click()`);
  await until("preview changed", async () => (await status()).Preview.length === 1);
  await sleep(1500);
  const held = JSON.stringify((await status()).Program) === JSON.stringify(before);
  await pc.shot("pc-confirm");
  await until("take", async () => { await pc.eval(click("#take")); await sleep(300); return (await status()).Program.length === 1; });
  check("本番前に確認する：反映を押すまで本番が変わらない", held);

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
