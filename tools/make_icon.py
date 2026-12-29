"""Draws app.ico: a cream chat bubble on a desert-brown rounded tile. Needs Pillow."""
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

BROWN, DEEP, CREAM = (0x99, 0x60, 0x3A), (0x7C, 0x4A, 0x2A), (0xFF, 0xF6, 0xE8)
root = Path(__file__).resolve().parent.parent


def draw(size):
    n = 1024  # drawn large, then scaled down for smooth edges
    tile = Image.new("RGBA", (n, n))
    shade = Image.new("RGBA", (n, n))
    d = ImageDraw.Draw(shade)
    for y in range(n):
        t = y / n
        d.line([(0, y), (n, y)], fill=tuple(round(a + (b - a) * t) for a, b in zip((0xAC, 0x70, 0x46), DEEP)) + (255,))
    mask = Image.new("L", (n, n))
    ImageDraw.Draw(mask).rounded_rectangle([20, 20, n - 20, n - 20], radius=220, fill=255)
    tile.paste(shade, (0, 0), mask)
    d = ImageDraw.Draw(tile)
    small = size <= 24  # small sizes: a bigger bubble and no detail, so it stays readable
    box = [120, 160, 904, 750] if small else [176, 220, 848, 708]
    d.rounded_rectangle(box, radius=180 if small else 160, fill=CREAM)
    x, bottom = box[0], box[3]
    d.polygon([(x + 110, bottom - 40), (x + 70, bottom + (160 if small else 140)), (x + 330, bottom - 10)], fill=CREAM)
    if not small:
        for cx in (356, 512, 668):
            d.ellipse([cx - 50, 414, cx + 50, 514], fill=BROWN)
    return tile.resize((size, size), Image.LANCZOS)


sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256]
images = [draw(s) for s in sizes]
images[-1].save(root / "app.ico", sizes=[(s, s) for s in sizes], append_images=images[:-1])
(root / "docs").mkdir(exist_ok=True)
draw(256).save(root / "docs" / "icon.png")

# Android TV shows a wide banner on the home screen instead of the icon.
banner = Image.new("RGB", (320, 180), (0x21, 0x1B, 0x15))
tile = draw(96)
banner.paste(tile, (26, 42), tile)
ImageDraw.Draw(banner).text((136, 90), "PC-Chat", font=ImageFont.truetype(str(root / "Fonts" / "Inter-SemiBold.ttf"), 40), fill=CREAM, anchor="lm")
banner.save(root / "docs" / "banner.png")
