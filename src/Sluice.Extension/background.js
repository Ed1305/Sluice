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

import "./media-detect.js";

const HOST = "com.sluice.bridge";

const DEFAULTS = {
  enabled: true,
  minSizeBytes: 0,
  extensions: [
    "zip", "rar", "7z", "tar", "gz", "bz2", "xz", "iso", "exe", "msi", "appx", "dmg",
    "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "epub",
    "mp3", "flac", "wav", "aac", "m4a", "ogg", "opus",
    "mp4", "mkv", "avi", "mov", "webm", "wmv", "flv", "m4v",
    "jpg", "jpeg", "png", "gif", "webp", "svg", "tiff",
    "apk", "deb", "rpm", "bin", "img"
  ],
  blockedHosts: []
};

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

/** A click on the floating panel: hand the manifest URL to the app, which parses it. */
async function handOverStream({ stream, title, pageUrl }) {
  const message = {
    v: 1,
    action: "media",
    url: stream.url,
    referrer: pageUrl || "",
    userAgent: navigator.userAgent,
    cookies: await cookieHeaderFor(stream.url),
    title: title || "",
    streamKind: stream.kind || "",
    sizeHint: stream.size || null
  };

  const reply = await sendToHost(message);
  if (!reply.ok) {
    await notify("Sluice could not take that video", reply.detail || "Is the app running?");
  }
  return reply;
}

chrome.runtime.onMessage.addListener((msg, _sender, respond) => {
  if (msg && msg.type === "sluice-download-stream") {
    handOverStream(msg).then(respond);
    return true;
  }
  if (msg && msg.type === "ping") {
    sendToHost({ v: 1, action: "add", url: "https://localhost/.sluice-ping" }).then((r) =>
      // The bridge refuses this URL, but a *reply* of any kind proves the host is reachable.
      respond({ reachable: r.detail !== undefined })
    );
    return true;
  }
  if (msg && msg.type === "download") {
    handOver({ url: msg.url, referrer: msg.referrer }).then(respond);
    return true;
  }
  return false;
});
