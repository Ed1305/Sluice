/**
 * Stream detection.
 *
 * Watches network requests for HLS and DASH manifests and progressive media files, and
 * remembers what each tab has offered. The extension does NOT parse manifests: it forwards
 * the URL and the app does the parsing, so there is one tested implementation and the DRM
 * check cannot be sidestepped by editing page script.
 */

const MANIFEST_PATTERN = /\.(m3u8|mpd)(\?|$)/i;
const MEDIA_PATTERN = /\.(mp4|webm|m4v|mov|mkv|flv|m4a|mp3)(\?|$)/i;

// Segment URLs are noise: the manifest is what we want, not its thousand pieces.
const SEGMENT_PATTERN = /\.(ts|m4s|aac)(\?|$)/i;

const MAX_PER_TAB = 25;

function kindOf(url, mimeType) {
  const type = (mimeType || "").toLowerCase();
  if (type.includes("mpegurl") || /\.m3u8(\?|$)/i.test(url)) return "hls";
  if (type.includes("dash+xml") || /\.mpd(\?|$)/i.test(url)) return "dash";
  if (MEDIA_PATTERN.test(url) || type.startsWith("video/") || type.startsWith("audio/")) {
    return "file";
  }
  return null;
}

async function readTab(tabId) {
  const key = `streams_${tabId}`;
  const stored = await chrome.storage.session.get(key);
  return stored[key] || [];
}

async function writeTab(tabId, streams) {
  await chrome.storage.session.set({ [`streams_${tabId}`]: streams.slice(-MAX_PER_TAB) });
}

async function remember(tabId, entry) {
  if (tabId < 0) return;
  const streams = await readTab(tabId);

  // A manifest supersedes progressive files from the same page: if a site offers both,
  // the manifest is the one with the quality choices.
  if (streams.some((s) => s.url === entry.url)) return;

  streams.push(entry);
  await writeTab(tabId, streams);
  await updateBadge(tabId, streams.length);
  notifyPanel(tabId, streams);
}

async function updateBadge(tabId, count) {
  try {
    await chrome.action.setBadgeText({ tabId, text: count > 0 ? String(count) : "" });
    await chrome.action.setBadgeBackgroundColor({ tabId, color: "#0e7c9b" });
  } catch {
    /* tab closed */
  }
}

function notifyPanel(tabId, streams) {
  chrome.tabs
    .sendMessage(tabId, { type: "sluice-streams", streams })
    .catch(() => {
      /* no content script on this page (chrome://, PDF viewer, etc) */
    });
}

chrome.webRequest.onHeadersReceived.addListener(
  (details) => {
    if (details.tabId < 0) return;
    if (SEGMENT_PATTERN.test(details.url)) return;

    const header = (details.responseHeaders || []).find(
      (h) => h.name.toLowerCase() === "content-type"
    );
    const mimeType = header ? header.value : "";
    const kind = kindOf(details.url, mimeType);
    if (!kind) return;

    const lengthHeader = (details.responseHeaders || []).find(
      (h) => h.name.toLowerCase() === "content-length"
    );
    const size = lengthHeader ? Number(lengthHeader.value) : 0;

    // Tiny "files" are almost always thumbnails or ad bumpers, not the feature.
    if (kind === "file" && size > 0 && size < 200 * 1024) return;

    remember(details.tabId, {
      url: details.url,
      kind,
      size: size || null,
      at: Date.now()
    });
  },
  { urls: ["<all_urls>"] },
  ["responseHeaders"]
);

// Clear a tab's findings when it navigates somewhere else.
chrome.webNavigation?.onCommitted?.addListener(async (details) => {
  if (details.frameId !== 0) return;
  await chrome.storage.session.remove(`streams_${details.tabId}`);
  await updateBadge(details.tabId, 0);
});

chrome.tabs.onRemoved.addListener((tabId) => {
  chrome.storage.session.remove(`streams_${tabId}`).catch(() => {});
});

// A freshly injected content script asks for whatever has been found so far.
chrome.runtime.onMessage.addListener((msg, sender, respond) => {
  if (msg?.type === "sluice-get-streams") {
    const tabId = msg.tabId ?? sender.tab?.id;
    if (tabId === undefined) {
      respond({ streams: [] });
      return false;
    }
    readTab(tabId).then((streams) => respond({ streams }));
    return true;
  }
  return false;
});
