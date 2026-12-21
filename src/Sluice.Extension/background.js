/**
 * Sluice browser integration.
 *
 * Intercepts downloads the user's rules say Sluice should handle, cancels the browser's
 * own transfer, and forwards the URL to the native host.
 *
 * MV3 note: the service worker is evicted aggressively, so nothing is kept in a module
 * variable that matters across events, and the native-messaging port is opened per message
 * rather than held open. Holding the port is the usual reason these extensions "stop
 * working after a while".
 */

import { findStream } from "./media-detect.js";

const HOST = "com.sluice.bridge";

// Shared with the options page, so both agree on what "not set yet" means.
import { DEFAULTS } from "./defaults.js";

async function settings() {
  const stored = await chrome.storage.sync.get(DEFAULTS);
  return { ...DEFAULTS, ...stored };
}

function extensionOf(url, filename) {
  const name = filename || url.split("?")[0].split("#")[0];
  const dot = name.lastIndexOf(".");
  return dot >= 0 ? name.slice(dot + 1).toLowerCase() : "";
}

function hostOf(url) {
  try {
    return new URL(url).hostname;
  } catch {
    return "";
  }
}

/** Send one message on a fresh port and resolve with the host's reply. */
function sendToHost(message) {
  return new Promise((resolve) => {
    try {
      chrome.runtime.sendNativeMessage(HOST, message, (reply) => {
        if (chrome.runtime.lastError) {
          resolve({ ok: false, detail: chrome.runtime.lastError.message });
        } else {
          resolve(reply || { ok: false, detail: "no reply" });
        }
      });
    } catch (err) {
      resolve({ ok: false, detail: String(err) });
    }
  });
}

async function cookieHeaderFor(url) {
  try {
    const jar = await chrome.cookies.getAll({ url });
    return jar.map((c) => `${c.name}=${c.value}`).join("; ");
  } catch {
    return "";
  }
}

async function handOver({ url, filename, referrer, sizeHint }) {
  if (!/^https?:/i.test(url)) return { ok: false, detail: "not http(s)" };

  const message = {
    v: 1,
    action: "add",
    url,
    referrer: referrer || "",
    userAgent: navigator.userAgent,
    cookies: await cookieHeaderFor(url),
    fileName: filename || "",
    sizeHint: typeof sizeHint === "number" && sizeHint > 0 ? sizeHint : null
  };

  const reply = await sendToHost(message);
  if (!reply.ok) {
    await notify("Sluice could not take that download", reply.detail || "Is the app installed?");
  }
  return reply;
}

async function notify(title, message) {
  // No notifications permission on purpose: a badge is enough and keeps the
  // permission list short, which matters for a review on the store.
  try {
    await chrome.action.setBadgeText({ text: "!" });
    await chrome.action.setTitle({ title: `${title}\n${message}` });
    setTimeout(() => chrome.action.setBadgeText({ text: "" }), 6000);
  } catch {
    /* the worker may already be going away */
  }
}

/* --- download interception ------------------------------------------------ */

chrome.downloads.onDeterminingFilename.addListener((item, suggest) => {
  (async () => {
    const config = await settings();

    if (!config.enabled) return suggest();
    if (config.blockedHosts.some((h) => h && hostOf(item.url).includes(h))) return suggest();

    const ext = extensionOf(item.url, item.filename);
    if (config.extensions.length && !config.extensions.includes(ext)) return suggest();
    if (config.minSizeBytes > 0 && item.fileSize > 0 && item.fileSize < config.minSizeBytes) {
      return suggest();
    }

    const reply = await handOver({
      url: item.url,
      filename: item.filename,
      referrer: item.referrer,
      sizeHint: item.fileSize
    });

    if (reply.ok) {
      // Only cancel once Sluice has actually accepted it. Cancelling first and failing
      // afterwards would lose the user's download entirely.
      try {
        await chrome.downloads.cancel(item.id);
        await chrome.downloads.erase({ id: item.id });
      } catch {
        /* already finished or gone */
      }
    } else {
      suggest();
    }
  })();

  return true; // async suggest
});

/* --- context menu --------------------------------------------------------- */

chrome.runtime.onInstalled.addListener(() => {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: "sluice-link",
      title: "Download with Sluice",
      contexts: ["link"]
    });
    chrome.contextMenus.create({
      id: "sluice-media",
      title: "Download this with Sluice",
      contexts: ["image", "video", "audio"]
    });
  });
});

chrome.contextMenus.onClicked.addListener((info, tab) => {
  const url = info.linkUrl || info.srcUrl;
  if (!url) return;
  handOver({ url, referrer: tab && tab.url ? tab.url : info.pageUrl });
});

/* --- popup / options messaging -------------------------------------------- */

/**
 * A click on the floating "Download this video" button, or on a video in the popup.
 *
 * A manifest (HLS/DASH) goes over as "media": the app reads it and offers the qualities it
 * carries, and refuses DRM-protected ones. A plain video file goes over as an ordinary "add",
 * named after the page's title. Both carry the headers and cookies the browser sent for that
 * URL, so the app's requests look like the player's.
 */
async function handOverStream({ stream, title, pageUrl, tabId: msgTabId }, sender) {
  if (!stream || !/^https?:/i.test(stream.url || "")) {
    return { ok: false, detail: "That video has no web address Sluice can download." };
  }

  // A player inside an iframe only knows the iframe's own title ("Embedded video" and the
  // like); the tab's title is what the user would call the video.
  const fromSubframe = sender && typeof sender.frameId === "number" && sender.frameId !== 0;
  const name = (fromSubframe && sender.tab?.title) || title || sender?.tab?.title || "";

  // Ask the way the page's player asked: its Referer, Origin, User-Agent, cookies and any
  // auth headers, as the browser sent them for this URL. Without them many hosts answer
  // 403 or 404 to Sluice. The popup has no tab of its own, so it names the tab it shows.
  const tabId = sender?.tab?.id ?? (typeof msgTabId === "number" ? msgTabId : undefined);
  const seen = await findStream(tabId, stream.url);
  const sentHeaders = seen?.request?.headers || {};
  const sentHeader = (wanted) => {
    const key = Object.keys(sentHeaders).find((k) => k.toLowerCase() === wanted);
    return key ? sentHeaders[key] : "";
  };
  const referrer = sentHeader("referer") || pageUrl || sender?.url || sender?.tab?.url || "";
  const userAgent = sentHeader("user-agent") || navigator.userAgent;
  const cookies = seen?.request?.cookie || (await cookieHeaderFor(stream.url));
  const headers = Object.keys(sentHeaders).length ? sentHeaders : undefined;

  if (stream.kind === "file") {
    const reply = await sendToHost({
      v: 1,
      action: "add",
      url: stream.url,
      referrer,
      userAgent,
      cookies,
      headers,
      fileName: globalThis.SluiceCore.fileNameFor(name, stream.url),
      title: name,
      sizeHint: typeof stream.size === "number" && stream.size > 0 ? stream.size : null
    });
    if (!reply.ok) await notify("Sluice could not take that video", reply.detail || "Is the app installed?");
    return reply;
  }

  const message = {
    v: 1,
    action: "media",
    url: stream.url,
    referrer,
    userAgent,
    cookies,
    headers,
    title: name,
    streamKind: stream.kind || "",
    // The other playlists the same player loaded, so Sluice can find the picture when the
    // one picked here turns out to carry only the sound.
    companions: Array.isArray(stream.companions)
      ? [...new Set(stream.companions.filter((u) => /^https?:\/\//i.test(u || "")))].slice(0, 16)
      : undefined,
    sizeHint: stream.size || null
  };

  const reply = await sendToHost(message);
  if (!reply.ok) {
    await notify("Sluice could not take that video", reply.detail || "Is the app running?");
  }
  return reply;
}

chrome.runtime.onMessage.addListener((msg, sender, respond) => {
  if (msg && msg.type === "sluice-download-stream") {
    handOverStream(msg, sender).then(respond);
    return true;
  }
  if (msg && msg.type === "ping") {
    // The bridge answers "ping" itself and never relays it, so checking reachability
    // cannot add a download or launch the app. sendToHost reports a missing host as
    // ok: false, so only a real answer counts.
    sendToHost({ v: 1, action: "ping" }).then((r) => respond({ reachable: r.ok === true }));
    return true;
  }
  if (msg && msg.type === "download") {
    handOver({ url: msg.url, referrer: msg.referrer }).then(respond);
    return true;
  }
  return false;
});
