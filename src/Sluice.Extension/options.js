// The same defaults the background worker uses. A separate, empty list here showed a blank
// "file types" box, and saving it meant "take over everything".
import { DEFAULTS } from "./defaults.js";

const $ = (id) => document.getElementById(id);

async function load() {
  const config = { ...DEFAULTS, ...(await chrome.storage.sync.get(DEFAULTS)) };
  $("enabled").checked = config.enabled;
  $("extensions").value = (config.extensions || []).join(", ");
  $("minSize").value = Math.round((config.minSizeBytes || 0) / 1024);
  $("blocked").value = (config.blockedHosts || []).join("\n");
  $("overlayEnabled").checked = config.overlayEnabled !== false;
  $("overlayHidden").value = (config.overlayHiddenHosts || []).join("\n");
}

const lines = (text) => text.split(/\n+/).map((s) => s.trim()).filter(Boolean);

function parseList(text) {
  return text
    .split(/[\s,]+/)
    .map((s) => s.trim().replace(/^\./, "").toLowerCase())
    .filter(Boolean);
}

$("save").addEventListener("click", async () => {
  await chrome.storage.sync.set({
    enabled: $("enabled").checked,
    extensions: parseList($("extensions").value),
    minSizeBytes: Math.max(0, Number($("minSize").value) || 0) * 1024,
    blockedHosts: lines($("blocked").value),
    overlayEnabled: $("overlayEnabled").checked,
    overlayHiddenHosts: lines($("overlayHidden").value)
  });
  const saved = $("saved");
  saved.classList.add("show");
  setTimeout(() => saved.classList.remove("show"), 1400);
});

load();
