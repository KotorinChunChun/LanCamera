// Optional test server. Serves the public sample and manual only, on this machine only.
import { createServer } from "node:http";
import { readFile } from "node:fs/promises";
import { pathToFileURL } from "node:url";

export async function serve(port = 0) {
  const allowed = new Map([["/", "index.html"], ["/sample.js", "sample.js"], ["/lan-camera.js", "lan-camera.js"]]);
  // API.html is included in the distribution kit.
  allowed.set("/API.html", "API.html");
  const server = createServer(async (req, res) => {
    const file = allowed.get(req.url);
    if (req.headers.host !== "127.0.0.1:" + server.address().port || req.method !== "GET" || !file) {
      res.writeHead(req.url === "/favicon.ico" ? 204 : 404).end();
      return;
    }
    try {
      const data = await readFile(new URL(file, import.meta.url));
      res.writeHead(200, {
        "Content-Type": (file.endsWith(".js") ? "text/javascript" : "text/html") + "; charset=utf-8",
        "Cache-Control": "no-store", "X-Content-Type-Options": "nosniff", "X-Frame-Options": "DENY",
        "Permissions-Policy": "camera=(), microphone=()", "Referrer-Policy": "no-referrer",
      }).end(data);
    } catch { res.writeHead(500).end(); }
  });
  await new Promise((resolve, reject) => server.once("error", reject).listen(port, "127.0.0.1", resolve));
  return { server, origin: "http://127.0.0.1:" + server.address().port };
}
if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const { origin } = await serve(Number(process.argv[2] ?? 0));
  console.log("LanCamera 送信サンプル  " + origin + "/");
}
