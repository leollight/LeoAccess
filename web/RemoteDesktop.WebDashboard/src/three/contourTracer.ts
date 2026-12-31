import * as THREE from 'three';

export interface Point2D {
  x: number;
  y: number;
}

/**
 * Extracts closed, smoothed THREE.Shape polygons (with nested holes)
 * from a binary alpha mask using Marching Squares + RDP simplification
 * + Chaikin curve smoothing.
 */
export function extractShapesFromMask(
  mask: Uint8Array,
  width: number,
  height: number,
  options?: {
    simplifyEpsilon?: number;
    chaikinIterations?: number;
    minArea?: number;
    worldWidth?: number;
  }
): {
  shapes: THREE.Shape[];
  worldWidth: number;
  worldHeight: number;
} {
  const simplifyEpsilon = options?.simplifyEpsilon ?? 1.1;
  const chaikinIterations = options?.chaikinIterations ?? 2;
  const minArea = options?.minArea ?? 18;
  const worldWidth = options?.worldWidth ?? 4.2;
  const aspect = height / width;
  const worldHeight = worldWidth * aspect;

  // Pad mask by 1px border of zeros so every foreground contour closes cleanly
  const pw = width + 2;
  const ph = height + 2;
  const padded = new Uint8Array(pw * ph);
  for (let y = 0; y < height; y++) {
    const srcOff = y * width;
    const dstOff = (y + 1) * pw + 1;
    for (let x = 0; x < width; x++) {
      padded[dstOff + x] = mask[srcOff + x] > 127 ? 1 : 0;
    }
  }

  // Marching squares directed half-edges (counter-clockwise around foreground)
  // Grid cell (x, y) has corners:
  // tl=(x,y), tr=(x+1,y), br=(x+1,y+1), bl=(x,y+1)
  // Edge midpoints encoded as integer keys (2*px, 2*py):
  // Top:    (2x+1, 2y)
  // Right:  (2x+2, 2y+1)
  // Bottom: (2x+1, 2y+2)
  // Left:   (2x,   2y+1)
  const nextEdge = new Map<number, number[]>();
  const keyOf = (hx: number, hy: number) => hy * (pw * 2 + 4) + hx;
  const stride = pw * 2 + 4;

  const addSeg = (ax: number, ay: number, bx: number, by: number) => {
    const ka = keyOf(ax, ay);
    const kb = keyOf(bx, by);
    let list = nextEdge.get(ka);
    if (!list) {
      list = [];
      nextEdge.set(ka, list);
    }
    list.push(kb);
  };

  for (let y = 0; y < ph - 1; y++) {
    const row0 = y * pw;
    const row1 = (y + 1) * pw;
    for (let x = 0; x < pw - 1; x++) {
      const tl = padded[row0 + x];
      const tr = padded[row0 + x + 1];
      const br = padded[row1 + x + 1];
      const bl = padded[row1 + x];
      const idx = (tl << 3) | (tr << 2) | (br << 1) | bl;
      if (idx === 0 || idx === 15) continue;

      const tx = 2 * x + 1;
      const ty = 2 * y;
      const rx = 2 * x + 2;
      const ry = 2 * y + 1;
      const bx = 2 * x + 1;
      const by = 2 * y + 2;
      const lx = 2 * x;
      const ly = 2 * y + 1;

      // Keep foreground on the left of directed segment (image coords y-down -> CW in y-down, CCW in y-up)
      switch (idx) {
        case 1: // bl
          addSeg(bx, by, lx, ly);
          break;
        case 2: // br
          addSeg(rx, ry, bx, by);
          break;
        case 3: // bl + br
          addSeg(rx, ry, lx, ly);
          break;
        case 4: // tr
          addSeg(tx, ty, rx, ry);
          break;
        case 5: // tr + bl (saddle)
          addSeg(tx, ty, lx, ly);
          addSeg(bx, by, rx, ry);
          break;
        case 6: // tr + br
          addSeg(tx, ty, bx, by);
          break;
        case 7: // tr + br + bl
          addSeg(tx, ty, lx, ly);
          break;
        case 8: // tl
          addSeg(lx, ly, tx, ty);
          break;
        case 9: // tl + bl
          addSeg(bx, by, tx, ty);
          break;
        case 10: // tl + br (saddle)
          addSeg(lx, ly, bx, by);
          addSeg(rx, ry, tx, ty);
          break;
        case 11: // tl + bl + br
          addSeg(rx, ry, tx, ty);
          break;
        case 12: // tl + tr
          addSeg(lx, ly, rx, ry);
          break;
        case 13: // tl + tr + bl
          addSeg(bx, by, rx, ry);
          break;
        case 14: // tl + tr + br
          addSeg(lx, ly, bx, by);
          break;
      }
    }
  }

  // Stitch directed segments into closed loops
  const loops: Point2D[][] = [];
  for (const [startKey, targets] of nextEdge.entries()) {
    while (targets.length > 0) {
      const loop: Point2D[] = [];
      let curr = startKey;
      let guard = 0;
      const maxSteps = pw * ph * 2;
      while (guard++ < maxSteps) {
        const hx = curr % stride;
        const hy = Math.floor(curr / stride);
        // Convert from padded half-pixel coordinates back to [0..width, 0..height]
        loop.push({
          x: hx * 0.5 - 1,
          y: hy * 0.5 - 1,
        });
        const list = nextEdge.get(curr);
        if (!list || list.length === 0) break;
        const next = list.pop()!;
        curr = next;
        if (curr === startKey) break;
      }
      if (loop.length >= 4) {
        loops.push(loop);
      }
    }
  }

  // Smooth & simplify each loop in pixel coordinates
  interface ProcessedLoop {
    points: Point2D[];
    area: number; // positive = outer in y-up world space, negative = hole
    absArea: number;
    isHole: boolean;
    parent: number;
  }

  const processed: ProcessedLoop[] = [];
  for (const rawLoop of loops) {
    const areaPx = signedArea(rawLoop);
    if (Math.abs(areaPx) < minArea) continue;

    let pts = simplifyClosedPolyline(rawLoop, simplifyEpsilon);
    if (pts.length < 3) continue;

    for (let i = 0; i < chaikinIterations; i++) {
      pts = chaikinSmoothClosed(pts);
    }

    // Re-simplify gently to prevent excess vertices while preserving smooth curves
    pts = simplifyClosedPolyline(pts, simplifyEpsilon * 0.35);
    if (pts.length < 3) continue;

    // Convert to centered world coordinates (y-up)
    const worldPts = pts.map((p) => ({
      x: (p.x / width - 0.5) * worldWidth,
      y: (0.5 - p.y / height) * worldHeight,
    }));

    const worldArea = signedArea(worldPts);
    if (Math.abs(worldArea) < 1e-5) continue;

    processed.push({
      points: worldPts,
      area: worldArea,
      absArea: Math.abs(worldArea),
      isHole: false,
      parent: -1,
    });
  }

  // Determine containment hierarchy (outer shapes vs holes vs islands inside holes)
  // Sort largest area first
  processed.sort((a, b) => b.absArea - a.absArea);

  for (let i = 0; i < processed.length; i++) {
    const testPt = processed[i].points[0];
    let depth = 0;
    let nearestParent = -1;
    for (let j = i - 1; j >= 0; j--) {
      if (pointInPolygon(testPt, processed[j].points)) {
        depth++;
        if (nearestParent === -1) {
          nearestParent = j;
        }
      }
    }
    processed[i].isHole = depth % 2 === 1;
    processed[i].parent = nearestParent;
  }

  const shapes: THREE.Shape[] = [];
  const shapeByIdx = new Map<number, THREE.Shape>();

  for (let i = 0; i < processed.length; i++) {
    const item = processed[i];
    if (!item.isHole) {
      // Ensure CCW winding for outer shape
      const pts = item.area < 0 ? [...item.points].reverse() : item.points;
      const shape = new THREE.Shape();
      shape.moveTo(pts[0].x, pts[0].y);
      for (let k = 1; k < pts.length; k++) {
        shape.lineTo(pts[k].x, pts[k].y);
      }
      shape.closePath();
      shapes.push(shape);
      shapeByIdx.set(i, shape);
    }
  }

  for (let i = 0; i < processed.length; i++) {
    const item = processed[i];
    if (item.isHole && item.parent !== -1) {
      const parentShape = shapeByIdx.get(item.parent);
      if (parentShape) {
        // Ensure CW winding for hole
        const pts = item.area > 0 ? [...item.points].reverse() : item.points;
        const hole = new THREE.Path();
        hole.moveTo(pts[0].x, pts[0].y);
        for (let k = 1; k < pts.length; k++) {
          hole.lineTo(pts[k].x, pts[k].y);
        }
        hole.closePath();
        parentShape.holes.push(hole);
      }
    }
  }

  return { shapes, worldWidth, worldHeight };
}

function signedArea(pts: Point2D[]): number {
  let area = 0;
  const n = pts.length;
  for (let i = 0; i < n; i++) {
    const a = pts[i];
    const b = pts[(i + 1) % n];
    area += a.x * b.y - b.x * a.y;
  }
  return area * 0.5;
}

function pointInPolygon(pt: Point2D, poly: Point2D[]): boolean {
  let inside = false;
  const n = poly.length;
  for (let i = 0, j = n - 1; i < n; j = i++) {
    const xi = poly[i].x;
    const yi = poly[i].y;
    const xj = poly[j].x;
    const yj = poly[j].y;
    const intersect =
      yi > pt.y !== yj > pt.y &&
      pt.x < ((xj - xi) * (pt.y - yi)) / (yj - yi + 1e-12) + xi;
    if (intersect) inside = !inside;
  }
  return inside;
}

function perpendicularDistance(pt: Point2D, a: Point2D, b: Point2D): number {
  const dx = b.x - a.x;
  const dy = b.y - a.y;
  const lenSq = dx * dx + dy * dy;
  if (lenSq < 1e-9) {
    return Math.hypot(pt.x - a.x, pt.y - a.y);
  }
  const t = ((pt.x - a.x) * dx + (pt.y - a.y) * dy) / lenSq;
  const px = a.x + t * dx;
  const py = a.y + t * dy;
  return Math.hypot(pt.x - px, pt.y - py);
}

function rdp(points: Point2D[], epsilon: number): Point2D[] {
  if (points.length <= 2) return points;
  let maxDist = 0;
  let index = 0;
  const end = points.length - 1;
  for (let i = 1; i < end; i++) {
    const d = perpendicularDistance(points[i], points[0], points[end]);
    if (d > maxDist) {
      maxDist = d;
      index = i;
    }
  }
  if (maxDist > epsilon) {
    const left = rdp(points.slice(0, index + 1), epsilon);
    const right = rdp(points.slice(index), epsilon);
    return left.slice(0, -1).concat(right);
  }
  return [points[0], points[end]];
}

function simplifyClosedPolyline(pts: Point2D[], epsilon: number): Point2D[] {
  if (pts.length < 4) return pts;
  // Split at two farthest opposite points to keep closure symmetric
  const mid = Math.floor(pts.length / 2);
  const firstHalf = rdp(pts.slice(0, mid + 1), epsilon);
  const secondHalf = rdp(pts.slice(mid).concat([pts[0]]), epsilon);
  const combined = firstHalf.slice(0, -1).concat(secondHalf.slice(0, -1));
  return combined;
}

function chaikinSmoothClosed(pts: Point2D[]): Point2D[] {
  const n = pts.length;
  const out: Point2D[] = [];
  for (let i = 0; i < n; i++) {
    const p0 = pts[i];
    const p1 = pts[(i + 1) % n];
    out.push({
      x: 0.75 * p0.x + 0.25 * p1.x,
      y: 0.75 * p0.y + 0.25 * p1.y,
    });
    out.push({
      x: 0.25 * p0.x + 0.75 * p1.x,
      y: 0.25 * p0.y + 0.75 * p1.y,
    });
  }
  return out;
}
