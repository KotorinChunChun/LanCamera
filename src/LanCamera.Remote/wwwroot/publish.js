// This window alone owns the receiver cookie. Only the validated opener gets a one-way video port.
const $ = id => document.getElementById(id);
const hello = "lancamera.publish.v1", canvas = $("monitor"), ctx = canvas.getContext("2d", { alpha: false });
let port, socket, timer, encoder, closing = false, busy = false, wantKey = true, keyAt = 0, jpeg = false;
let lastFrame = 0, approved = false, registration, delivery, fps;
function status(message) { $("status").textContent = message; }
function stop(error = "") {
  if (closing) return;
  closing = true;
  clearInterval(timer);
  delivery?.stop();
  $("delivery").hidden = true;
  $("status").removeAttribute("data-stage");
  if (encoder && encoder.state !== "closed") encoder.close();
  socket?.close();
  if (port) { port.postMessage(error ? { error } : "stop"); port.close(); }
  canvas.hidden = true;
  ctx.clearRect(0, 0, canvas.width, canvas.height);
  $("check").hidden = $("allow").hidden = $("register").hidden = true;
  $("stop").textContent = "閉じる";
  status(error || "停止しました");
}
$("stop").onclick = () => { if (closing) window.close(); else stop(); };
window.addEventListener("pagehide", () => stop());
async function identify() {
  $("check").hidden = $("register").hidden = true;
  $("allow").disabled = true;
  try {
    const r = await fetch("/api/state", { cache: "no-store", credentials: "same-origin" });
    if (closing) return;
    if (r.status === 401) {
      $("register").hidden = $("check").hidden = false;
      status("このブラウザーは未登録です。登録後に再確認してください。");
      return;
    }
    if (!r.ok) throw new Error();
    const s = await r.json();
    if (closing) return;
    $("receiver").textContent = s.nodeName;
    if (!s.canCamera) {
      $("check").hidden = false;
      status("受信PCでこのブラウザーのカメラが許可されていません。");
      return;
    }
    registration = s.selfInput;
    $("allow").disabled = false;
    status("本番に映る場合があります。同じブラウザーの送信は置き換わります。");
  } catch {
    if (!closing) { $("check").hidden = false; status("受信PCに接続できません。"); }
  }
}
$("check").onclick = identify;
window.addEventListener("message", function handshake(e) {
  if (closing || !window.opener || e.source !== window.opener || e.data?.type !== hello || e.origin === "null") return;
  const u = new URL(e.origin);
  if (!(u.protocol === "https:" || u.protocol === "http:" && ["localhost", "127.0.0.1", "[::1]"].includes(u.hostname))) return;
  window.removeEventListener("message", handshake);
  fps = e.data.fps === 1 ? 1 : undefined;
  $("origin").textContent = e.origin;
  $("label").textContent = String(e.data.name || "").replace(/[\p{Cc}\p{Cf}]/gu, "").trim().slice(0, 40) || "Web映像";
  const pair = new MessageChannel();
  port = pair.port1;
  port.onmessage = ({ data }) => {
    if (data === "stop") stop();
    else if (data instanceof ImageBitmap) receive(data);
  };
  port.onmessageerror = () => stop("映像を読み取れませんでした");
  e.source.postMessage(hello, e.origin, [pair.port2]);
  status("登録を確認しています");
  identify();
});
$("allow").onclick = async () => {
  if (!port || closing || approved || $("allow").disabled) return;
  approved = true;
  $("allow").disabled = true;
  status("接続中…");
  try {
    const state = await fetch("/api/state", { cache: "no-store" });
    if (!state.ok) throw new Error();
    const info = await state.json();
    if (!info.canCamera || !registration || info.selfInput !== registration) throw new Error();
    if (closing) return;
    const url = new URL("/ws/camera", location.href);
    url.protocol = location.protocol === "https:" ? "wss:" : "ws:";
    socket = new WebSocket(url);
    socket.onopen = () => {
      if (closing) { socket.close(); return; }
      socket.send(JSON.stringify({ lenses: [{ id: "1", name: $("label").textContent }], lens: "1", feedback: true, fps }));
      delivery = cameraDelivery((progress, text, details) => {
        if (closing) return;
        if ($("status").textContent !== text) status(text);
        $("status").dataset.stage = progress.stage;
        $("delivery").hidden = false;
        $("delivery").textContent = details;
        port.postMessage({ progress });
      });
      $("stop").textContent = "送信を停止";
      $("stop").className = "stop";
      $("allow").hidden = true;
      status("映像を待っています");
      lastFrame = performance.now();
      timer = setInterval(() => {
        if (!window.opener || window.opener.closed || performance.now() - lastFrame > 15000)
          stop("送信元からの映像が途切れました");
      }, 1000);
      port.postMessage("start");
    };
    socket.onmessage = e => {
      if (closing) return;
      if (e.data === "keyframe") wantKey = true;
      else delivery?.receipt(e.data);
    };
    socket.onclose = e => stop(e.code === 4001 ? "別の画面が送信を開始しました" :
      e.code === 4002 ? "受信PCの映像枠が満杯です。不要な送信を停止し、本番・プレビューから外して再度開始してください。" : "接続が終了しました。登録とカメラ許可を確認してください");
  } catch { stop("登録とカメラ許可を再確認してください"); }
};

function push(kind, payload) {
  if (closing || socket.readyState !== 1) return;
  if (payload.byteLength >= 1048576 || socket.bufferedAmount > 262144) { wantKey = true; return; }
  const msg = new Uint8Array(payload.byteLength + 1);
  msg[0] = kind;
  msg.set(payload, 1);
  socket.send(msg);
  canvas.hidden = false;
  delivery.sent();
}
function encode(now) {
  if (!encoder) {
    encoder = new VideoEncoder({
      output(chunk) {
        const bytes = new Uint8Array(chunk.byteLength);
        chunk.copyTo(bytes);
        push(chunk.type === "key" ? 1 : 2, bytes);
      },
      error() { jpeg = true; },
    });
    encoder.configure({ codec: "avc1.42E01F", width: canvas.width, height: canvas.height,
      bitrate: 3000000, framerate: 30, latencyMode: "realtime", avc: { format: "annexb" } });
  }
  if (encoder.encodeQueueSize > 1) return;
  const keyFrame = wantKey || now - keyAt > 2000;
  if (keyFrame) { wantKey = false; keyAt = now; }
  const frame = new VideoFrame(canvas, { timestamp: Math.round(now * 1000) });
  try { encoder.encode(frame, { keyFrame }); } finally { frame.close(); }
}

let jpegAt = -Infinity;
async function receive(bitmap) {
  if (closing || busy || !approved || socket?.readyState !== 1) { bitmap.close(); return; }
  if (!bitmap.width || !bitmap.height) { bitmap.close(); stop("空の映像は送信できません"); return; }
  busy = true;
  try {
    const now = lastFrame = performance.now();
    delivery.input();
    if (socket.bufferedAmount > 262144) { wantKey = true; return; }
    if (jpeg && now - jpegAt < 66) return;
    const scale = Math.min(canvas.width / bitmap.width, canvas.height / bitmap.height);
    const w = Math.round(bitmap.width * scale), h = Math.round(bitmap.height * scale);
    ctx.fillStyle = "#000";
    ctx.fillRect(0, 0, canvas.width, canvas.height);
    ctx.drawImage(bitmap, (canvas.width - w) / 2, (canvas.height - h) / 2, w, h);
    if (!jpeg) {
      try { encode(now); return; } catch { jpeg = true; }
    }
    jpegAt = now;
    const blob = await new Promise(resolve => canvas.toBlob(resolve, "image/jpeg", 0.78));
    if (blob) push(3, new Uint8Array(await blob.arrayBuffer()));
  } catch { stop("映像の変換に失敗しました"); }
  finally {
    bitmap.close();
    busy = false;
    if (!closing) port.postMessage("ack");
  }
}
