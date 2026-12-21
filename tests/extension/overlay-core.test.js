// Run with: node --test tests/extension
const test = require("node:test");
const assert = require("node:assert/strict");
const core = require("../../src/Sluice.Extension/overlay-core.js");

const h = (pairs) => Object.entries(pairs).map(([name, value]) => ({ name, value: String(value) }));

test("classify recognises manifests, files and segments", () => {
  assert.equal(core.classify("https://cdn.example/a/master.m3u8?token=1", ""), "hls");
  assert.equal(core.classify("https://cdn.example/play", "application/vnd.apple.mpegurl"), "hls");
  assert.equal(core.classify("https://cdn.example/manifest.mpd", ""), "dash");
  assert.equal(core.classify("https://cdn.example/stream", "application/dash+xml; charset=utf-8"), "dash");
  assert.equal(core.classify("https://cdn.example/movie.mp4", ""), "file");
  assert.equal(core.classify("https://cdn.example/clip", "video/webm"), "file");
  assert.equal(core.classify("https://cdn.example/seg-001.ts", "video/mp2t"), null);
  assert.equal(core.classify("https://cdn.example/chunk-5.m4s", "video/mp4"), null);
  assert.equal(core.classify("https://cdn.example/page.html", "text/html"), null);
  assert.equal(core.classify("blob:https://site/123", "video/mp4"), null);
});

test("size comes from Content-Range on partial answers", () => {
  assert.equal(core.sizeFromHeaders(h({ "Content-Length": "65536", "Content-Range": "bytes 0-65535/9000000" })), 9000000);
  assert.equal(core.sizeFromHeaders(h({ "content-length": "1234567" })), 1234567);
  assert.equal(core.sizeFromHeaders(h({ "Content-Range": "bytes 0-10/*" })), 0);
  assert.equal(core.sizeFromHeaders([]), 0);
});

test("a range request for a big video is kept with its full size", () => {
  const s = core.streamFromResponse({
    url: "https://media.example/v/film.mp4",
    headers: h({ "Content-Type": "video/mp4", "Content-Length": "65536", "Content-Range": "bytes 0-65535/50000000" }),
    statusCode: 206
  });
  assert.deepEqual(s, { url: "https://media.example/v/film.mp4", kind: "file", size: 50000000 });
});

test("thumbnails, errors and chunk fragments are not offered", () => {
  assert.equal(core.streamFromResponse({
    url: "https://x.example/preview.mp4", headers: h({ "Content-Type": "video/mp4", "Content-Length": 90000 })
  }), null);
  assert.equal(core.streamFromResponse({
    url: "https://x.example/gone.mp4", headers: h({ "Content-Type": "video/mp4" }), statusCode: 403
  }), null);
  assert.equal(core.streamFromResponse({
    url: "https://rr1.googlevideo.com/videoplayback?itag=137&rn=3&range=0-500000",
    headers: h({ "Content-Type": "video/mp4", "Content-Length": 500001 })
  }), null);
  assert.equal(core.streamFromResponse({
    url: "https://cdn.example/v.mp4?range=1000-2000",
    headers: h({ "Content-Type": "video/mp4", "Content-Length": 900000 })
  }), null);
});

test("bytestart/byteend chunk parameters are dropped to get the whole file", () => {
  const s = core.streamFromResponse({
    url: "https://video.fbcdn.example/v/t42/abc.mp4?efg=xyz&bytestart=0&byteend=900000",
    headers: h({ "Content-Type": "video/mp4", "Content-Length": 900001 })
  });
  assert.equal(s.url, "https://video.fbcdn.example/v/t42/abc.mp4?efg=xyz");
  assert.equal(s.kind, "file");
});

test("a video with a plain URL source offers exactly that URL", () => {
  const list = core.candidatesFor({
    src: "https://site.example/media/talk.mp4#t=10",
    frameStreams: [{ url: "https://site.example/other.m3u8", kind: "hls", at: 5 }],
    tabStreams: []
  });
  assert.equal(list.length, 1);
  assert.equal(list[0].url, "https://site.example/media/talk.mp4");
  assert.equal(list[0].kind, "file");
});

test("a native HLS source is sent as a stream", () => {
  const [only] = core.candidatesFor({ src: "https://site.example/live/index.m3u8", frameStreams: [], tabStreams: [] });
  assert.equal(only.kind, "hls");
});

test("a blob: player offers this frame's manifests first, newest first, HLS as one choice", () => {
  const frame = [
    { url: "https://cdn.example/a.mp4", kind: "file", at: 30, frameId: 4 },
    { url: "https://cdn.example/old.m3u8", kind: "hls", at: 10, frameId: 4 },
    { url: "https://cdn.example/new.m3u8", kind: "hls", at: 20, frameId: 4 },
    { url: "https://cdn.example/new.m3u8", kind: "hls", at: 21, frameId: 4 },
    { url: "https://cdn.example/x.mpd", kind: "dash", at: 25, frameId: 4 }
  ];
  const list = core.candidatesFor({ src: "blob:https://site.example/9f0c", frameStreams: frame, tabStreams: [] });
  assert.deepEqual(list.map((s) => s.url), [
    "https://cdn.example/new.m3u8",
    "https://cdn.example/x.mpd",
    "https://cdn.example/a.mp4"
  ]);
  assert.deepEqual(list[0].companions, ["https://cdn.example/old.m3u8"], "the older playlist rides along");
});

test("a frame that saw nothing falls back to the whole tab", () => {
  const tab = [{ url: "https://cdn.example/main.m3u8", kind: "hls", at: 1, frameId: 0 }];
  const list = core.candidatesFor({ src: "blob:x", frameStreams: [], tabStreams: tab });
  assert.equal(list[0].url, "https://cdn.example/main.m3u8");
  assert.deepEqual(core.candidatesFor({ src: "", frameStreams: [], tabStreams: [] }), []);
});

test("hidden sites match their subdomains", () => {
  assert.equal(core.hostMatches("www.example.com", ["example.com"]), true);
  assert.equal(core.hostMatches("example.com", ["*.example.com"]), true);
  assert.equal(core.hostMatches("notexample.com", ["example.com"]), false);
  assert.equal(core.hostMatches("a.b", []), false);
});

test("descriptions and file names read like words", () => {
  assert.equal(core.describe({ kind: "hls" }), "Stream (HLS), pick the quality in Sluice");
  assert.equal(core.describe({ kind: "file", size: 52428800 }), "Video file, 50 MB");
  assert.equal(core.describe({ kind: "file" }), "Video file");
  assert.equal(core.fileNameFor('Sunday: "Psalm 116" / live', "https://x/v/a.webm?x=1"), "Sunday Psalm 116 live.webm");
  assert.equal(core.fileNameFor("Talk", "https://x/stream"), "Talk.mp4");
  assert.equal(core.fileNameFor("", "https://x/a.mp4"), "");
});

test("player-sized means bigger than a thumbnail", () => {
  assert.equal(core.isPlayerSized(640, 360), true);
  assert.equal(core.isPlayerSized(120, 68), false);
});

test("files that other players on the page are playing are left out", () => {
  const frame = [
    { url: "https://site.example/intro.webm", kind: "file", at: 1 },
    { url: "https://cdn.example/main.m3u8", kind: "hls", at: 2 },
    { url: "https://cdn.example/feature.mp4", kind: "file", at: 3 }
  ];
  const list = core.candidatesFor({
    src: "blob:https://site.example/1",
    frameStreams: frame,
    tabStreams: frame,
    exclude: ["https://site.example/intro.webm#t=0", "blob:https://site.example/2", ""]
  });
  assert.deepEqual(list.map((s) => s.url), ["https://cdn.example/main.m3u8", "https://cdn.example/feature.mp4"]);
});

test("the player's request headers are kept for replay, transport headers are not", () => {
  const { headers, cookie } = core.replayableHeaders([
    { name: "Referer", value: "https://player.example/embed/1" },
    { name: "Origin", value: "https://player.example" },
    { name: "User-Agent", value: "Mozilla/5.0 Chrome/143" },
    { name: "Cookie", value: "sess=1; theme=dark" },
    { name: "Authorization", value: "Bearer x" },
    { name: "X-Player-Token", value: "tok" },
    { name: "sec-fetch-mode", value: "cors" },
    { name: "Range", value: "bytes=0-" },
    { name: "Host", value: "cdn.example" },
    { name: "Accept-Encoding", value: "gzip" },
    { name: "X-Split", value: "a\r\nInjected: 1" },
    { name: "Bad Name", value: "x" }
  ]);
  assert.equal(cookie, "sess=1; theme=dark");
  assert.deepEqual(Object.keys(headers).sort(), [
    "Authorization", "Origin", "Referer", "User-Agent", "X-Player-Token", "sec-fetch-mode"
  ]);
});

test("entries shared with page frames carry no request headers or cookies", () => {
  const entry = { url: "https://cdn.example/a.m3u8", kind: "hls", request: { headers: { Authorization: "x" }, cookie: "s=1" } };
  const shared = core.publicEntry(entry);
  assert.equal(shared.request, undefined);
  assert.equal(shared.url, entry.url);
  assert.ok(entry.request, "the stored entry keeps them");
});

test("a picture playlist and a sound playlist become one choice that leads with the picture", () => {
  const frame = [
    { url: "https://cdn.example/hls/x/1/v1/playlist.m3u8", kind: "hls", at: 10, frameId: 3 },
    { url: "https://cdn.example/hls/x/1/a0/playlist.m3u8", kind: "hls", at: 11, frameId: 3 }
  ];
  const list = core.candidatesFor({ src: "blob:https://player.example/1", frameStreams: frame, tabStreams: frame });
  assert.equal(list.length, 1, "one choice, not a sound-only trap");
  assert.equal(list[0].url, "https://cdn.example/hls/x/1/v1/playlist.m3u8");
  assert.deepEqual(list[0].companions, ["https://cdn.example/hls/x/1/a0/playlist.m3u8"]);
});

test("a master playlist leads its group", () => {
  const frame = [
    { url: "https://cdn.example/v/master.m3u8", kind: "hls", at: 1 },
    { url: "https://cdn.example/v/720/index.m3u8", kind: "hls", at: 5 }
  ];
  const [only] = core.candidatesFor({ src: "blob:x", frameStreams: frame, tabStreams: frame });
  assert.equal(only.url, "https://cdn.example/v/master.m3u8");
});

test("playlists from different frames stay separate in the tab-wide list", () => {
  const tab = [
    { url: "https://a.example/1.m3u8", kind: "hls", at: 1, frameId: 0 },
    { url: "https://b.example/2.m3u8", kind: "hls", at: 2, frameId: 7 }
  ];
  const list = core.candidatesFor({ src: "", frameStreams: [], tabStreams: tab });
  assert.equal(list.length, 2);
  assert.equal(list[0].companions, undefined);
});
