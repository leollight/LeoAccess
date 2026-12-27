#!/usr/bin/env python3
"""Builds the LEO ACCESS brand asset set from the supplied master logo.

For the Controller app/tray/title-bar icon use:
    python scripts/Build-LaMonogramIcon.py --install
Do not use this legacy generator for the LA-monogram application icon.


LEGACY (2026-12-10): this generator predates the corrected 2D wordmark that is live in
production (verified in wwwroot with SHA-256 848C4C5C5051BD9113FA3EC301870945E3439070D45E96C3D3CEA9AE31437947).
Its edge flood-fill background removal leaves enclosed counters (O/A letter holes) opaque
white, and the "-white" variants are white-BACKGROUND composites, not white-foreground logos.
Running it overwrites artifacts/brand/ and will REGRESS the corrected assets unless the
output is visually diffed against production before deploy. Use it only when the master
logo itself changes and a corrected regeneration is intended.

Input : the master PNG (emblem + wordmark + tagline).
Output: artifacts/brand/
  - leo-access-logo.png / -white.png          (full composition)
  - leo-access-emblem.png / -white.png        (square emblem)
  - leo-access-icon-{16..512}.png             (square emblem icons)
  - leo-access.ico                             (multi-size Windows icon)
  - favicon-32.png / favicon-64.png / favicon.svg

Usage: python scripts/Build-BrandAssets.py --source "C:\path\Leo Access Logo.png"
"""
from __future__ import annotations

import argparse
import base64
import io
from pathlib import Path

from PIL import Image, ImageDraw

FILL = (1, 255, 1)  # sentinel colour, not present in the palette
ICON_SIZES = (16, 24, 32, 48, 64, 128, 256, 512)


def remove_white_background(image: Image.Image, threshold: int = 22) -> Image.Image:
    """Flood-fills the connected near-white background from the edges to transparent.

    The white lion head is enclosed by the blue shield, so it is preserved.
    """
    rgb = image.convert("RGB")
    for corner in ((0, 0), (rgb.width - 1, 0), (0, rgb.height - 1), (rgb.width - 1, rgb.height - 1)):
        if _is_near_white(rgb.getpixel(corner)):
            ImageDraw.floodfill(rgb, corner, FILL, thresh=threshold)

    result = rgb.convert("RGBA")
    pixels = result.load()
    for y in range(result.height):
        for x in range(result.width):
            r, g, b, a = pixels[x, y]
            if (r, g, b) == FILL:
                pixels[x, y] = (0, 0, 0, 0)

    # Soften one-pixel white fringes adjacent to the removed background.
    for y in range(1, result.height - 1):
        for x in range(1, result.width - 1):
            r, g, b, a = pixels[x, y]
            if a == 0 or not (r >= 244 and g >= 244 and b >= 244):
                continue
            if (pixels[x - 1, y][3] == 0 or pixels[x + 1, y][3] == 0
                    or pixels[x, y - 1][3] == 0 or pixels[x, y + 1][3] == 0):
                pixels[x, y] = (r, g, b, 0)
    return result


def _is_near_white(pixel: tuple[int, int, int], level: int = 244) -> bool:
    return pixel[0] >= level and pixel[1] >= level and pixel[2] >= level


def crop_with_padding(image: Image.Image, box: tuple[int, int, int, int], padding_ratio: float = 0.05) -> Image.Image:
    left, top, right, bottom = box
    pad = int(max(right - left, bottom - top) * padding_ratio)
    return image.crop((max(0, left - pad), max(0, top - pad),
                       min(image.width, right + pad), min(image.height, bottom + pad)))


def square_canvas(image: Image.Image, size: int = 1024, fill_ratio: float = 0.92) -> Image.Image:
    target = int(size * fill_ratio)
    scale = min(target / image.width, target / image.height)
    resized = image.resize((max(1, int(image.width * scale)), max(1, int(image.height * scale))), Image.LANCZOS)
    canvas = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    canvas.alpha_composite(resized, ((size - resized.width) // 2, (size - resized.height) // 2))
    return canvas


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--source", required=True)
    parser.add_argument("--out", default=str(Path(__file__).resolve().parent.parent / "artifacts" / "brand"))
    args = parser.parse_args()

    source_path = Path(args.source)
    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)

    print("WARNING: Build-BrandAssets.py is a LEGACY generator. Its edge flood-fill regresses the "
          "corrected production wordmark (enclosed O/A counters stay opaque white; -white variants "
          "are white-background composites). Visually diff the output against the live wwwroot "
          "assets before deploying anything regenerated here.")

    master = Image.open(source_path).convert("RGB")
    # Verified composition of the supplied 1536x1024 master:
    # emblem y 27..677, wordmark y 681..839, tagline y 869..906.
    emblem_box = (282, 27, 1238, 677)

    full_transparent = remove_white_background(master)
    full_transparent.save(out / "leo-access-logo.png")
    master.save(out / "leo-access-logo-white.png")

    emblem = crop_with_padding(master, emblem_box, 0.015)
    emblem_transparent = remove_white_background(emblem)
    emblem_square = square_canvas(emblem_transparent)
    emblem_square.save(out / "leo-access-emblem.png")

    emblem_white_square = Image.new("RGBA", emblem_square.size, (255, 255, 255, 255))
    emblem_white_square.alpha_composite(emblem_square)
    emblem_white_square.save(out / "leo-access-emblem-white.png")

    frames = []
    for size in ICON_SIZES:
        frame = emblem_square.resize((size, size), Image.LANCZOS)
        frame.save(out / f"leo-access-icon-{size}.png")
        frames.append(frame)

    frames[-1].save(out / "leo-access.ico", format="ICO",
                    sizes=[(s, s) for s in ICON_SIZES], append_images=frames[:-1])

    emblem_square.resize((64, 64), Image.LANCZOS).save(out / "favicon-64.png")
    emblem_square.resize((32, 32), Image.LANCZOS).save(out / "favicon-32.png")

    buffer = io.BytesIO()
    emblem_square.resize((64, 64), Image.LANCZOS).save(buffer, format="PNG")
    encoded = base64.b64encode(buffer.getvalue()).decode("ascii")
    (out / "favicon.svg").write_text(
        '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64">'
        f'<image width="64" height="64" href="data:image/png;base64,{encoded}"/></svg>\n',
        encoding="utf-8")

    print(f"Brand assets written to {out}")


if __name__ == "__main__":
    main()
