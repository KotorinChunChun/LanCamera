// LanCamera Publisher API v1. No frameworks, no credentials and no device capture.
const HELLO = "lancamera.publish.v1";
function allowed(url) {
  return url.protocol === "https:" ||
    (url.protocol === "http:" && ["localhost", "127.0.0.1", "[::1]"].includes(url.hostname));
}

/** Call directly from a click. The caller owns all tracks. */
export function publish({ receiver, source, name = "Web映像", fps = 30, onState = () => {}, onProgress }) {
  const dest = new URL(receiver);
  if (!allowed(dest) || dest.username || dest.password || dest.pathname !== "/" || dest.search || dest.hash ||
      !allowed(location) || !window.isSecureContext) throw new TypeError("送信元と受信先のURLを確認してください");
  if (!Number.isInteger(fps) || fps < 1 || fps > 30) throw new RangeError("fps は1〜30の整数です");
  if (typeof onState !== "function") throw new TypeError("onState が関数ではありません");
  if (onProgress !== undefined && typeof onProgress !== "function") throw new TypeError("onProgress が関数ではありません");
  const stream = source instanceof MediaStream;
  if (stream && !source.getVideoTracks().some(t => t.readyState === "live")) throw new TypeError("映像トラックがありません");
  if (!stream && !(source instanceof HTMLVideoElement || source instanceof HTMLCanvasElement))
    throw new TypeError("canvas・video・MediaStream を指定してください");
  const label = String(name).replace(/[\p{Cc}\p{Cf}]/gu, "").trim().slice(0, 40) || "Web映像";
  const frame = stream ? document.createElement("video") : source;
  const popup = window.open(new URL("/publish", dest).href, "_blank", "popup,width=520,height=520");
  if (!popup) throw new Error("送信確認画面を開けません。ポップアップを許可してください");
  const period = 1000 / fps;
  let port, timer, busy = false, closed = false, running = false, nextDue = 0, lastReply = 0;
  const started = performance.now();
  function notify(state, reason = "") {
    try { onState({ state, reason }); } catch (e) { console.error(e); }
  }
  function stop(reason = "") {
    if (closed) return;
    closed = true;
    clearInterval(probe);
    clearInterval(timer);
    window.removeEventListener("message", connect);
    window.removeEventListener("pagehide", leave);
    if (stream) { frame.pause(); frame.srcObject = null; }
    if (port) { port.postMessage("stop"); port.close(); }
    if (!popup.closed) popup.close();
    notify(reason ? "error" : "stopped", reason);
  }
  function leave() { stop(); }
  async function sendFrame() {
    const now = performance.now();
    if (closed || busy || !running || now + 1 < nextDue) return;
    const video = frame instanceof HTMLVideoElement;
    if (video && frame.readyState < 2) return;
    if (!(video ? frame.videoWidth && frame.videoHeight : frame.width && frame.height)) return;
    // Keep the schedule through small timer jitter. After a stall start a new
    // schedule at the latest frame, never repay missed ticks in a burst.
    nextDue = Math.max(nextDue + period, now + period - 5);
    busy = true;
    let bitmap;
    try {
      bitmap = await createImageBitmap(frame);
      if (closed) { bitmap.close(); return; }
      port.postMessage(bitmap, [bitmap]);
    } catch {
      bitmap?.close();
      stop("映像を読み取れません。描画元と利用権限を確認してください");
    }
  }
  function connect(e) {
    if (e.source !== popup || e.origin !== dest.origin || e.data !== HELLO || !e.ports[0] || port || closed) return;
    port = e.ports[0];
    window.removeEventListener("message", connect);
    port.onmessage = async ({ data }) => {
      if (closed) return;
      if (data === "ack") { busy = false; lastReply = performance.now(); }
      else if (running && onProgress && data?.progress) {
        const { stage, seconds, input, sent, decoded } = data.progress;
        if (!["starting", "sending", "confirmed", "waiting", "unconfirmed"].includes(stage) ||
            ![seconds, input, sent, decoded].every(n => Number.isSafeInteger(n) && n >= 0) ||
            decoded > sent || sent > input || (stage === "confirmed" && !decoded)) return;
        try { onProgress({ stage, seconds, input, sent, decoded }); } catch (e) { console.error(e); }
      }
      else if (data === "stop") stop();
      else if (data?.error) stop(String(data.error));
      else if (data === "start" && !running) {
        running = true;
        if (stream) {
          frame.muted = frame.playsInline = true;
          frame.srcObject = source;
          try { await frame.play(); } catch { stop("映像を再生できません"); return; }
          if (closed) return;
        }
        lastReply = performance.now();
        nextDue = lastReply + period;
        timer = setInterval(sendFrame, Math.ceil(period));
        notify("sending");
      }
    };
    port.onmessageerror = () => stop("送信確認画面との通信に失敗しました");
    notify("approval");
  }
  window.addEventListener("message", connect);
  window.addEventListener("pagehide", leave);
  const probe = setInterval(() => {
    if (popup.closed) { stop(); return; }
    if (!port) {
      if (performance.now() - started > 30000) { stop("受信先のURL、証明書、ポップアップの設定を確認してください"); return; }
      popup.postMessage({ type: HELLO, name: label, fps }, dest.origin);
    } else if (running) {
      if (stream && !source.getVideoTracks().some(t => t.readyState === "live")) stop("映像トラックが終了しました");
      else if (performance.now() - lastReply > 15000) stop("映像を送信できませんでした");
    }
  }, 250);
  notify("connecting");
  return Object.freeze({ stop: leave });
}
