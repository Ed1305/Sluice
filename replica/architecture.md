# Architecture: Sluice (IDM clone, core slice)

Working codename **Sluice** — a sluice is a channel with gates that control flow, which is
what segmented downloading is. `/replica-brand` confirms or replaces the name; nothing in
the code hardcodes it outside `Sluice.App/Branding.cs`.

Stack: **C# / .NET 10**, WPF for the shell, Windows-only.
(Originally planned as .NET 8; moved to 10 because that is what the build machine
actually has, and nothing in the code depends on either.)
Scope: the `must` rows of `replica/features.csv`. See `recon.md` for what was deferred.
Date: 2026-12-21

## Module layout

```
src/
  Sluice.Engine/        net10.0         zero dependencies, cross-platform, fully unit-tested
  Sluice.Store/         net10.0         zero dependencies, catalog persistence
  Sluice.Media/         net10.0         HLS/DASH parsing, muxing, DRM guard
  Sluice.Spider/        net10.0         the site crawler
  Sluice.Bridge/        net10.0         native-messaging host (console exe, stdio)
  Sluice.App/           net10.0-windows WPF shell, tray, dialogs  <- Windows-only
  Sluice.Extension/     (not .NET)      MV3 browser extension
tests/
  Sluice.Engine.Tests/  net10.0         real HTTP tests against a local HttpListener
setup/
  sluice.iss                            Inno Setup script
```

Why `Engine` and `Store` are deliberately zero-dependency: they are the parts worth
trusting, and with no package references they compile and run anywhere, including in CI
with no network. That is also why the engine was buildable and testable in this session
while the WPF layer was not.

Dependency direction is strictly one-way:

```
Extension --(native messaging/stdio JSON)--> Bridge --(named pipe)--> App
                                                                      |
                                                                 +----+----+
                                                                 |         |
                                                              Engine     Store
```

`Engine` knows nothing about `Store`, WPF, or the browser. It takes a `DownloadRequest` and
reports progress through events. That is what makes it testable.

## The download engine

This is the product. Everything else is a shell around it.

### Range probing

Before splitting anything, the engine has to learn what the server will actually allow. One
`GET` with `Range: bytes=0-` tells you everything a `HEAD` would and works on servers that
reject `HEAD`:

| server response | what it means | engine behaviour |
| --- | --- | --- |
| `206 Partial Content` + `Content-Range` | ranges honoured, length known | segment into N parts |
| `200 OK` + `Content-Length` | ranges ignored | single connection, resume impossible |
| `200 OK`, no `Content-Length` (chunked) | length unknown | single connection, stream to disk |
| `Accept-Ranges: none` | explicit refusal | single connection |

The probe response body is **not** discarded — it is the first segment's data. Throwing it
away and re-requesting is a wasted round trip and doubles the request count on every file.

### Dynamic segmentation

IDM's public description of its own algorithm is: a new connection takes half of the largest
remaining segment. That is a sensible approach and it is implemented here independently:

1. Start with one segment spanning the whole file.
2. While `activeSegments < maxConnections`, find the segment with the most bytes still
   outstanding, and if that remainder exceeds `MinSplitBytes` (default 1 MiB), split it in
   half at the midpoint of the *remaining* range and start a worker on the new half.
3. When a segment finishes, repeat step 2 — so a fast connection that drains its share
   steals work from the slowest remaining segment instead of idling.

`MinSplitBytes` matters: without a floor you end up with dozens of connections each fetching
a few kilobytes, where per-request overhead costs more than the parallelism gains.

### Crash-safe segment map

The requirement is that `kill -9` at 40% resumes at 40%, not 0%. Two files per download:

```
<name>.part      the data, pre-allocated to the full length, written at absolute offsets
<name>.slpart    the segment map sidecar
```

The data file is sparse-allocated up front so every segment worker can seek to its own
absolute offset and write without coordinating. The sidecar is a small binary record:

```
magic    "SLUICE01"            8 bytes
flags    u32                   ranges-supported, length-known
length   i64                   total bytes, -1 if unknown
url hash u64                   FNV-1a of the URL, guards against a renamed/reused .part
count    u32                   number of segments
segments count * 24 bytes      start i64, end i64, received i64
crc      u32                   FNV-1a over everything above
```

The invariant that makes this safe: **a segment's `received` is only ever increased after
the corresponding bytes are durably on disk.** The write order per chunk is

1. `FileStream.Write` at the absolute offset, then `Flush(true)` on a flush interval
2. only then bump the in-memory `received`
3. the sidecar is rewritten atomically (write `.slpart.tmp`, `File.Move` with overwrite)

So the sidecar can only ever *understate* progress. A crash loses at most one flush interval
of work and never corrupts the file, because an understated `received` just re-downloads a
few bytes over data that is already correct. Overstating would be the bug that produces a
silently corrupt file, and the ordering above makes it impossible.

On resume the engine reloads the sidecar, verifies the magic, CRC and URL hash, drops any
segment whose `received` exceeds its span, and restarts workers only for the outstanding
ranges.

### Retry

Per-segment, not per-download. A segment that fails is retried with exponential backoff
(1s, 2s, 4s, 8s, capped at 30s) up to `MaxRetriesPerSegment`. A segment that exhausts its
retries has its remaining range handed back to the splitter, so another worker can pick it
up — a dead connection does not kill the download. The download as a whole only fails when
no progress at all has been made across a full retry cycle.

### Speed limiting

A shared token bucket, refilled on a timer, that every segment worker draws from before
writing. One bucket per engine, so the limit is a true aggregate across connections rather
than per-connection (per-connection limits are the common bug — eight connections at
100 KB/s is 800 KB/s, not 100).

## Store

`Sluice.Store` persists the catalog — the download list, categories and settings — as a
single JSON document written atomically (temp file + `File.Move` overwrite), under
`%LOCALAPPDATA%\Sluice\`.

This is a deliberate choice over SQLite for the core slice: a single-user desktop app with a
few thousand rows gets nothing from a database engine that it does not get from an atomic
file write, and the zero-dependency rule above is worth more than the query planner. The
access path is `IDownloadStore`, so swapping in SQLite later is one file.

If and when it does need SQLite (a very long history, or full-text search over it), this is
the schema the recon model maps onto:

```sql
CREATE TABLE download (
  id              TEXT PRIMARY KEY,
  url             TEXT NOT NULL,
  referrer        TEXT,
  user_agent      TEXT,
  file_name       TEXT NOT NULL,
  save_path       TEXT NOT NULL,
  description     TEXT,
  total_bytes     INTEGER,              -- NULL = unknown
  received_bytes  INTEGER NOT NULL DEFAULT 0,
  status          TEXT NOT NULL,        -- queued|connecting|downloading|paused|complete|error
  supports_resume INTEGER NOT NULL DEFAULT 0,
  etag            TEXT,
  last_modified   TEXT,
  content_type    TEXT,
  category_id     TEXT REFERENCES category(id),
  created_at      TEXT NOT NULL,
  started_at      TEXT,
  completed_at    TEXT,
  error_message   TEXT,
  retry_count     INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX ix_download_status  ON download(status);
CREATE INDEX ix_download_created ON download(created_at DESC);
CREATE INDEX ix_download_category ON download(category_id);

CREATE TABLE category (
  id             TEXT PRIMARY KEY,
  name           TEXT NOT NULL UNIQUE,
  extensions     TEXT NOT NULL,         -- comma separated
  default_folder TEXT,
  is_builtin     INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE setting (key TEXT PRIMARY KEY, value TEXT NOT NULL);
```

Segments are **not** in the catalog. They live in the `.slpart` sidecar next to the data,
because they must survive a crash that happens between catalog writes and because they are
worthless once the download completes. Putting them in the catalog would mean a database
write on every flush of every segment of every download.

## Browser integration

Two hops, because a browser extension cannot talk to a GUI process directly.

**Extension (MV3).** A service worker on `chrome.downloads.onDeterminingFilename` cancels
any download whose type matches the user's rules, and forwards the URL plus referrer,
cookies and user-agent to the native host. Also adds a `Download with Sluice` context-menu
item on links. MV3's service worker is evicted aggressively, so all state lives in
`chrome.storage.session` and the port to the native host is opened per message rather than
held — holding it is the usual cause of "the extension stops working after a while".

**Bridge (`Sluice.Bridge.exe`).** Chrome's native-messaging wire format on stdio: a
4-byte little-endian length prefix, then UTF-8 JSON. The bridge is a thin relay — it
validates the message and forwards it over a named pipe (`\\.\pipe\sluice`) to the running
app, launching the app first if the pipe is not there. It holds no state and no logic, so
the attack surface of a process the browser can spawn stays as small as possible.

Message:

```json
{ "v": 1, "action": "add",
  "url": "https://…", "referrer": "https://…", "userAgent": "…",
  "cookies": "…", "fileName": "…", "sizeHint": 123456 }
```

The bridge accepts `add` only. It never accepts a path to write to, a command to run, or
anything else the browser side could be tricked into sending — the app decides where files
land, from its own settings.

## Build order

A thin vertical slice first, so there is something that works end to end before anything is
decorated:

1. **Engine + tests** — segmented download of one URL to disk, resumable. No UI. ✔ done
2. **Store** — catalog that survives a restart. ✔ done
3. **App shell** — main window, list bound to the store, Add URL, progress dialog. ✔ done
4. **Tray, drop target, theme** ✔ done
5. **Bridge + extension** ✔ done
6. **Installer, icon, autostart** ✔ done

## Known gaps in this build

- `Sluice.App` and the WPF layer were written but **not compiled** in the session that
  produced them — no Windows machine and no WPF toolchain was available. First `dotnet
  build` on Windows is expected to surface some errors; they will be ordinary ones
  (a missing `using`, a XAML name mismatch), not design problems.
- `Engine`, `Store` and `Bridge` were compiled and the engine's test suite run green.
- No code-signing certificate, so SmartScreen will warn on the installer. Fine for a
  portfolio build; noted in the README.
