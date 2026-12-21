/**
 * The video download panel.
 *
 * A floating button that appears over a player once a stream has been detected on the page.
 * Everything lives inside a shadow root so no page stylesheet can reach in and break it,
 * and nothing of the page's CSS leaks out into the panel.
 */

(() => {
  if (window.__sluicePanelLoaded) return;
  window.__sluicePanelLoaded = true;

  let streams = [];
  let host = null;
  let root = null;
  let expanded = false;
  let anchorVideo = null;

  const CSS = `
    :host { all: initial; }
    .wrap {
      position: absolute; z-index: 2147483000;
      font: 13px/1.4 "Segoe UI", system-ui, -apple-system, sans-serif;
      color: #e6edf0;
    }
    .pill {
      display: inline-flex; align-items: center; gap: 7px;
      background: rgba(14,24,27,.92); border: 1px solid rgba(255,255,255,.14);
      border-radius: 7px; padding: 7px 11px; cursor: pointer;
      box-shadow: 0 4px 16px rgba(0,0,0,.45);
      backdrop-filter: blur(6px); user-select: none;
      transition: background .12s ease, transform .12s ease;
    }
    .pill:hover { background: rgba(19,152,190,.95); transform: translateY(-1px); }
    .pill svg { display: block; }
    .count {
      background: rgba(255,255,255,.18); border-radius: 10px;
      padding: 1px 6px; font-size: 11px;
    }
    .menu {
      margin-top: 6px; min-width: 260px; max-width: 360px;
      background: rgba(14,24,27,.97); border: 1px solid rgba(255,255,255,.14);
      border-radius: 8px; box-shadow: 0 8px 28px rgba(0,0,0,.5); overflow: hidden;
    }
    .menu header {
      padding: 9px 12px; font-size: 11px; letter-spacing: .04em;
      text-transform: uppercase; color: #93a4ad;
      border-bottom: 1px solid rgba(255,255,255,.08);
    }
    .item {
      display: flex; justify-content: space-between; align-items: center; gap: 10px;
      padding: 9px 12px; cursor: pointer; border-bottom: 1px solid rgba(255,255,255,.05);
    }
    .item:last-child { border-bottom: 0; }
    .item:hover { background: rgba(19,152,190,.28); }
    .item .name { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    .item .tag {
      font-size: 10px; text-transform: uppercase; letter-spacing: .05em;
      color: #0e181b; background: #48c8e8; border-radius: 3px; padding: 2px 5px;
      flex: 0 0 auto; font-weight: 700;
    }
    .item .tag.file { background: #93a4ad; }
    .hint { padding: 9px 12px; color: #93a4ad; font-size: 11px; }
    .hide {
      padding: 8px 12px; color: #93a4ad; cursor: pointer; font-size: 11px;
      border-top: 1px solid rgba(255,255,255,.08);
    }
    .hide:hover { color: #e6edf0; }
  `;

  const ICON = `<svg width="15" height="15" viewBox="0 0 24 24" fill="none"
      stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round">
      <path d="M12 3v12"/><path d="m7 11 5 5 5-5"/><path d="M4 21h16"/></svg>`;

  function ensureHost() {
    if (host) return;
    host = document.createElement("div");
    host.setAttribute("data-sluice", "");
    host.style.cssText = "position:absolute;top:0;left:0;width:0;height:0;";
    root = host.attachShadow({ mode: "closed" });
    const style = document.createElement("style");
    style.textContent = CSS;
    root.appendChild(style);
    const wrap = document.createElement("div");
    wrap.className = "wrap";
    root.appendChild(wrap);
    document.documentElement.appendChild(host);
  }

  /** The biggest <video> on the page is almost always the one the user is watching. */
  function findPlayer() {
    const videos = [...document.querySelectorAll("video")]
      .map((v) => ({ el: v, rect: v.getBoundingClientRect() }))
      .filter((v) => v.rect.width > 160 && v.rect.height > 90)
      .sort((a, b) => b.rect.width * b.rect.height - a.rect.width * a.rect.height);
    return videos.length ? videos[0] : null;
  }

  function label(stream) {
    if (stream.kind === "hls") return "HLS";
    if (stream.kind === "dash") return "DASH";
    return "FILE";
  }

  function friendlyName(stream) {
    try {
      const path = new URL(stream.url).pathname.split("/").filter(Boolean);
      return decodeURIComponent(path[path.length - 1] || stream.url).slice(0, 70);
    } catch {
      return stream.url.slice(0, 70);
    }
  }

  function render() {
    if (!streams.length) {
      if (host) host.style.display = "none";
      return;
    }
    ensureHost();
    host.style.display = "";

    const wrap = root.querySelector(".wrap");
    wrap.innerHTML = "";

    const pill = document.createElement("div");
    pill.className = "pill";
    pill.innerHTML = `${ICON}<span>Download video</span>` +
      (streams.length > 1 ? `<span class="count">${streams.length}</span>` : "");
    pill.addEventListener("click", (e) => {
      e.stopPropagation();
      if (streams.length === 1) {
        send(streams[0]);
      } else {
        expanded = !expanded;
        render();
      }
    });
    wrap.appendChild(pill);

    if (expanded && streams.length > 1) {
      const menu = document.createElement("div");
      menu.className = "menu";
      menu.innerHTML = `<header>${streams.length} streams found</header>`;

      for (const stream of [...streams].reverse()) {
        const item = document.createElement("div");
        item.className = "item";
        item.innerHTML =
          `<span class="name">${escapeHtml(friendlyName(stream))}</span>` +
          `<span class="tag ${stream.kind === "file" ? "file" : ""}">${label(stream)}</span>`;
        item.addEventListener("click", (e) => {
          e.stopPropagation();
          send(stream);
        });
        menu.appendChild(item);
      }

      const hint = document.createElement("div");
      hint.className = "hint";
      hint.textContent = "Sluice picks the quality after reading the manifest.";
      menu.appendChild(hint);

      const hide = document.createElement("div");
      hide.className = "hide";
      hide.textContent = "Hide on this page";
      hide.addEventListener("click", (e) => {
        e.stopPropagation();
        streams = [];
        render();
      });
      menu.appendChild(hide);

      wrap.appendChild(menu);
    }

    position();
  }

  function escapeHtml(text) {
    const div = document.createElement("div");
    div.textContent = text;
    return div.innerHTML;
  }

  function position() {
    if (!host) return;
    const wrap = root.querySelector(".wrap");
    const player = findPlayer();
    anchorVideo = player ? player.el : null;

    if (player) {
      const r = player.rect;
      wrap.style.top = `${window.scrollY + r.top + 12}px`;
      wrap.style.left = `${window.scrollX + r.left + 12}px`;
      wrap.style.right = "auto";
    } else {
      // No player on the page, but a stream was still seen: park it out of the way.
      wrap.style.top = `${window.scrollY + 14}px`;
      wrap.style.left = `${window.scrollX + document.documentElement.clientWidth - 190}px`;
    }
  }

  function send(stream) {
    expanded = false;
    render();
    chrome.runtime.sendMessage({
      type: "sluice-download-stream",
      stream,
      title: document.title,
      pageUrl: location.href
    });

    const pill = root?.querySelector(".pill span");
    if (pill) {
      const original = pill.textContent;
      pill.textContent = "Sent to Sluice";
      setTimeout(() => {
        if (pill.isConnected) pill.textContent = original;
      }, 2200);
    }
  }

  chrome.runtime.onMessage.addListener((msg) => {
    if (msg?.type === "sluice-streams") {
      streams = msg.streams || [];
      render();
    }
  });

  chrome.runtime
    .sendMessage({ type: "sluice-get-streams" })
    .then((reply) => {
      streams = reply?.streams || [];
      render();
    })
    .catch(() => {});

  addEventListener("scroll", position, { passive: true });
  addEventListener("resize", position, { passive: true });
  document.addEventListener("click", () => {
    if (expanded) { expanded = false; render(); }
  });

  // Players resize when they go fullscreen or the layout settles.
  setInterval(() => { if (streams.length) position(); }, 1200);
})();
