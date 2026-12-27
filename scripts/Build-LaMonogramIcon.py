#!/usr/bin/env python3
"""Build the Leo Access LA-monogram application icon set.

The master artwork is a solid black square with a thick white geometric LA
monogram. This generator preserves the monogram's aspect ratio, crops only the
outer black margin so the mark stays legible at tray size, and produces one
canonical multi-resolution ICO plus matching PNG sizes.

Usage:
    python scripts/Build-LaMonogramIcon.py
    python scripts/Build-LaMonogramIcon.py --install
"""
from __future__ import annotations

import argparse
import base64
import hashlib
import io
import struct
from pathlib import Path

from PIL import Image, ImageFilter

REPO = Path(__file__).resolve().parent.parent
DEFAULT_SOURCE = REPO / "brand-new" / "la-monogram-master.png"
DEFAULT_OUT = REPO / "artifacts" / "brand-la"
CROP_SIZE = 1020
ICON_SIZES = (16, 20, 24, 32, 40, 48, 64, 96, 128, 256, 512)
ICO_SIZES = (16, 20, 24, 32, 40, 48, 64, 96, 128, 256)


def _content_box(image: Image.Image, threshold: int = 128) -> tuple[int, int, int, int]:
    gray = image.convert("L")
    mask = gray.point(lambda value: 255 if value >= threshold else 0)
    box = mask.getbbox()
    if box is None:
        raise SystemExit("The LA monogram master contains no white pixels.")
    return box


def _square_crop(image: Image.Image, side: int = CROP_SIZE) -> Image.Image:
    if image.width != image.height:
        raise SystemExit(f"Expected a square master image, got {image.width}x{image.height}.")
    left, top, right, bottom = _content_box(image)
    center_x = (left + right) / 2
    center_y = (top + bottom) / 2
    crop_left = max(0, min(image.width - side, int(round(center_x - side / 2))))
    crop_top = max(0, min(image.height - side, int(round(center_y - side / 2))))
    crop = image.crop((crop_left, crop_top, crop_left + side, crop_top + side))
    # The tile must stay a solid black square; a white or transparent corner
    # means the crop drifted outside the supplied artwork.
    for point in ((0, 0), (side - 1, 0), (0, side - 1), (side - 1, side - 1)):
        if max(crop.getpixel(point)) > 32:
            raise SystemExit(f"LA monogram crop has a non-black corner at {point}.")
    return crop


def _render(crop: Image.Image, size: int) -> Image.Image:
    frame = crop.resize((size, size), Image.Resampling.LANCZOS)
    if size <= 32:
        # Keep the two diagonal strokes and the L crossbar distinct in the
        # 16-32 px tray sizes without changing the monogram's geometry.
        frame = frame.filter(ImageFilter.UnsharpMask(radius=0.55, percent=65, threshold=1))
    return frame


def _bmp_frame(frame: Image.Image) -> bytes:
    """Build a classic 32-bit DIB icon frame (bottom-up BGRA + AND mask).

    GDI/WPF's Icon loader is unreliable with PNG-compressed small frames, so
    every native size below 256 is stored as a traditional BMP frame. The 256
    frame remains PNG-compressed, which Windows has supported since Vista.
    """
    size = frame.width
    rgba = frame.convert("RGBA")
    xor = bytearray()
    for y in range(size - 1, -1, -1):
        for x in range(size):
            r, g, b, a = rgba.getpixel((x, y))
            xor.extend((b, g, r, a))
    mask_stride = ((size + 31) // 32) * 4
    mask = bytes(mask_stride * size)
    header = struct.pack(
        "<IiiHHIIiiII",
        40,          # biSize
        size,        # biWidth
        size * 2,    # biHeight: XOR + AND mask
        1,           # biPlanes
        32,          # biBitCount
        0,           # biCompression (BI_RGB)
        len(xor) + len(mask),
        0, 0, 0, 0,
    )
    return header + bytes(xor) + mask


def _write_ico(path: Path, frames: dict[int, Image.Image], sizes: tuple[int, ...]) -> None:
    payloads: list[tuple[int, bytes]] = []
    for size in sizes:
        frame = frames[size]
        if size == 256:
            buffer = io.BytesIO()
            frame.save(buffer, format="PNG", optimize=True)
            payloads.append((size, buffer.getvalue()))
        else:
            payloads.append((size, _bmp_frame(frame)))

    header_size = 6 + 16 * len(payloads)
    offset = header_size
    directory = bytearray(struct.pack("<HHH", 0, 1, len(payloads)))
    body = bytearray()
    for size, payload in payloads:
        width = 0 if size == 256 else size
        directory.extend(
            struct.pack("<BBBBHHII", width, width, 0, 0, 1, 32, len(payload), offset)
        )
        body.extend(payload)
        offset += len(payload)
    path.write_bytes(bytes(directory + body))


def _write_favicon_svg(path: Path, frame: Image.Image) -> None:
    buffer = io.BytesIO()
    frame.save(buffer, format="PNG", optimize=True)
    encoded = base64.b64encode(buffer.getvalue()).decode("ascii")
    path.write_text(
        '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64">'
        f'<image width="64" height="64" href="data:image/png;base64,{encoded}"/></svg>\n',
        encoding="utf-8",
    )


def _copy_all(source: Path, targets: list[Path]) -> None:
    data = source.read_bytes()
    for target in targets:
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--source", default=str(DEFAULT_SOURCE))
    parser.add_argument("--out", default=str(DEFAULT_OUT))
    parser.add_argument("--install", action="store_true", help="Copy the generated set into all app/brand asset folders.")
    args = parser.parse_args()

    source = Path(args.source)
    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)

    master = Image.open(source).convert("RGB")
    crop = _square_crop(master)
    frames = {size: _render(crop, size) for size in ICON_SIZES}

    for size, frame in frames.items():
        frame.save(out / f"leo-access-icon-{size}.png", format="PNG", optimize=True)

    _write_ico(out / "leo-access.ico", frames, ICO_SIZES)

    frames[32].save(out / "favicon-32.png", format="PNG", optimize=True)
    frames[64].save(out / "favicon-64.png", format="PNG", optimize=True)
    _write_favicon_svg(out / "favicon.svg", frames[64])

    icon_hash = hashlib.sha256((out / "leo-access.ico").read_bytes()).hexdigest()
    print(f"LA monogram assets written to {out}")
    print(f"leo-access.ico SHA-256 {icon_hash}")

    if not args.install:
        return

    ico_targets = [
        REPO / "brand-new" / "leo-access.ico",
        REPO / "src" / "LeoAccess.Controller" / "Assets" / "leo-access.ico",
        REPO / "src" / "LeoAccess.Controller.Installer" / "Assets" / "leo-access.ico",
        REPO / "src" / "LeoAccess.Backend" / "Assets" / "leo-access.ico",
        REPO / "src" / "LeoAccess.Backend" / "wwwroot" / "brand" / "leo-access.ico",
        REPO / "src" / "LeoAccess.Host.Agent" / "Assets" / "leo-access.ico",
        REPO / "src" / "LeoAccess.Host.Installer" / "Assets" / "leo-access.ico",
        REPO / "src" / "LeoAccess.Host.Service" / "Assets" / "leo-access.ico",
        REPO / "web" / "RemoteDesktop.WebDashboard" / "public" / "brand" / "leo-access.ico",
    ]
    _copy_all(out / "leo-access.ico", ico_targets)

    ico_alias_targets = [
        REPO / "brand-new" / "zaccess.ico",
        REPO / "src" / "LeoAccess.Controller" / "Assets" / "zaccess.ico",
        REPO / "src" / "LeoAccess.Host.Agent" / "Assets" / "zaccess.ico",
        REPO / "src" / "LeoAccess.Host.Installer" / "Assets" / "zaccess.ico",
        REPO / "src" / "LeoAccess.Host.Service" / "Assets" / "zaccess.ico",
    ]
    _copy_all(out / "leo-access.ico", ico_alias_targets)

    for size in ICON_SIZES:
        data = (out / f"leo-access-icon-{size}.png").read_bytes()
        for target in (
            REPO / "brand-new",
            REPO / "src" / "LeoAccess.Backend" / "wwwroot" / "brand",
            REPO / "web" / "RemoteDesktop.WebDashboard" / "public" / "brand",
        ):
            (target / f"leo-access-icon-{size}.png").write_bytes(data)
        # Keep the legacy file names in the master-art folder in sync so a
        # future manual rebuild cannot pick up the previous L/lion artwork.
        (REPO / "brand-new" / f"icon-{size}.png").write_bytes(data)

    _copy_all(
        out / "leo-access-icon-256.png",
        [
            REPO / "src" / "LeoAccess.Controller" / "Assets" / "leo-access-icon-256.png",
            REPO / "src" / "LeoAccess.Backend" / "wwwroot" / "brand" / "leo-access-icon-256.png",
            REPO / "src" / "LeoAccess.Backend" / "wwwroot" / "leo-access-icon.png",
            REPO / "web" / "RemoteDesktop.WebDashboard" / "public" / "brand" / "leo-access-icon-256.png",
            REPO / "web" / "RemoteDesktop.WebDashboard" / "public" / "leo-access-icon.png",
        ],
    )

    _copy_all(out / "favicon-32.png", [
        REPO / "brand-new" / "favicon-32.png",
        REPO / "src" / "LeoAccess.Backend" / "wwwroot" / "brand" / "favicon-32.png",
        REPO / "web" / "RemoteDesktop.WebDashboard" / "public" / "brand" / "favicon-32.png",
    ])
    _copy_all(out / "favicon-64.png", [
        REPO / "brand-new" / "favicon-64.png",
        REPO / "src" / "LeoAccess.Backend" / "wwwroot" / "brand" / "favicon-64.png",
        REPO / "web" / "RemoteDesktop.WebDashboard" / "public" / "brand" / "favicon-64.png",
    ])
    _copy_all(out / "favicon.svg", [
        REPO / "brand-new" / "favicon.svg",
        REPO / "src" / "LeoAccess.Backend" / "wwwroot" / "favicon.svg",
        REPO / "src" / "LeoAccess.Backend" / "wwwroot" / "brand" / "favicon.svg",
        REPO / "web" / "RemoteDesktop.WebDashboard" / "public" / "favicon.svg",
        REPO / "web" / "RemoteDesktop.WebDashboard" / "public" / "brand" / "favicon.svg",
    ])

    print("Installed the LA monogram icon into controller, installer, backend, host and web assets.")


if __name__ == "__main__":
    main()
