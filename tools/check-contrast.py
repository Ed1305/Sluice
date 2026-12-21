"""
WCAG 2.1 contrast checker for the Sluice palette.

Run it after any change to Themes/Dark.xaml or Themes/Light.xaml:

    python3 tools/check-contrast.py

Exits non-zero if any pair drops below its requirement, so it can go in CI.
"""
import sys

# role -> (dark, light)
PALETTE = {
    "BgWindow":      ("#14181B", "#F5F7F8"),
    "BgSurface":     ("#1B2125", "#FFFFFF"),
    "BgSelected":    ("#0E7C9B", "#0E7C9B"),
    "TextPrimary":   ("#E6EDF0", "#151E23"),
    "TextSecondary": ("#93A4AD", "#5A6B75"),
    "TextDisabled":  ("#5C6B74", "#7E8D97"),
    "TextOnAccent":  ("#FFFFFF", "#FFFFFF"),
    "Accent":        ("#1398BE", "#0E7C9B"),
}

# (foreground role, background role, required ratio, note)
PAIRS = [
    ("TextPrimary",   "BgWindow",   4.5, "body text"),
    ("TextPrimary",   "BgSurface",  4.5, "body text on chrome"),
    ("TextSecondary", "BgWindow",   4.5, "captions"),
    ("TextDisabled",  "BgWindow",   3.0, "disabled, exempt from 4.5"),
    ("TextOnAccent",  "BgSelected", 4.5, "selected row text"),
    ("TextOnAccent",  "Accent",     3.0, "primary button face"),
    ("Accent",        "BgWindow",   3.0, "progress bar"),
]


def luminance(value):
    h = value.lstrip("#")
    channels = [int(h[i:i + 2], 16) / 255 for i in (0, 2, 4)]
    channels = [c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4 for c in channels]
    return 0.2126 * channels[0] + 0.7152 * channels[1] + 0.0722 * channels[2]


def contrast(a, b):
    la, lb = luminance(a), luminance(b)
    hi, lo = max(la, lb), min(la, lb)
    return (hi + 0.05) / (lo + 0.05)


def main():
    failures = 0
    for index, theme in enumerate(("dark", "light")):
        print(f"\n{theme}")
        for fg, bg, need, note in PAIRS:
            ratio = contrast(PALETTE[fg][index], PALETTE[bg][index])
            ok = ratio >= need
            failures += 0 if ok else 1
            flag = "ok  " if ok else "FAIL"
            print(f"  {flag} {ratio:5.2f}:1  (needs {need:.1f})  {fg} on {bg} — {note}")

    print()
    if failures:
        print(f"{failures} pair(s) below requirement")
        return 1
    print("all pairs meet WCAG 2.1 AA")
    return 0


if __name__ == "__main__":
    sys.exit(main())
