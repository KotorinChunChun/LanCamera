// node --test tools/Test-PublisherTiming.mjs — deterministic timer without a camera or a network.
import { test } from "node:test";
import assert from "node:assert/strict";
import { publish } from "../sdk/lan-camera.js";

class Canvas { width = 1280; height = 720; }
const receiver = "https://receiver.invalid";
const ticks = new Map();
let time, popup, bitmap, hello;
Object.assign(globalThis, {
  location: new URL("https://example.invalid"), MediaStream: class {}, HTMLVideoElement: class {},
  HTMLCanvasElement: Canvas, performance: { now: () => time },
  createImageBitmap: () => bitmap(),
  setInterval(fn, ms) { ticks.set(fn, ms); return fn; }, clearInterval(fn) { ticks.delete(fn); },
  window: {
    isSecureContext: true, open: () => popup,
    addEventListener(type, fn) { if (type === "message") hello = fn; },
    removeEventListener() {},
  },
});

async function start(fps) {
  time = 0;
  bitmap = () => ({ close() {} });
  popup = { closed: false, close() { this.closed = true; } };
  const frames = [], states = [], progress = [];
  const port = { postMessage(data) { if (typeof data === "object") frames.push(time); }, close() {} };
  const session = publish({ receiver, source: new Canvas(), fps,
    onState: s => states.push(s.state), onProgress: p => progress.push(p) });
  hello({ source: popup, origin: receiver, data: "lancamera.publish.v1", ports: [port] });
  const message = data => port.onmessage({ data });
  await message("start");
  const pump = [...ticks.keys()].at(-1);
  assert.equal(ticks.get(pump), Math.ceil(1000 / fps));
  return {
    frames, states, progress, message,
    async tick(at, ack = true) {
      time = at;
      const before = frames.length;
      await pump();
      if (ack && frames.length > before) await message("ack");
    },
    stop() { session.stop(); assert.equal(ticks.size, 0); },
  };
}

for (const fps of [1, 10, 30]) {
  for (let jitter = 0; jitter <= 4; jitter++) {
    test(fps + "fps / alternating " + jitter + "ms late", async () => {
      const s = await start(fps);
      const period = Math.ceil(1000 / fps);
      for (let i = 1; i <= 120; i++) await s.tick(i * period + (i % 2 ? jitter : 0));
      assert.equal(s.frames.length, 120);
      assert.ok(s.frames.slice(1).every((t, i) => t - s.frames[i] <= period + jitter));
      s.stop();
    });
  }
  test(fps + "fps / rate limit, pause, no backlog", async () => {
    const s = await start(fps);
    for (let i = 1; i <= 2000; i++) await s.tick(i);
    assert.equal(s.frames.length, 2 * fps);
    const before = s.frames.length;
    for (let i = 3000; i < 3010; i++) await s.tick(i);
    assert.equal(s.frames.length, before + 1);
    s.stop();
    await s.tick(5000);
    assert.equal(s.frames.length, before + 1);
  });
}
test("one outstanding bitmap and no transfer after stop", async () => {
  const s = await start(30);
  await s.tick(34, false);
  await s.tick(68);
  await s.tick(1100);
  assert.deepEqual(s.frames, [34]);
  await s.message("ack");
  let resolve, closed = false;
  bitmap = () => new Promise(r => { resolve = r; });
  const pending = s.tick(1150);
  s.stop();
  resolve({ close() { closed = true; } });
  await pending;
  assert.equal(closed, true);
  assert.deepEqual(s.frames, [34]);
  assert.deepEqual(s.states, ["connecting", "approval", "sending", "stopped"]);
});

test("optional progress forwards only this session's counters, not a new onState event", async () => {
  const s = await start(30);
  const progress = { stage: "confirmed", input: 15, sent: 12, decoded: 9, seconds: 0 };
  await s.message({ progress: { ...progress, decoded: 0 } });
  await s.message({ progress: { ...progress, sent: 100 } });
  await s.message({ progress: { ...progress, stage: "none" } });
  await s.message({ progress: { ...progress, extra: "ignored" } });
  assert.deepEqual(s.progress, [progress]);
  s.stop();
  await s.message({ progress });
  assert.equal(s.progress.length, 1);
  assert.deepEqual(s.states, ["connecting", "approval", "sending", "stopped"]);
});
