/**
 * Stream detection.
 *
 * Watches network requests for HLS and DASH manifests and progressive media files, and
 * remembers what each tab, and each frame in it, has offered. The extension does NOT parse
 * manifests: it forwards the URL and the app does the parsing, so there is one tested implementation and the DRM
 * check cannot be sidestepped by editing page script.
 */

import "./overlay-core.js";

const core = globalThis.SluiceCore;
const MAX_PER_TAB = 40;

/** The stored entry for a URL in a tab, with the request headers it was fetched with. */
export async function findStream(tabId, url) {
  if (typeof tabId !== "number" || !url) return null;
  const target = core.normaliseUrl(url);
  const streams = await readTab(tabId);
  return streams.find((s) => s.url === target || s.url === url) || null;
}

async function readTab(tabId) {
  const key = `streams_${tabId}`;
  const stored = await chrome.storage.session.get(key);
  return stored[key] || [];
}

async function writeTab(tabId, streams) {
  await chrome.storage.session.set({ [`streams_${tabId}`]: streams.slice(-MAX_PER_TAB) });
}

// Responses arrive in bursts. Each tab's list is read, changed and written back in turn,
// so two answers landing together cannot overwrite each other's entry.
const queues = new Map();

function remember(tabId, entry) {
  if (tabId < 0) return Promise.resolve();
  const previous = queues.get(tabId) || Promise.resolve();
  const next = previous.then(() => rememberNow(tabId, entry)).catch(() => {});
  queues.set(tabId, next);
  next.then(() => {
    if (queues.get(tabId) === next) queues.delete(tabId);
  });
  return next;
}

async function rememberNow(tabId, entry) {
  const streams = await readTab(tabId);

  // The same file is fetched again on every seek; one entry is enough. A later answer
  // may carry the size an earlier one lacked.
  const existing = streams.find((s) => s.url === entry.url);
  if (existing) {
    let changed = false;
    if (!existing.size && entry.size) {
      existing.size = entry.size;
      changed = true;
    }
    // Keep the newest headers: signed cookies and tokens get refreshed while a video plays.
    if (entry.request) {
      existing.request = entry.request;
      changed = true;
    }
    if (changed) await writeTab(tabId, streams);
    return;
  }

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
    .sendMessage(tabId, { type: "sluice-streams", streams: streams.map(core.publicEntry) })
    .catch(() => {
      /* no content script on this page (chrome://, PDF viewer, etc) */
    });
}

// What the browser sent for each in-flight request, held until its answer shows whether it
// was a video. The player's own Referer, Origin, cookies and auth headers are what many
// hosts check, and the app replays them when it fetches the stream itself.
const sent = new Map();
const MAX_PENDING = 400;

chrome.webRequest.onSendHeaders.addListener(
  (details) => {
    if (details.tabId < 0) return;
    sent.set(details.requestId, core.replayableHeaders(details.requestHeaders));
    if (sent.size > MAX_PENDING) sent.delete(sent.keys().next().value);
  },
  { urls: ["<all_urls>"], types: ["xmlhttprequest", "media", "other"] },
  ["requestHeaders", "extraHeaders"]
);

const forget = (details) => sent.delete(details.requestId);
chrome.webRequest.onCompleted.addListener(forget, { urls: ["<all_urls>"] });
chrome.webRequest.onErrorOccurred.addListener(forget, { urls: ["<all_urls>"] });

chrome.webRequest.onHeadersReceived.addListener(
  (details) => {
    if (details.tabId < 0) return;
    const request = sent.get(details.requestId);
    const found = core.streamFromResponse({
      url: details.url,
      headers: details.responseHeaders,
      statusCode: details.statusCode
    });
    if (!found) return;

    // frameId lets the button over a video inside an iframe offer that frame's stream
    // rather than whatever else the page happened to load.
    remember(details.tabId, {
      ...found,
      frameId: details.frameId ?? 0,
      at: Date.now(),
      // Kept in session storage, which page content scripts cannot read, and never sent
      // to them: see publicEntry.
      request: request || null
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
    // A page may only ask about its own tab; the popup (no tab) names the active one.
    const tabId = sender.tab ? sender.tab.id : msg.tabId;
    if (tabId === undefined) {
      respond({ streams: [] });
      return false;
    }
    // frameId tells the asking frame which entries are its own.
    readTab(tabId).then((streams) =>
      respond({ streams: streams.map(core.publicEntry), frameId: sender.frameId ?? 0 }));
    return true;
  }
  return false;
});
