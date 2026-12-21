/**
 * Pure helpers shared by the stream detector (background), the floating video button
 * (content script) and the popup. No DOM and no chrome.* calls in here, so the same file
 * runs under `node --test` and every rule about "what counts as a downloadable video" lives
 * in one tested place.
 *
 * Loaded three ways: as a classic content script before overlay.js, as a side-effect import
 * from the background module, and with require() from the tests. It always publishes itself
 * on globalThis.SluiceCore.
 */
(function (global) {
  "use strict";

  const MANIFEST_EXT = /\.(m3u8|mpd)(\?|#|$)/i;
  const MEDIA_EXT = /\.(mp4|webm|m4v|mov|mkv|flv|ogv|3gp)(\?|#|$)/i;

  // Pieces of a stream, never the stream itself. A manifest is what Sluice wants.
  const SEGMENT_EXT = /\.(ts|m4s|aac|vtt|webvtt|key|init)(\?|#|$)/i;

  // Query parameters that cut a progressive file into byte ranges. Facebook and
  // Instagram fetch their .mp4 in bytestart/byteend chunks: dropping those two gives
  // the whole file back. YouTube-style range=123-456 chunks are pieces of separate
  // picture and sound tracks behind signed URLs, so those are ignored rather than
  // offered as a "video" that turns out to be a 2-second fragment.
  const STRIPPABLE_RANGE_PARAMS = ["bytestart", "byteend"];
  const RANGE_VALUE = /^\d+-\d+$/;

  /** Progressive "files" smaller than this are thumbnails, previews or ad bumpers. */
  const MIN_FILE_BYTES = 200 * 1024;

  function isHttp(url) {
    return typeof url === "string" && /^https?:\/\//i.test(url);
  }

  /** "hls", "dash", "file" or null for anything that is not a whole video. */
  function classify(url, mimeType) {
    if (!isHttp(url)) return null;
    const type = String(mimeType || "").toLowerCase().split(";")[0].trim();

    if (type.includes("mpegurl") || /\.m3u8(\?|#|$)/i.test(url)) return "hls";
    if (type === "application/dash+xml" || /\.mpd(\?|#|$)/i.test(url)) return "dash";
    if (SEGMENT_EXT.test(url) && !MEDIA_EXT.test(url)) return null;
    if (type === "video/mp2t" || type === "video/iso.segment") return null;
    if (MEDIA_EXT.test(url) || type.startsWith("video/")) return "file";
    return null;
  }

  /** True when the URL is one byte range of a longer track that can't be stitched here. */
  function isFragment(url) {
    try {
      const u = new URL(url);
      const range = u.searchParams.get("range");
      if (range && RANGE_VALUE.test(range)) return true;
      // YouTube's player fetches every track as videoplayback?...&rn=N chunks.
      if (/(^|\.)googlevideo\.com$/i.test(u.hostname) && u.pathname.includes("videoplayback")) {
        return true;
      }
      return false;
    } catch {
      return false;
    }
  }

  /** The URL of the whole file, with chunking parameters removed. */
  function normaliseUrl(url) {
    try {
      const u = new URL(url);
      let changed = false;
      for (const name of STRIPPABLE_RANGE_PARAMS) {
        if (u.searchParams.has(name)) {
          u.searchParams.delete(name);
          changed = true;
        }
      }
      u.hash = "";
      return changed ? u.toString() : url.split("#")[0];
    } catch {
      return url;
    }
  }

  function header(headers, name) {
    const wanted = name.toLowerCase();
    const found = (headers || []).find((h) => String(h.name).toLowerCase() === wanted);
    return found ? String(found.value || "") : "";
  }

  /**
   * Full size of the resource. A 206 answer's Content-Length is only the slice that was
   * sent; the total is after the slash in Content-Range.
   */
  function sizeFromHeaders(headers) {
    const range = header(headers, "content-range");
    const total = /\/(\d+)\s*$/.exec(range);
    if (total) return Number(total[1]);
    const length = Number(header(headers, "content-length"));
    return Number.isFinite(length) && length > 0 ? length : 0;
  }

  /**
   * Decide whether one network response is a video worth remembering, and in what form.
   * Returns { url, kind, size } or null.
   */
  function streamFromResponse({ url, mimeType, headers, statusCode }) {
    if (statusCode && statusCode >= 400) return null;
    if (isFragment(url)) return null;
    const kind = classify(url, mimeType || header(headers, "content-type"));
    if (!kind) return null;

    const size = sizeFromHeaders(headers);
    if (kind === "file" && size > 0 && size < MIN_FILE_BYTES) return null;

    return { url: kind === "file" ? normaliseUrl(url) : url, kind, size: size || null };
  }

  /** A source the video element plays straight from the network (not blob:/MSE). */
  function directSource(src) {
    if (!isHttp(src)) return null;
    if (isFragment(src)) return null;
    const kind = classify(src, "") || "file";
    return { url: normaliseUrl(src), kind, size: null, direct: true };
  }

  // Request headers worth replaying when Sluice fetches the stream itself. Hosts that only
  // serve their own player check these; transport headers (Host, Range, Accept-Encoding...)
  // are the app's own business and are left out.
  const REPLAY_EXACT = new Set([
    "referer", "origin", "user-agent", "accept", "accept-language", "authorization"
  ]);
  const REPLAY_PREFIX = ["x-", "sec-fetch-", "sec-ch-ua"];
  const MAX_HEADER_VALUE = 8192;

  /**
   * Split the headers the browser sent into the ones to replay and the Cookie header.
   * Takes webRequest's [{ name, value }] list.
   */
  function replayableHeaders(requestHeaders) {
    const headers = {};
    let cookie = "";
    let count = 0;
    for (const h of requestHeaders || []) {
      const name = String(h && h.name || "");
      const value = h && typeof h.value === "string" ? h.value : "";
      const lower = name.toLowerCase();
      if (!name || !value || /[\r\n\0]/.test(value) || value.length > MAX_HEADER_VALUE) continue;
      if (!/^[A-Za-z0-9!#$%&'*+.^_`|~-]{1,64}$/.test(name)) continue;
      if (lower === "cookie") {
        cookie = value;
        continue;
      }
      if (!REPLAY_EXACT.has(lower) && !REPLAY_PREFIX.some((p) => lower.startsWith(p))) continue;
      if (count >= 24) continue;
      headers[name] = value;
      count++;
    }
    return { headers, cookie };
  }

  /** Strip what a page's frames must never see (cookies, auth) before sharing an entry. */
  function publicEntry(stream) {
    if (!stream) return stream;
    const { request, ...rest } = stream;
    void request;
    return rest;
  }

  const KIND_RANK = { hls: 0, dash: 1, file: 2 };

  /**
   * What the button offers for one video element.
   *
   *  - A video that plays a plain http(s) URL is that URL and nothing else.
   *  - A blob:/MediaSource player (most streaming sites) is fed from a manifest the network
   *    watcher saw. Prefer streams seen in this frame; fall back to the whole tab when the
   *    frame saw none (players that fetch from a parent frame).
   *  - Manifests come before loose files, newest first, because a manifest carries the
   *    quality choices and the newest one is usually the video that just started.
   *  - `exclude` holds the plain sources of the page's other players: a file another
   *    <video> is playing is that video's, not this one's.
   */
  function candidatesFor({ src, frameStreams, tabStreams, exclude }) {
    const direct = directSource(src);
    if (direct) return [direct];

    const pool = frameStreams && frameStreams.length ? frameStreams : tabStreams || [];
    const seen = new Set((exclude || []).filter(isHttp).map(normaliseUrl));
    const sorted = pool
      .filter((s) => s && isHttp(s.url) && KIND_RANK[s.kind] !== undefined)
      .map((s, index) => ({ s, index }))
      .sort((a, b) =>
        KIND_RANK[a.s.kind] - KIND_RANK[b.s.kind] ||
        (b.s.at || 0) - (a.s.at || 0) ||
        b.index - a.index)
      .map(({ s }) => s)
      .filter((s) => (seen.has(s.url) ? false : (seen.add(s.url), true)));
    return groupHls(sorted);
  }

  const AUDIO_PATH = /\/(a\d+|audio[^/]*|aud[^/]*|sound)\//i;
  // Only the file name counts: "/main/" or "/index/" folders say nothing.
  const MASTER_NAME = /\/[^/?#]*master[^/?#]*\.m3u8(\?|#|$)/i;

  /**
   * A player that skips the master playlist loads one playlist for the picture and another
   * for the sound. Offered one by one, the user may pick the sound and get a file with no
   * picture. So the HLS playlists one frame loaded become a single choice: the likeliest
   * master (or picture) playlist, with the rest as companions for Sluice to sort out.
   */
  function groupHls(list) {
    const out = [];
    const groups = new Map();
    for (const s of list) {
      if (s.kind !== "hls") {
        out.push(s);
        continue;
      }
      const key = s.frameId ?? 0;
      let group = groups.get(key);
      if (!group) {
        group = [];
        groups.set(key, group);
        out.push(group);
      }
      group.push(s);
    }
    return out.map((item) => {
      if (!Array.isArray(item)) return item;
      if (item.length === 1) return item[0];
      const rank = (s) => (MASTER_NAME.test(s.url) ? 0 : AUDIO_PATH.test(s.url) ? 2 : 1);
      const main = [...item].sort((a, b) => rank(a) - rank(b))[0];
      return {
        ...main,
        companions: item.filter((s) => s !== main).map((s) => s.url).slice(0, 15)
      };
    });
  }

  /** Big enough to be a player rather than a thumbnail, avatar or tracking pixel. */
  function isPlayerSized(width, height) {
    return width >= 180 && height >= 100;
  }

  function hostMatches(hostname, list) {
    const host = String(hostname || "").toLowerCase();
    return (list || []).some((entry) => {
      const e = String(entry || "").trim().toLowerCase().replace(/^\*\./, "");
      return e && (host === e || host.endsWith("." + e));
    });
  }

  function formatBytes(n) {
    if (!n || n <= 0) return "";
    const units = ["B", "KB", "MB", "GB", "TB"];
    let i = 0;
    let v = n;
    while (v >= 1024 && i < units.length - 1) {
      v /= 1024;
      i++;
    }
    return `${v >= 10 || i === 0 ? Math.round(v) : v.toFixed(1)} ${units[i]}`;
  }

  /** One line for the menu: what the thing is, in words. */
  function describe(stream) {
    if (stream.kind === "hls") return "Stream (HLS), pick the quality in Sluice";
    if (stream.kind === "dash") return "Stream (DASH), pick the quality in Sluice";
    const size = formatBytes(stream.size);
    return size ? `Video file, ${size}` : "Video file";
  }

  function fileNameFor(title, url) {
    let ext = "mp4";
    try {
      const m = /\.([a-z0-9]{2,4})$/i.exec(new URL(url).pathname);
      if (m && MEDIA_EXT.test("." + m[1])) ext = m[1].toLowerCase();
    } catch {
      /* keep mp4 */
    }
    const stem = String(title || "")
      .replace(/[\\/:*?"<>|\u0000-\u001f]+/g, " ")
      .replace(/\s+/g, " ")
      .trim()
      .slice(0, 120);
    return stem ? `${stem}.${ext}` : "";
  }

  const api = {
    MIN_FILE_BYTES,
    classify,
    isFragment,
    normaliseUrl,
    sizeFromHeaders,
    streamFromResponse,
    directSource,
    candidatesFor,
    isPlayerSized,
    hostMatches,
    formatBytes,
    describe,
    fileNameFor,
    replayableHeaders,
    publicEntry
  };

  global.SluiceCore = api;
  if (typeof module !== "undefined" && module.exports) module.exports = api;
})(typeof globalThis !== "undefined" ? globalThis : this);
