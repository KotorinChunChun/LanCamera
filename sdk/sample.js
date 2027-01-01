import { publish } from "./lan-camera.js";
const canvas = document.querySelector("canvas");
const g = canvas.getContext("2d");
function draw() {
  const t = new Date();
  g.fillStyle = "#143656"; g.fillRect(0, 0, 1280, 720);
  g.fillStyle = "#9ee6dc"; g.font = "bold 42px system-ui"; g.fillText("LanCamera   /   映像送信テスト", 85, 124);
  g.fillStyle = "#fff"; g.font = "bold 186px monospace"; g.fillText(t.toTimeString().slice(0, 8), 80, 421);
  g.fillStyle = "#456887"; g.fillRect(90, 555, 1100, 20);
  g.fillStyle = "#55e3cc"; g.fillRect(90, 555, 1100 * (t.getTime() % 5000) / 5000, 20);
}
draw();
setInterval(draw, 33);
const start = document.querySelector("#start"), stop = document.querySelector("#stop"), result = document.querySelector("#result");
let session;
start.onclick = () => {
  try {
    session = publish({
      receiver: document.querySelector("#url").value.trim(),
      name: "時計", source: canvas,
      onState({ state, reason }) {
        start.hidden = !["error", "stopped"].includes(state);
        stop.hidden = !start.hidden;
        result.textContent = reason || ({ connecting:"接続中", approval:"受信確認画面で許可を待っています", sending:"送信中・受信未確認", stopped:"停止しました" })[state];
      },
      onProgress({ stage, seconds }) {
        const text = { starting:"映像を待っています", sending:"送信中・受信未確認", confirmed:"受信PCで確認済み",
          waiting:"送信待ち " + seconds + "秒", unconfirmed:"受信確認待ち " + seconds + "秒" }[stage];
        if (result.textContent !== text) result.textContent = text;
      }
    });
  } catch (e) { result.textContent = e instanceof TypeError ? "受信PCのアドレスを確認してください" : e.message; }
};
stop.onclick = () => session?.stop();
