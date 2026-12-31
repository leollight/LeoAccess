import * as THREE from 'three';

export const LOGO_ASSET_URL =
  '/brand/3d/leo-access-source-3d.png';

export interface CutoutAsset {
  width: number;
  height: number;
  /** Left crop offset in original source image pixels */
  cropMinX: number;
  /** Exact vertical alignment axis X in original source image pixels (shield tip / 'A' apex) */
  anchorX: number;
  /** High-res edge-dilated full-color albedo canvas (SRGB) */
  albedoCanvas: HTMLCanvasElement;
  /** High-res normal map canvas (Linear) */
  normalCanvas: HTMLCanvasElement;
  /** High-res roughness map canvas (Linear) */
  roughnessCanvas: HTMLCanvasElement;
  /** Binary mask for Marching Squares extrusion */
  traceMask: Uint8Array;
  traceWidth: number;
  traceHeight: number;
  /** Optional downsampled emerald-arrow layer mask (Emblem only) */
  arrowTraceMask?: Uint8Array;
  /** Optional downsampled sculpted lion-face relief mask (Emblem only) */
  lionTraceMask?: Uint8Array;
  /** Edge color sampler buffer for vertex-coloring glossy metallic sidewalls */
  colorSampleData: Uint8ClampedArray;
  /** Clean RGBA PNG data URL for Cutout Inspector */
  previewUrl: string;
  /** High-contrast silhouette mask PNG data URL for Cutout Inspector */
  maskUrl: string;
  /** Stats */
  foregroundRatio: number;
  holesRemoved: number;
}

export interface ProcessedLogoBundle {
  sourceWidth: number;
  sourceHeight: number;
  originalUrl: string;
  emblem: CutoutAsset;
  wordmark: CutoutAsset;
  /** Composite full lockup preview (Emblem + clean spacing + Wordmark) */
  fullPreviewUrl: string;
  fullMaskUrl: string;
  fullWidth: number;
  fullHeight: number;
  totalHolesRemoved: number;
  arrowLayerPreviewUrl: string;
  lionLayerPreviewUrl: string;
}

/**
 * Loads the attached PNG, surgically removes the baked-in RGB checkerboard
 * (exterior AND every enclosed letter/emblem counter including O, A, CONNECT,
 * ACCESS, STEALTH, and the shield-arrow gap), cleanly separates the Emblem
 * from the Wordmark at the exact shield-tip / A-apex pinch point (y = 664),
 * and produces crisp high-resolution extrusion masks + glossy relief maps.
 */
export async function processLogoAsset(
  url: string = LOGO_ASSET_URL
): Promise<ProcessedLogoBundle> {
  const img = await loadImage(url);
  const w = img.naturalWidth;
  const h = img.naturalHeight;

  const srcCanvas = document.createElement('canvas');
  srcCanvas.width = w;
  srcCanvas.height = h;
  const srcCtx = srcCanvas.getContext('2d', { willReadFrequently: true })!;
  srcCtx.drawImage(img, 0, 0);
  const srcImg = srcCtx.getImageData(0, 0, w, h);
  const src = srcImg.data;

  const total = w * h;
  const isBg = new Uint8Array(total);
  const queue = new Int32Array(total);
  let qHead = 0;
  let qTail = 0;

  const isCheckerPixel = (
    idx: number,
    chromaLimit: number,
    minLum = 118,
    maxLum = 236
  ) => {
    const p = idx * 4;
    const r = src[p];
    const g = src[p + 1];
    const b = src[p + 2];
    const maxC = r > g ? (r > b ? r : b) : g > b ? g : b;
    const minC = r < g ? (r < b ? r : b) : g < b ? g : b;
    if (maxC - minC > chromaLimit) return false;
    const lum = (r + g + b) / 3;
    return lum >= minLum && lum <= maxLum;
  };

  // Step 1: Exterior BFS flood-fill seeded from all 4 image borders
  const enqueue = (x: number, y: number) => {
    const idx = y * w + x;
    if (!isBg[idx] && isCheckerPixel(idx, 20, 118, 236)) {
      isBg[idx] = 1;
      queue[qTail++] = idx;
    }
  };

  for (let x = 0; x < w; x++) {
    enqueue(x, 0);
    enqueue(x, h - 1);
  }
  for (let y = 0; y < h; y++) {
    enqueue(0, y);
    enqueue(w - 1, y);
  }

  while (qHead < qTail) {
    const idx = queue[qHead++];
    const x = idx % w;
    const y = (idx - x) / w;
    if (x > 0) {
      const n = idx - 1;
      if (!isBg[n] && isCheckerPixel(n, 20, 118, 236)) {
        isBg[n] = 1;
        queue[qTail++] = n;
      }
    }
    if (x + 1 < w) {
      const n = idx + 1;
      if (!isBg[n] && isCheckerPixel(n, 20, 118, 236)) {
        isBg[n] = 1;
        queue[qTail++] = n;
      }
    }
    if (y > 0) {
      const n = idx - w;
      if (!isBg[n] && isCheckerPixel(n, 20, 118, 236)) {
        isBg[n] = 1;
        queue[qTail++] = n;
      }
    }
    if (y + 1 < h) {
      const n = idx + w;
      if (!isBg[n] && isCheckerPixel(n, 20, 118, 236)) {
        isBg[n] = 1;
        queue[qTail++] = n;
      }
    }
  }

  // Step 2: Detect ALL enclosed checkerboard pockets
  // Uses region-aware precision:
  // - In the Emblem zone (y < 660): strict bimodal checker test (both dark & light checks
  //   present, low chroma) so the white lion face is 100% untouched while the shield-arrow
  //   pocket is cleanly removed.
  // - In the Wordmark zone (y >= 660): every letter is saturated blue/cyan/green, so EVERY
  //   enclosed neutral gray pocket (O upper counter, O lower counter, A counter, A-C gap,
  //   and every small counter in CONNECT • ACCESS • STEALTH) is cleanly removed!
  const visited = new Uint8Array(total);
  const compBuf = new Int32Array(total);
  let emblemHolesRemoved = 0;
  let wordmarkHolesRemoved = 0;

  for (let i = 0; i < total; i++) {
    const startY = Math.floor(i / w);
    const inWordmark = startY >= 660;
    const chLim = inWordmark ? 26 : 16;
    const maxLumLim = inWordmark ? 238 : 232;

    if (isBg[i] || visited[i] || !isCheckerPixel(i, chLim, 116, maxLumLim)) {
      continue;
    }

    let cHead = 0;
    let cTail = 0;
    visited[i] = 1;
    compBuf[cTail++] = i;

    let darkCnt = 0;
    let lightCnt = 0;
    let sumChroma = 0;
    let maxLum = 0;
    let minY = startY;

    while (cHead < cTail) {
      const idx = compBuf[cHead++];
      const p = idx * 4;
      const r = src[p];
      const g = src[p + 1];
      const b = src[p + 2];
      const maxC = r > g ? (r > b ? r : b) : g > b ? g : b;
      const minC = r < g ? (r < b ? r : b) : g < b ? g : b;
      const ch = maxC - minC;
      const lum = (r + g + b) / 3;
      sumChroma += ch;
      if (lum < 178) darkCnt++;
      if (lum > 190) lightCnt++;
      if (lum > maxLum) maxLum = lum;

      const x = idx % w;
      const y = (idx - x) / w;
      if (y < minY) minY = y;

      const localCh = y >= 660 ? 26 : 16;
      const localMaxL = y >= 660 ? 238 : 232;

      if (x > 0) {
        const n = idx - 1;
        if (!isBg[n] && !visited[n] && isCheckerPixel(n, localCh, 116, localMaxL)) {
          visited[n] = 1;
          compBuf[cTail++] = n;
        }
      }
      if (x + 1 < w) {
        const n = idx + 1;
        if (!isBg[n] && !visited[n] && isCheckerPixel(n, localCh, 116, localMaxL)) {
          visited[n] = 1;
          compBuf[cTail++] = n;
        }
      }
      if (y > 0) {
        const n = idx - w;
        if (!isBg[n] && !visited[n] && isCheckerPixel(n, localCh, 116, localMaxL)) {
          visited[n] = 1;
          compBuf[cTail++] = n;
        }
      }
      if (y + 1 < h) {
        const n = idx + w;
        if (!isBg[n] && !visited[n] && isCheckerPixel(n, localCh, 116, localMaxL)) {
          visited[n] = 1;
          compBuf[cTail++] = n;
        }
      }
    }

    const size = cTail;
    const meanChroma = sumChroma / Math.max(1, size);
    const minSide = Math.min(darkCnt, lightCnt);

    let remove = false;
    if (minY < 660) {
      // Emblem region: strictly bimodal checkerboard (protects white lion face 100%)
      remove =
        size >= 24 &&
        minSide >= 6 &&
        minSide / size >= 0.14 &&
        meanChroma <= 10.5 &&
        maxLum <= 232;
    } else if (minY < 840) {
      // Main wordmark (LEO ACCESS): remove every inner letter counter (O upper/lower, A, A-C gap)
      // Protects bright cyan/white lightning gleam (which has maxLum > 240 or 0 dark pixels)
      remove =
        size >= 16 &&
        darkCnt >= 5 &&
        lightCnt >= 5 &&
        meanChroma <= 17.5 &&
        maxLum <= 238;
    } else {
      // Tagline (CONNECT • ACCESS • STEALTH): remove all letter counters including tiny A/O triangles
      remove = size >= 8 && meanChroma <= 18.5 && maxLum <= 238;
    }

    if (remove) {
      if (minY < 660) emblemHolesRemoved++;
      else wordmarkHolesRemoved++;
      for (let k = 0; k < cTail; k++) {
        isBg[compBuf[k]] = 1;
      }
    }
  }

  // Step 3: Clean neutral anti-aliased fringe pixels along background boundary (2 passes for crispness)
  const alpha = new Uint8Array(total);
  for (let i = 0; i < total; i++) {
    alpha[i] = isBg[i] ? 0 : 255;
  }

  const fringeTrim = new Uint8Array(total);
  for (let pass = 0; pass < 2; pass++) {
    fringeTrim.fill(0);
    const chThresh = pass === 0 ? 34 : 24;
    for (let y = 1; y < h - 1; y++) {
      const row = y * w;
      for (let x = 1; x < w - 1; x++) {
        const idx = row + x;
        if (alpha[idx] === 0) continue;
        const touchesBg =
          alpha[idx - 1] === 0 ||
          alpha[idx + 1] === 0 ||
          alpha[idx - w] === 0 ||
          alpha[idx + w] === 0;
        if (!touchesBg) continue;

        const p = idx * 4;
        const r = src[p];
        const g = src[p + 1];
        const b = src[p + 2];
        const maxC = Math.max(r, g, b);
        const minC = Math.min(r, g, b);
        const ch = maxC - minC;
        const lum = (r + g + b) / 3;
        if (ch <= chThresh && lum >= 112 && lum <= 238) {
          fringeTrim[idx] = 1;
        }
      }
    }
    for (let i = 0; i < total; i++) {
      if (fringeTrim[i]) alpha[i] = 0;
    }
  }

  // Subtle 1px edge anti-aliasing for crisp 2D inspection previews
  const smoothAlpha = new Uint8Array(alpha);
  for (let y = 1; y < h - 1; y++) {
    const row = y * w;
    for (let x = 1; x < w - 1; x++) {
      const idx = row + x;
      if (alpha[idx] === 255) {
        let bgN = 0;
        if (alpha[idx - 1] === 0) bgN++;
        if (alpha[idx + 1] === 0) bgN++;
        if (alpha[idx - w] === 0) bgN++;
        if (alpha[idx + w] === 0) bgN++;
        if (bgN >= 3) smoothAlpha[idx] = 145;
        else if (bgN === 2) smoothAlpha[idx] = 210;
      }
    }
  }

  // Step 4: Surgically split Emblem vs Wordmark at the exact pinch point (y = 664)
  // Note: the blue arrow on top-right of 'S' reaches up to y = 643 at x > 1300,
  // so it belongs strictly to the Wordmark!
  const SPLIT_Y = 664;
  const emblemAlpha = new Uint8Array(total);
  const wordmarkAlpha = new Uint8Array(total);

  for (let y = 0; y < h; y++) {
    const row = y * w;
    for (let x = 0; x < w; x++) {
      const idx = row + x;
      const a = smoothAlpha[idx];
      if (a === 0) continue;

      const isTopRightSArrow = y >= 640 && x > 1300;
      if (y < SPLIT_Y && !isTopRightSArrow) {
        emblemAlpha[idx] = a;
      } else if (y > SPLIT_Y || isTopRightSArrow) {
        wordmarkAlpha[idx] = a;
      }
    }
  }

  // Measure exact X coordinates of the shield bottom tip (just above SPLIT_Y)
  // and the letter 'A' top apex (just below SPLIT_Y) so they align point-to-point!
  const emblemAnchorX = measureApexCenterX(
    emblemAlpha,
    w,
    Math.max(0, SPLIT_Y - 10),
    SPLIT_Y - 1,
    Math.floor(w * 0.44),
    Math.floor(w * 0.56),
    w * 0.5
  );
  const wordmarkAnchorX = measureApexCenterX(
    wordmarkAlpha,
    w,
    SPLIT_Y + 1,
    Math.min(h - 1, SPLIT_Y + 10),
    Math.floor(w * 0.44),
    Math.floor(w * 0.56),
    emblemAnchorX
  );

  // Build Emblem CutoutAsset (cropped tightly, crisp 420px trace resolution + sub-layers)
  const emblem = buildCutoutAsset(src, emblemAlpha, w, h, emblemHolesRemoved, {
    extractSubLayers: true,
    targetTraceWidth: 420,
    pad: 18,
    anchorX: emblemAnchorX,
  });

  // Build Wordmark CutoutAsset (cropped tightly, ultra-crisp 860px trace resolution so EVERY
  // letter counter in LEO ACCESS & CONNECT • ACCESS • STEALTH is razor sharp!)
  const wordmark = buildCutoutAsset(
    src,
    wordmarkAlpha,
    w,
    h,
    wordmarkHolesRemoved,
    {
      extractSubLayers: false,
      targetTraceWidth: 860,
      pad: 14,
      anchorX: wordmarkAnchorX,
    }
  );

  // Compose clean Full Lockup inspection preview with visible spacing between Emblem & Wordmark
  const gapPx = 42;
  const { fullPreviewUrl, fullMaskUrl, fullWidth, fullHeight } =
    composeSeparatedFullPreviews(emblem, wordmark, gapPx);

  const arrowLayerPreviewUrl = buildLayerPreviewUrl(
    emblem.albedoCanvas,
    emblem.arrowTraceMask!,
    emblem.traceWidth,
    emblem.traceHeight
  );
  const lionLayerPreviewUrl = buildLayerPreviewUrl(
    emblem.albedoCanvas,
    emblem.lionTraceMask!,
    emblem.traceWidth,
    emblem.traceHeight
  );

  return {
    sourceWidth: w,
    sourceHeight: h,
    originalUrl: url,
    emblem,
    wordmark,
    fullPreviewUrl,
    fullMaskUrl,
    fullWidth,
    fullHeight,
    totalHolesRemoved: emblemHolesRemoved + wordmarkHolesRemoved,
    arrowLayerPreviewUrl,
    lionLayerPreviewUrl,
  };
}

function measureApexCenterX(
  alphaMask: Uint8Array,
  srcW: number,
  yStart: number,
  yEnd: number,
  xMinSearch: number,
  xMaxSearch: number,
  fallbackX: number
): number {
  let weightedSum = 0;
  let weightTotal = 0;
  for (let y = yStart; y <= yEnd; y++) {
    let rowMin = srcW;
    let rowMax = -1;
    const row = y * srcW;
    for (let x = xMinSearch; x <= xMaxSearch; x++) {
      if (alphaMask[row + x] > 127) {
        if (x < rowMin) rowMin = x;
        if (x > rowMax) rowMax = x;
      }
    }
    if (rowMax >= rowMin) {
      const span = rowMax - rowMin + 1;
      // Weight the narrowest tip rows highest for pinpoint apex accuracy
      const weight = 1 / Math.max(1, span);
      weightedSum += ((rowMin + rowMax) * 0.5) * weight;
      weightTotal += weight;
    }
  }
  return weightTotal > 0 ? weightedSum / weightTotal : fallbackX;
}

function composeSeparatedFullPreviews(
  emblem: InternalCutoutBuild,
  wordmark: InternalCutoutBuild,
  gapPx: number
) {
  // Align Emblem shield tip and Wordmark 'A' apex onto the exact same horizontal center
  const embAnchorLocal = emblem.anchorX - emblem.cropMinX;
  const wordAnchorLocal = wordmark.anchorX - wordmark.cropMinX;
  const maxLeft = Math.max(embAnchorLocal, wordAnchorLocal);
  const maxRight = Math.max(
    emblem.width - embAnchorLocal,
    wordmark.width - wordAnchorLocal
  );

  const padX = 16;
  const fullWidth = Math.ceil(maxLeft + maxRight + padX * 2);
  const fullHeight = emblem.height + gapPx + wordmark.height + 24;
  const axisX = padX + maxLeft;

  const pCanvas = document.createElement('canvas');
  pCanvas.width = fullWidth;
  pCanvas.height = fullHeight;
  const pCtx = pCanvas.getContext('2d')!;

  const mCanvas = document.createElement('canvas');
  mCanvas.width = fullWidth;
  mCanvas.height = fullHeight;
  const mCtx = mCanvas.getContext('2d')!;
  mCtx.fillStyle = '#080d18';
  mCtx.fillRect(0, 0, fullWidth, fullHeight);

  const embX = Math.round(axisX - embAnchorLocal);
  const embY = 12;
  const wordX = Math.round(axisX - wordAnchorLocal);
  const wordY = embY + emblem.height + gapPx;

  pCtx.drawImage(emblem._previewCanvas, embX, embY);
  pCtx.drawImage(wordmark._previewCanvas, wordX, wordY);

  mCtx.drawImage(emblem._maskCanvas, embX, embY);
  mCtx.drawImage(wordmark._maskCanvas, wordX, wordY);

  return {
    fullPreviewUrl: pCanvas.toDataURL('image/png'),
    fullMaskUrl: mCanvas.toDataURL('image/png'),
    fullWidth,
    fullHeight,
  };
}

interface InternalCutoutBuild extends CutoutAsset {
  _previewCanvas: HTMLCanvasElement;
  _maskCanvas: HTMLCanvasElement;
}

function buildCutoutAsset(
  src: Uint8ClampedArray,
  alphaMask: Uint8Array,
  srcW: number,
  srcH: number,
  holesRemoved: number,
  opts: {
    extractSubLayers: boolean;
    targetTraceWidth: number;
    pad: number;
    anchorX: number;
  }
): InternalCutoutBuild {
  let minX = srcW;
  let maxX = 0;
  let minY = srcH;
  let maxY = 0;
  let fgCount = 0;

  for (let y = 0; y < srcH; y++) {
    const row = y * srcW;
    for (let x = 0; x < srcW; x++) {
      if (alphaMask[row + x] > 127) {
        fgCount++;
        if (x < minX) minX = x;
        if (x > maxX) maxX = x;
        if (y < minY) minY = y;
        if (y > maxY) maxY = y;
      }
    }
  }

  minX = Math.max(0, minX - opts.pad);
  minY = Math.max(0, minY - opts.pad);
  maxX = Math.min(srcW - 1, maxX + opts.pad);
  maxY = Math.min(srcH - 1, maxY + opts.pad);

  const cw = maxX - minX + 1;
  const ch = maxY - minY + 1;

  const previewCanvas = document.createElement('canvas');
  previewCanvas.width = cw;
  previewCanvas.height = ch;
  const pCtx = previewCanvas.getContext('2d')!;
  const pImg = pCtx.createImageData(cw, ch);
  const pData = pImg.data;

  const maskCanvas = document.createElement('canvas');
  maskCanvas.width = cw;
  maskCanvas.height = ch;
  const mCtx = maskCanvas.getContext('2d')!;
  const mImg = mCtx.createImageData(cw, ch);
  const mData = mImg.data;

  const cropAlpha = new Uint8Array(cw * ch);

  for (let y = 0; y < ch; y++) {
    for (let x = 0; x < cw; x++) {
      const si = ((y + minY) * srcW + (x + minX)) * 4;
      const di = (y * cw + x) * 4;
      const a = alphaMask[(y + minY) * srcW + (x + minX)];
      cropAlpha[y * cw + x] = a;

      // Keep crisp 100% original vivid sRGB colors
      pData[di] = src[si];
      pData[di + 1] = src[si + 1];
      pData[di + 2] = src[si + 2];
      pData[di + 3] = a;

      mData[di] = a > 127 ? 238 : 8;
      mData[di + 1] = a > 127 ? 248 : 13;
      mData[di + 2] = a > 127 ? 255 : 24;
      mData[di + 3] = 255;
    }
  }

  pCtx.putImageData(pImg, 0, 0);
  mCtx.putImageData(mImg, 0, 0);

  // Dilated vivid full-color albedo canvas (prevents any seam darkening along 3D edges/mipmaps)
  const albedoCanvas = document.createElement('canvas');
  albedoCanvas.width = cw;
  albedoCanvas.height = ch;
  const aCtx = albedoCanvas.getContext('2d')!;
  const aImg = aCtx.createImageData(cw, ch);
  const aData = aImg.data;
  aData.set(pData);

  const filled = new Uint8Array(cw * ch);
  for (let i = 0; i < cw * ch; i++) {
    if (cropAlpha[i] >= 225) {
      filled[i] = 1;
      aData[i * 4 + 3] = 255;
    }
  }
  const nextFilled = new Uint8Array(cw * ch);
  const scratch = new Uint8ClampedArray(aData.length);

  for (let pass = 0; pass < 10; pass++) {
    nextFilled.set(filled);
    scratch.set(aData);
    for (let y = 1; y < ch - 1; y++) {
      const row = y * cw;
      for (let x = 1; x < cw - 1; x++) {
        const idx = row + x;
        if (filled[idx]) continue;
        let rr = 0;
        let gg = 0;
        let bb = 0;
        let cnt = 0;
        const nIdx = [idx - 1, idx + 1, idx - cw, idx + cw];
        for (let k = 0; k < 4; k++) {
          const ni = nIdx[k];
          if (filled[ni]) {
            const np = ni * 4;
            rr += aData[np];
            gg += aData[np + 1];
            bb += aData[np + 2];
            cnt++;
          }
        }
        if (cnt > 0) {
          const dp = idx * 4;
          scratch[dp] = Math.round(rr / cnt);
          scratch[dp + 1] = Math.round(gg / cnt);
          scratch[dp + 2] = Math.round(bb / cnt);
          scratch[dp + 3] = 255;
          nextFilled[idx] = 1;
        }
      }
    }
    aData.set(scratch);
    filled.set(nextFilled);
  }
  for (let i = 0; i < cw * ch; i++) {
    if (!filled[i]) {
      const dp = i * 4;
      aData[dp] = 10;
      aData[dp + 1] = 74;
      aData[dp + 2] = 186;
      aData[dp + 3] = 255;
    }
  }
  aCtx.putImageData(aImg, 0, 0);

  // Build crisp normal & glossy roughness maps
  const mapW = Math.min(820, Math.round(cw * 0.72));
  const mapH = Math.max(64, Math.round((ch / cw) * mapW));
  const { normalCanvas, roughnessCanvas } = buildGlossyMaps(
    albedoCanvas,
    cropAlpha,
    cw,
    ch,
    mapW,
    mapH
  );

  // High-resolution trace mask for crisp Marching Squares contours & counters
  const traceWidth = Math.min(opts.targetTraceWidth, cw);
  const traceHeight = Math.max(48, Math.round((ch / cw) * traceWidth));
  const traceMask = downsampleMask(
    cropAlpha,
    cw,
    ch,
    traceWidth,
    traceHeight,
    132
  );

  let arrowTraceMask: Uint8Array | undefined;
  let lionTraceMask: Uint8Array | undefined;

  if (opts.extractSubLayers) {
    const arrowFull = new Uint8Array(cw * ch);
    const lionFull = new Uint8Array(cw * ch);

    for (let y = 0; y < ch; y++) {
      const ny = y / ch;
      for (let x = 0; x < cw; x++) {
        const nx = x / cw;
        const idx = y * cw + x;
        if (cropAlpha[idx] < 180) continue;
        const p = idx * 4;
        const r = pData[p];
        const g = pData[p + 1];
        const b = pData[p + 2];

        const isEmeraldArrow =
          g > 110 &&
          g - b > 35 &&
          (ny > 0.42 || nx > 0.66) &&
          !(nx > 0.25 && nx < 0.48 && ny > 0.28 && ny < 0.68);
        if (isEmeraldArrow) {
          arrowFull[idx] = 255;
        }

        const isLionFace =
          r > 155 &&
          g > 165 &&
          b > 175 &&
          nx > 0.36 &&
          nx < 0.72 &&
          ny > 0.16 &&
          ny < 0.62;
        if (isLionFace) {
          lionFull[idx] = 255;
        }
      }
    }

    arrowTraceMask = morphClose(
      downsampleMask(arrowFull, cw, ch, traceWidth, traceHeight, 128),
      traceWidth,
      traceHeight,
      2
    );
    lionTraceMask = morphClose(
      downsampleMask(lionFull, cw, ch, traceWidth, traceHeight, 128),
      traceWidth,
      traceHeight,
      2
    );
  }

  return {
    width: cw,
    height: ch,
    cropMinX: minX,
    anchorX: opts.anchorX,
    albedoCanvas,
    normalCanvas,
    roughnessCanvas,
    traceMask,
    traceWidth,
    traceHeight,
    arrowTraceMask,
    lionTraceMask,
    colorSampleData: aData,
    previewUrl: previewCanvas.toDataURL('image/png'),
    maskUrl: maskCanvas.toDataURL('image/png'),
    foregroundRatio: fgCount / (srcW * srcH),
    holesRemoved,
    _previewCanvas: previewCanvas,
    _maskCanvas: maskCanvas,
  };
}

function buildGlossyMaps(
  albedoCanvas: HTMLCanvasElement,
  cropAlpha: Uint8Array,
  cw: number,
  ch: number,
  mapW: number,
  mapH: number
) {
  const tmp = document.createElement('canvas');
  tmp.width = mapW;
  tmp.height = mapH;
  const tCtx = tmp.getContext('2d', { willReadFrequently: true })!;
  tCtx.drawImage(albedoCanvas, 0, 0, mapW, mapH);
  const rgb = tCtx.getImageData(0, 0, mapW, mapH).data;

  const height = new Float32Array(mapW * mapH);
  const alphaSmall = downsampleMask(cropAlpha, cw, ch, mapW, mapH, 128);

  const dist = new Float32Array(mapW * mapH);
  const INF = 1e6;
  for (let i = 0; i < mapW * mapH; i++) {
    dist[i] = alphaSmall[i] > 127 ? INF : 0;
  }
  for (let y = 1; y < mapH - 1; y++) {
    for (let x = 1; x < mapW - 1; x++) {
      const i = y * mapW + x;
      if (dist[i] === 0) continue;
      const m = Math.min(dist[i - 1] + 1, dist[i - mapW] + 1);
      if (m < dist[i]) dist[i] = m;
    }
  }
  for (let y = mapH - 2; y >= 1; y--) {
    for (let x = mapW - 2; x >= 1; x--) {
      const i = y * mapW + x;
      if (dist[i] === 0) continue;
      const m = Math.min(dist[i + 1] + 1, dist[i + mapW] + 1);
      if (m < dist[i]) dist[i] = m;
    }
  }

  const roughnessCanvas = document.createElement('canvas');
  roughnessCanvas.width = mapW;
  roughnessCanvas.height = mapH;
  const rCtx = roughnessCanvas.getContext('2d')!;
  const rImg = rCtx.createImageData(mapW, mapH);

  const bevelRadius = Math.max(4, mapW * 0.018);

  for (let i = 0; i < mapW * mapH; i++) {
    const p = i * 4;
    const r = rgb[p] / 255;
    const g = rgb[p + 1] / 255;
    const b = rgb[p + 2] / 255;
    const lum = 0.299 * r + 0.587 * g + 0.114 * b;

    const dNorm = Math.min(1, dist[i] / bevelRadius);
    const bevelProfile = Math.sqrt(Math.max(0, 1 - (1 - dNorm) * (1 - dNorm)));
    height[i] = bevelProfile * (0.5 + 0.5 * lum);

    // Ultra-glossy lacquered enamel roughness (0.08 .. 0.22)
    const rough = THREE.MathUtils.clamp(0.22 - lum * 0.14, 0.07, 0.24);
    const roughByte = Math.round(rough * 255);
    rImg.data[p] = roughByte;
    rImg.data[p + 1] = roughByte;
    rImg.data[p + 2] = roughByte;
    rImg.data[p + 3] = 255;
  }
  rCtx.putImageData(rImg, 0, 0);

  // Smooth 3x3 Gaussian blur on heightfield for silky specular normal reflections
  const blurred = new Float32Array(mapW * mapH);
  for (let y = 1; y < mapH - 1; y++) {
    for (let x = 1; x < mapW - 1; x++) {
      const i = y * mapW + x;
      blurred[i] =
        (height[i - mapW - 1] +
          2 * height[i - mapW] +
          height[i - mapW + 1] +
          2 * height[i - 1] +
          4 * height[i] +
          2 * height[i + 1] +
          height[i + mapW - 1] +
          2 * height[i + mapW] +
          height[i + mapW + 1]) /
        16;
    }
  }

  const normalCanvas = document.createElement('canvas');
  normalCanvas.width = mapW;
  normalCanvas.height = mapH;
  const nCtx = normalCanvas.getContext('2d')!;
  const nImg = nCtx.createImageData(mapW, mapH);
  const strength = 2.6;

  for (let y = 0; y < mapH; y++) {
    const ym = Math.max(0, y - 1);
    const yp = Math.min(mapH - 1, y + 1);
    for (let x = 0; x < mapW; x++) {
      const xm = Math.max(0, x - 1);
      const xp = Math.min(mapW - 1, x + 1);

      const tl = blurred[ym * mapW + xm];
      const t = blurred[ym * mapW + x];
      const tr = blurred[ym * mapW + xp];
      const l = blurred[y * mapW + xm];
      const r = blurred[y * mapW + xp];
      const bl = blurred[yp * mapW + xm];
      const b = blurred[yp * mapW + x];
      const br = blurred[yp * mapW + xp];

      const dx = (tr + 2 * r + br - (tl + 2 * l + bl)) * strength;
      const dy = (bl + 2 * b + br - (tl + 2 * t + tr)) * strength;
      const dz = 1.0;
      const invLen = 1 / Math.hypot(dx, dy, dz);

      const p = (y * mapW + x) * 4;
      nImg.data[p] = Math.round((-dx * invLen * 0.5 + 0.5) * 255);
      nImg.data[p + 1] = Math.round((dy * invLen * 0.5 + 0.5) * 255);
      nImg.data[p + 2] = Math.round((dz * invLen * 0.5 + 0.5) * 255);
      nImg.data[p + 3] = 255;
    }
  }
  nCtx.putImageData(nImg, 0, 0);

  return { normalCanvas, roughnessCanvas };
}

function downsampleMask(
  src: Uint8Array,
  sw: number,
  sh: number,
  dw: number,
  dh: number,
  threshold = 128
): Uint8Array {
  const out = new Uint8Array(dw * dh);
  const scaleX = sw / dw;
  const scaleY = sh / dh;
  for (let y = 0; y < dh; y++) {
    const sy0 = Math.floor(y * scaleY);
    const sy1 = Math.min(sh, Math.ceil((y + 1) * scaleY));
    for (let x = 0; x < dw; x++) {
      const sx0 = Math.floor(x * scaleX);
      const sx1 = Math.min(sw, Math.ceil((x + 1) * scaleX));
      let sum = 0;
      let cnt = 0;
      for (let sy = sy0; sy < sy1; sy++) {
        const row = sy * sw;
        for (let sx = sx0; sx < sx1; sx++) {
          sum += src[row + sx];
          cnt++;
        }
      }
      out[y * dw + x] = cnt > 0 && sum / cnt >= threshold ? 255 : 0;
    }
  }
  return out;
}

function morphClose(
  mask: Uint8Array,
  w: number,
  h: number,
  radius: number
): Uint8Array {
  const dil = new Uint8Array(w * h);
  for (let y = 0; y < h; y++) {
    for (let x = 0; x < w; x++) {
      let found = 0;
      for (let dy = -radius; dy <= radius && !found; dy++) {
        const ny = y + dy;
        if (ny < 0 || ny >= h) continue;
        for (let dx = -radius; dx <= radius; dx++) {
          const nx = x + dx;
          if (nx < 0 || nx >= w) continue;
          if (mask[ny * w + nx] > 127) {
            found = 255;
            break;
          }
        }
      }
      dil[y * w + x] = found;
    }
  }
  const out = new Uint8Array(w * h);
  for (let y = 0; y < h; y++) {
    for (let x = 0; x < w; x++) {
      let all = 255;
      for (let dy = -radius; dy <= radius && all; dy++) {
        const ny = y + dy;
        if (ny < 0 || ny >= h) {
          all = 0;
          break;
        }
        for (let dx = -radius; dx <= radius; dx++) {
          const nx = x + dx;
          if (nx < 0 || nx >= w || dil[ny * w + nx] <= 127) {
            all = 0;
            break;
          }
        }
      }
      out[y * w + x] = all;
    }
  }
  return out;
}

function buildLayerPreviewUrl(
  albedoCanvas: HTMLCanvasElement,
  traceMask: Uint8Array,
  tw: number,
  th: number
): string {
  const pw = 420;
  const ph = Math.round((th / tw) * pw);
  const c = document.createElement('canvas');
  c.width = pw;
  c.height = ph;
  const ctx = c.getContext('2d')!;
  ctx.drawImage(albedoCanvas, 0, 0, pw, ph);
  const img = ctx.getImageData(0, 0, pw, ph);
  const d = img.data;
  for (let y = 0; y < ph; y++) {
    const ty = Math.min(th - 1, Math.floor((y / ph) * th));
    for (let x = 0; x < pw; x++) {
      const tx = Math.min(tw - 1, Math.floor((x / pw) * tw));
      const p = (y * pw + x) * 4;
      d[p + 3] = traceMask[ty * tw + tx] > 127 ? 255 : 0;
    }
  }
  ctx.putImageData(img, 0, 0);
  return c.toDataURL('image/png');
}

function loadImage(url: string): Promise<HTMLImageElement> {
  return new Promise((resolve, reject) => {
    const img = new Image();
    img.crossOrigin = 'anonymous';
    img.onload = () => resolve(img);
    img.onerror = (err) => reject(err);
    img.src = url;
  });
}
