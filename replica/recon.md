# Recon map: Internet Download Manager 6.4x (Windows desktop)

Scope: **confirmed — the core downloader (size M).** Segmented download engine,
resume-after-crash, main window + download list, the Download File Info and progress
dialogs, browser extension with native messaging, and a signed Windows installer with its
own icon, tray presence and autostart. Scheduler/queues, the video panel and the site
grabber are mapped below as later phases and are **not** in this build.
For: Garden — portfolio piece. Optimise for a polished core loop and a convincing README
over feature count. Licensing, store listings and a paid-product legal position can wait.
Stack: **C# / .NET 8 + WPF**, Windows-only, native.
Date: 2026-12-21
Target: IDM 6.42/6.43, Windows 7-11, ~11 MB installer, written in C/C++ by Tonec Inc.

## Clean-room rules applied to this recon

Everything below came from IDM's public marketing site, its public help documentation and
public write-ups. No IDM binary was decompiled, no bundle or private API was read, no
network traffic of theirs was logged, and nothing of theirs is reproduced here beyond
plain descriptions of what the features do.

`replica/screens/` is intentionally empty. IDM's own screenshots are their copyrighted
marketing assets, so they are referenced by URL in the Sources table instead of being
copied into this project. If you want pixel references for `/replica-diff` later, install
the 30-day trial yourself and screenshot your own copy into that folder — it never ships.

## Sources

| # | source | URL | notes |
| --- | --- | --- | --- |
| 1 | marketing home | https://www.internetdownloadmanager.com/ | headline claims, supported browsers, OS support, 6.40 changes |
| 2 | features page | https://www.internetdownloadmanager.com/features.html | the canonical 21-feature list — the spine of features.csv |
| 3 | help: main window | https://www.internetdownloadmanager.com/support/main.html | columns, toolbar buttons, menus, category tree, Q column |
| 4 | help: using IDM | https://www.internetdownloadmanager.com/support/using_idm/using_idm.html | toolbar skins, column customization, category right-click menu |
| 5 | help: starting downloads | https://www.internetdownloadmanager.com/support/using_idm/starting.html | the 6 ways to start a download, Download File Info dialog, drop target, CLI switches |
| 6 | help: options dialog | https://www.internetdownloadmanager.com/support/options.html | all 9 option tabs, field by field |
| 7 | help: scheduler | https://www.internetdownloadmanager.com/support/idm-scheduler/idm_scheduler.html | Schedule tab + Files in queue tab, every option |
| 8 | help: queues | https://www.internetdownloadmanager.com/support/idm-scheduler/idm_queues.html | the two built-in queues, queue icons, moving files between queues |
| 9 | help: grabber intro | https://www.internetdownloadmanager.com/support/idm-grabber/index.html | what the spider does, project templates, saved projects |
| 10 | help: grabber wizard | https://www.internetdownloadmanager.com/support/idm-grabber/grabber_wizard.html | the 4 wizard steps |
| 11 | help: grabber filters | https://www.internetdownloadmanager.com/support/idm-grabber/filters.html | include/exclude file filters |
| 12 | help: grabber link levels | https://www.internetdownloadmanager.com/support/idm-grabber/nlevels.html | the crawl-depth model |
| 13 | help: grabber main window | https://www.internetdownloadmanager.com/support/idm-grabber/action.html | grabber window toolbar + site tree |
| 14 | help: properties dialog | https://www.internetdownloadmanager.com/support/properties.html | thin — location, URL, description, Open |
| 15 | help: browser integration | https://www.internetdownloadmanager.com/support/old/support/integration.html | per-browser integration, registry/admin caveat |
| 16 | pricing | https://secure.internetdownloadmanager.com/buy_idm.html | $11.95/yr/PC, $24.95 lifetime/PC, volume tiers, 30-day trial |
| 17 | FAQ: video panel | https://mirror5.internetdownloadmanager.com/register/new_faq/video1.html | why the panel fails; RTSP unsupported |
| 18 | FAQ: grabber vs video | https://mirror5.internetdownloadmanager.com/register/new_faq/functions20.html | grabber explicitly does NOT do streaming video |
| 19 | version history | https://www.videohelp.com/software/Internet-Download-Manager/version-history | what they actually keep fixing (mostly video recognition) |
| 20 | Wikipedia | https://en.wikipedia.org/wiki/Internet_Download_Manager | auth protocols (Basic/NTLM/Kerberos), import/export, platform facts |

Screenshots referenced but not copied: the main-window, Options, Scheduler and Grabber
dialog screenshots embedded in sources 3, 6, 7 and 13.

## Core loop

A user clicks a download link anywhere in their browser; the app silently takes it over,
splits it into parallel segments, downloads it several times faster than the browser would,
files it into the right folder by type, and can resume it after a crash, a dropped
connection or a reboot. **That is the thing people pay $25 for — speed plus resume.**
Everything else (scheduler, grabber, video panel) is upsell around that loop.

## Screens

A desktop app's "screens" are windows and dialogs. Route = how the user reaches it.

| ID | screen | route / how to reach | purpose | key components | states seen |
| --- | --- | --- | --- | --- | --- |
| S01 | Main window | app launch, tray double-click | the download list; everything hangs off here | menu bar, toolbar, category tree (left), download list (right), splitter | empty (no downloads), filled, downloading (live rows), all-complete, filtered-by-category, filtered-by-queue |
| S02 | Download File Info | fires when a download is intercepted | confirm/redirect a download before it starts | file name, size, URL, save-to folder, category picker, description, Start / Download Later / Preview / Cancel | normal, unknown size, resume-not-supported warning, duplicate-filename conflict |
| S03 | Download Progress | auto on start, or double-click a live row | per-download detail while it runs | segment chart (one bar per connection), speed, ETA, transferred/total, resume-supported flag, Pause / Cancel / speed limiter | connecting, downloading, stalled, paused, error/retrying, complete |
| S04 | Download Complete | on finish, if enabled | confirm + act on the finished file | file path, Open / Open Folder / Close, "don't show again" | normal, antivirus-scan-ran, scan-flagged |
| S05 | Add URL | toolbar "Add URL", Ctrl+N | manual download entry | URL field, referrer, user-agent, cookies, auth user/pass, Use proxy toggle | blank, prefilled from clipboard, auth-required |
| S06 | Properties | right-click row -> Properties, double-click name | inspect/repair one download | file name, local path, source URL, description, Open, and (needed for repair) referrer/auth | complete, incomplete, dead-link |
| S07 | Options | toolbar "Options" | all settings — 9 tabs | tabs: General, File Types, Connection, Save To, Downloads, Proxy/Socks, Site Logins, Dial-Up, Sounds | per-tab default, modified, invalid-input |
| S08 | Scheduler | toolbar "Scheduler", queue context menu | schedule and order queues | queue list (left), Schedule tab, Files in the Queue tab | idle queue, running queue, periodic-sync queue, empty queue |
| S09 | Grabber wizard | Tasks -> Site Grabber (4 steps) | define a crawl project | step 1 start page + template + login, step 2 save-to, step 3 explorer filters + link levels, step 4 file filters | each step, back/forward, saved-project reopen |
| S10 | Grabber window | after wizard finishes | run the crawl, pick files | site tree (left), found-files list (right), toolbar: Start/Stop Exploring, Check/Uncheck All, Start/Stop Download, Add to IDM, Statistics | exploring, stopped, downloading, nothing-found |
| S11 | Drop target | Tasks -> Show drop target | always-on-top mini window that accepts dragged links | small frameless always-on-top window, icon, drag-hover highlight | idle, drag-over, hidden |
| S12 | Video download panel | browser overlay over a playing video | the video grabber's entry point | floating "Download this video" button over the player, quality/format menu on click | hidden (no media), single quality, multiple qualities, unsupported-protocol |
| S13 | Tray icon + menu | always, while running | background presence and quick actions | tray icon, balloon on complete, context menu (open, start/stop queue, drop target, options, exit) | idle, downloading (animated), paused, complete |
| S14 | Batch / Download All links | right-click page -> Download all links with IDM | pick from many links at once | checkbox list of found links, file type filter, Check All/None, per-row Edit, OK | many links, filtered to none, after-edit |
| S15 | Category editor | category tree right-click -> Add/Edit | define a category | name, extension list, default folder, icon | new, editing built-in, editing custom |
| S16 | Speed limiter | Downloads -> Speed Limiter | throttle total bandwidth | on/off, KB/s field, apply-to-queue | off, on, custom |
| S17 | Import / Export list | File -> Import/Export | move the download list between machines | file picker, format (.ef2), what-to-include | export, import, import-conflict |
| S18 | Setup wizard (installer) | running the .exe | install the app, icon, shortcuts, integration | welcome, licence, install path, shortcut/desktop-icon options, browser-extension prompt, finish + launch | fresh install, upgrade, repair, uninstall |
| S19 | About / Quick Update | Help menu | version, update check, what's-new list | version string, check-now, changelog list, download+install update | up-to-date, update available, checking, offline |
| S20 | Licence / Registration | Help -> Registration, or trial expiry | activate the product | name/email/key fields, activate, trial-days-left banner | trial active, trial expired, registered, invalid key |

## Flows

```
F01 Install, first run, browser hooked up
    S18 installer -> S01 main window -> S07 options (General) -> browser extension installed
    happy path clicks: ~8 (next/next/install/finish, then approve the extension in the browser)
    edge: no admin rights (IDM's own docs admit integration can fail writing to the registry),
          upgrade over an existing install, extension installed but disabled by the browser,
          antivirus quarantines the installer, per-user vs all-users install

F02 Download a file from the browser  *** THE CORE LOOP ***
    browser click -> S02 Download File Info -> S03 progress -> S04 complete -> S01 row = Complete
    happy path clicks: 1 (click link, then Start Download) - or 0 in silent mode
    edge: server sends no Content-Length (size unknown, can't segment),
          server ignores Range (no resume, no segments - must fall back to 1 connection),
          HTTP 302/307 chains, cookie/referrer-gated link, 401/407 auth,
          filename only in Content-Disposition, filename collision on disk,
          disk full, path > 260 chars, server caps connections per IP,
          link expires mid-download (signed URL), connection drops at 97%

F03 Add a download manually
    S01 -> S05 Add URL -> S02 -> S03
    happy path clicks: 3
    edge: pasted URL needs auth, URL is an HTML page not a file, clipboard auto-detect fires unwanted

F04 Resume after a crash / reboot  *** THE OTHER HALF OF THE CORE LOOP ***
    (app killed mid-download) -> relaunch -> S01 shows the row as Paused with bytes kept
      -> Resume -> S03 continues from the saved offset
    happy path clicks: 2
    edge: .tmp segment files orphaned, segment map on disk disagrees with file length,
          server no longer supports Range, file changed on the server (IDM has an explicit
          "ignore file modification time" option for exactly this), partial file deleted by hand

F05 Download a video from a web player
    browser plays video -> S12 panel appears -> pick quality -> S02 -> S03 -> mux -> S04
    happy path clicks: 2
    edge: DRM-protected stream (must refuse - see Out of scope),
          separate audio+video streams needing a mux step,
          HLS/DASH manifest with many segments rather than one file,
          only 360p offered (their single most-fixed bug across releases),
          protocol unsupported (their docs admit RTSP is not supported),
          live stream with no end

F06 Download every link on a page
    right-click page -> S14 batch list -> check/filter -> OK -> rows queued in S01
    happy path clicks: 4
    edge: hundreds of links, mixed types, relative URLs, duplicates already in the list

F07 Schedule an overnight queue that shuts the PC down
    S01 -> S08 Scheduler -> Schedule tab -> start 02:00, stop 06:00, "Turn off computer when done"
    happy path clicks: 6
    edge: PC asleep at start time, queue still running at stop time, Windows blocks the
          shutdown, user cancels manually (IDM's rule: completion actions do NOT run on a
          manual stop), retry cap reached

F08 Keep a folder of files in sync
    S08 -> new queue -> Periodic synchronization -> every N hours
    happy path clicks: 6
    edge: server file unchanged (skip), changed (replace), gone (404), changed size but same date

F09 Grab a whole site for offline reading
    S01 -> S09 wizard step 1-4 -> S10 explore -> check files -> download -> links rewritten local
    happy path clicks: ~10
    edge: infinite crawl (calendar/pagination traps), robots.txt, login-gated site,
          JS-rendered links, millions of pages from a careless depth setting
          (their own docs warn about this), rate-limited/banned mid-crawl

F10 Find a finished file later
    S01 -> category tree (Video/Music/Programs/Documents) or sort by column -> Open Folder
    happy path clicks: 2
    edge: file moved/deleted outside the app, category reassigned, search across a long list
```

## Components

| component | variants | states | used on |
| --- | --- | --- | --- |
| Toolbar button | large/small icon+label, icon-only, dropdown-split | default, hover, pressed, disabled, active | S01, S10 |
| Download list (virtual table) | - | empty, populated, sorted, multi-select, live-updating rows | S01, S14 |
| List column | text, size, percent-bar, speed, ETA, status pill, queue badge ("Q") | default, sorted asc/desc, hidden, resized, reordered | S01 |
| Status pill | complete, downloading, paused, queued, error, scheduled | - | S01, S03 |
| Progress bar | row-inline thin, dialog-large | determinate, indeterminate (unknown size), error-tinted, complete | S01, S03 |
| Segment chart | one bar per connection | idle, active, finished, failed segment | S03 |
| Tree (category / site structure) | category tree, queue tree, grabber site tree | collapsed, expanded, selected, empty | S01, S10 |
| Dialog shell | modal, modeless, always-on-top | - | S02-S09, S15-S20 |
| Tab strip | horizontal tabs | selected, unselected, disabled | S07, S08 |
| Form field | text, number, path+Browse, password, time, dropdown, checkbox, radio, spinner | default, focus, invalid, disabled, readonly | S05, S07, S08, S15 |
| Path picker | folder, file (+ executable for the AV hook) | empty, filled, invalid path | S07, S15, S18 |
| Filter/extension editor | comma-separated list, wildcard list | empty, filled, invalid pattern | S07, S09, S15 |
| Editable table | per-server connection limits, site logins, proxy bypass, file-type rules | empty, rows, row-editing, row-selected | S07 |
| Wizard frame | 4-step | step N, back-disabled, next-disabled, finish | S09, S18 |
| Context menu | row, category, queue, column header, toolbar, tray | items enabled/disabled by selection | S01, S10, S13 |
| Tray icon | - | idle, active (animated), paused, complete | S13 |
| Toast / balloon | complete, error, update available | - | S13 |
| Speed limiter control | - | off, on + value | S03, S16 |
| Theme | light, dark | - | all |

## Inferred data model

A desktop app, so this is local embedded storage (SQLite), not a server schema.

```
Download   id, url, referrer, user_agent, cookies, auth_user, auth_ref,
           file_name, save_path, temp_path, description,
           total_bytes (nullable - unknown size), received_bytes,
           status (queued|connecting|downloading|paused|complete|error|scheduled),
           supports_resume (bool), etag, last_modified, content_type,
           category_id, queue_id, queue_position,
           created_at, started_at, completed_at, error_code, retry_count,
           speed_limit_bps (nullable), av_scan_result
           evidence: S01 columns (size, status, ETA, speed, description), S02 fields,
                     S06 properties, Options->Downloads "ignore file modification time",
                     Options->Downloads user-agent + virus-check settings
           confidence: high

Segment    id, download_id, index, start_offset, end_offset, received_bytes,
           state (pending|active|done|failed), connection_attempts
           evidence: S03 segment chart, "dynamic segmentation" on the features page
                     (new connections take half of the largest remaining segment)
           confidence: high  (the split ALGORITHM is described publicly; implement your own)

Category   id, name, extensions[], default_folder, icon, is_builtin
           evidence: S15, S01 tree, built-ins Music/Video/Programs/Documents,
                     Options->Save To per-category folders
           confidence: high

Queue      id, name, kind (download|synchronization), is_builtin, max_concurrent_files
           evidence: S08 queue list, the two built-in queues, "Files in the queue" tab
                     (per-queue simultaneous-file count)
           confidence: high

QueueSchedule  queue_id, start_enabled, start_time, stop_enabled, stop_time,
               mode (one_time|periodic_sync), period_minutes,
               retry_cap (nullable - null = retry every 30s forever),
               on_done_hangup, on_done_shutdown, on_done_force_terminate,
               on_done_open_file (path),
               limit_bytes, limit_window_hours
           evidence: S08 Schedule tab, field by field, incl. the explicit rule that
                     completion actions are skipped on a manual stop
           confidence: high

FileTypeRule   id, pattern (ext or wildcard), action (take_over|ignore), category_id
               evidence: Options->File Types
               confidence: high

SiteRule       id, host_pattern, never_download (bool), max_connections,
               login_user, login_ref, scope_path
               evidence: Options->File Types exclusion list, Options->Connection
                         per-server exceptions table, Options->Site Logins
               confidence: high  (three tabs, but one host-keyed table in practice)

ProxyConfig    mode (none|system|pac|manual), pac_url, per_protocol_host/port,
               bypass_patterns[], auth_user, auth_ref, ftp_passive (bool)
               evidence: Options->Proxy/Socks
               confidence: high

GrabberProject id, name, start_page, template, save_root, use_relative_subfolders,
               convert_links_local, overwrite_existing, add_to_main_list,
               depth_this_site, depth_other_sites, ignore_popups, run_javascript,
               login_page, logout_pages[], explore_include[], explore_exclude[],
               file_include[], file_exclude[], schedule_id
               evidence: S09 steps 1-4, link-levels page, filters page,
                         saved projects shown under a "Grabber projects" tree node
               confidence: high

GrabberFile    id, project_id, url, parent_page_url, file_type, size, checked (bool),
               state (found|downloading|done|failed), local_path
               evidence: S10 file list + site tree
               confidence: medium

MediaStream    id, page_url, title, duration, container, has_separate_audio,
               video_url, audio_url, width, height, bitrate, codec, manifest_type
               evidence: S12 quality menu; their changelog's repeated "only 360p offered" bug
               confidence: guess  (the panel's internals are not public - design your own)

Setting        key, value            evidence: all of S07   confidence: high
Licence        key, name, email, activated_at, expires_at, device_id
               evidence: S20, the pricing page's 1-year vs lifetime per-PC model
               confidence: medium  (build your own; do not mirror theirs)
HistoryEvent   id, download_id, at, event, detail    evidence: inferred   confidence: guess
```

Relationships: Category 1-n Download; Queue 1-n Download (ordered); Queue 1-1 QueueSchedule;
Download 1-n Segment; GrabberProject 1-n GrabberFile; GrabberProject 0-1 QueueSchedule;
Category 0-n FileTypeRule; MediaStream 0-1 Download.

## Feature matrix

See `features.csv` — 63 rows. Must: 21, should: 18, could: 18, skip: 6.

## Out of scope (cannot or should not be cloned)

- **Their name, logo, icon, toolbar skins and installer branding.** The whole visual identity
  is theirs. `/replica-brand` replaces all of it before anything ships.
- **DRM-protected streams** (Widevine, PlayReady, FairPlay). Not a capability gap — stripping
  DRM is illegal under the DMCA and equivalents, and IDM does not do it either. The app must
  detect a protected stream and decline, not attempt it.
- **Sites whose terms forbid downloading.** YouTube's ToS is the obvious one. IDM ships the
  panel and leaves the liability with the user; that is a choice you are making too, and it
  is the single biggest legal exposure in this project. Decide it deliberately, not by default.
- **Their 50+ language translations.** Human translation work you would have to redo.
- **The "up to 8x faster" claim.** Marketing, and their own meta tags say 5x and 10x on the same
  site. Real speedup is whatever the server's per-connection throttling allows. Do not repeat
  a number you have not measured.
- **Their registration/serial system, affiliate programme and "Tell a Friend".** Build your own
  licensing; their scheme is also the single most-pirated thing about the product, which is a
  lesson, not a model.
- **Patent-encumbered codecs.** If you bundle ffmpeg to mux audio+video, H.264/HEVC licensing
  is a real question for a paid product. Muxing already-encoded streams without re-encoding is
  the safer path.
- **Their 20+ years of per-site video-recognition fixes.** Not a feature, a maintenance treadmill
  — their changelog is mostly "resolved problems with video recognition on several web sites",
  release after release. This is the hidden cost of shipping a video downloader at all.

## Size

Screens 20, flows 10, entities 14.

Hard parts, in order:
1. **The segmented download engine** — range requests, dynamic re-splitting, per-segment retry,
   an on-disk segment map that survives a kill -9, and correct reassembly. This is the product.
2. **Browser integration** — a Manifest V3 extension per browser plus native messaging to the
   desktop app, and MV3's service-worker lifecycle makes request interception genuinely awkward.
   (You have already been here with E:\VideoButton.)
3. **The video grabber** — HLS/DASH manifest parsing, separate audio+video muxing, and endless
   per-site breakage.
4. **Windows native shell** — installer, per-user vs machine install, file associations, tray,
   autostart, "run as admin" for registry integration, code signing (a download manager that
   isn't signed will be eaten alive by SmartScreen and antivirus).
5. **Site spider** — crawl politeness, depth limits, link rewriting for offline browsing.
6. **Licensing + update channel** — key validation offline, and a signed auto-updater.

Size: **XL for full parity.** The honest slice:
- **S (a weekend):** engine spike — segmented download of one URL, resumable, CLI only.
- **M (a few weeks):** F02 + F04 + S01 + S02 + S03 + S13 + S18 — a real, installed, shippable
  download manager with browser integration. This is where I would stop and ship.
- **L (a quarter):** + scheduler/queues (F07, F08), categories, full options, video panel (F05).
- **XL:** + site grabber (F09), skins, 50 languages, licensing, auto-update.

## Next step

`/replica-architect` — turn the model above into real SQLite DDL and a C#/.NET 8 + WPF
module layout: `Engine` (segment scheduler, range probing, segment-map persistence),
`Store` (SQLite via EF Core or Dapper), `Shell` (WPF views, tray, drop target),
`Bridge` (native-messaging host) and `Setup` (WiX or Inno installer).

### What the slice decision means for the matrix

In scope for this build (the 21 `must` rows): the engine, the list, the two dialogs, the
extension + bridge, installer/tray/icon/autostart, save folders, signing.

Deferred but already mapped: everything marked `should` and `could`. Leave their `clone`
column at `no` — `/replica-diff` weights by priority, so deferring a `could` row costs
almost nothing against the parity score, while a missing `must` row costs a lot.

### Portfolio-piece notes

- The segment chart in S03 is the single most demo-able thing in this app. It is what makes
  an invisible engine visible in a screenshot or a GIF. Build it properly, not as an
  afterthought.
- Resume-after-kill is the demo that separates this from a weekend project. A README clip of
  the process being killed at 40% and picking up at 40% is worth more than ten features.
- The video panel sitting out of phase 1 also removes the project's whole legal exposure.
  Keep it out until there is a reason to take that on.
- Signing is listed as `must` because SmartScreen will flag an unsigned download manager —
  but for a portfolio build, an unsigned local install is fine. Note the gap in the README
  rather than spending on a certificate.
