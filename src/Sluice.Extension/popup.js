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
