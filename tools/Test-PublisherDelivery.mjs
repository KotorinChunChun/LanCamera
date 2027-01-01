// node --test tools/Test-PublisherDelivery.mjs
// The actual approval page with a clock, a codec and a slow socket under test control.
import { readFileSync } from "node:fs";
import { runInNewContext } from "node:vm";
import { test } from "node:test";
import assert from "node:assert/strict";

const script = ["delivery.js", "publish.js"].map(file =>
  readFileSync(new URL("../src/LanCamera.Remote/wwwroot/" + file, import.meta.url), "utf8")).join("\n");

async function open(h264) {
  const ui = {}, events = {}, timers = new Map(), frames = [], notes = [];
  let time = 0, socket, port;
  const blank = () => {};
  const opener = { postMessage: blank };
  class Encoder {
    constructor({ output }) { this.output = output; }
    configure() {}
    encode(frame, { keyFrame }) { this.output({ type: keyFrame ? "key" : "delta", byteLength: 40, copyTo: blank }); }
    close() {}
  }
  class Bitmap { width = 640; height = 360; close() {} }
  ui.monitor = { width: 1280, height: 720, hidden: true,
    getContext: () => ({ drawImage: blank, fillRect: blank, clearRect: blank }),
    toBlob(done) { done({ arrayBuffer: async () => new ArrayBuffer(24) }); } };
  runInNewContext(script, {
    URL, location: new URL("https://receiver.invalid/publish"),
    window: { opener, addEventListener(name, fn) { events[name] = fn; }, removeEventListener: blank },
    document: { getElementById: id => ui[id] ??= { dataset: {}, removeAttribute: blank } },
    MessageChannel: class { port1 = port = { close: blank, postMessage: x => notes.push(x) }; },
    fetch: async () => ({ ok: true, json: async () => ({ selfInput: "only", canCamera: true }) }),
    performance: { now: () => time },
    setInterval(fn, ms) { timers.set(fn, time + ms); fn.step = ms; return fn; },
    clearInterval: fn => timers.delete(fn),
    ImageBitmap: Bitmap, VideoEncoder: h264 ? Encoder : undefined, VideoFrame: Bitmap,
    WebSocket: class {
      constructor() { socket = this; this.readyState = 1; this.bufferedAmount = 0; }
      send(data) { if (typeof data !== "string") frames.push(data[0]); }
      close() { this.readyState = 3; }
    },
  });
  events.message({ source: opener, origin: "https://example.invalid", data: { type: "lancamera.publish.v1" } });
  await new Promise(resolve => setImmediate(resolve));
  await ui.allow.onclick();
  socket.onopen();
  return { frames, notes, ui, socket, timers,
    async tick(n, receipts = true) {
      for (let i = 0; i < n; i++) {
        time += 100;
        for (const [fn, due] of timers) if (time >= due) { timers.set(fn, due + fn.step); fn(); }
        const before = frames.length;
        port.onmessage({ data: new Bitmap() });
        await new Promise(resolve => setImmediate(resolve));
        if (receipts && frames.length > before) socket.onmessage({ data: "decoded:" + frames.length });
      }
    },
  };
}

for (const codec of ["H264", "JPEG"]) {
  for (const queued of [0, 262144, 262145]) {
    test(codec + " / " + queued + " bytes queued, 10fps, 20s", async () => {
      const s = await open(codec === "H264");
      await s.tick(20);
      assert.equal(s.frames.length, 20);
      assert.equal(s.ui.status.dataset.stage, "confirmed");
      s.socket.bufferedAmount = queued;
      await s.tick(31);
      const stalled = queued > 262144;
      assert.equal(s.ui.status.dataset.stage, stalled ? "waiting" : "confirmed");
      await s.tick(169);
      assert.equal(s.frames.length, stalled ? 20 : 220);
      assert.equal(s.notes.filter(x => x === "ack").length, 220);
      if (stalled) assert.match(s.ui.status.textContent, /^送信待ち 1?\d+秒$/);
      s.socket.bufferedAmount = 0;
      await s.tick(20);
      assert.equal(s.frames.length, stalled ? 40 : 240);
      if (stalled) assert.equal(s.frames[20], codec === "H264" ? 1 : 3);
      assert.equal(s.ui.status.dataset.stage, "confirmed");
      s.socket.onclose({ code: 4001 });
      assert.equal(s.timers.size, 0);
      assert.match(s.notes.at(-1).error, /別の画面/);
    });
  }
}
test("only a new valid decoded count confirms receipt, never an ack or stale reply", async () => {
  const s = await open(true);
  await s.tick(40, false);
  for (const data of ["decoded:0", "decoded:41", "decoded:-1", "decoded:3x", "keyframe"]) s.socket.onmessage({ data });
  assert.equal(s.ui.status.dataset.stage, "unconfirmed");
  s.socket.onmessage({ data: "decoded:3" });
  assert.equal(s.ui.status.dataset.stage, "confirmed");
  await s.tick(35, false);
  s.socket.onmessage({ data: "decoded:3" });
  assert.equal(s.ui.status.dataset.stage, "unconfirmed");
  s.ui.stop.onclick();
  assert.equal(s.timers.size, 0);
  assert.equal(s.notes.at(-1), "stop");
});
