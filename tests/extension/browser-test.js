/**
 * End-to-end check of the floating "Download this video" button in a real Chromium.
 *
 * Loads src/Sluice.Extension unpacked, installs a stand-in native host that records what
 * the extension would hand to Sluice, opens a test page on two local origins and clicks the
 * button on each kind of player:
 *
 *   1. a plain <video src="file.webm">                     -> "add" with the file URL
 *   2. a MediaSource player that loaded an HLS manifest      -> "media" with that manifest
 *   3. a cross-origin iframe player with separate picture and sound playlists
 *                                                            -> "media" with the picture playlist, sound as companion
 *   4. a video added late, inside a closed shadow root       -> "add" with its URL
 *   5. a DRM (EME) player                                    -> "Protected video", nothing sent
 *
 * Needs Node 18+, Playwright (npm i -D playwright, or a global install on NODE_PATH),
 * ffmpeg on PATH, and a Chromium build. The extension is loaded over the DevTools protocol
 * (Extensions.loadUnpacked), because current Chromium ignores --load-extension:
 *
 *   CHROMIUM=/path/to/chrome node tests/extension/browser-test.js [screenshot-dir]
 *
 * Linux/macOS only, because the stand-in host is a shell-launched script.
 */
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const http = require("node:http");
const { execFileSync, spawn } = require("node:child_process");
const assert = require("node:assert/strict");
const { chromium } = require("playwright");

const EXT_DIR = path.resolve(__dirname, "../../src/Sluice.Extension");
const EXT_ID = fs.readFileSync(path.join(EXT_DIR, "EXTENSION_ID"), "utf8").trim();
const SHOTS = process.argv[2] ? path.resolve(process.argv[2]) : null;
const work = fs.mkdtempSync(path.join(os.tmpdir(), "sluice-overlay-"));
const messagesFile = path.join(work, "messages.jsonl");

/* --- test media ------------------------------------------------------------ */

const clip = path.join(work, "clip.webm");
execFileSync("ffmpeg", [
  "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc=size=640x360:rate=25",
  "-t", "12", "-c:v", "libvpx", "-b:v", "600k", clip
]);

const playlist = (name) => [
  "#EXTM3U", "#EXT-X-VERSION:3", "#EXT-X-TARGETDURATION:6",
  `#EXT-X-STREAM-INF:BANDWIDTH=1500000,RESOLUTION=1280x720`, `${name}/720.m3u8`, ""
].join("\n");

/* --- two origins ----------------------------------------------------------- */

function page(body, title) {
  return `<!doctype html><html><head><meta charset="utf-8"><title>${title}</title>
  <style>body{font:15px system-ui;margin:24px;background:#f4f1ea} section{margin:0 0 28px}
  h2{font-size:15px;margin:0 0 8px} video,iframe{display:block;background:#000;border:0}</style>
  </head><body>${body}</body></html>`;
}

const mseScript = (manifest, headers = {}) => `
  fetch(${JSON.stringify(manifest)}, { headers: ${JSON.stringify(headers)} }).then(r => r.text());
  document.currentScript.previousElementSibling.src = URL.createObjectURL(new MediaSource());`;

function routes(otherOrigin) {
  return {
    "/index.html": page(`
      <section><h2>1. Plain video file</h2>
        <video id="direct" src="/clip.webm" width="640" height="360" muted controls></video></section>
      <section><h2>2. Streaming player (HLS)</h2>
        <video id="mse" width="640" height="360" muted></video>
        <script>${mseScript("/hls/master.m3u8", { "X-Player-Token": "tok-123" })}</script></section>
      <section><h2>3. Embedded player from another site</h2>
        <iframe id="embed" src="${otherOrigin}/embed.html" width="700" height="420"></iframe></section>
      <section><h2>4. Player added later, inside a closed shadow root</h2><div id="late"></div>
        <script>
          setTimeout(() => {
            customElements.define("fancy-player", class extends HTMLElement {
              constructor() { super();
                const r = this.attachShadow({ mode: "closed" });
                r.innerHTML = '<video src="/clip.webm?late=1" width="640" height="360" muted controls></video>'; }
            });
            document.getElementById("late").innerHTML = "<fancy-player></fancy-player>";
          }, 1500);
        </script></section>
      <section><h2>5. DRM-protected player</h2>
        <video id="drm" width="640" height="360" muted></video>
        <script>
          (async () => {
            const access = await navigator.requestMediaKeySystemAccess("org.w3.clearkey", [{
              initDataTypes: ["webm"], videoCapabilities: [{ contentType: 'video/webm; codecs="vp8"' }] }]);
            await document.getElementById("drm").setMediaKeys(await access.createMediaKeys());
            document.title = document.title; window.drmReady = true;
          })().catch(e => { window.drmError = String(e); });
        </script></section>`, "Sunday Service: Psalm 116"),
    "/embed.html": page(`<video id="inner" width="640" height="360" muted></video>
        <script>
          // Like Garden's site: picture and sound playlists, no master.
          fetch("/embed/v1/playlist.m3u8").then(() => fetch("/embed/a0/playlist.m3u8"));
          document.getElementById("inner").src = URL.createObjectURL(new MediaSource());
        </script>`, "Embedded player"),
    "/hls/master.m3u8": playlist("hls"),
    "/embed/v1/playlist.m3u8": "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4,\nseg0.ts\n#EXT-X-ENDLIST\n",
    "/embed/a0/playlist.m3u8": "#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXTINF:4,\nseg0.ts\n#EXT-X-ENDLIST\n"
  };
}

function serve(port, otherOrigin) {
  const table = routes(otherOrigin);
  const server = http.createServer((req, res) => {
    const url = new URL(req.url, "http://x");
    if (url.pathname === "/clip.webm") {
      const size = fs.statSync(clip).size;
      const m = /bytes=(\d+)-(\d*)/.exec(req.headers.range || "");
      if (m) {
        const start = Number(m[1]);
        const end = m[2] ? Number(m[2]) : size - 1;
        res.writeHead(206, {
          "Content-Type": "video/webm", "Accept-Ranges": "bytes",
          "Content-Range": `bytes ${start}-${end}/${size}`, "Content-Length": end - start + 1
        });
        fs.createReadStream(clip, { start, end }).pipe(res);
      } else {
        res.writeHead(200, { "Content-Type": "video/webm", "Content-Length": size, "Accept-Ranges": "bytes" });
        fs.createReadStream(clip).pipe(res);
      }
      return;
    }
    const body = table[url.pathname];
    if (!body) { res.writeHead(404).end(); return; }
    const type = url.pathname.endsWith(".m3u8") ? "application/vnd.apple.mpegurl" : "text/html";
    const extra = url.pathname === "/index.html" ? { "Set-Cookie": "sess=abc123; Path=/" } : {};
    res.writeHead(200, { "Content-Type": type, ...extra }).end(body);
  });
  return new Promise((resolve) => server.listen(port, "127.0.0.1", () => resolve(server)));
}

/* --- stand-in native host -------------------------------------------------- */

function installHost(profile) {
  const script = path.join(work, "fake-bridge.js");
  fs.writeFileSync(script, `#!${process.execPath}
const fs = require("fs");
let buf = Buffer.alloc(0);
process.stdin.on("data", (d) => {
  buf = Buffer.concat([buf, d]);
  while (buf.length >= 4) {
    const n = buf.readUInt32LE(0);
    if (buf.length < 4 + n) break;
    const msg = JSON.parse(buf.slice(4, 4 + n).toString("utf8"));
    buf = buf.slice(4 + n);
    if (msg.action !== "ping") fs.appendFileSync(${JSON.stringify(messagesFile)}, JSON.stringify(msg) + "\\n");
    const out = Buffer.from(JSON.stringify({ ok: true, detail: "queued" }));
    const len = Buffer.alloc(4); len.writeUInt32LE(out.length, 0);
    process.stdout.write(Buffer.concat([len, out]));
  }
});
`);
  fs.chmodSync(script, 0o755);
  const dir = path.join(profile, "NativeMessagingHosts");
  fs.mkdirSync(dir, { recursive: true });
  fs.writeFileSync(path.join(dir, "com.sluice.bridge.json"), JSON.stringify({
    name: "com.sluice.bridge", description: "test", path: script, type: "stdio",
    allowed_origins: [`chrome-extension://${EXT_ID}/`]
  }));
}

function messages() {
  if (!fs.existsSync(messagesFile)) return [];
  return fs.readFileSync(messagesFile, "utf8").trim().split("\n").filter(Boolean).map(JSON.parse);
}

async function waitFor(fn, what, ms = 8000) {
  const until = Date.now() + ms;
  while (Date.now() < until) {
    const v = await fn();
    if (v) return v;
    await new Promise((r) => setTimeout(r, 150));
  }
  throw new Error(`timed out waiting for ${what}`);
}

/* --- run ------------------------------------------------------------------- */

(async () => {
  const A = 47811;
  const B = 47812;
  const servers = [await serve(A, `http://localhost:${B}`), await serve(B, `http://127.0.0.1:${A}`)];
  const profile = path.join(work, "profile");
  installHost(profile);

  const PORT = 47813;
  const chrome = spawn(process.env.CHROMIUM || "chromium", [
    "--headless=new", "--no-sandbox", `--user-data-dir=${profile}`, `--remote-debugging-port=${PORT}`,
    "--enable-unsafe-extension-debugging", "--autoplay-policy=no-user-gesture-required",
    "--no-first-run", "--window-size=1100,760", "about:blank"
  ], { stdio: "ignore" });
  const browser = await waitFor(
    () => chromium.connectOverCDP(`http://127.0.0.1:${PORT}`).catch(() => null), "Chromium to start", 15000);
  const loaded = await (await browser.newBrowserCDPSession()).send("Extensions.loadUnpacked", { path: EXT_DIR });
  assert.equal(loaded.id, EXT_ID, "the extension loaded under a different ID; its key is wrong");
  const context = browser.contexts()[0];
  const results = [];
  let tab = null;
  const step = async (name, fn) => {
    try {
      // Start each check from a clean slate: no open menu, pointer off every player.
      if (tab) {
        await tab.keyboard.press("Escape");
        await tab.mouse.move(1, 1);
        await tab.waitForTimeout(150);
      }
      await fn();
      results.push(`ok   ${name}`);
    } catch (err) {
      results.push(`FAIL ${name}: ${err.message}`);
    }
  };

  try {
    await waitFor(() => context.serviceWorkers().some((w) => w.url().includes(EXT_ID)), "the extension's service worker");
    tab = await context.newPage();
    await tab.setViewportSize({ width: 1100, height: 760 });
    await tab.goto(`http://127.0.0.1:${A}/index.html`);
    await tab.waitForTimeout(2500); // manifests fetched, late player added, DRM keys set

    const shot = async (name, clipBox) => {
      if (!SHOTS) return;
      fs.mkdirSync(SHOTS, { recursive: true });
      await tab.screenshot({ path: path.join(SHOTS, `${name}.png`), clip: clipBox });
    };

    /** Hover a player, then click where the button sits (top-right corner, left of the ×). */
    const hoverAndClick = async (box, name) => {
      await tab.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
      await tab.waitForTimeout(300);
      await shot(`${name}-hover`, { x: box.x - 10, y: box.y - 10, width: box.width + 20, height: box.height + 20 });
      // Taking a screenshot can drop the hover state in an iframe: move again, like a hand would.
      await tab.mouse.move(box.x + box.width - 110, box.y + 26, { steps: 4 });
      await tab.waitForTimeout(250);
      await tab.mouse.click(box.x + box.width - 110, box.y + 26);
      await tab.waitForTimeout(700);
      await shot(`${name}-clicked`, { x: box.x - 10, y: box.y - 10, width: box.width + 20, height: Math.min(box.height + 140, 600) });
    };
    const boxOf = async (locator) => {
      await locator.scrollIntoViewIfNeeded();
      await tab.waitForTimeout(200);
      return locator.boundingBox();
    };

    await step("button appears on hover over a plain video", async () => {
      const box = await boxOf(tab.locator("#direct"));
      await tab.mouse.move(box.x + 50, box.y + 50);
      await tab.waitForTimeout(300);
      const shown = await tab.evaluate(() => {
        const host = document.querySelector("sluice-video-button");
        return !!host && host.matches(":popover-open");
      });
      assert.ok(shown, "the button layer is not in the top layer");
    });

    await step("plain video file is handed over as a download", async () => {
      const before = messages().length;
      await hoverAndClick(await boxOf(tab.locator("#direct")), "1-plain-file");
      const msg = await waitFor(() => messages()[before], "a message to Sluice");
      assert.equal(msg.action, "add");
      assert.equal(msg.url, `http://127.0.0.1:${A}/clip.webm`);
      assert.ok(msg.headers && Object.keys(msg.headers).some((k) => k.toLowerCase() === "referer"),
        "a plain file also goes with the headers the browser fetched it with");
      assert.equal(msg.fileName, "Sunday Service Psalm 116.webm");
      assert.equal(msg.referrer, `http://127.0.0.1:${A}/index.html`);
    });

    await step("streaming player hands over its HLS manifest", async () => {
      const before = messages().length;
      await hoverAndClick(await boxOf(tab.locator("#mse")), "2-hls-player");
      const msg = await waitFor(() => messages()[before], "a message to Sluice");
      assert.equal(msg.action, "media");
      assert.equal(msg.url, `http://127.0.0.1:${A}/hls/master.m3u8`);
      assert.equal(msg.streamKind, "hls");
      const token = Object.entries(msg.headers || {}).find(([k]) => k.toLowerCase() === "x-player-token");
      assert.equal(token && token[1], "tok-123", "the player's own header is passed on");
      assert.match(msg.cookies || "", /sess=abc123/, "the cookie the player's request carried is passed on");
      assert.ok(Object.keys(msg.headers).some((k) => k.toLowerCase() === "user-agent"), "the real User-Agent is passed on");
    });

    await step("player in a cross-origin iframe hands over its own manifest", async () => {
      const before = messages().length;
      const frame = tab.frameLocator("#embed");
      await boxOf(tab.locator("#embed"));
      const box = await frame.locator("#inner").boundingBox();
      await hoverAndClick(box, "3-iframe-player");
      const msg = await waitFor(() => messages()[before], "a message to Sluice");
      assert.equal(msg.action, "media");
      assert.equal(msg.url, `http://localhost:${B}/embed/v1/playlist.m3u8`, "the picture playlist leads");
      assert.deepEqual(msg.companions, [`http://localhost:${B}/embed/a0/playlist.m3u8`], "the sound playlist rides along");
      assert.equal(msg.title, "Sunday Service: Psalm 116", "should use the tab's title, not the iframe's");
      assert.equal(msg.referrer, `http://localhost:${B}/embed.html`);
    });

    await step("late player in a closed shadow root gets a button", async () => {
      const before = messages().length;
      const box = await boxOf(tab.locator("#late"));
      await hoverAndClick({ ...box, height: 360, width: 640 }, "4-late-shadow-player");
      const msg = await waitFor(() => messages()[before], "a message to Sluice");
      assert.equal(msg.url, `http://127.0.0.1:${A}/clip.webm?late=1`);
    });

    await step("DRM player says it is protected and sends nothing", async () => {
      const ready = await tab.evaluate(() => window.drmReady || window.drmError);
      assert.equal(ready, true, `clear key setup failed: ${ready}`);
      const before = messages().length;
      await hoverAndClick(await boxOf(tab.locator("#drm")), "5-drm-player");
      await tab.waitForTimeout(800);
      assert.equal(messages().length, before, "something was sent for a DRM player");
    });

    await step("button shows over a player in fullscreen", async () => {
      const box = await boxOf(tab.locator("#direct"));
      await tab.evaluate(() => document.getElementById("direct").parentElement.requestFullscreen());
      await tab.waitForTimeout(600);
      const vbox = await tab.locator("#direct").boundingBox();
      await tab.mouse.move(vbox.x + 40, vbox.y + 40);
      await tab.waitForTimeout(300);
      await shot("6-fullscreen", undefined);
      const onTop = await tab.evaluate(() => {
        const host = document.querySelector("sluice-video-button");
        return host.matches(":popover-open") && !!document.fullscreenElement;
      });
      assert.ok(onTop);
      await tab.evaluate(() => document.exitFullscreen());
      void box;
    });
  } finally {
    await browser.close().catch(() => {});
    chrome.kill();
    servers.forEach((s) => s.close());
  }

  console.log(results.join("\n"));
  if (results.some((r) => r.startsWith("FAIL"))) process.exit(1);
})().catch((err) => {
  console.error(err);
  process.exit(1);
});
