"""Draws Mailroom's icons into Mailroom/Assets: the app icon (the mockup's envelope, #60CDFF, on the night-sky colours)
and the taskbar badges Badge1.ico to Badge9.ico and Badge9plus.ico. Each size is drawn on its own at 8x and scaled down.

    python tools/icons.py        (needs Pillow, and Segoe UI Bold from Windows)
"""
import os
from PIL import Image, ImageDraw, ImageFont

ASSETS = os.path.join(os.path.dirname(__file__), "..", "Mailroom", "Assets")
BLUE = (0x60, 0xCD, 0xFF, 255)
K = 8


def app_icon(size):
    s = size * K
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    # Rounded square, top to bottom #18203A -> #2A3350, like the window background.
    grad = Image.new("RGBA", (s, s))
    gd = ImageDraw.Draw(grad)
    for y in range(s):
        t = y / (s - 1)
        c = tuple(round(a + (b - a) * t) for a, b in zip((0x18, 0x20, 0x3A), (0x2A, 0x33, 0x50)))
        gd.line([(0, y), (s, y)], fill=c + (255,))
    mask = Image.new("L", (s, s), 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, s - 1, s - 1], radius=round(s * 0.22), fill=255)
    img.paste(grad, (0, 0), mask)
    # Envelope from the mockup's 24-unit icon (rect 3,5 18x14 rx2, flap 3,7 -> 12,13 -> 21,7), 86% of the width: the navy
    # tile all but disappears on a dark taskbar, so the envelope is what has to look as big as the other apps' icons.
    u = s * 0.86 / 18
    ox, oy = (s - 18 * u) / 2 - 3 * u, (s - 14 * u) / 2 - 5 * u
    p = lambda x, y: (ox + x * u, oy + y * u)
    w = max(round(s * (0.09 if size <= 24 else 0.075)), K)  # thicker lines when small so they survive scaling
    d.rounded_rectangle([p(3, 5), p(21, 19)], radius=round(2 * u), outline=BLUE, width=w)
    d.line([p(3.6, 7), p(12, 13), p(20.4, 7)], fill=BLUE, width=w, joint="curve")
    return img.resize((size, size), Image.LANCZOS)


def badge(size, text):
    # The taskbar draws this over the bottom-right corner of the app icon: a blue disc with the count in the window's dark
    # navy, inside a navy ring so it stands apart from the blue envelope under it.
    navy = (0x12, 0x18, 0x2C, 255)
    s = size * K
    img = Image.new("RGBA", (s, s), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    ring = max(round(s * 0.08), K)
    d.ellipse([0, 0, s - 1, s - 1], fill=navy)
    d.ellipse([ring, ring, s - 1 - ring, s - 1 - ring], fill=BLUE)
    font = ImageFont.truetype("segoeuib.ttf", round(s * (0.7 if len(text) == 1 else 0.54)))
    l, t, r, b = d.textbbox((0, 0), text, font=font)
    d.text(((s - (r - l)) / 2 - l, (s - (b - t)) / 2 - t), text, font=font, fill=navy)
    return img.resize((size, size), Image.LANCZOS)


def save(path, draw, sizes):
    imgs = [draw(n) for n in sizes]
    imgs[-1].save(path, format="ICO", sizes=[(n, n) for n in sizes], append_images=imgs[:-1])
    print("wrote", os.path.normpath(path))


save(os.path.join(ASSETS, "Mailroom.ico"), app_icon, [16, 20, 24, 32, 40, 48, 64, 96, 128, 256])
# Overlay icons are shown at the small icon size: 16 px at 100% scaling up to 48 px at 300%.
for n in range(1, 10):
    save(os.path.join(ASSETS, f"Badge{n}.ico"), lambda size: badge(size, str(n)), [16, 20, 24, 32, 40, 48])
save(os.path.join(ASSETS, "Badge9plus.ico"), lambda size: badge(size, "9+"), [16, 20, 24, 32, 40, 48])
