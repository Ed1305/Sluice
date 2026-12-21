const enabled = document.getElementById("enabled");
const status = document.getElementById("status");

chrome.storage.sync.get({ enabled: true }).then((c) => {
  enabled.checked = c.enabled;
});

enabled.addEventListener("change", () =>
  chrome.storage.sync.set({ enabled: enabled.checked })
);

document.getElementById("options").addEventListener("click", (e) => {
  e.preventDefault();
  chrome.runtime.openOptionsPage();
});

chrome.runtime.sendMessage({ type: "ping" }, (reply) => {
  status.textContent =
    reply && reply.reachable
      ? "Connected to the Sluice app."
      : "Sluice app not reachable — is it installed?";
});

// The same videos the floating button offers, for players it cannot sit on (a <canvas>
// player, or a video in a frame the page hides).
(async () => {
  const core = globalThis.SluiceCore;
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  if (!tab || tab.id === undefined) return;
  const reply = await chrome.runtime.sendMessage({ type: "sluice-get-streams", tabId: tab.id });
  const list = core.candidatesFor({ src: "", frameStreams: [], tabStreams: reply?.streams || [] });
  const ul = document.getElementById("videos");
  document.getElementById("none").style.display = list.length ? "none" : "";

  for (const stream of list.slice(0, 10)) {
    const li = document.createElement("li");
    const what = document.createElement("span");
    what.className = "what";
    what.textContent = core.describe(stream);
    what.title = stream.url;
    const go = document.createElement("button");
    go.textContent = "Download";
    go.addEventListener("click", async () => {
      go.disabled = true;
      go.textContent = "Sending\u2026";
      const r = await chrome.runtime.sendMessage({
        type: "sluice-download-stream",
        stream,
        title: tab.title || "",
        pageUrl: tab.url || "",
        tabId: tab.id
      });
      go.textContent = r && r.ok ? "Sent" : "Failed";
    });
    li.append(what, go);
    ul.appendChild(li);
  }
})();
