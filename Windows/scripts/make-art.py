"""Draws the app icon and the installer pictures (Pillow). Run from Windows/:
    python scripts/make-art.py"""
from PIL import Image, ImageDraw, ImageFilter, ImageFont

ORANGE, CYAN, TEXT = (255, 171, 69), (147, 236, 246), (243, 243, 250)


def font(size, weight="Bold"):
    return ImageFont.truetype(f"Fonts/Exo2-{weight}.ttf", max(1, round(size)))


def gradient(w, h, a, b):
    """Diagonal two-stop gradient."""
    small = Image.new("RGB", (64, 64))
    px = small.load()
    for y in range(64):
        for x in range(64):
            t = (x * 0.35 + y) / (63 * 1.35)
            px[x, y] = tuple(round(p + (q - p) * t) for p, q in zip(a, b))
    return small.resize((w, h), Image.BICUBIC)


def tile(size):
    """Raised slate tile with an orange BS, drawn at 4x."""
    s = size * 4
    img = Image.new("RGBA", (s, s))
    mask = Image.new("L", (s, s))
    r, pad = s * 0.24, s * 0.03
    ImageDraw.Draw(mask).rounded_rectangle((pad, pad, s - pad, s - pad), r, fill=255)
    img.paste(gradient(s, s, (99, 100, 127), (43, 45, 67)), (0, 0), mask)
    d = ImageDraw.Draw(img)
    d.rounded_rectangle((pad, pad, s - pad, s - pad), r, outline=(146, 148, 176), width=max(4, s // 56))
    d.text((s / 2, s / 2), "BS", font=font(s * (0.56 if size <= 24 else 0.48)), fill=ORANGE, anchor="mm")
    return img.resize((size, size), Image.LANCZOS)


def wizard(w, h):
    k = w / 164
    img = gradient(w * 2, h * 2, (88, 89, 117), (27, 31, 50)).convert("RGBA")
    k *= 2
    t = round(64 * k)
    shadow = Image.new("RGBA", img.size)
    ImageDraw.Draw(shadow).rounded_rectangle((20 * k, 34 * k, 20 * k + t, 34 * k + t), 15 * k, fill=(10, 12, 26, 150))
    img.alpha_composite(shadow.filter(ImageFilter.GaussianBlur(8 * k)))
    img.alpha_composite(tile(t), (round(20 * k), round(26 * k)))
    d = ImageDraw.Draw(img)
    d.text((20 * k, 116 * k), "Bison", font=font(25 * k, "SemiBold"), fill=TEXT, anchor="ls", )
    d.text((20 * k, 143 * k), "Switcher", font=font(25 * k, "SemiBold"), fill=TEXT, anchor="ls")
    d.rounded_rectangle((16 * k, 210 * k, 148 * k, 284 * k), 13 * k, fill=(23, 26, 43))
    d.line((30 * k, 284 * k, 134 * k, 284 * k), fill=(104, 106, 134), width=round(k))
    d.text((30 * k, 239 * k), "ghbdsn", font=font(19 * k, "SemiBold"), fill=ORANGE, anchor="ls")
    d.text((30 * k, 269 * k), "привіт", font=font(19 * k, "SemiBold"), fill=CYAN, anchor="ls")
    return img.convert("RGB").resize((w, h), Image.LANCZOS)


SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]
for path in ("BisonSwitcher.ico", "installer/art/BisonSwitcher.ico"):
    tiles = [tile(s) for s in SIZES]
    tiles[-1].save(path, sizes=[(s, s) for s in SIZES], append_images=tiles[:-1])
for pct, w, h, small in ((100, 164, 314, 55), (125, 205, 392, 69), (150, 246, 471, 82),
                         (175, 287, 550, 96), (200, 328, 628, 110), (250, 410, 785, 138)):
    wizard(w, h).save(f"installer/art/wizard-{pct}.bmp")
    bg = Image.new("RGB", (small, small), "white")
    t = tile(small)
    bg.paste(t, (0, 0), t)
    bg.save(f"installer/art/wizard-small-{pct}.bmp")
