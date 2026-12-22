/**
 * The floating "Download this video" button.
 *
 * Runs in every frame of every page (iframes included, so embedded players get their own
 * button), finds each <video> on the page, in open and closed shadow roots too, and keeps
 * finding them as the page adds more. When the user hovers a video, or it starts playing,
 * a button appears at its top-right corner. One click hands the video to Sluice:
 *
 *   - a video playing a plain file URL goes over as that file;
 *   - a streaming player (blob:/MediaSource) goes over as the HLS or DASH manifest the
 *     network watcher saw this frame load, and the app offers the qualities it carries;
 *   - a DRM-protected player (Netflix and the like) shows "Protected video" instead, because
 *     those streams cannot be downloaded.
 *
 * The UI lives in a closed shadow root inside a top-layer popover, so page CSS cannot reach
 * it, page z-index cannot bury it, and it still shows when a player goes fullscreen.
 */
(() => {
  if (window.__sluiceOverlayLoaded) return;
  window.__sluiceOverlayLoaded = true;

  const core = globalThis.SluiceCore;
  if (!core) return;

  const SHOW_AFTER_PLAY_MS = 4000;
  const SETTINGS_DEFAULTS = { overlayEnabled: true, overlayHiddenHosts: [] };

  /** video element -> its state and its button */
  const tracked = new Map();
  let streams = [];
  let myFrameId = null;
  let settings = { ...SETTINGS_DEFAULTS };
  let pointer = { x: -1, y: -1 };
  let host = null;
  let layer = null;
  let framePending = false;
  let alive = true;

  /* --- where am I ---------------------------------------------------------- */

  function siteHosts() {
    const hosts = [location.hostname];
    try {
      // An embedded player should obey "hide on this site" for the page it is on.
      const origins = location.ancestorOrigins;
      if (origins && origins.length) hosts.push(new URL(origins[origins.length - 1]).hostname);
    } catch {
      /* not available */
    }
    return hosts.filter(Boolean);
  }

  function topHost() {
    const hosts = siteHosts();
    return hosts[hosts.length - 1] || location.hostname;
  }

  function hiddenHere() {
    return !settings.overlayEnabled ||
      siteHosts().some((h) => core.hostMatches(h, settings.overlayHiddenHosts));
  }

  /* --- the layer ----------------------------------------------------------- */

  const CSS = `
    :host { all: initial; }
    .layer { position: fixed; inset: 0; pointer-events: none; }
    .btn {
      position: fixed; display: none; pointer-events: auto;
      font: 600 13px/1 "Segoe UI", system-ui, -apple-system, sans-serif;
      color: #f2f7f9; letter-spacing: .01em;
      filter: drop-shadow(0 3px 10px rgba(0,0,0,.45));
    }
    .btn.show { display: block; }
    .pill {
      display: inline-flex; align-items: stretch; overflow: hidden;
      border-radius: 7px; border: 1px solid rgba(255,255,255,.16);
      background: rgba(12,22,26,.9); backdrop-filter: blur(6px);
    }
    .main {
      display: inline-flex; align-items: center; gap: 8px;
      padding: 8px 12px; cursor: pointer; user-select: none; white-space: nowrap;
      transition: background .12s ease;
    }
    .main:hover { background: #0e7c9b; }
    .main svg { display: block; flex: 0 0 auto; }
    .close {
      display: inline-flex; align-items: center; padding: 0 9px; cursor: pointer;
      color: rgba(242,247,249,.6); border-left: 1px solid rgba(255,255,255,.12);
      font-size: 15px; font-weight: 400;
    }
    .close:hover { color: #fff; background: rgba(255,255,255,.12); }
    .btn.drm .main { cursor: help; }
    .btn.drm .main:hover { background: #5a3d12; }
    .btn.ok .main { background: #1f7a4a; }
    .menu {
      position: absolute; right: 0; top: calc(100% + 6px);
      width: 300px; max-width: 80vw; overflow: hidden;
      background: rgba(12,22,26,.97); border: 1px solid rgba(255,255,255,.14);
      border-radius: 8px; box-shadow: 0 10px 30px rgba(0,0,0,.5);
      font: 400 13px/1.4 "Segoe UI", system-ui, -apple-system, sans-serif;
    }
    .menu header {
      padding: 9px 12px; font-size: 11px; letter-spacing: .05em; text-transform: uppercase;
      color: #93a4ad; border-bottom: 1px solid rgba(255,255,255,.08);
    }
    .item {
      display: block; padding: 9px 12px; cursor: pointer;
      border-bottom: 1px solid rgba(255,255,255,.06);
    }
    .item:hover { background: rgba(14,124,155,.45); }
    .item .what { display: block; color: #f2f7f9; }
    .item .from {
      display: block; color: #93a4ad; font-size: 11px; margin-top: 2px;
      overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
    }
    .note { padding: 10px 12px; color: #d6e0e4; }
    .note small { display: block; color: #93a4ad; margin-top: 4px; font-size: 11px; }
    .foot {
      padding: 8px 12px; color: #93a4ad; cursor: pointer; font-size: 11px;
      border-top: 1px solid rgba(255,255,255,.08);
    }
    .foot:hover { color: #f2f7f9; }
  `;

  const ICON_DOWN = `<svg width="15" height="15" viewBox="0 0 24 24" fill="none"
    stroke="currentColor" stroke-width="2.3" stroke-linecap="round" stroke-linejoin="round"
    aria-hidden="true"><path d="M12 3v12"/><path d="m7 11 5 5 5-5"/><path d="M4 21h16"/></svg>`;
  const ICON_LOCK = `<svg width="15" height="15" viewBox="0 0 24 24" fill="none"
    stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"
    aria-hidden="true"><rect x="5" y="11" width="14" height="10" rx="2"/>
    <path d="M8 11V7a4 4 0 0 1 8 0v4"/></svg>`;
  const ICON_TICK = `<svg width="15" height="15" viewBox="0 0 24 24" fill="none"
    stroke="currentColor" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round"
    aria-hidden="true"><path d="m5 12 5 5 9-10"/></svg>`;

  function force(el, styles) {
    for (const [name, value] of Object.entries(styles)) el.style.setProperty(name, value, "important");
  }

  function ensureLayer() {
    if (host && host.isConnected) return;
    if (!host) {
      host = document.createElement("sluice-video-button");
      force(host, {
        position: "fixed", inset: "0", width: "100vw", height: "100vh",
        margin: "0", padding: "0", border: "0", background: "transparent",
        overflow: "visible", "pointer-events": "none", "z-index": "2147483647",
        display: "block", "max-width": "none", "max-height": "none", color: "inherit"
      });
      const root = host.attachShadow({ mode: "closed" });
      const style = document.createElement("style");
      style.textContent = CSS;
      root.appendChild(style);
      layer = document.createElement("div");
      layer.className = "layer";
      root.appendChild(layer);
      for (const state of tracked.values()) layer.appendChild(state.ui.btn);
    }
    (document.body || document.documentElement).appendChild(host);
    raise();
  }

  /**
   * Put the layer into the browser's top layer, above everything the page draws, a
   * fullscreen player included. Shown again after each fullscreen change so it sits above
   * the element that just went fullscreen.
   */
  function raise() {
    if (!host || typeof host.showPopover !== "function") return;
    try {
      if (!host.hasAttribute("popover")) host.setAttribute("popover", "manual");
      if (host.matches(":popover-open")) host.hidePopover();
      host.showPopover();
    } catch {
      /* fixed position with the highest z-index still works outside fullscreen */
    }
  }

  /* --- finding videos ------------------------------------------------------- */

  function shadowOf(el) {
    if (el.shadowRoot) return el.shadowRoot;
    // Closed shadow roots are visible to extensions only. Custom elements are where
    // players hide their <video>, so only those are asked.
    if (el.localName.includes("-") && chrome.dom?.openOrClosedShadowRoot) {
      try {
        return chrome.dom.openOrClosedShadowRoot(el);
      } catch {
        return null;
      }
    }
    return null;
  }

  const observedRoots = new WeakSet();

  function collect(root, out, depth) {
    for (const v of root.querySelectorAll("video")) out.add(v);
    if (depth > 8) return;
    const walker = document.createTreeWalker(root, NodeFilter.SHOW_ELEMENT);
    for (let n = walker.nextNode(); n; n = walker.nextNode()) {
      if (n === host) continue;
      const shadow = shadowOf(n);
      if (shadow) {
        watch(shadow);
        collect(shadow, out, depth + 1);
      }
    }
  }

  let scanTimer = 0;
  function scanSoon() {
    if (scanTimer) return;
    scanTimer = setTimeout(() => {
      scanTimer = 0;
      scan();
    }, 350);
  }

  function watch(root) {
    if (observedRoots.has(root)) return;
    observedRoots.add(root);
    new MutationObserver((records) => {
      for (const r of records) {
        if (r.addedNodes.length || r.removedNodes.length) {
          scanSoon();
          return;
        }
      }
    }).observe(root, { childList: true, subtree: true });
  }

  function scan() {
    if (!alive) return;
    const found = new Set();
    collect(document, found, 0);
    for (const v of found) if (!tracked.has(v)) track(v);
    for (const v of [...tracked.keys()]) if (!v.isConnected) untrack(v);
    schedule();
  }

  /* --- one video ------------------------------------------------------------ */

  function track(video) {
    const btn = document.createElement("div");
    btn.className = "btn";
    btn.setAttribute("role", "group");
    const pill = document.createElement("div");
    pill.className = "pill";
    const main = document.createElement("div");
    main.className = "main";
    main.setAttribute("role", "button");
    main.tabIndex = 0;
    const close = document.createElement("div");
    close.className = "close";
    close.setAttribute("role", "button");
    close.title = "Hide for this video";
    close.textContent = "\u00d7";
    pill.append(main, close);
    btn.append(pill);

    const state = {
      video,
      ui: { btn, main, close, menu: null },
      playedAt: 0,
      drm: false,
      dismissed: false,
      hover: false,
      menuOpen: false,
      busy: false,
      flash: null
    };
    tracked.set(video, state);

    const onPlay = () => {
      state.playedAt = Date.now();
      schedule();
    };
    const onEncrypted = () => {
      state.drm = true;
      paint(state);
    };
    const onSourceChange = () => {
      state.drm = false;
      state.flash = null;
      closeMenu(state);
      paint(state);
    };
    video.addEventListener("play", onPlay);
    video.addEventListener("playing", onPlay);
    video.addEventListener("seeked", onPlay);
    video.addEventListener("encrypted", onEncrypted);
    video.addEventListener("emptied", onSourceChange);
    state.detach = () => {
      video.removeEventListener("play", onPlay);
      video.removeEventListener("playing", onPlay);
      video.removeEventListener("seeked", onPlay);
      video.removeEventListener("encrypted", onEncrypted);
      video.removeEventListener("emptied", onSourceChange);
    };
    if (!video.paused) state.playedAt = Date.now();

    const activate = (e) => {
      e.preventDefault();
      e.stopPropagation();
      onButton(state);
    };
    main.addEventListener("click", activate);
    main.addEventListener("keydown", (e) => {
      if (e.key === "Enter" || e.key === " ") activate(e);
    });
    close.addEventListener("click", (e) => {
      e.preventDefault();
      e.stopPropagation();
      state.dismissed = true;
      closeMenu(state);
      schedule();
    });
    // Clicks on the button must not reach the player underneath (play/pause toggles).
    for (const type of ["mousedown", "mouseup", "pointerdown", "pointerup", "dblclick"]) {
      btn.addEventListener(type, (e) => e.stopPropagation());
    }

    paint(state);
    if (layer) layer.appendChild(btn);
  }

  function untrack(video) {
    const state = tracked.get(video);
    if (!state) return;
    state.detach();
    state.ui.btn.remove();
    tracked.delete(video);
  }

  function sourceOf(video) {
    if (video.currentSrc) return video.currentSrc;
    if (video.src) return video.src;
    const source = video.querySelector("source[src]");
    return source ? source.src : "";
  }

  function isProtected(state) {
    // mediaKeys is set when the page has started a DRM session (EME) on this player.
    return state.drm || !!state.video.mediaKeys;
  }

  function candidates(state) {
    const others = [];
    for (const other of tracked.values()) {
      if (other !== state) others.push(sourceOf(other.video));
    }
    return core.candidatesFor({
      src: sourceOf(state.video),
      frameStreams: streams.filter((s) => (s.frameId ?? 0) === myFrameId),
      tabStreams: streams,
      exclude: others
    });
  }

  /** Draw the button's label for its current state. */
  function paint(state) {
    const { btn, main } = state.ui;
    const drm = isProtected(state);
    btn.classList.toggle("drm", drm);
    btn.classList.toggle("ok", state.flash === "ok");

    let icon = ICON_DOWN;
    let text = "Download this video";
    if (drm) {
      icon = ICON_LOCK;
      text = "Protected video";
    } else if (state.busy) {
      text = "Sending to Sluice\u2026";
    } else if (state.flash === "ok") {
      icon = ICON_TICK;
      text = "Sent to Sluice";
    }
    const key = icon + text;
    if (main.dataset.key !== key) {
      main.dataset.key = key;
      main.innerHTML = icon;
      const span = document.createElement("span");
      span.textContent = text;
      main.appendChild(span);
    }
  }

  /* --- clicking ------------------------------------------------------------- */

  function onButton(state) {
    if (state.busy) return;
    if (state.menuOpen) {
      closeMenu(state);
      return;
    }
    closeAllMenus();

    if (isProtected(state)) {
      openNote(state,
        "This video is protected with DRM copy protection, so Sluice can't download it.",
        "Sites like Netflix, Disney+ and Prime Video lock their videos this way.");
      return;
    }

    const list = candidates(state);
    if (list.length === 0 && siteHosts().some((h) => core.hostMatches(h, ["youtube.com", "youtube-nocookie.com"]))) {
      // Waiting will not help here, so don't tell the user to wait.
      openNote(state,
        "Sluice can't download YouTube videos yet.",
        "YouTube sends picture and sound in separate signed pieces with no playlist file to hand over.");
      return;
    }
    if (list.length === 0) {
      openNote(state,
        "Sluice hasn't found this video's stream yet.",
        "Let it play for a few seconds, then click again.");
      return;
    }
    if (list.length === 1) {
      send(state, list[0]);
      return;
    }
    openChoices(state, list);
  }

  function friendlyName(stream) {
    try {
      const u = new URL(stream.url);
      const parts = u.pathname.split("/").filter(Boolean);
      return `${u.hostname} \u203a ${decodeURIComponent(parts[parts.length - 1] || "")}`.slice(0, 90);
    } catch {
      return String(stream.url).slice(0, 90);
    }
  }

  function menuShell(state, heading) {
    closeMenu(state);
    const menu = document.createElement("div");
    menu.className = "menu";
    if (heading) {
      const h = document.createElement("header");
      h.textContent = heading;
      menu.appendChild(h);
    }
    menu.addEventListener("click", (e) => e.stopPropagation());
    state.ui.menu = menu;
    state.ui.btn.appendChild(menu);
    state.menuOpen = true;
    return menu;
  }

  function addHideSite(menu, state) {
    const foot = document.createElement("div");
    foot.className = "foot";
    foot.setAttribute("role", "button");
    foot.textContent = `Don't show this button on ${topHost()}`;
    foot.addEventListener("click", async () => {
      const list = [...new Set([...(settings.overlayHiddenHosts || []), topHost()])];
      settings.overlayHiddenHosts = list;
      closeMenu(state);
      schedule();
      try {
        await chrome.storage.sync.set({ overlayHiddenHosts: list });
      } catch {
        /* extension reloaded */
      }
    });
    menu.appendChild(foot);
  }

  function openNote(state, text, small) {
    const menu = menuShell(state, "");
    const note = document.createElement("div");
    note.className = "note";
    note.textContent = text;
    if (small) {
      const s = document.createElement("small");
      s.textContent = small;
      note.appendChild(s);
    }
    menu.appendChild(note);
    addHideSite(menu, state);
    schedule();
  }

  function openChoices(state, list) {
    const menu = menuShell(state, `${list.length} videos found here`);
    for (const stream of list.slice(0, 8)) {
      const item = document.createElement("div");
      item.className = "item";
      item.setAttribute("role", "button");
      const what = document.createElement("span");
      what.className = "what";
      what.textContent = core.describe(stream);
      const from = document.createElement("span");
      from.className = "from";
      from.textContent = friendlyName(stream);
      from.title = stream.url;
      item.append(what, from);
      item.addEventListener("click", () => send(state, stream));
      menu.appendChild(item);
    }
    addHideSite(menu, state);
    schedule();
  }

  function closeMenu(state) {
    if (state.ui.menu) state.ui.menu.remove();
    state.ui.menu = null;
    state.menuOpen = false;
  }

  function closeAllMenus() {
    for (const state of tracked.values()) closeMenu(state);
  }

  async function send(state, stream) {
    closeMenu(state);
    state.busy = true;
    paint(state);
    let reply;
    try {
      reply = await chrome.runtime.sendMessage({
        type: "sluice-download-stream",
        stream,
        title: document.title,
        pageUrl: location.href
      });
    } catch (err) {
      reply = { ok: false, detail: String(err && err.message ? err.message : err) };
    }
    state.busy = false;

    if (reply && reply.ok) {
      state.flash = "ok";
      paint(state);
      setTimeout(() => {
        state.flash = null;
        paint(state);
      }, 2500);
    } else {
      paint(state);
      const detail = (reply && reply.detail) || "";
      if (/native messaging host not found/i.test(detail)) {
        // Chrome has no record of where Sluice is: the link Options > Connect browsers made
        // is missing (an older build kept it in the folder each rebuild clears).
        openNote(state,
          "Chrome can't find Sluice, so nothing was downloaded.",
          "Open Sluice once and it reconnects itself, or use Options > Connect browsers in Sluice. Then try again.");
      } else {
        openNote(state,
          "Sluice didn't answer, so nothing was downloaded.",
          "Check that Sluice is installed on this PC, then try again." + (detail ? ` (${detail})` : ""));
      }
    }
    state.playedAt = Date.now();
    schedule();
  }

  /* --- placing -------------------------------------------------------------- */

  function schedule() {
    if (framePending || !alive) return;
    framePending = true;
    requestAnimationFrame(() => {
      framePending = false;
      layout();
    });
  }

  /** contains() that also looks through shadow roots, for players inside web components. */
  function composedContains(outer, node) {
    for (let n = node; n; ) {
      if (n === outer) return true;
      if (n.parentNode) n = n.parentNode;
      else n = n instanceof ShadowRoot ? n.host : null;
    }
    return false;
  }

  function layout() {
    const hidden = hiddenHere();
    const fullscreen = document.fullscreenElement;
    const vw = document.documentElement.clientWidth || innerWidth;
    const vh = document.documentElement.clientHeight || innerHeight;
    const now = Date.now();
    let anyShown = false;

    for (const state of tracked.values()) {
      const { btn } = state.ui;
      const r = state.video.getBoundingClientRect();
      // In fullscreen only the players inside the fullscreen element are on screen; the
      // rest of the page keeps its layout boxes underneath.
      const onScreen = core.isPlayerSized(r.width, r.height) &&
        r.bottom > 0 && r.right > 0 && r.top < vh && r.left < vw &&
        (!fullscreen || composedContains(fullscreen, state.video));

      state.hover = pointer.x >= r.left && pointer.x <= r.right &&
        pointer.y >= r.top && pointer.y <= r.bottom;

      const wanted = !hidden && !state.dismissed && onScreen && (
        state.hover || state.menuOpen || state.busy || state.flash ||
        (!state.video.paused && now - state.playedAt < SHOW_AFTER_PLAY_MS));

      if (!wanted) {
        if (btn.classList.contains("show")) {
          btn.classList.remove("show");
          closeMenu(state);
        }
        continue;
      }

      anyShown = true;
      paint(state);
      btn.classList.add("show");
      const width = btn.firstChild.offsetWidth || 190;
      const top = Math.max(r.top, 0) + 10;
      const left = Math.min(r.right, vw) - width - 10;
      btn.style.top = `${Math.round(top)}px`;
      btn.style.left = `${Math.round(Math.max(left, Math.max(r.left, 0) + 4))}px`;
    }

    if (anyShown) ensureLayer();
  }

  /* --- events --------------------------------------------------------------- */

  addEventListener("pointermove", (e) => {
    pointer = { x: e.clientX, y: e.clientY };
    schedule();
  }, { capture: true, passive: true });
  // The pointer leaving the page, or moving into an iframe (whose own copy of this script
  // takes over there), hides a hover-only button here.
  addEventListener("mouseout", (e) => {
    const to = e.relatedTarget;
    if (to && !(to instanceof HTMLIFrameElement || to instanceof HTMLFrameElement ||
                to instanceof HTMLObjectElement || to instanceof HTMLEmbedElement)) return;
    pointer = { x: -1, y: -1 };
    schedule();
  }, { capture: true, passive: true });
  // A click inside an iframe never reaches this document, but it does take focus away.
  addEventListener("blur", () => {
    closeAllMenus();
    schedule();
  });
  addEventListener("keydown", (e) => {
    if (e.key !== "Escape") return;
    closeAllMenus();
    schedule();
  }, true);
  addEventListener("scroll", schedule, { capture: true, passive: true });
  addEventListener("resize", schedule, { passive: true });
  document.addEventListener("fullscreenchange", () => {
    raise();
    schedule();
  });
  document.addEventListener("click", () => {
    let changed = false;
    for (const state of tracked.values()) {
      if (state.menuOpen) {
        closeMenu(state);
        changed = true;
      }
    }
    if (changed) schedule();
  });
  // Videos in the light DOM announce themselves before the next scan.
  document.addEventListener("loadstart", (e) => {
    if (e.target instanceof HTMLVideoElement && !tracked.has(e.target)) scanSoon();
  }, true);

  function alivePing() {
    if (!chrome.runtime?.id) {
      // The extension was reloaded or removed: stop and leave the page clean.
      alive = false;
      if (host) host.remove();
      for (const v of [...tracked.keys()]) untrack(v);
      return false;
    }
    return true;
  }

  try {
    chrome.runtime.onMessage.addListener((msg) => {
      if (msg?.type === "sluice-streams") {
        streams = Array.isArray(msg.streams) ? msg.streams : [];
        schedule();
      }
    });

    chrome.runtime
      .sendMessage({ type: "sluice-get-streams" })
      .then((reply) => {
        streams = reply?.streams || [];
        if (typeof reply?.frameId === "number") myFrameId = reply.frameId;
        schedule();
      })
      .catch(() => {});

    chrome.storage.sync
      .get(SETTINGS_DEFAULTS)
      .then((stored) => {
        settings = { ...SETTINGS_DEFAULTS, ...stored };
        schedule();
      })
      .catch(() => {});

    chrome.storage.onChanged.addListener((changes, area) => {
      if (area !== "sync") return;
      for (const key of Object.keys(SETTINGS_DEFAULTS)) {
        if (changes[key]) settings[key] = changes[key].newValue ?? SETTINGS_DEFAULTS[key];
      }
      schedule();
    });
  } catch {
    return;
  }

  watch(document);
  scan();
  // Players move while they play (theatre mode, sticky mini players); new shadow-DOM
  // players do not always trigger a mutation the observer sees.
  let ticks = 0;
  setInterval(() => {
    if (!alive || !alivePing()) return;
    if (++ticks % 6 === 0) scan();
    if (tracked.size) schedule();
  }, 500);
})();
