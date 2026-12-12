"""Draws the sample site's lead images: layered mountain and fjord silhouettes in a muted Nordic palette.

The images are made here rather than downloaded, so they carry no licence but the repository's. Run it from anywhere
with Python 3 and Pillow (`python3 samples/seed/images.py`); it writes the JPEGs into files/ beside it. The output is
deterministic: the same seed draws the same ridges.
"""

import math
import random
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter

WIDTH, HEIGHT = 1600, 900
OUT = Path(__file__).resolve().parent / "files"


def lerp(a, b, t):
    return tuple(round(x + (y - x) * t) for x, y in zip(a, b))


def sky(draw, top, bottom, horizon):
    for y in range(HEIGHT):
        draw.line([(0, y), (WIDTH, y)], fill=lerp(top, bottom, min(1.0, y / horizon)))


def ridge(rng, base, roughness, peaks):
    """A ridgeline by midpoint displacement, lifted by a few broad peaks."""
    n = 257
    ys = [0.0] * n
    step, scale = n - 1, roughness
    while step > 1:
        half = step // 2
        for i in range(half, n, step):
            ys[i] = (ys[i - half] + ys[i + half]) / 2 + rng.uniform(-scale, scale)
        step, scale = half, scale * 0.55
    points = []
    for i, dy in enumerate(ys):
        x = i * WIDTH / (n - 1)
        lift = sum(h * math.exp(-(((x - px) / w) ** 2)) for px, w, h in peaks)
        points.append((x, base + dy - lift))
    return points


def layer(draw, points, colour):
    draw.polygon(points + [(WIDTH, HEIGHT), (0, HEIGHT)], fill=colour)


def mountains(draw, rng, layers):
    for base, roughness, peaks, colour in layers:
        layer(draw, ridge(rng, base, roughness, peaks), colour)


def water(image, horizon, tint):
    """A fjord: the scene above the horizon mirrored, softened and tinted."""
    depth = HEIGHT - horizon
    above = image.crop((0, horizon - depth, WIDTH, horizon))
    mirror = above.transpose(Image.Transpose.FLIP_TOP_BOTTOM)
    mirror = mirror.filter(ImageFilter.GaussianBlur(3))
    mirror = Image.blend(mirror, Image.new("RGB", mirror.size, tint), 0.35)
    draw = ImageDraw.Draw(mirror)
    rng = random.Random(7)
    for _ in range(140):
        y = rng.randrange(0, HEIGHT - horizon)
        x = rng.randrange(0, WIDTH)
        length = rng.randrange(20, 160)
        draw.line([(x, y), (x + length, y)], fill=lerp(tint, (255, 255, 255), 0.25), width=1)
    image.paste(mirror, (0, horizon))


def sun(draw, x, y, r, colour):
    draw.ellipse([x - r, y - r, x + r, y + r], fill=colour)


def autumn_fjord():
    rng = random.Random(11)
    image = Image.new("RGB", (WIDTH, HEIGHT))
    draw = ImageDraw.Draw(image)
    horizon = 600
    sky(draw, (214, 196, 170), (240, 222, 196), horizon)
    sun(draw, 1150, 300, 70, (246, 232, 206))
    mountains(draw, rng, [
        (470, 60, [(400, 260, 180), (1200, 200, 120)], (164, 160, 158)),
        (520, 50, [(250, 180, 110), (900, 260, 150)], (122, 116, 110)),
        (575, 30, [(1350, 220, 90)], (150, 92, 58)),
        (600, 12, [], (96, 74, 58)),
    ])
    water(image, horizon, (74, 88, 96))
    return image


def ridge_dawn():
    rng = random.Random(23)
    image = Image.new("RGB", (WIDTH, HEIGHT))
    draw = ImageDraw.Draw(image)
    sky(draw, (58, 72, 102), (232, 170, 136), 620)
    sun(draw, 420, 520, 60, (250, 214, 168))
    mountains(draw, rng, [
        (560, 70, [(300, 220, 170), (1100, 300, 240)], (120, 108, 134)),
        (640, 60, [(700, 260, 200), (1450, 200, 150)], (84, 78, 104)),
        (760, 40, [(200, 260, 160), (1000, 320, 220)], (52, 52, 74)),
    ])
    # The nearest ridge, with a trail just below its crest.
    near = ridge(rng, 880, 20, [(1300, 300, 170), (300, 260, 60)])
    layer(draw, near, (30, 32, 48))
    draw.line([(x, y + 14) for x, y in near], fill=(206, 150, 120), width=3, joint="curve")
    return image


def tent_night():
    rng = random.Random(5)
    image = Image.new("RGB", (WIDTH, HEIGHT))
    draw = ImageDraw.Draw(image)
    sky(draw, (20, 30, 52), (64, 86, 112), 700)
    for _ in range(220):
        x, y = rng.randrange(WIDTH), rng.randrange(520)
        shade = rng.randrange(170, 255)
        draw.point((x, y), fill=(shade, shade, min(255, shade + 10)))
    sun(draw, 1280, 170, 46, (232, 234, 222))
    mountains(draw, rng, [
        (560, 60, [(500, 280, 220), (1300, 220, 160)], (58, 76, 98)),
        (680, 40, [(900, 300, 140)], (38, 52, 68)),
        (790, 16, [], (24, 34, 44)),
    ])
    # A small tent, lit from inside.
    cx, base = 720, 800
    draw.polygon([(cx - 120, base), (cx, base - 110), (cx + 120, base)], fill=(212, 150, 74))
    draw.polygon([(cx - 26, base), (cx, base - 70), (cx + 26, base)], fill=(250, 214, 150))
    draw.line([(cx - 120, base), (cx + 120, base)], fill=(24, 34, 44), width=3)
    return image


def main():
    OUT.mkdir(exist_ok=True)
    for name, draw in [("autumn-fjord.jpg", autumn_fjord), ("ridge-dawn.jpg", ridge_dawn), ("tent-night.jpg", tent_night)]:
        draw().save(OUT / name, "JPEG", quality=82, optimize=True, progressive=True)
        print(name, (OUT / name).stat().st_size, "bytes")


if __name__ == "__main__":
    main()
