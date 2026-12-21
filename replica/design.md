# Design system: Sluice

Original throughout. Nothing here is taken from the app studied in `recon.md` — not the
palette, not the icon, not the toolbar treatment.

## Direction

A download manager is a tool people leave running and glance at. So: low-chroma surfaces,
one saturated accent reserved for progress and primary actions, and nothing that competes
with the only thing on screen that moves.

Dark is the default. The app lives in a tray and gets opened at odd hours.

## Colour roles

Roles, not names, so the two theme dictionaries swap values and no control changes.

| role | dark | light | used for |
| --- | --- | --- | --- |
| BgWindow | `#14181B` | `#F5F7F8` | window behind everything |
| BgSurface | `#1B2125` | `#FFFFFF` | toolbar, sidebar, status bar |
| BgSurfaceAlt | `#222A2F` | `#EEF2F4` | inputs, column headers |
| BgHover | `#2A343A` | `#E2E9ED` | row and button hover |
| BgSelected | `#0E7C9B` | `#0E7C9B` | selected row |
| Border | `#2E383E` | `#D7E0E5` | hairlines, input outlines |
| TextPrimary | `#E6EDF0` | `#151E23` | body |
| TextSecondary | `#93A4AD` | `#5A6B75` | captions, column headers |
| TextDisabled | `#5C6B74` | `#7E8D97` | disabled controls |
| Accent | `#1398BE` | `#0E7C9B` | progress, primary button |
| AccentHover | `#19ADD6` | `#1398BE` | hover on the above |
| Success | `#3BAF6D` | `#2E9E5B` | complete |
| Warning | `#D9952B` | `#B9801F` | retrying |
| Danger | `#D65A4F` | `#C2453B` | error, destructive actions |

### Contrast

Measured, not estimated — `tools/check-contrast.py` computes these from the theme
dictionaries and exits non-zero on any failure, so it can sit in CI. Re-run it after any
palette change.

| pair | dark | light | needs |
| --- | --- | --- | --- |
| TextPrimary on BgWindow | 15.08:1 | 15.74:1 | 4.5 |
| TextPrimary on BgSurface | 13.74:1 | 16.91:1 | 4.5 |
| TextSecondary on BgWindow | 6.93:1 | 5.15:1 | 4.5 |
| TextDisabled on BgWindow | 3.24:1 | 3.18:1 | 3.0 (disabled is exempt from 4.5) |
| TextOnAccent on BgSelected | 4.80:1 | 4.80:1 | 4.5 |
| TextOnAccent on Accent | 3.35:1 | 4.80:1 | 3.0 (button face) |
| Accent on BgWindow | 5.32:1 | 4.47:1 | 3.0 (progress bar) |

Two of these started out failing and the checker caught both. The light theme originally
used `#9AA9B2` for disabled text (2.25:1, under the 3.0 floor) and the brighter `#1398BE`
for a selected row, which put white text at 3.35:1 against a 4.5 requirement. Both were
darkened. This is exactly the kind of thing that survives a visual review and fails an
audit, which is why the numbers are computed rather than eyeballed.

The remaining one to watch is white on the dark-theme accent at 3.35:1. It clears the
UI-component bar but not the small-text bar, so primary buttons use it at 13px semibold and
never smaller.

## Type

Segoe UI throughout — it is on every target machine and a download manager has no business
shipping a webfont.

| role | size | weight | use |
| --- | --- | --- | --- |
| Heading | 18 | SemiBold | dialog titles |
| Body | 13 | Regular | everything |
| Caption | 11 | Regular | column headers, field labels, hints |

Field labels are uppercase caption. Numbers in the list stay regular weight — bolding them
makes a busy list look alarming.

## Spacing

A 4pt grid. Three named paddings only: tight `6,4`, base `12,8`, roomy `16,12`. Dialogs use
a 20px margin, the toolbar 8px, list rows 3px vertical.

Radii: 3px for inputs and small chrome, 6px for cards and buttons. Nothing is fully rounded;
a pill-shaped button in a Win32 app looks like a web page that got lost.

## Components

| component | variants | states |
| --- | --- | --- |
| Button | tool (ghost), primary (accent) | default, hover, pressed, disabled |
| TextBox | single line | default, focus, invalid, disabled |
| ListView row | — | default, hover, selected |
| Column header | — | default, hover, sorted |
| ProgressBar | row (4px), dialog (6px) | determinate, hidden when size unknown |
| SegmentChart | — | track, done, active, boundary |
| TreeViewItem | category, state filter | default, selected, expanded |
| TabControl | — | selected, unselected |
| Tray icon | — | idle, active, paused |

### The segment chart

The one piece of custom drawing, and the piece that carries the product.

- Full width is the whole file. Each segment is drawn at its true offset, so the bars are a
  map of the file, not a legend.
- Filled portion uses Accent; a segment still in flight uses the lighter AccentActive, so
  you can see which connections are still working.
- A 1px hairline in BgWindow at each boundary, drawn only when the segment is wider than
  1.5px — below that the hairlines would eat the bar.
- 34px tall in the progress dialog. Big enough to read at a glance from across a desk, which
  is how people actually look at a download.

## What is deliberately missing

- **No skins.** The app studied in recon ships downloadable toolbar skins; that is a dead UI
  fashion and a pile of artwork to maintain.
- **No custom window chrome.** The standard Windows title bar behaves correctly with snap,
  high contrast and per-monitor DPI. Reimplementing it is a lot of work to end up slightly
  worse.
- **No icon font.** Text labels on the toolbar. They are unambiguous, they localise, and
  they do not need a legend.

## Known rough edge

`TabControl` in the Options window uses the stock WPF template, which does not pick up the
dark palette properly. It is the one control that still looks like a default. Restyling it
is a contained job and the first thing to fix in a visual pass.
