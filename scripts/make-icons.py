"""Build every Vision icon (Windows + macOS) from the one skull artwork.

usage: python3 make_icons.py <source image> <vision-windows dir> <vision-mac dir>
"""
import os, shutil, subprocess, sys, tempfile
from PIL import Image, ImageFilter, ImageDraw

src_path, win, mac = sys.argv[1:4]
src = Image.open(src_path).convert("RGB")
W, H = src.size

# 1. Cut the dark squircle out of the black surround. Outside is pure black, the squircle body is
#    never darker than ~20, so luminance near the edges gives an anti-aliased alpha.
lum = src.convert("L")
band = 340  # the corners curve in over ~300px
alpha = Image.new("L", src.size, 255)
ap, lp = alpha.load(), lum.load()
for y in range(H):
    for x in range(W):
        if x < band or y < band or x >= W - band or y >= H - band:
            ap[x, y] = min(255, lp[x, y] * 255 // 18)
# Fill any dark pixel inside the body (shadows) so only the true outside is transparent:
# flood the outside from the border; everything not reached is opaque.
mask = Image.new("L", src.size, 0)
outside = lum.point(lambda v: 255 if v <= 10 else 0)
ImageDraw.floodfill(outside, (0, 0), 128)
op, mp = outside.load(), mask.load()
for y in range(H):
    for x in range(W):
        mp[x, y] = 0 if op[x, y] == 128 else 255
mask = mask.filter(ImageFilter.MaxFilter(3))  # keep the AA edge pixels
alpha = Image.composite(alpha, Image.new("L", src.size, 0), mask)
# Everything more than a few pixels inside the outline is fully opaque, however dark.
core = mask.filter(ImageFilter.MinFilter(9)).load()
ap = alpha.load()
for y in range(H):
    for x in range(W):
        if core[x, y] == 255:
            ap[x, y] = 255
icon = src.copy()
icon.putalpha(alpha)
bbox = alpha.point(lambda v: 255 if v > 8 else 0).getbbox()
side = max(bbox[2] - bbox[0], bbox[3] - bbox[1])
cx, cy = (bbox[0] + bbox[2]) / 2, (bbox[1] + bbox[3]) / 2
body = icon.crop((int(cx - side / 2), int(cy - side / 2), int(cx + side / 2), int(cy + side / 2)))
print("squircle", bbox, "side", side)


def full_bleed(size):
    """The squircle filling the canvas, with a hair of margin (Windows icons, in-app logo)."""
    m = round(size * 0.02)
    inner = size - 2 * m
    im = body.resize((inner, inner), Image.LANCZOS)
    if size <= 48:
        im = im.filter(ImageFilter.UnsharpMask(radius=0.6, percent=60, threshold=1))
    out = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    out.alpha_composite(im, (m, m))
    return out


def mac_grid(size):
    """Apple's icon grid: 824/1024 body, centered a touch high, soft drop shadow."""
    s = size / 1024
    inner = round(824 * s)
    im = body.resize((inner, inner), Image.LANCZOS)
    if size <= 64:
        im = im.filter(ImageFilter.UnsharpMask(radius=0.6, percent=60, threshold=1))
    out = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    x = (size - inner) // 2
    y = x - round(10 * s)
    if size >= 64:
        sh = Image.new("RGBA", (size, size), (0, 0, 0, 0))
        a = im.getchannel("A").point(lambda v: v * 0.45)
        sh.paste(Image.new("RGBA", im.size, (0, 0, 0, 255)), (x, y + round(12 * s)), a)
        sh = sh.filter(ImageFilter.GaussianBlur(14 * s))
        out.alpha_composite(sh)
    out.alpha_composite(im, (x, y))
    return out


# ---------- Windows ----------
A = os.path.join(win, "assets")
master = full_bleed(1024)
master.save(os.path.join(A, "logo-1024.png"), optimize=True)
full_bleed(512).save(os.path.join(A, "logo.png"), optimize=True)
full_bleed(256).save(os.path.join(A, "logo-256.png"), optimize=True)
ico_sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
frames = [full_bleed(s) for s in ico_sizes]
frames[-1].save(os.path.join(A, "vision.ico"), format="ICO", sizes=[(s, s) for s in ico_sizes],
                append_images=frames[:-1])

I = os.path.join(win, "installer")
# Wizard side panel: dark, like the icon's own ground, with the icon in the middle.
def wizard_large(w, h):
    bg = Image.new("RGBA", (w, h))
    top, bot = (34, 33, 32), (12, 12, 12)
    d = ImageDraw.Draw(bg)
    for y in range(h):
        t = y / (h - 1)
        d.line([(0, y), (w, y)], fill=tuple(round(top[i] + (bot[i] - top[i]) * t) for i in range(3)) + (255,))
    # warm glow behind the icon, echoing the amber eye
    glow = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    gd = ImageDraw.Draw(glow)
    r = w * 0.55
    gd.ellipse([w / 2 - r, h * 0.46 - r, w / 2 + r, h * 0.46 + r], fill=(255, 150, 30, 38))
    bg.alpha_composite(glow.filter(ImageFilter.GaussianBlur(w * 0.18)))
    s = round(w * 0.62)
    bg.alpha_composite(full_bleed(1024).resize((s, s), Image.LANCZOS), ((w - s) // 2, round(h * 0.46 - s / 2)))
    return bg.convert("RGB")

for name, (w, h) in {"wizard-large.png": (164, 314), "wizard-large-150.png": (246, 471),
                     "wizard-large-2x.png": (328, 628)}.items():
    wizard_large(w, h).save(os.path.join(I, name), optimize=True)
for name, s in {"wizard-small.png": 55, "wizard-small-150.png": 83, "wizard-small-2x.png": 110}.items():
    full_bleed(s).save(os.path.join(I, name), optimize=True)
for name, s in {"wizard-small.bmp": 55, "wizard-small-2x.bmp": 110}.items():
    white = Image.new("RGBA", (s, s), (255, 255, 255, 255))
    white.alpha_composite(full_bleed(s))
    white.convert("RGB").save(os.path.join(I, name))

# ---------- macOS ----------
L = os.path.join(mac, "assets", "logo")
mac_grid(1024).save(os.path.join(L, "logo.png"), optimize=True)
tmp = tempfile.mkdtemp()
iconset = os.path.join(tmp, "AppIcon.iconset")
os.makedirs(iconset)
for base in [16, 32, 128, 256, 512]:
    mac_grid(base).save(os.path.join(iconset, f"icon_{base}x{base}.png"))
    mac_grid(base * 2).save(os.path.join(iconset, f"icon_{base}x{base}@2x.png"))
subprocess.run(["iconutil", "-c", "icns", iconset, "-o", os.path.join(L, "AppIcon.icns")], check=True)
shutil.rmtree(tmp)
print("done")
