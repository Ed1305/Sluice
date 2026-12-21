# Sluice

A segmented download manager for Windows. Splits a file across several connections, writes
them to disk in parallel, and resumes from exactly where it stopped after a crash, a dropped
connection or a reboot.

Built from scratch in C# / .NET 10 with WPF. The engine, the crash-safe segment map and the
browser bridge are all original work.

![icon](src/Sluice.App/Assets/sluice-256.png)

---

## What it does

- **Parallel segments.** One connection becomes several: a new worker takes half of the
  largest remaining range, so a fast connection steals work from the slowest one instead of
  sitting idle.
- **Resume that actually resumes.** Kill the process at 40% and it starts again at 40%.
- **Honest fallback.** If a server ignores `Range`, the app notices on the first response,
  drops to a single connection and says resume is unsupported rather than pretending.
- **Video downloads.** A "Download this video" button appears at the top-right of any video
  when you hover it or it starts playing: every site, embedded players in iframes, players
  added after the page loads, and players hidden in shadow DOM. HLS and DASH manifests are
  parsed, qualities offered, separate audio and video tracks downloaded and muxed with
  ffmpeg. DRM players show "Protected video" instead.
- **Browser integration with nothing to paste.** An MV3 extension pins its own ID with a
  public key, so the app can register itself with every installed browser in one click.
- **Scheduler and queues.** Named queues with start and stop times, overnight windows that
  cross midnight, periodic synchronisation, and a shutdown-when-done that never fires if you
  stopped the queue yourself.
- **Site grabber.** A breadth-first crawler with depth limits, wildcard filters, robots.txt
  and a politeness delay.
- **Tray-resident.** Closing the window parks it in the tray; a download manager that dies
  with its window is useless.
- **Dark and light themes**, categories by file type, aggregate speed limiting, drag-and-drop.

## What it will not do

It does not remove DRM. Widevine, PlayReady and FairPlay streams are detected and refused
with an explanation, so Netflix, Disney+, Prime and Spotify are out and cannot be argued in.
Plain HLS AES-128 *is* supported, because that is ordinary delivery encryption from the HLS
spec where the key is served openly to any client — not an access-control system.

It does not record live streams, and it is not a YouTube-ToS opinion: what you point it at
is your business, and the legal position of downloading from a given site is yours to check.

## The part worth reading

`src/Sluice.Engine` — no dependencies, no UI, no platform calls. It takes a request, writes a
file, reports progress. That is why it is the only part with a full test suite, and why that
suite runs anywhere.

**The segment map.** Two files per download: `<name>.part` holds the data, `<name>.slpart`
holds a small binary map of which ranges are done. The invariant that makes resume safe is
the write order:

1. write the bytes at their absolute offset
2. `FlushToDisk`
3. **only then** advance the recorded offset

So the map can only ever *understate* progress. An understated offset re-downloads a few
bytes over data that is already correct. An overstated one would silently corrupt the file,
and the ordering makes that impossible. The map is itself written atomically — temp file,
then move over the target — so a crash mid-write cannot leave a torn map either.

**One handle, explicit offsets.** Workers share a single `SafeFileHandle` and write through
`RandomAccess.WriteAsync(handle, buffer, offset)`. An earlier version gave each worker a
`FileStream` from a `ThreadLocal`, which is wrong with async: continuations resume on
different threads, so workers swapped handles mid-loop and writes landed at scrambled
offsets. The test for a 4 MiB download caught it — the file came out 470 KB too long.

**Aggregate rate limiting.** One token bucket per download, not per connection. Eight
connections capped at 100 KB/s each is 800 KB/s, which is the bug this avoids.

**Ordered writes from unordered downloads.** `Sluice.Media` fetches video segments
concurrently but writes them strictly in order, holding early arrivals in a bounded window.
The obvious alternative — download everything, then concatenate — costs a second full copy
of the video on disk.

**Manifest parsing lives in the app, not the extension.** The browser only ever forwards a
URL. One tested implementation, and the DRM check cannot be sidestepped by editing page
script.

## Build

Requires the .NET 10 SDK on Windows. WPF does not build on Linux or macOS, so the shell is
Windows-only; everything below it (`Engine`, `Media`, `Spider`, `Store`, `Ipc`, `Bridge`) is
plain `net10.0` and builds and tests anywhere, which is how the suite runs in CI.

Targeting .NET 10 rather than 8 is deliberate: it is the current LTS, so there is nothing to
install alongside a recent SDK. To go back to 8, change `TargetFramework` in the eight
project files — nothing in the code depends on a .NET 10 API.

```powershell
dotnet run --project tests\Sluice.Engine.Tests   # the test suite
powershell -ExecutionPolicy Bypass -File .\build.ps1             # test + publish to dist\app
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Run        # ...and start Sluice
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Installer  # also build the installer (needs Inno Setup 6)
```

`build.ps1` publishes self-contained by default — someone trying the app should not have to
install a runtime first. Pass `-FrameworkDependent` for a much smaller payload that needs the
.NET 10 Desktop Runtime.

## Browser extension

1. Build and install the app.
2. Open **Options → Connect browsers**. Sluice registers itself with every Chromium browser
   and Firefox it finds, under `HKEY_CURRENT_USER` — no admin rights.
3. In the browser: Extensions → Developer mode → **Load unpacked** →
   `<install dir>\extension` (or `dist\app\extension` after `build.ps1`).
4. Restart the browser.

There is no extension ID to copy anywhere. An unpacked extension normally gets an ID derived
from its folder, which changes per machine — the usual reason tools like this make you paste
one into a config file. Putting the public key in `manifest.json` pins the ID permanently
(`tools/make-extension-key.py` generates it), so the native-messaging manifest can name it up
front.

For a video, those request headers are the ones the page's player actually sent for the
stream (Referer, Origin, User-Agent, cookies, and any token header the player added), read
with `webRequest`. Hosts that only serve their own player answer anything else with 403 or
404. The app replays them on the playlist, every segment and the key, but sends cookies and
`Authorization`/`X-` headers only to the manifest's own host, never to a CDN on another one.

The extension only ever sends one kind of message: a URL plus request headers. No save path,
no command, nothing else — the app decides where files land, from its own settings. That
keeps the surface of a browser-spawnable process as small as it can be.

## Tests

```
$ dotnet run --project tests/Sluice.Engine.Tests

segment map      round-trip, corrupt sidecar, wrong URL, wrong length, splitting, split floor
downloads        multi-segment integrity, parallelism, Range ignored, unknown length,
                 dropped connections, Content-Disposition, name collisions, cleanup
resume           resume from the saved offset after a kill, restart on an unusable sidecar
rate limiting    aggregate cap across connections
store            round-trip across restart, categories, corrupt catalog, atomic write
queue schedules  same-day window, midnight-crossing window, open-ended, days, seeded queues
ipc contract     message framing, oversized message, non-http URL, disallowed action
hls parsing      master playlists, quoted CODECS commas, byte ranges, init segments, IVs
drm refusal      AES-128 accepted; SAMPLE-AES, Widevine, FairPlay and DASH DRM refused
dash parsing     SegmentTemplate timelines, $Number%05d$ substitution, ISO-8601 durations
quality          deduplication by height, audio pairing by group
end to end       builds a real HLS stream with ffmpeg, serves it, downloads it, muxes it,
                 and verifies the result with ffprobe
link extraction  href/src/srcset, relative resolution, javascript:/mailto: skipped
filters          shell wildcards, robots.txt longest-match, user-agent groups
crawling         depth 0 and 1, file type filters, path confinement, page limits

59 passed, 0 failed
```

The extension has its own checks:

```
$ node --test tests/extension/*.test.js          # what counts as a video, which one a button sends
$ CHROMIUM=/path/to/chromium node tests/extension/browser-test.js [screenshot-dir]
```

The second loads the extension into a real Chromium with a stand-in native host and clicks
the button on a plain video, an HLS player, a player in a cross-origin iframe, a player added
late inside a closed shadow root, a DRM player and a fullscreen player. It needs Playwright
and ffmpeg.

The tests run against real `HttpListener` servers on loopback that honour ranges, ignore
them, go chunked, or drop the connection partway through — real sockets, not a mocked
handler. The end-to-end video test genuinely encodes a six-second clip, segments it into
HLS, downloads it back through the full pipeline and asks ffprobe whether the result is a
playable file with both tracks.

## Layout

```
src/Sluice.Engine      the download engine        zero deps, fully tested
src/Sluice.Media       HLS/DASH, muxing, DRM guard  zero deps, fully tested
src/Sluice.Spider      the site crawler           zero deps, fully tested
src/Sluice.Store       the catalog and queues     zero deps, atomic JSON
src/Sluice.Ipc         the wire contract          shared by bridge and app
src/Sluice.Bridge      native messaging host      a dumb, deliberately tiny relay
src/Sluice.App         WPF shell, tray, dialogs   Windows only
src/Sluice.Extension   MV3 extension + "Download this video" button
tests/                 the suite above
setup/sluice.iss       Inno Setup installer
docs/SIGNING.md        code signing, and what it costs
tools/                 icon, extension key, contrast checker, dev certificate
```

## Known gaps

- **Not code signed.** SmartScreen will warn on first run. `build.ps1 -Sign` is wired and
  ready; it needs a certificate, which is a purchase, not a code change. `docs/SIGNING.md`
  covers the options — including that Azure's cheap managed signing is not open to
  individuals outside the USA and Canada.
- **ffmpeg is not bundled.** It is fetched once, with permission, when a video first needs
  muxing. Invoked as a separate process and only ever with `-c copy`, so streams are remuxed
  rather than re-encoded.
- **Per-site video quirks are not handled.** Sites that hide their manifest behind page
  script, or sign segment URLs with short-lived tokens, will not work. YouTube is one of them:
  its player fetches separate picture and sound tracks in signed pieces with no manifest, so
  the button there says it has not found the stream. This is the permanent maintenance cost
  of any video downloader.
- **The WPF layer has not been run.** The engine, media, spider, store, IPC and bridge are
  all compiled and tested; the WPF project was written without a Windows machine to hand, so
  expect the first `dotnet build` on Windows to turn up a few ordinary errors there.

## Licence

MIT — see `LICENSE`.

Nothing here is copied from any other download manager. The feature set was derived from
public documentation and marketing pages; `replica/recon.md` records exactly which sources,
and `replica/features.csv` tracks what was built against what was deliberately left out.
