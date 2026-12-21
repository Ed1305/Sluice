"""
Generates the Sluice app icon.

The mark: three parallel channels of different lengths running into a gate, over a download
arrow -- segmented downloading, drawn literally. Original work; it carries nothing of the
app studied during recon.

    python3 tools/make-icon.py
"""
from PIL import Image, ImageDraw

TEAL_DARK = (14, 108, 132)
TEAL = (19, 152, 190)
TEAL_LIGHT = (72, 200, 232)
WHITE = (255, 255, 255)

SS = 8  # supersample factor; the output sizes are tiny so this is cheap


def draw(size):
    s = size * SS
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))

    radius = int(s * 0.22)
    mask = Image.new("L", (s, s), 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, s - 1, s - 1], radius=radius, fill=255)

    grad = Image.new("RGBA", (1, s))
    for y in range(s):
        t = y / max(s - 1, 1)
        grad.putpixel((0, y), (
            int(TEAL[0] + (TEAL_DARK[0] - TEAL[0]) * t),
            int(TEAL[1] + (TEAL_DARK[1] - TEAL[1]) * t),
            int(TEAL[2] + (TEAL_DARK[2] - TEAL[2]) * t),
            255,
        ))
    img.paste(grad.resize((s, s)), (0, 0), mask)

    d = ImageDraw.Draw(img)

    # three channels of different lengths: the segments, mid-transfer
    bar_h = int(s * 0.088)
    gap = int(s * 0.068)
    left = int(s * 0.235)
    top = int(s * 0.215)
    full = int(s * 0.53)

    for i, frac in enumerate((1.0, 0.58, 0.80)):
        y = top + i * (bar_h + gap)
        w = int(full * frac)
        colour = WHITE if i == 0 else TEAL_LIGHT
        d.rounded_rectangle([left, y, left + w, y + bar_h], radius=bar_h // 2, fill=colour)

    # the download arrow: stem plus head, centred under the channels, so the mark reads as
    # "downloading in parallel" rather than as a bar chart
    bars_bottom = top + 3 * bar_h + 2 * gap
    cx = s // 2
    stem_w = int(s * 0.072)
    stem_top = bars_bottom + int(s * 0.075)
    stem_bottom = stem_top + int(s * 0.115)
    d.rounded_rectangle(
        [cx - stem_w // 2, stem_top, cx + stem_w // 2, stem_bottom],
        radius=int(s * 0.018), fill=WHITE)

    arm = int(s * 0.135)
    d.polygon(
        [(cx - arm, stem_bottom - int(s * 0.005)),
         (cx + arm, stem_bottom - int(s * 0.005)),
         (cx, stem_bottom + int(s * 0.125))],
        fill=WHITE)

    return img.resize((size, size), Image.LANCZOS)


def main():
    sizes = [16, 20, 24, 32, 48, 64, 128, 256]
    frames = [draw(n) for n in sizes]
    frames[-1].save(
        "src/Sluice.App/Assets/sluice.ico",
        format="ICO",
        sizes=[(n, n) for n in sizes],
        append_images=frames[:-1],
    )
    for n in (16, 32, 48, 128):
        draw(n).save("src/Sluice.Extension/icons/icon%d.png" % n)
    draw(256).save("src/Sluice.App/Assets/sluice-256.png")
    print("wrote sluice.ico (%s) + extension PNGs" % ", ".join(str(n) for n in sizes))


if __name__ == "__main__":
    main()
