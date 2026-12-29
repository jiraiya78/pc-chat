"""Turns the frames from `PC-Chat.exe --demo <dir>` into docs/: screenshots, demo.mp4 and demo.gif.
Needs Pillow and PyAV.  Usage: python render_demo.py <dir> [--sheet]"""
import bisect, json, sys
from pathlib import Path
import av
from PIL import Image, ImageDraw, ImageFont

src = Path(sys.argv[1])
root = Path(__file__).resolve().parent.parent
docs = root / "docs"
data = json.loads((src / "demo.json").read_text())
times = [t - data["start"] for t in data["frames"]]
events = [dict(e, t=e["t"] - data["start"]) for e in data["events"]]
W, H, FPS, END = 1920, 1080, 30, 3.0


def font(name, size):
    return ImageFont.truetype(str(root / "Fonts" / name), size)


title, small, keyfont, big = font("Inter-SemiBold.ttf", 40), font("Inter-Medium.ttf", 22), font("Inter-SemiBold.ttf", 28), font("Inter-SemiBold.ttf", 92)
icon = Image.open(docs / "icon.png").convert("RGBA")
tiny = icon.resize((28, 28), Image.LANCZOS)
BACK, INK, MUTED = (0xE7, 0xD6, 0xBC), (0x3F, 0x2D, 0x1D), (0x7E, 0x65, 0x4C)
XS, TOP, BAR = (95, 1007), 82, 44
# Once the third PC joins (the "three" event) all three are drawn smaller, side by side.
NAMES, XS3, W3, TOP3 = ("Office-PC", "Laptop", "Studio-PC"), (15, 650, 1285), 620, 200


def framed(content, name):
    w, h = content.size
    dark = sum(content.getpixel((4, 4))[:3]) < 300
    frame = Image.new("RGB", (w, h + BAR), (0x21, 0x1B, 0x15) if dark else (0xFB, 0xF6, 0xEE))
    frame.paste(content, (0, BAR))
    d = ImageDraw.Draw(frame)
    ink = (0xF1, 0xE7, 0xDA) if dark else INK
    frame.paste(tiny, (16, 9), tiny)
    d.text((54, BAR / 2), name, font=small, fill=ink, anchor="lm")
    d.line([(w - 36, 16), (w - 24, 28)], fill=ink, width=2)
    d.line([(w - 36, 28), (w - 24, 16)], fill=ink, width=2)
    return frame


def compose(contents, caption):
    three = len(contents) == 3
    canvas = Image.new("RGB", (W, H), BACK)
    ImageDraw.Draw(canvas).text((W / 2, 120 if three else 42), caption, font=title, fill=INK, anchor="mm")
    for n, content in enumerate(contents):
        frame = framed(content, NAMES[n])
        x, top = (XS3[n], TOP3) if three else (XS[n], TOP)
        if three:
            frame = frame.resize((W3, round(frame.height * W3 / frame.width)), Image.LANCZOS)
        w, h = frame.size
        mask = Image.new("L", frame.size)
        ImageDraw.Draw(mask).rounded_rectangle([0, 0, w - 1, h - 1], radius=14, fill=255)
        ImageDraw.Draw(canvas).rounded_rectangle([x + 4, top + 8, x + w + 3, top + h + 7], radius=14, fill=(0xD0, 0xBA, 0x97))
        canvas.paste(frame, (x, top), mask)
    return canvas


def cursor(d, x, y):
    shape = [(0, 0), (0, 30), (8, 23), (13, 35), (19, 32), (14, 21), (24, 21)]
    d.polygon([(x + px, y + py) for px, py in shape], fill=(255, 255, 255), outline=(30, 20, 10), width=2)


cache = {}


joined = next(e["t"] for e in events if e["kind"] == "three")


def shot_at(t):
    i = max(0, bisect.bisect_right(times, t) - 1)
    if i not in cache:
        cache.clear()
        count = 3 if (src / f"f{i:04}-2.jpg").exists() else 2
        cache[i] = [Image.open(src / f"f{i:04}-{k}.jpg").convert("RGB") for k in range(count)]
    return cache[i]


clicks = [e for e in events if e["kind"] == "click"]
captions = [e for e in events if e["kind"] == "caption"]
keys = [e for e in events if e["kind"] == "key"]


def place(c):
    if c["t"] < joined:
        return XS[c["win"]] + c["x"], TOP + BAR + c["y"]
    k = W3 / width
    return XS3[c["win"]] + c["x"] * k, TOP3 + (BAR + c["y"]) * k


def frame_at(t):
    caption = next((c["text"] for c in reversed(captions) if c["t"] <= t), captions[0]["text"])
    img = compose(shot_at(t), caption)
    d = ImageDraw.Draw(img, "RGBA")
    for k in keys:
        if 0 <= t - k["t"] + 0.15 < 1.2:
            cx, cy = (XS3[k["win"]] + W3 / 2, H - 150) if k["t"] >= joined else (XS[k["win"]] + width / 2, H - 190)
            wide = d.textlength(k["text"], font=keyfont) / 2 + 28
            d.rounded_rectangle([cx - wide, cy - 30, cx + wide, cy + 30], radius=12, fill=(63, 45, 29, 235))
            d.text((cx, cy), k["text"], font=keyfont, fill=(255, 246, 232), anchor="mm")
    # The pointer glides to each click, then rests there for a moment.
    pos = (W / 2, H - 140)
    for c in clicks:
        target = place(c)
        if t < c["t"] - 0.6:
            break
        u = min(1.0, (t - (c["t"] - 0.6)) / 0.55)
        u = u * u * (3 - 2 * u)
        if t < c["t"] + 0.8:
            x, y = pos[0] + (target[0] - pos[0]) * u, pos[1] + (target[1] - pos[1]) * u
            age = t - c["t"]
            if 0 <= age < 0.4:
                r = 12 + 90 * age
                d.ellipse([target[0] - r, target[1] - r, target[0] + r, target[1] + r], outline=(153, 96, 58, int(255 * (1 - age / 0.4))), width=5)
            cursor(d, x, y)
        pos = target
    return img


def end_card():
    img = Image.new("RGB", (W, H), BACK)
    large = icon.resize((220, 220), Image.LANCZOS)
    img.paste(large, (W // 2 - 110, 230), large)
    d = ImageDraw.Draw(img)
    d.text((W / 2, 560), "PC-Chat", font=big, fill=INK, anchor="mm")
    d.text((W / 2, 660), "Text and files between your devices on the same network", font=title, fill=INK, anchor="mm")
    d.text((W / 2, 740), "github.com/jiraiya78/pc-chat", font=keyfont, fill=MUTED, anchor="mm")
    return img


width = shot_at(0)[0].width
length = times[-1]
if "--sheet" in sys.argv:
    picks = [1.0, 5.4, 12.0, joined + 1.5, joined + 4.0, joined + 6.5, joined + 9.5, joined + 14.0, length - 0.5]
    sheet = Image.new("RGB", (1920, 1080))
    for n, t in enumerate(picks):
        sheet.paste(frame_at(t).resize((640, 360), Image.LANCZOS), ((n % 3) * 640, (n // 3) * 360))
    sheet.save(src / "sheet.png")
    sys.exit()

for name, caption in [("connect", "The other PC accepts before anything is shared"), ("chat-light", "Text and files, both ways"), ("chat-dark", "Dark theme")]:
    compose([Image.open(src / f"{name}-{k}.png").convert("RGB") for k in "ab"], caption).save(docs / f"{name}.png", optimize=True)
compose([Image.open(src / f"group-{k}.png").convert("RGB") for k in "abc"], "Group chat, with one PC as the host").save(docs / "group.png", optimize=True)

card = end_card()
out = av.open(str(docs / "demo.mp4"), "w")
stream = out.add_stream("libx264", rate=FPS)
stream.width, stream.height, stream.pix_fmt = W, H, "yuv420p"
stream.options = {"crf": "22", "preset": "slow"}
gif, GIF_FPS = [], 8
total = int((length + END) * FPS)
next_gif = 0.0
for n in range(total):
    t = n / FPS
    img = frame_at(t) if t <= length else card
    if t > length and t < length + 0.4:
        img = Image.blend(frame_at(length), card, (t - length) / 0.4)
    for packet in stream.encode(av.VideoFrame.from_image(img)):
        out.mux(packet)
    if t >= next_gif:
        gif.append(img.resize((960, 540), Image.LANCZOS))
        next_gif += 1 / GIF_FPS
for packet in stream.encode():
    out.mux(packet)
out.close()

# One palette for the whole GIF, taken from a light, a dark and the end frame, so colours don't flicker.
sample = Image.new("RGB", (960, 1620))
for row, img in enumerate((gif[int(len(gif) * 0.55)], gif[int((length - 0.5) * GIF_FPS)], gif[-1])):
    sample.paste(img, (0, row * 540))
palette = sample.quantize(colors=200, method=Image.Quantize.MEDIANCUT)
frames = [f.quantize(palette=palette, dither=Image.Dither.NONE) for f in gif]
frames[0].save(docs / "demo.gif", save_all=True, append_images=frames[1:], duration=1000 // GIF_FPS, loop=0, optimize=True)
print(f"{length + END:.1f} s, {total} frames")
