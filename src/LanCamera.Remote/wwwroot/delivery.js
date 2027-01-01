// One instance per camera socket. A bitmap acknowledgement only frees the sender's next slot.
function cameraDelivery(report) {
  const clock = () => performance.now();
  const started = clock(), timeout = 3000;
  let input = 0, sent = 0, decoded = 0;
  let written = started, received = started, lastReport = -Infinity, previous;
  let needReceipt = false;

  function update() {
    const now = clock();
    let stage = "starting", text = "映像を待っています", seconds = 0;
    if (now - written >= timeout) {
      needReceipt = true;
      stage = "waiting";
      seconds = Math.floor((now - written) / 1000);
      text = "送信待ち " + seconds + "秒";
    } else if (sent && now - received >= timeout) {
      stage = "unconfirmed";
      seconds = Math.floor((now - received) / 1000);
      text = "受信確認待ち " + seconds + "秒";
    } else if (decoded && !needReceipt) {
      stage = "confirmed"; text = "受信PCで確認済み";
    } else if (sent) {
      stage = "sending"; text = "送信中・受信未確認";
    }
    if (previous === stage && now - lastReport < 1000) return;
    previous = stage;
    lastReport = now;
    const details = "入力 " + input + "　送信 " + sent + "　復号 " + decoded;
    report({ stage, seconds, input, sent, decoded }, text, details);
  }
  const timer = setInterval(update, 250);
  return {
    input() { input++; },
    sent() {
      written = clock();
      if (++sent === 1 || previous === "waiting") update();
    },
    receipt(message) {
      if (typeof message !== "string" || !/^decoded:[1-9]\d{0,14}$/.test(message)) return;
      const count = Number(message.slice(8));
      if (count <= decoded || count > sent) return;
      decoded = count;
      received = clock();
      needReceipt = false;
      update();
    },
    stop() { clearInterval(timer); },
  };
}
