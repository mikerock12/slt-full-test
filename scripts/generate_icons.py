#!/usr/bin/env python3
"""Convert the generated icon artwork into transparent-corner PNG and multi-resolution ICO."""
from __future__ import annotations

import pathlib
import sys
from PIL import Image, ImageDraw, ImageChops

ROOT = pathlib.Path(__file__).resolve().parent.parent
ASSETS = ROOT / "assets"
APP_ASSETS = ROOT / "src" / "SltFullTest.App" / "Assets"

def crop_badge(img: Image.Image) -> Image.Image:
    rgb = img.convert("RGB")
    w, h = rgb.size
    # Detect bounding box of non-white badge
    bg = Image.new("RGB", (w, h), (255, 255, 255))
    diff = ImageChops.difference(rgb, bg).convert("L")
    # Threshold to ignore faint JPEG halos around white background
    mask = diff.point(lambda p: 255 if p > 22 else 0)
    bbox = mask.getbbox()
    if bbox:
        # Make square centered on bbox with slight inset to remove white anti-alias fringe
        x0, y0, x1, y1 = bbox
        bw, bh = x1 - x0, y1 - y0
        side = min(bw, bh)
        inset = max(4, int(side * 0.015))
        cx, cy = (x0 + x1) // 2, (y0 + y1) // 2
        half = (side // 2) - inset
        cropped = rgb.crop((cx - half, cy - half, cx + half, cy + half))
    else:
        cropped = rgb

    size = 1024
    resized = cropped.resize((size, size), Image.Resampling.LANCZOS).convert("RGBA")

    # Apply crisp rounded-square alpha mask matching Windows 11 / modern app icon geometry
    alpha = Image.new("L", (size, size), 0)
    draw = ImageDraw.Draw(alpha)
    radius = int(size * 0.21)
    draw.rounded_rectangle((0, 0, size - 1, size - 1), radius=radius, fill=255)
    resized.putalpha(alpha)
    return resized

def main() -> int:
    src = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else ASSETS / "app-icon-source.jpg"
    if not src.exists():
        print(f"Source image not found: {src}", file=sys.stderr)
        return 1

    ASSETS.mkdir(parents=True, exist_ok=True)
    APP_ASSETS.mkdir(parents=True, exist_ok=True)

    icon_rgba = crop_badge(Image.open(src))
    icon_512 = icon_rgba.resize((512, 512), Image.Resampling.LANCZOS)
    icon_256 = icon_rgba.resize((256, 256), Image.Resampling.LANCZOS)

    icon_512.save(ASSETS / "app-icon.png", "PNG", optimize=True)
    icon_256.save(APP_ASSETS / "app-icon.png", "PNG", optimize=True)

    sizes = [(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)]
    icon_rgba.save(ASSETS / "app.ico", format="ICO", sizes=sizes)
    icon_rgba.save(APP_ASSETS / "app.ico", format="ICO", sizes=sizes)
    print(f"Generated icons in {ASSETS} and {APP_ASSETS}")
    return 0

if __name__ == "__main__":
    raise SystemExit(main())
