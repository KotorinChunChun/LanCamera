// Local disposable browser, no OS trust changes. Requires Playwright and Microsoft Edge.
const { chromium } = require('playwright');
const { spawn } = require('node:child_process');
const { createInterface } = require('node:readline');
const { mkdtempSync, rmSync } = require('node:fs');
const { tmpdir } = require('node:os');
const { join, resolve } = require('node:path');
const { once } = require('node:events');
const { X509Certificate, createHash } = require('node:crypto');
const tls = require('node:tls');
const assert = require('node:assert/strict');

async function run() {
  assert(process.argv[2], 'Pass the full path to lancam.exe');
  const dir = mkdtempSync(join(tmpdir(), 'lancamera-https-'));
  const node = spawn(resolve(process.argv[2]), ['node', '--data', dir, '--test', '--role', 'receiver',
    '--no-cameras', '--output', 'none', '--remote', '--remote-port', '0'], { windowsHide: true });
  const exit = once(node, 'exit');
  const lines = createInterface({ input: node.stdout });
  const next = async () => {
    const [line] = await once(lines, 'line', { signal: AbortSignal.timeout(15000) });
    return JSON.parse(line);
  };
  let browser;
  try {
    const started = await next();
    assert.equal(started.event, 'started');
    const url = new URL(started.Remote);
    assert.equal(url.protocol, 'https:');
    assert.equal(url.hostname, '127.0.0.1');
    node.stdin.write('{"cmd":"remote-pair","seconds":60}\n');
    const { Result: challenge } = await next();

    // Read only the public leaf before sending any HTTP request. Authenticate it
    // against the fingerprint obtained from our own subprocess over its pipe.
    const socket = tls.connect({ host: url.hostname, port: Number(url.port), rejectUnauthorized: false });
    let pin;
    try {
      await once(socket, 'secureConnect', { signal: AbortSignal.timeout(5000) });
      const leaf = new X509Certificate(socket.getPeerCertificate().raw);
      assert.equal(leaf.fingerprint256.replaceAll(':', '').toUpperCase(), challenge.fingerprint.replaceAll(':', '').toUpperCase());
      assert.equal(leaf.checkIP(url.hostname), url.hostname);
      assert(Date.parse(leaf.validFrom) <= Date.now() && Date.now() <= Date.parse(leaf.validTo));
      pin = createHash('sha256').update(leaf.publicKey.export({ type: 'spki', format: 'der' })).digest('base64');
    } finally { socket.destroy(); }

    browser = await chromium.launch({ channel: 'msedge', headless: true,
      args: ['--ignore-certificate-errors-spki-list=' + pin, '--disable-background-networking'] });
    const page = await browser.newPage({ viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true });
    await page.route('**/*', r => new URL(r.request().url()).origin === url.origin ? r.continue() : r.abort());
    await page.goto(url.href, { waitUntil: 'domcontentloaded' });
    await page.locator('#pair').waitFor();
    const status = () => page.evaluate(async () => (await fetch('/api/state')).status);
    assert.equal(await status(), 401);
    await page.locator('#code').fill(challenge.code);
    await page.locator('#pairBtn').tap();
    await page.locator('#ctl').waitFor();
    assert.equal(await status(), 200);
    await page.reload({ waitUntil: 'domcontentloaded' });
    await page.locator('#ctl').waitFor();
    await page.locator('#logout').tap();
    await page.locator('#logout').tap();
    await page.locator('#pair').waitFor();
    assert.equal(await status(), 401);
    console.log('PASS Edge 390x844 HTTPS loopback, fingerprint + IP + expiry, 401 -> pair -> 200 -> reload -> logout -> 401');
  } finally {
    node.stdin.end('{"cmd":"quit"}\n');
    const timer = setTimeout(() => node.kill(), 6000);
    try { await browser?.close(); await exit; }
    finally {
      clearTimeout(timer);
      lines.close();
      rmSync(dir, { recursive: true, force: true, maxRetries: 3 });
    }
  }
}
run().catch(error => { console.error(error.name, error.stack?.split('\n').find(l => l.includes('Test-LocalHttps'))); process.exitCode = 1; });
