#!/usr/bin/env python3
"""
Builds genuine layered 3D brand assets for RemoteDesktop.WebDashboard from the
approved LEO ACCESS emblem reference artwork.

Outputs under web/RemoteDesktop.WebDashboard/public/brand/3d/:
  - emblem-bleed.webp     (1024x1024 RGBA clean cutout of shield + lion + arrow)
  - emblem-bump.webp      (1024x1024 height map for physical surface relief)
  - emblem-emissive.webp  (1024x1024 selective emissive glow: eye, slash, arrow core)
  - emblem-base.svg       (solid extruded shield+arrow silhouette contour)
  - emblem-simple.svg     (raised sculpted lion+arrow relief contour)
  - wordmark-bleed.webp   (1481x280 RGBA clean cutout of LEO ACCESS + tagline)
  - wordmark-shape.svg    (solid per-glyph extruded contour for LEO ACCESS & tagline)
"""

from collections import deque
from pathlib import Path
import numpy as np
from PIL import Image, ImageFilter

REPO_ROOT = Path(__file__).resolve().parent.parent
OUT_DIR = REPO_ROOT / "web" / "RemoteDesktop.WebDashboard" / "public" / "brand" / "3d"
SOURCE_JPG = Path(
    r"C:/Users/deenl/.gemini/antigravity/brain/24168f65-96aa-403e-b6ed-4d333ec0c0f8/.user_uploaded/media_1797420906320_03316f4d.jpg"
)


def extract_foreground_alpha(rgb: np.ndarray) -> np.ndarray:
    """
    Separates the exterior grey/white checkerboard from the emblem/wordmark while
    preserving internal white surfaces (lion face, silver rims, highlights).
    """
    h, w, _ = rgb.shape
    arr = rgb.astype(np.int16)
    mx = arr.max(axis=2)
    mn = arr.min(axis=2)
    sat = mx - mn
    bright = arr.mean(axis=2)

    # Exterior checkerboard squares are neutral grey/white (low saturation, medium-high brightness).
    # Foreground perimeter is bounded by saturated cobalt/cyan/green or deep dark outlines.
    is_neutral_checker = (sat <= 24) & (bright >= 112)

    bg = np.zeros((h, w), dtype=bool)
    q: deque[tuple[int, int]] = deque()

    # Seed from all 4 image edges
    for x in range(w):
        if is_neutral_checker[0, x]:
            bg[0, x] = True
            q.append((0, x))
        if is_neutral_checker[h - 1, x] and not bg[h - 1, x]:
            bg[h - 1, x] = True
            q.append((h - 1, x))
    for y in range(h):
        if is_neutral_checker[y, 0] and not bg[y, 0]:
            bg[y, 0] = True
            q.append((y, 0))
        if is_neutral_checker[y, w - 1] and not bg[y, w - 1]:
            bg[y, w - 1] = True
            q.append((y, w - 1))

    # Flood fill 4-connected neutral exterior
    while q:
        cy, cx = q.popleft()
        for ny, nx in ((cy - 1, cx), (cy + 1, cx), (cy, cx - 1), (cy, cx + 1)):
            if 0 <= ny < h and 0 <= nx < w and not bg[ny, nx] and is_neutral_checker[ny, nx]:
                bg[ny, nx] = True
                q.append((ny, nx))

    # Also remove enclosed neutral checkerboard holes inside the wordmark counters (O, A)
    # Wordmark band starts around y=435; lion face sits above y=260 inside the shield.
    word_mask = np.zeros((h, w), dtype=bool)
    word_mask[442:620, :] = True
    word_neutral = word_mask & is_neutral_checker & (~bg)
    # Keep tiny white highlights inside letters (e.g. slash in O has bright ~255 with cyan tint, or very small islands);
    # checkerboard counters inside O/A have larger neutral regions or darker grey check cells (<205 brightness).
    visited = np.zeros((h, w), dtype=bool)
    for y in range(442, min(h, 620)):
        for x in range(w):
            if word_neutral[y, x] and not visited[y, x]:
                comp = []
                cq: deque[tuple[int, int]] = deque([(y, x)])
                visited[y, x] = True
                has_grey_check = False
                while cq:
                    py, px = cq.popleft()
                    comp.append((py, px))
                    if bright[py, px] < 215:
                        has_grey_check = True
                    for ny, nx in ((py - 1, px), (py + 1, px), (py, px - 1), (py, px + 1)):
                        if 442 <= ny < 620 and 0 <= nx < w and word_neutral[ny, nx] and not visited[ny, nx]:
                            visited[ny, nx] = True
                            cq.append((ny, nx))
                if len(comp) >= 8 and has_grey_check:
                    for py, px in comp:
                        bg[py, px] = True

    # Remove tiny disconnected foreground dust specks (e.g. compression flecks far from emblem/letters)
    fg = ~bg
    fg_vis = np.zeros((h, w), dtype=bool)
    for y in range(h):
        for x in range(w):
            if fg[y, x] and not fg_vis[y, x]:
                comp = []
                fq: deque[tuple[int, int]] = deque([(y, x)])
                fg_vis[y, x] = True
                while fq:
                    py, px = fq.popleft()
                    comp.append((py, px))
                    for ny, nx in ((py - 1, px), (py + 1, px), (py, px - 1), (py, px + 1)):
                        if 0 <= ny < h and 0 <= nx < w and fg[ny, nx] and not fg_vis[ny, nx]:
                            fg_vis[ny, nx] = True
                            fq.append((ny, nx))
                min_size = 180 if y < 440 else 10
                if len(comp) < min_size:
                    for py, px in comp:
                        bg[py, px] = True

    # Trim 1-2px JPEG checkerboard fringe right next to bg where pixels are still neutral & medium-bright
    fringe = np.zeros((h, w), dtype=bool)
    fg = ~bg
    for dy, dx in ((-1, 0), (1, 0), (0, -1), (0, 1)):
        shifted_bg = np.roll(bg, shift=(dy, dx), axis=(0, 1))
        fringe |= shifted_bg & fg & (sat <= 26) & (bright >= 122)
    bg |= fringe

    alpha = np.where(bg, 0, 255).astype(np.uint8)
    # Gentle edge smoothing for clean anti-aliased silhouettes
    alpha_img = Image.fromarray(alpha, mode="L").filter(ImageFilter.GaussianBlur(radius=0.65))
    alpha_arr = np.array(alpha_img, dtype=np.float32)
    # Sharpen mask transition without eating interiors
    alpha_arr = np.clip((alpha_arr - 90.0) * (255.0 / 120.0), 0.0, 255.0)
    alpha_arr[bg] = 0.0
    # Re-solidify deep interior foreground
    solid = (~bg) & (
        (np.roll(fg, 1, 0) & np.roll(fg, -1, 0) & np.roll(fg, 1, 1) & np.roll(fg, -1, 1))
    )
    alpha_arr[solid] = 255.0
    return alpha_arr.astype(np.uint8)


def trace_mask_to_svg(mask: np.ndarray, width: int, height: int, step: int = 2) -> str:
    """
    Traces a binary/alpha mask into guaranteed-closed, non-self-intersecting SVG paths
    via sub-pixel Marching Squares with asymptotic decider on saddles. Each connected
    outer shape is grouped with its enclosed holes using Three.js SVGLoader winding
    conventions (clockwise in Y-down for solids, counter-clockwise for holes).
    """
    smooth_img = Image.fromarray(np.clip(mask, 0, 255).astype(np.uint8), mode="L").filter(
        ImageFilter.GaussianBlur(radius=0.85)
    )
    arr = np.array(smooth_img, dtype=np.float32) / 255.0

    s = max(1, step)
    if s > 1:
        sh = arr.shape[0] // s
        sw = arr.shape[1] // s
        arr = arr[: sh * s, : sw * s].reshape(sh, s, sw, s).mean(axis=(1, 3))

    field = np.pad(arr, 1, mode="constant", constant_values=0.0)
    field[np.abs(field - 0.5) < 1e-4] = 0.5 - 1e-4
    gh, gw = field.shape
    T = 0.5

    def interp(v1: float, v2: float) -> float:
        d = v2 - v1
        if abs(d) < 1e-8:
            return 0.5
        return float(np.clip((T - v1) / d, 1e-3, 1.0 - 1e-3))

    def edge_pt(x: int, y: int, edge: int) -> tuple[float, float]:
        if edge == 0:
            return (x + interp(float(field[y, x]), float(field[y, x + 1])), float(y))
        if edge == 1:
            return (float(x + 1), y + interp(float(field[y, x + 1]), float(field[y + 1, x + 1])))
        if edge == 2:
            return (x + interp(float(field[y + 1, x]), float(field[y + 1, x + 1])), float(y + 1))
        return (float(x), y + interp(float(field[y, x]), float(field[y + 1, x])))

    half_edges: dict[tuple[int, int, int], tuple[int, tuple[float, float]]] = {}
    inside = field > T
    step_delta = {0: (0, -1, 2), 1: (1, 0, 3), 2: (0, 1, 0), 3: (-1, 0, 1)}

    for y in range(gh - 1):
        for x in range(gw - 1):
            tl = bool(inside[y, x])
            tr = bool(inside[y, x + 1])
            br = bool(inside[y + 1, x + 1])
            bl = bool(inside[y + 1, x])
            case = (8 if tl else 0) | (4 if tr else 0) | (2 if br else 0) | (1 if bl else 0)
            if case == 0 or case == 15:
                continue

            if case == 1:
                pairs = ((3, 2),)
            elif case == 14:
                pairs = ((2, 3),)
            elif case == 2:
                pairs = ((2, 1),)
            elif case == 13:
                pairs = ((1, 2),)
            elif case == 4:
                pairs = ((1, 0),)
            elif case == 11:
                pairs = ((0, 1),)
            elif case == 8:
                pairs = ((0, 3),)
            elif case == 7:
                pairs = ((3, 0),)
            elif case == 3:
                pairs = ((3, 1),)
            elif case == 12:
                pairs = ((1, 3),)
            elif case == 6:
                pairs = ((2, 0),)
            elif case == 9:
                pairs = ((0, 2),)
            elif case == 5:
                center = 0.25 * (float(field[y, x]) + float(field[y, x + 1]) + float(field[y + 1, x + 1]) + float(field[y + 1, x]))
                pairs = ((3, 0), (1, 2)) if center >= T else ((3, 2), (1, 0))
            else:
                center = 0.25 * (float(field[y, x]) + float(field[y, x + 1]) + float(field[y + 1, x + 1]) + float(field[y + 1, x]))
                pairs = ((0, 1), (2, 3)) if center >= T else ((0, 3), (2, 1))

            for e_in, e_out in pairs:
                half_edges[(x, y, e_in)] = (e_out, edge_pt(x, y, e_in))

    raw_loops: list[list[tuple[float, float]]] = []
    while half_edges:
        start_key = next(iter(half_edges))
        pts: list[tuple[float, float]] = []
        curr = start_key
        while curr in half_edges:
            e_out, pt = half_edges.pop(curr)
            pts.append((pt[0] - 1.0, pt[1] - 1.0))
            dx, dy, next_in = step_delta[e_out]
            curr = (curr[0] + dx, curr[1] + dy, next_in)
            if curr == start_key:
                break
        if len(pts) >= 4:
            raw_loops.append(pts)

    def poly_area(pts: list[tuple[float, float]]) -> float:
        a = 0.0
        n = len(pts)
        for i in range(n):
            x1, y1 = pts[i]
            x2, y2 = pts[(i + 1) % n]
            a += x1 * y2 - x2 * y1
        return a * 0.5

    def rdp_closed(pts: list[tuple[float, float]], eps: float) -> list[tuple[float, float]]:
        if len(pts) < 6:
            return pts
        p0 = pts[0]
        far_i = max(range(1, len(pts)), key=lambda i: (pts[i][0] - p0[0]) ** 2 + (pts[i][1] - p0[1]) ** 2)

        def rdp(seg: list[tuple[float, float]]) -> list[tuple[float, float]]:
            if len(seg) <= 2:
                return seg
            a, b = seg[0], seg[-1]
            dx, dy = b[0] - a[0], b[1] - a[1]
            len_sq = dx * dx + dy * dy
            max_d = -1.0
            max_idx = 0
            for idx in range(1, len(seg) - 1):
                px, py = seg[idx]
                if len_sq <= 1e-9:
                    d = ((px - a[0]) ** 2 + (py - a[1]) ** 2) ** 0.5
                else:
                    d = abs(dy * px - dx * py + b[0] * a[1] - b[1] * a[0]) / (len_sq ** 0.5)
                if d > max_d:
                    max_d = d
                    max_idx = idx
            if max_d > eps:
                left = rdp(seg[: max_idx + 1])
                right = rdp(seg[max_idx:])
                return left[:-1] + right
            return [a, b]

        h1 = rdp(pts[: far_i + 1])
        h2 = rdp(pts[far_i:] + [pts[0]])
        return h1[:-1] + h2[:-1]

    def point_in_poly(pt: tuple[float, float], poly: list[tuple[float, float]]) -> bool:
        x, y = pt
        inside_pt = False
        n = len(poly)
        for i in range(n):
            x1, y1 = poly[i]
            x2, y2 = poly[(i + 1) % n]
            if ((y1 > y) != (y2 > y)) and (x < (x2 - x1) * (y - y1) / ((y2 - y1) + 1e-12) + x1):
                inside_pt = not inside_pt
        return inside_pt

    scale_x = width / float(mask.shape[1])
    scale_y = height / float(mask.shape[0])

    # Keep-FG-on-Right produces POSITIVE area for outers and NEGATIVE area for holes in Y-down.
    # Reversing loops produces NEGATIVE area (Three.js SVGLoader solids) and POSITIVE area (holes).
    outers: list[tuple[float, list[tuple[float, float]]]] = []
    holes: list[tuple[float, list[tuple[float, float]]]] = []
    for raw in raw_loops:
        scaled = [(px * s * scale_x, py * s * scale_y) for px, py in raw]
        area = poly_area(scaled)
        if abs(area) < 16.0:
            continue
        simp = rdp_closed(scaled, eps=0.9 if s >= 2 else 0.7)
        if len(simp) < 3:
            continue
        simp.reverse()
        if area > 0:
            outers.append((abs(area), simp))
        else:
            holes.append((abs(area), simp))

    outers.sort(key=lambda item: item[0])
    outer_holes: list[list[list[tuple[float, float]]]] = [[] for _ in outers]
    for _, hole_poly in holes:
        test_pt = hole_poly[0]
        for oi, (_, outer_poly) in enumerate(outers):
            if point_in_poly(test_pt, outer_poly):
                outer_holes[oi].append(hole_poly)
                break

    def fmt_ring(ring: list[tuple[float, float]]) -> str:
        segs = [f"M {ring[0][0]:.2f} {ring[0][1]:.2f}"]
        for px, py in ring[1:]:
            segs.append(f"L {px:.2f} {py:.2f}")
        segs.append("Z")
        return " ".join(segs)

    path_elements: list[str] = []
    for oi in range(len(outers) - 1, -1, -1):
        _, outer_poly = outers[oi]
        sub_rings = [fmt_ring(outer_poly)]
        for hole_poly in outer_holes[oi]:
            sub_rings.append(fmt_ring(hole_poly))
        path_elements.append(f'<path fill="#ffffff" d="{" ".join(sub_rings)}"/>')

    return (
        f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {width} {height}" width="{width}" height="{height}">'
        + "".join(path_elements)
        + "</svg>"
    )


def build_emblem_assets() -> None:
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    src = Image.open(SOURCE_JPG).convert("RGB")
    rgb = np.array(src, dtype=np.uint8)
    alpha = extract_foreground_alpha(rgb)
    rgba = np.dstack([rgb, alpha])

    # Tight bounds check for Emblem (shield + lion + arrow): y in [0..438], keep single main emblem component
    emblem_band = rgba[:439, :, :].copy()
    ea = emblem_band[:, :, 3] > 20
    eh, ew = ea.shape
    e_vis = np.zeros((eh, ew), dtype=bool)
    largest_comp: list[tuple[int, int]] = []
    for y in range(eh):
        for x in range(ew):
            if ea[y, x] and not e_vis[y, x]:
                comp = []
                eq: deque[tuple[int, int]] = deque([(y, x)])
                e_vis[y, x] = True
                while eq:
                    py, px = eq.popleft()
                    comp.append((py, px))
                    for ny, nx in ((py - 1, px), (py + 1, px), (py, px - 1), (py, px + 1)):
                        if 0 <= ny < eh and 0 <= nx < ew and ea[ny, nx] and not e_vis[ny, nx]:
                            e_vis[ny, nx] = True
                            eq.append((ny, nx))
                if len(comp) > len(largest_comp):
                    largest_comp = comp
    keep_emblem = np.zeros((eh, ew), dtype=bool)
    for py, px in largest_comp:
        keep_emblem[py, px] = True
    emblem_band[~keep_emblem, 3] = 0

    ey, ex = np.where(emblem_band[:, :, 3] > 20)
    ex0, ex1 = int(ex.min()), int(ex.max()) + 1
    ey0, ey1 = int(ey.min()), int(ey.max()) + 1
    e_crop = Image.fromarray(emblem_band[ey0:ey1, ex0:ex1, :], mode="RGBA")

    # Fit cleanly inside 1024x1024 with balanced transparent padding so ExtrudeGeometry bevels never clip UV edges
    emblem_canvas = Image.new("RGBA", (1024, 1024), (0, 0, 0, 0))
    pad = 48
    max_side = 1024 - 2 * pad
    scale = min(max_side / e_crop.width, max_side / e_crop.height)
    new_w = max(1, int(round(e_crop.width * scale)))
    new_h = max(1, int(round(e_crop.height * scale)))
    e_resized = e_crop.resize((new_w, new_h), Image.Resampling.LANCZOS)
    ox = (1024 - new_w) // 2
    oy = (1024 - new_h) // 2
    emblem_canvas.paste(e_resized, (ox, oy), e_resized)
    emblem_canvas.save(OUT_DIR / "emblem-bleed.webp", "WEBP", quality=96, method=6)

    # Height / bump map (from luminance + saturation + alpha edge bevel so lion face & shield rims pop in 3D lighting)
    eb_arr = np.array(emblem_canvas, dtype=np.float32)
    lum = (0.299 * eb_arr[:, :, 0] + 0.587 * eb_arr[:, :, 1] + 0.114 * eb_arr[:, :, 2]) / 255.0
    a_norm = eb_arr[:, :, 3] / 255.0
    bump = np.clip((lum * 0.85 + 0.15) * a_norm * 255.0, 0, 255).astype(np.uint8)
    Image.fromarray(bump, mode="L").filter(ImageFilter.GaussianBlur(radius=1.0)).save(
        OUT_DIR / "emblem-bump.webp", "WEBP", quality=92, method=6
    )

    # Selective emissive glow map: bright neon green/cyan arrow + piercing blue eye
    r, g, b = eb_arr[:, :, 0], eb_arr[:, :, 1], eb_arr[:, :, 2]
    is_bright_glow = ((g > 180) & (r < 170) & (b < 140)) | ((b > 215) & (g > 195) & (r > 180))
    emissive = np.zeros_like(eb_arr[:, :, :3], dtype=np.uint8)
    emissive[:, :, 0] = np.where(is_bright_glow, r * 0.45, r * 0.12)
    emissive[:, :, 1] = np.where(is_bright_glow, g * 0.65, g * 0.15)
    emissive[:, :, 2] = np.where(is_bright_glow, b * 0.70, b * 0.18)
    emissive[eb_arr[:, :, 3] < 32] = 0
    Image.fromarray(emissive, mode="RGB").filter(ImageFilter.GaussianBlur(radius=1.2)).save(
        OUT_DIR / "emblem-emissive.webp", "WEBP", quality=92, method=6
    )

    # SVG 1: Complete base shield + lion + arrow contour at 1024x1024
    eb_alpha = eb_arr[:, :, 3]
    base_svg = trace_mask_to_svg(eb_alpha, 1024, 1024, step=2)
    (OUT_DIR / "emblem-base.svg").write_text(base_svg, encoding="utf-8")

    # SVG 2: Elevated inner lion face + swept glowing arrow core (protrudes forward +Z for real sculptural relief!)
    relief_mask = np.where(
        (eb_alpha > 140) & (
            ((eb_arr[:, :, 0] > 165) & (eb_arr[:, :, 1] > 175) & (eb_arr[:, :, 2] > 185))  # white/silver lion face
            | ((eb_arr[:, :, 1] > 155) & (eb_arr[:, :, 0] < 180) & (eb_arr[:, :, 2] < 130))  # electric green swoosh/mane
        ),
        255,
        0,
    ).astype(np.uint8)
    # Dilate slightly to bridge fine anti-aliased strokes cleanly into continuous sculptural reliefs
    relief_img = Image.fromarray(relief_mask, mode="L").filter(ImageFilter.MaxFilter(5))
    relief_svg = trace_mask_to_svg(np.array(relief_img), 1024, 1024, step=2)
    (OUT_DIR / "emblem-simple.svg").write_text(relief_svg, encoding="utf-8")

    # Wordmark + tagline band (LEO ACCESS + CONNECT • ACCESS • STEALTH): y in [438..620]
    word_band = rgba[438:620, :, :]
    wy, wx = np.where(word_band[:, :, 3] > 20)
    wx0, wx1 = int(wx.min()), int(wx.max()) + 1
    wy0, wy1 = int(wy.min()), int(wy.max()) + 1
    w_crop = Image.fromarray(word_band[wy0:wy1, wx0:wx1, :], mode="RGBA")

    # Fit cleanly inside 1481x280 preserving aspect ratio & crisp padding
    w_canvas_w, w_canvas_h = 1481, 280
    w_pad_x, w_pad_y = 24, 16
    w_scale = min((w_canvas_w - 2 * w_pad_x) / w_crop.width, (w_canvas_h - 2 * w_pad_y) / w_crop.height)
    wn_w = max(1, int(round(w_crop.width * w_scale)))
    wn_h = max(1, int(round(w_crop.height * w_scale)))
    w_resized = w_crop.resize((wn_w, wn_h), Image.Resampling.LANCZOS)
    wordmark_canvas = Image.new("RGBA", (w_canvas_w, w_canvas_h), (0, 0, 0, 0))
    wox = (w_canvas_w - wn_w) // 2
    woy = (w_canvas_h - wn_h) // 2
    wordmark_canvas.paste(w_resized, (wox, woy), w_resized)
    wordmark_canvas.save(OUT_DIR / "wordmark-bleed.webp", "WEBP", quality=96, method=6)

    wb_alpha = np.array(wordmark_canvas, dtype=np.uint8)[:, :, 3]
    wordmark_svg = trace_mask_to_svg(wb_alpha, w_canvas_w, w_canvas_h, step=1)
    (OUT_DIR / "wordmark-shape.svg").write_text(wordmark_svg, encoding="utf-8")

    # Create clean composite diagnostic preview image to inspect cutout quality visually
    preview = Image.new("RGB", (1024, 700), (10, 22, 48))
    p_e = emblem_canvas.resize((460, 460), Image.Resampling.LANCZOS)
    p_w = wordmark_canvas.resize((880, int(round(880 * w_canvas_h / w_canvas_w))), Image.Resampling.LANCZOS)
    preview.paste(p_e, ((1024 - 460) // 2, 24), p_e)
    preview.paste(p_w, ((1024 - 880) // 2, 492), p_w)
    preview_path = REPO_ROOT / "artifacts" / "emblem-cutout-preview.png"
    preview_path.parent.mkdir(parents=True, exist_ok=True)
    preview.save(preview_path, "PNG")

    print(f"Generated 3D brand assets in {OUT_DIR}")
    print(f"Emblem crop: {e_crop.size}, Wordmark crop: {w_crop.size}, Preview: {preview_path}")


if __name__ == "__main__":
    build_emblem_assets()
