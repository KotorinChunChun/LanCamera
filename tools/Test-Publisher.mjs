// Run via node tools/Test-Browser.mjs --part sdk. Independent sender and receiver origins on loopback.
import { serve } from "../sdk/serve.mjs";
import { writeFileSync } from "node:fs";
import { join } from "node:path";

export async function testPublisher({ B, browser, status, until, check, sleep, images }) {
  const { server, origin } = await serve();
  try {
    const receiver = new URL(B.remote).origin;
    const app = await browser.page(origin, { width: 960, height: 900, mobile: false });
    await until("sample ready", () => app.eval("!!document.getElementById('start')?.onclick"));
    const id = (await B.cmd("remote-devices"))[0].Id;
    const roles = roles => B.cmd("remote-roles", { browser: id, roles });
    await roles("Camera");
    const originOnly = await app.eval(`import("./lan-camera.js").then(({publish}) =>
      ["http://example.com","https://user@example.com","https://example.com/#secret","https://example.com/path"].every(receiver => {
        try { publish({receiver, source:document.querySelector("canvas")}); return false; } catch { return true; }
      }))`);
    check("送信SDKは外部HTTP、認証情報、登録リンク、別パスを拒否", originOnly);
    const active = async () => (await status()).Browsers.find(i => i.Connected);
    async function open(mode = "canvas") {
      const before = new Set((await browser.send("Target.getTargets")).targetInfos.map(t => t.targetId));
      const code = mode === "canvas"
        ? `document.getElementById("url").value = ${JSON.stringify(receiver)}; document.getElementById("start").click()`
        : `(async () => {
          const {publish} = await import("./lan-camera.js");
          const s = document.querySelector("canvas").captureStream(20);
          const v = document.createElement("video");
          v.muted = true; v.srcObject = s; await v.play();
          window.sessionTest = publish({receiver:${JSON.stringify(receiver)},source:${mode === "video" ? "v" : "s"},name:"${mode}"});
        })()`;
      await app.cdp("Runtime.evaluate", { expression: code, userGesture: true, awaitPromise: true });
      const popup = await until("receiver approval popup", async () => (await browser.send("Target.getTargets")).targetInfos
        .find(t => !before.has(t.targetId) && t.url === receiver + "/publish"));
      const { sessionId } = await browser.send("Target.attachToTarget", { targetId: popup.targetId, flatten: true });
      const evaluate = async expression => (await browser.send("Runtime.evaluate", { expression, returnByValue: true }, sessionId)).result.value;
      await until("source origin", () => evaluate(`document.getElementById('origin')?.textContent === "${origin}"`));
      return { evaluate, sessionId };
    }
    await app.shot("publisher-before");
    for (const mode of ["canvas", "video", "stream"]) {
      const { evaluate, sessionId } = await open(mode);
      await until("allow", () => evaluate("!document.getElementById('allow').disabled"));
      check(mode + " 許可前は受信なし", !(await active()));
      if (mode === "video") await evaluate("window.VideoEncoder = undefined");
      await evaluate("document.getElementById('allow').click()");
      const started = await until(mode + " connected", active);
      const live = await until(mode + " decoded", async () => {
        const b = await active();
        return b?.Receiving && b.Frames > started.Frames + 5 && b;
      });
      check(mode + " 別オリジンから映像を復号", live.Refused === 0, live.Frames + "枚");
      if (mode === "canvas") {
        await until("named input", async () => (await active())?.Camera === "時計");
        check("映像名が受信PCに届く", true);
        const initial = await active(), start = Date.now();
        await sleep(2500);
        const updated = await active();
        const fps = (updated.Frames - initial.Frames) * 1000 / (Date.now() - start);
        check("時計が継続して更新される", fps > 0 && updated.Refused === 0, fps.toFixed(1) + "fps");
        check("送信元には受信機Cookieを渡さない", await app.eval("!document.cookie.includes('lancamera')"));
        await app.shot("publisher-sending");
        if (images) writeFileSync(join(images, "approval.png"), Buffer.from((await browser.send("Page.captureScreenshot", { format:"png" }, sessionId)).data, "base64"));
        await app.eval("document.getElementById('stop').click()");
      } else if (mode === "video") await evaluate("document.getElementById('stop').click()");
      else await roles("Control");
      await until("stop", async () => !(await active()));
      check(mode + " " + ({canvas:"Web側で停止",video:"受信確認側で停止",stream:"PC側で権限を解除して停止"})[mode], true);
      await sleep(500);
    }
    const denied = await open();
    await until("no camera permission", () => denied.evaluate("document.getElementById('status').textContent.includes('許可されていません')"));
    check("カメラ権限なしでは送信しない", !(await active()) && await denied.evaluate("document.getElementById('allow').disabled"));
    await denied.evaluate("document.getElementById('stop').click()");
  } finally { server.close(); }
}
