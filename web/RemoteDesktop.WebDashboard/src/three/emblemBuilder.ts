import * as THREE from 'three';
import { extractShapesFromMask } from './contourTracer';
import type { CutoutAsset } from './logoProcessor';

export type BackFinishMode = 'double-sided' | 'titanium';

export interface BuiltEmblemAssembly {
  root: THREE.Group;
  parts: {
    emblemGroup: THREE.Group;
    wordmarkGroup?: THREE.Group;
    haloRing?: THREE.Mesh;
  };
  setLayerState: (depthScale: number, explodeAmount: number) => void;
  setBackFinish: (mode: BackFinishMode) => void;
  setLightingStyle: (isLightBackdrop: boolean) => void;
  dispose: () => void;
}

interface SubPartRefs {
  core: THREE.Mesh;
  coreMatArray: THREE.Material[];
  frontMat: THREE.MeshPhysicalMaterial;
  backDoubleMat: THREE.MeshPhysicalMaterial;
  backTitaniumMat: THREE.MeshPhysicalMaterial;
  sideMetalMat: THREE.MeshPhysicalMaterial;
  arrowMat?: THREE.MeshPhysicalMaterial;
  lionMat?: THREE.MeshPhysicalMaterial;
  coreDepth: number;
  coreBevel: number;
  arrowFront?: THREE.Mesh;
  arrowBack?: THREE.Mesh;
  lionFront?: THREE.Mesh;
  lionBack?: THREE.Mesh;
}

/**
 * Builds a vivid, full-color glossy 3D assembly:
 * - Emblem Only: multi-part beveled Shield + forward-curving Emerald Arrow + sculpted Lion Relief
 * - Full Lockup: cleanly SEPARATED 3D Emblem (top) + razor-sharp high-res 3D Wordmark (bottom)
 *   with visible open breathing space between the shield tip and the apex of 'A'!
 */
export function buildLogoAssembly(
  emblemAsset: CutoutAsset,
  wordmarkAsset: CutoutAsset | null,
  renderer: THREE.WebGLRenderer,
  options: {
    backFinish: BackFinishMode;
  }
): BuiltEmblemAssembly {
  const maxAniso = renderer.capabilities.getMaxAnisotropy();
  const disposables: Array<{ dispose: () => void }> = [];
  const root = new THREE.Group();

  const isFullLockup = wordmarkAsset !== null;
  // Scale proportions faithfully to original pixel widths:
  // emblem ~1050px wide, wordmark ~1500px wide
  const wordWorldWidth = 5.1;
  const emblemWorldWidth = isFullLockup
    ? wordWorldWidth * (emblemAsset.width / wordmarkAsset.width)
    : 3.9;

  // 1. Build Sculpted 3D Emblem Sub-Group
  const emblemGroup = new THREE.Group();
  const emblemPart = buildSculptedPart(emblemAsset, maxAniso, disposables, {
    worldWidth: emblemWorldWidth,
    coreDepth: 0.22,
    bevelThickness: 0.036,
    bevelSize: 0.022,
    simplifyEpsilon: 0.95,
    chaikinIterations: 2,
    minArea: 14,
    includeSubLayers: true,
    backFinish: options.backFinish,
  });
  emblemGroup.add(emblemPart.group);

  // Subtle metallic orbital accent ring behind the emblem
  const haloGeo = new THREE.TorusGeometry(
    emblemWorldWidth * 0.56,
    0.013,
    16,
    128
  );
  disposables.push(haloGeo);
  const haloMat = new THREE.MeshPhysicalMaterial({
    color: new THREE.Color('#38bdf8'),
    metalness: 0.85,
    roughness: 0.16,
    emissive: new THREE.Color('#0284c7'),
    emissiveIntensity: 0.35,
    transparent: true,
    opacity: isFullLockup ? 0.28 : 0.42,
    fog: false,
  });
  disposables.push(haloMat);
  const haloRing = new THREE.Mesh(haloGeo, haloMat);
  haloRing.rotation.x = Math.PI * 0.08;
  haloRing.rotation.y = -Math.PI * 0.06;

  // Align the shield's pointy bottom tip onto exact X = 0 (vertical spin axis)
  const emblemWorldPerPx = emblemWorldWidth / emblemAsset.width;
  const emblemLocalAnchorX =
    (emblemAsset.anchorX - (emblemAsset.cropMinX + emblemAsset.width * 0.5)) *
    emblemWorldPerPx;
  emblemGroup.position.x = -emblemLocalAnchorX;

  // Keep the subtle orbital halo ring centered right on the shield's vertical axis (world X = 0)
  haloRing.position.x = emblemLocalAnchorX;
  emblemGroup.add(haloRing);

  root.add(emblemGroup);

  // 2. Build Separated High-Resolution 3D Wordmark Sub-Group (Full Lockup)
  let wordmarkGroup: THREE.Group | undefined;
  let wordmarkPart: SubPartRefs | undefined;

  const emblemWorldHeight =
    emblemWorldWidth * (emblemAsset.height / emblemAsset.width);
  const wordWorldHeight = wordmarkAsset
    ? wordWorldWidth * (wordmarkAsset.height / wordmarkAsset.width)
    : 0;

  // Crisp visible vertical gap between bottom tip of shield and top apex of letter 'A'
  const verticalGap = 0.22;

  let emblemBaseY = 0;
  let wordBaseY = 0;

  if (wordmarkAsset) {
    wordmarkGroup = new THREE.Group();
    const builtWord = buildSculptedPart(wordmarkAsset, maxAniso, disposables, {
      worldWidth: wordWorldWidth,
      coreDepth: 0.16,
      // Micro-chamfer bevelSize (0.0035) guarantees ZERO hole collapse on O, A, CONNECT, ACCESS, STEALTH!
      bevelThickness: 0.018,
      bevelSize: 0.0035,
      simplifyEpsilon: 0.48,
      chaikinIterations: 1,
      minArea: 3,
      includeSubLayers: false,
      backFinish: options.backFinish,
    });
    wordmarkGroup.add(builtWord.group);
    wordmarkPart = builtWord.refs;
    root.add(wordmarkGroup);

    // Align the letter 'A' top apex onto exact X = 0 so it points directly at the shield's pointy bottom tip!
    const wordWorldPerPx = wordWorldWidth / wordmarkAsset.width;
    const wordLocalAnchorX =
      (wordmarkAsset.anchorX -
        (wordmarkAsset.cropMinX + wordmarkAsset.width * 0.5)) *
      wordWorldPerPx;
    wordmarkGroup.position.x = -wordLocalAnchorX;

    // Vertically center the separated Emblem + Gap + Wordmark stack around Y = 0
    const totalH = emblemWorldHeight + verticalGap + wordWorldHeight;
    emblemBaseY = totalH * 0.5 - emblemWorldHeight * 0.5;
    wordBaseY = -totalH * 0.5 + wordWorldHeight * 0.5;

    emblemGroup.position.y = emblemBaseY;
    wordmarkGroup.position.y = wordBaseY;
  }

  let currentBackFinish: BackFinishMode = options.backFinish;

  const setBackFinish = (mode: BackFinishMode) => {
    currentBackFinish = mode;
    const applyTo = (p: SubPartRefs) => {
      p.coreMatArray[2] =
        mode === 'double-sided' ? p.backDoubleMat : p.backTitaniumMat;
      if (p.arrowBack) p.arrowBack.visible = mode === 'double-sided';
      if (p.lionBack) p.lionBack.visible = mode === 'double-sided';
    };
    applyTo(emblemPart.refs);
    if (wordmarkPart) applyTo(wordmarkPart);
  };

  const setLayerState = (depthScale: number, explodeAmount: number) => {
    const e = emblemPart.refs;
    e.core.scale.z = depthScale;

    const halfCore = (e.coreDepth * 0.5 + e.coreBevel * 0.5) * depthScale;
    const explode = explodeAmount * 0.65;

    if (e.lionFront) {
      e.lionFront.scale.z = Math.max(0.75, depthScale * 0.85);
      e.lionFront.position.z = halfCore + 0.015 + explode * 0.45;
    }
    if (e.lionBack) {
      e.lionBack.scale.z = Math.max(0.75, depthScale * 0.85);
      e.lionBack.position.z = -(halfCore + 0.015 + explode * 0.45);
      e.lionBack.visible = currentBackFinish === 'double-sided';
    }
    if (e.arrowFront) {
      e.arrowFront.scale.z = Math.max(0.75, depthScale * 0.85);
      e.arrowFront.position.z = halfCore + 0.032 + explode * 1.05;
    }
    if (e.arrowBack) {
      e.arrowBack.scale.z = Math.max(0.75, depthScale * 0.85);
      e.arrowBack.position.z = -(halfCore + 0.032 + explode * 1.05);
      e.arrowBack.visible = currentBackFinish === 'double-sided';
    }

    haloRing.position.z = -explode * 0.55;
    haloRing.scale.setScalar(1 + explode * 0.12);

    if (wordmarkPart && wordmarkGroup) {
      wordmarkPart.core.scale.z = depthScale;
      // Gently widen separation between Emblem and Wordmark when Explode Layers is active
      emblemGroup.position.y = emblemBaseY + explode * 0.22;
      wordmarkGroup.position.y = wordBaseY - explode * 0.22;
      wordmarkGroup.position.z = explode * 0.35;
    }
  };

  const setLightingStyle = (isLightBackdrop: boolean) => {
    const tune = (p: SubPartRefs) => {
      if (isLightBackdrop) {
        // High-contrast jewel-like gloss against light studio:
        // crisp deep navy outlines, punchy saturated color, stronger specular clearcoat
        p.frontMat.emissiveIntensity = 0.12;
        p.frontMat.metalness = 0.14;
        p.frontMat.envMapIntensity = 1.45;
        p.frontMat.clearcoatRoughness = 0.03;

        p.backDoubleMat.emissiveIntensity = 0.12;
        p.backDoubleMat.metalness = 0.14;
        p.backDoubleMat.envMapIntensity = 1.45;
        p.backDoubleMat.clearcoatRoughness = 0.03;

        p.sideMetalMat.metalness = 0.62;
        p.sideMetalMat.roughness = 0.12;
        p.sideMetalMat.envMapIntensity = 1.75;

        if (p.arrowMat) {
          p.arrowMat.emissiveIntensity = 0.16;
          p.arrowMat.metalness = 0.16;
          p.arrowMat.envMapIntensity = 1.5;
        }
        if (p.lionMat) {
          p.lionMat.emissiveIntensity = 0.1;
          p.lionMat.metalness = 0.08;
          p.lionMat.envMapIntensity = 1.4;
        }
      } else {
        // Luminous rich gloss against dark obsidian / sapphire stage
        p.frontMat.emissiveIntensity = 0.28;
        p.frontMat.metalness = 0.1;
        p.frontMat.envMapIntensity = 1.15;
        p.frontMat.clearcoatRoughness = 0.04;

        p.backDoubleMat.emissiveIntensity = 0.28;
        p.backDoubleMat.metalness = 0.1;
        p.backDoubleMat.envMapIntensity = 1.15;
        p.backDoubleMat.clearcoatRoughness = 0.04;

        p.sideMetalMat.metalness = 0.52;
        p.sideMetalMat.roughness = 0.14;
        p.sideMetalMat.envMapIntensity = 1.45;

        if (p.arrowMat) {
          p.arrowMat.emissiveIntensity = 0.34;
          p.arrowMat.metalness = 0.12;
          p.arrowMat.envMapIntensity = 1.25;
        }
        if (p.lionMat) {
          p.lionMat.emissiveIntensity = 0.26;
          p.lionMat.metalness = 0.06;
          p.lionMat.envMapIntensity = 1.15;
        }
      }
    };

    tune(emblemPart.refs);
    if (wordmarkPart) tune(wordmarkPart);

    haloMat.color.set(isLightBackdrop ? '#1d4ed8' : '#38bdf8');
    haloMat.emissive.set(isLightBackdrop ? '#1e40af' : '#0284c7');
    haloMat.opacity = isLightBackdrop
      ? isFullLockup
        ? 0.22
        : 0.32
      : isFullLockup
        ? 0.28
        : 0.42;
  };

  setLayerState(1.0, 0);

  return {
    root,
    parts: {
      emblemGroup,
      wordmarkGroup,
      haloRing,
    },
    setLayerState,
    setBackFinish,
    setLightingStyle,
    dispose: () => {
      disposables.forEach((d) => d.dispose());
    },
  };
}

function buildSculptedPart(
  asset: CutoutAsset,
  maxAniso: number,
  disposables: Array<{ dispose: () => void }>,
  opts: {
    worldWidth: number;
    coreDepth: number;
    bevelThickness: number;
    bevelSize: number;
    simplifyEpsilon: number;
    chaikinIterations: number;
    minArea: number;
    includeSubLayers: boolean;
    backFinish: BackFinishMode;
  }
): { group: THREE.Group; refs: SubPartRefs } {
  const group = new THREE.Group();

  // Calibrated full-color sRGB Albedo + Linear Normal & Glossy Roughness textures
  const albedoTex = new THREE.CanvasTexture(asset.albedoCanvas);
  albedoTex.colorSpace = THREE.SRGBColorSpace;
  albedoTex.anisotropy = maxAniso;
  albedoTex.wrapS = THREE.ClampToEdgeWrapping;
  albedoTex.wrapT = THREE.ClampToEdgeWrapping;
  albedoTex.needsUpdate = true;

  const normalTex = new THREE.CanvasTexture(asset.normalCanvas);
  normalTex.anisotropy = maxAniso;
  normalTex.wrapS = THREE.ClampToEdgeWrapping;
  normalTex.wrapT = THREE.ClampToEdgeWrapping;
  normalTex.needsUpdate = true;

  const roughnessTex = new THREE.CanvasTexture(asset.roughnessCanvas);
  roughnessTex.anisotropy = maxAniso;
  roughnessTex.wrapS = THREE.ClampToEdgeWrapping;
  roughnessTex.wrapT = THREE.ClampToEdgeWrapping;
  roughnessTex.needsUpdate = true;

  disposables.push(albedoTex, normalTex, roughnessTex);

  // VIVID FULL-COLOR GLOSSY LACQUER MATERIAL (Front)
  // Low metalness (0.10) preserves 100% of electric blue, neon lime & snow-white saturation;
  // full clearcoat (1.0) + low clearcoatRoughness (0.04) creates high-gloss mirror shine;
  // calibrated self-luminous emissiveMap keeps brand colors luminous at every spin angle!
  const frontMat = new THREE.MeshPhysicalMaterial({
    map: albedoTex,
    normalMap: normalTex,
    normalScale: new THREE.Vector2(0.85, 0.85),
    roughnessMap: roughnessTex,
    roughness: 0.72,
    metalness: 0.1,
    clearcoat: 1.0,
    clearcoatRoughness: 0.04,
    ior: 1.6,
    reflectivity: 1.0,
    emissive: new THREE.Color('#ffffff'),
    emissiveMap: albedoTex,
    emissiveIntensity: 0.28,
    envMapIntensity: 1.15,
    fog: false,
  });

  // Matching VIVID FULL-COLOR GLOSSY BACK (Double-Sided)
  const backDoubleMat = new THREE.MeshPhysicalMaterial({
    map: albedoTex,
    normalMap: normalTex,
    normalScale: new THREE.Vector2(-0.85, 0.85),
    roughnessMap: roughnessTex,
    roughness: 0.72,
    metalness: 0.1,
    clearcoat: 1.0,
    clearcoatRoughness: 0.04,
    ior: 1.6,
    reflectivity: 1.0,
    emissive: new THREE.Color('#ffffff'),
    emissiveMap: albedoTex,
    emissiveIntensity: 0.28,
    envMapIntensity: 1.15,
    fog: false,
  });

  // Optional Brushed Royal-Sapphire Titanium Reverse
  const backTitaniumMat = new THREE.MeshPhysicalMaterial({
    color: new THREE.Color('#1d4ed8'),
    normalMap: normalTex,
    normalScale: new THREE.Vector2(-1.35, 1.35),
    roughness: 0.2,
    metalness: 0.82,
    anisotropy: 0.7,
    clearcoat: 1.0,
    clearcoatRoughness: 0.08,
    envMapIntensity: 1.45,
    fog: false,
  });

  // VIVID CANDY-GLOSS METALLIC SIDEWALLS (vertex-colored from logo perimeter)
  const sideMetalMat = new THREE.MeshPhysicalMaterial({
    color: new THREE.Color('#ffffff'),
    vertexColors: true,
    metalness: 0.52,
    roughness: 0.14,
    clearcoat: 1.0,
    clearcoatRoughness: 0.04,
    ior: 1.6,
    envMapIntensity: 1.45,
    fog: false,
  });

  disposables.push(frontMat, backDoubleMat, backTitaniumMat, sideMetalMat);

  // Extract crisp contours + nested counters
  const { shapes, worldWidth, worldHeight } = extractShapesFromMask(
    asset.traceMask,
    asset.traceWidth,
    asset.traceHeight,
    {
      simplifyEpsilon: opts.simplifyEpsilon,
      chaikinIterations: opts.chaikinIterations,
      minArea: opts.minArea,
      worldWidth: opts.worldWidth,
    }
  );

  const coreGeo = createMappedExtrudeGeometry(
    shapes,
    {
      depth: opts.coreDepth,
      bevelEnabled: true,
      bevelThickness: opts.bevelThickness,
      bevelSize: opts.bevelSize,
      bevelSegments: opts.includeSubLayers ? 4 : 3,
      curveSegments: opts.includeSubLayers ? 10 : 6,
      steps: 1,
    },
    worldWidth,
    worldHeight,
    asset
  );
  disposables.push(coreGeo);

  const coreMatArray: THREE.Material[] = [
    frontMat,
    sideMetalMat,
    opts.backFinish === 'double-sided' ? backDoubleMat : backTitaniumMat,
  ];
  const coreMesh = new THREE.Mesh(coreGeo, coreMatArray);
  coreMesh.castShadow = true;
  coreMesh.receiveShadow = true;
  group.add(coreMesh);

  let arrowFront: THREE.Mesh | undefined;
  let arrowBack: THREE.Mesh | undefined;
  let lionFront: THREE.Mesh | undefined;
  let lionBack: THREE.Mesh | undefined;
  let arrowMat: THREE.MeshPhysicalMaterial | undefined;
  let lionMat: THREE.MeshPhysicalMaterial | undefined;

  if (opts.includeSubLayers && asset.arrowTraceMask && asset.lionTraceMask) {
    // High-gloss vibrant emerald arrow material
    arrowMat = new THREE.MeshPhysicalMaterial({
      map: albedoTex,
      normalMap: normalTex,
      normalScale: new THREE.Vector2(0.95, 0.95),
      roughness: 0.1,
      metalness: 0.12,
      clearcoat: 1.0,
      clearcoatRoughness: 0.03,
      ior: 1.65,
      emissive: new THREE.Color('#ffffff'),
      emissiveMap: albedoTex,
      emissiveIntensity: 0.34,
      envMapIntensity: 1.25,
      fog: false,
    });

    // High-gloss crisp porcelain-enamel lion relief material
    lionMat = new THREE.MeshPhysicalMaterial({
      map: albedoTex,
      normalMap: normalTex,
      normalScale: new THREE.Vector2(1.05, 1.05),
      roughness: 0.12,
      metalness: 0.06,
      clearcoat: 1.0,
      clearcoatRoughness: 0.03,
      ior: 1.58,
      emissive: new THREE.Color('#ffffff'),
      emissiveMap: albedoTex,
      emissiveIntensity: 0.26,
      envMapIntensity: 1.15,
      fog: false,
    });
    disposables.push(arrowMat, lionMat);

    // Sweeping 3D curved emerald arrow
    const arrowExtracted = extractShapesFromMask(
      asset.arrowTraceMask,
      asset.traceWidth,
      asset.traceHeight,
      {
        simplifyEpsilon: 1.05,
        chaikinIterations: 2,
        minArea: 22,
        worldWidth,
      }
    );
    if (arrowExtracted.shapes.length > 0) {
      const arrowGeo = createMappedExtrudeGeometry(
        arrowExtracted.shapes,
        {
          depth: 0.085,
          bevelEnabled: true,
          bevelThickness: 0.024,
          bevelSize: 0.016,
          bevelSegments: 3,
          curveSegments: 8,
          steps: 1,
        },
        worldWidth,
        worldHeight,
        asset,
        (x: number) => {
          const nx = THREE.MathUtils.clamp(x / (worldWidth * 0.5), -1, 1);
          const centerArch = Math.max(0, 1 - nx * nx) * 0.13;
          const tipLift = Math.max(0, nx) * 0.12;
          return centerArch + tipLift;
        }
      );
      disposables.push(arrowGeo);

      arrowFront = new THREE.Mesh(arrowGeo, [
        arrowMat,
        sideMetalMat,
        sideMetalMat,
      ]);
      arrowFront.castShadow = true;
      arrowFront.receiveShadow = true;
      group.add(arrowFront);

      const arrowBackGeo = arrowGeo.clone();
      arrowBackGeo.scale(1, 1, -1);
      flipGeometryWinding(arrowBackGeo);
      arrowBackGeo.computeVertexNormals();
      disposables.push(arrowBackGeo);

      arrowBack = new THREE.Mesh(arrowBackGeo, [
        arrowMat,
        sideMetalMat,
        sideMetalMat,
      ]);
      arrowBack.visible = opts.backFinish === 'double-sided';
      group.add(arrowBack);
    }

    // Raised sculpted white lion head relief
    const lionExtracted = extractShapesFromMask(
      asset.lionTraceMask,
      asset.traceWidth,
      asset.traceHeight,
      {
        simplifyEpsilon: 1.0,
        chaikinIterations: 2,
        minArea: 22,
        worldWidth,
      }
    );
    if (lionExtracted.shapes.length > 0) {
      const lionGeo = createMappedExtrudeGeometry(
        lionExtracted.shapes,
        {
          depth: 0.06,
          bevelEnabled: true,
          bevelThickness: 0.02,
          bevelSize: 0.014,
          bevelSegments: 3,
          curveSegments: 8,
          steps: 1,
        },
        worldWidth,
        worldHeight,
        asset
      );
      disposables.push(lionGeo);

      lionFront = new THREE.Mesh(lionGeo, [
        lionMat,
        sideMetalMat,
        sideMetalMat,
      ]);
      lionFront.castShadow = true;
      lionFront.receiveShadow = true;
      group.add(lionFront);

      const lionBackGeo = lionGeo.clone();
      lionBackGeo.scale(1, 1, -1);
      flipGeometryWinding(lionBackGeo);
      lionBackGeo.computeVertexNormals();
      disposables.push(lionBackGeo);

      lionBack = new THREE.Mesh(lionBackGeo, [
        lionMat,
        sideMetalMat,
        sideMetalMat,
      ]);
      lionBack.visible = opts.backFinish === 'double-sided';
      group.add(lionBack);
    }
  }

  return {
    group,
    refs: {
      core: coreMesh,
      coreMatArray,
      frontMat,
      backDoubleMat,
      backTitaniumMat,
      sideMetalMat,
      arrowMat,
      lionMat,
      coreDepth: opts.coreDepth,
      coreBevel: opts.bevelThickness,
      arrowFront,
      arrowBack,
      lionFront,
      lionBack,
    },
  };
}

function createMappedExtrudeGeometry(
  shapes: THREE.Shape[],
  settings: THREE.ExtrudeGeometryOptions,
  worldWidth: number,
  worldHeight: number,
  asset: CutoutAsset,
  zCurveFn?: (x: number, y: number) => number
): THREE.BufferGeometry {
  const rawGeo = new THREE.ExtrudeGeometry(shapes, settings);
  const depth = settings.depth ?? 0.2;
  rawGeo.translate(0, 0, -depth * 0.5);

  const geo = rawGeo.index ? rawGeo.toNonIndexed() : rawGeo;
  if (geo !== rawGeo) rawGeo.dispose();

  const pos = geo.attributes.position as THREE.BufferAttribute;

  if (zCurveFn) {
    for (let i = 0; i < pos.count; i++) {
      const x = pos.getX(i);
      const y = pos.getY(i);
      const z = pos.getZ(i);
      pos.setZ(i, z + zCurveFn(x, y));
    }
    pos.needsUpdate = true;
  }

  geo.computeVertexNormals();
  const norm = geo.attributes.normal as THREE.BufferAttribute;

  const triCount = pos.count / 3;
  const buckets: [number[], number[], number[]] = [[], [], []];

  for (let t = 0; t < triCount; t++) {
    const i0 = t * 3;
    const i1 = i0 + 1;
    const i2 = i0 + 2;
    const avgNz = (norm.getZ(i0) + norm.getZ(i1) + norm.getZ(i2)) / 3;
    const avgZ = (pos.getZ(i0) + pos.getZ(i1) + pos.getZ(i2)) / 3;

    if (avgNz > 0.72 && avgZ > 0) {
      buckets[0].push(i0, i1, i2);
    } else if (avgNz < -0.72 && avgZ < 0) {
      buckets[2].push(i0, i1, i2);
    } else {
      buckets[1].push(i0, i1, i2);
    }
  }

  const orderedPos = new Float32Array(pos.count * 3);
  const orderedNorm = new Float32Array(pos.count * 3);
  const orderedUv = new Float32Array(pos.count * 2);
  const orderedColor = new Float32Array(pos.count * 3);

  const sampleW = asset.width;
  const sampleH = asset.height;
  const sampleData = asset.colorSampleData;
  const tmpColor = new THREE.Color();

  let writeIdx = 0;
  const groupStarts: number[] = [];
  const groupCounts: number[] = [];

  for (let b = 0; b < 3; b++) {
    groupStarts.push(writeIdx);
    const list = buckets[b];
    groupCounts.push(list.length);

    for (let k = 0; k < list.length; k++) {
      const srcIdx = list[k];
      const x = pos.getX(srcIdx);
      const y = pos.getY(srcIdx);
      const z = pos.getZ(srcIdx);

      orderedPos[writeIdx * 3] = x;
      orderedPos[writeIdx * 3 + 1] = y;
      orderedPos[writeIdx * 3 + 2] = z;

      orderedNorm[writeIdx * 3] = norm.getX(srcIdx);
      orderedNorm[writeIdx * 3 + 1] = norm.getY(srcIdx);
      orderedNorm[writeIdx * 3 + 2] = norm.getZ(srcIdx);

      const u = THREE.MathUtils.clamp(x / worldWidth + 0.5, 0, 1);
      const v = THREE.MathUtils.clamp(y / worldHeight + 0.5, 0, 1);
      orderedUv[writeIdx * 2] = u;
      orderedUv[writeIdx * 2 + 1] = v;

      // Sample artwork color for rich, glossy candy-sapphire & emerald sidewalls
      const px = Math.min(
        sampleW - 1,
        Math.max(0, Math.round(u * (sampleW - 1)))
      );
      const py = Math.min(
        sampleH - 1,
        Math.max(0, Math.round((1 - v) * (sampleH - 1)))
      );
      const sp = (py * sampleW + px) * 4;
      const r = sampleData[sp] / 255;
      const g = sampleData[sp + 1] / 255;
      const bl = sampleData[sp + 2] / 255;

      tmpColor.setRGB(r, g, bl, THREE.SRGBColorSpace);
      const hsl = { h: 0, s: 0, l: 0 };
      tmpColor.getHSL(hsl);
      // Lift dark navy perimeter outlines into rich vivid sapphire / emerald gloss
      if (hsl.l < 0.34) {
        hsl.h = hsl.s > 0.18 ? hsl.h : 0.6; // electric royal blue
        hsl.s = Math.max(hsl.s, 0.85);
        hsl.l = 0.5;
      } else {
        hsl.s = THREE.MathUtils.clamp(hsl.s * 1.2, 0.45, 1.0);
        hsl.l = THREE.MathUtils.clamp(hsl.l * 1.06 + 0.06, 0.42, 0.72);
      }
      tmpColor.setHSL(hsl.h, hsl.s, hsl.l);

      orderedColor[writeIdx * 3] = tmpColor.r;
      orderedColor[writeIdx * 3 + 1] = tmpColor.g;
      orderedColor[writeIdx * 3 + 2] = tmpColor.b;

      writeIdx++;
    }
  }

  const outGeo = new THREE.BufferGeometry();
  outGeo.setAttribute('position', new THREE.BufferAttribute(orderedPos, 3));
  outGeo.setAttribute('normal', new THREE.BufferAttribute(orderedNorm, 3));
  outGeo.setAttribute('uv', new THREE.BufferAttribute(orderedUv, 2));
  outGeo.setAttribute('color', new THREE.BufferAttribute(orderedColor, 3));

  outGeo.clearGroups();
  for (let b = 0; b < 3; b++) {
    if (groupCounts[b] > 0) {
      outGeo.addGroup(groupStarts[b], groupCounts[b], b);
    }
  }

  outGeo.computeBoundingBox();
  outGeo.computeBoundingSphere();

  geo.dispose();
  return outGeo;
}

function flipGeometryWinding(geo: THREE.BufferGeometry) {
  const pos = geo.attributes.position as THREE.BufferAttribute;
  const norm = geo.attributes.normal as THREE.BufferAttribute;
  const uv = geo.attributes.uv as THREE.BufferAttribute;
  const color = geo.attributes.color as THREE.BufferAttribute | undefined;

  for (let i = 0; i < pos.count; i += 3) {
    const a = i + 1;
    const b = i + 2;

    const tx = pos.getX(a),
      ty = pos.getY(a),
      tz = pos.getZ(a);
    pos.setXYZ(a, pos.getX(b), pos.getY(b), pos.getZ(b));
    pos.setXYZ(b, tx, ty, tz);

    if (norm) {
      const nx = norm.getX(a),
        ny = norm.getY(a),
        nz = norm.getZ(a);
      norm.setXYZ(a, norm.getX(b), norm.getY(b), norm.getZ(b));
      norm.setXYZ(b, nx, ny, nz);
    }
    if (uv) {
      const ux = uv.getX(a),
        uy = uv.getY(a);
      uv.setXY(a, uv.getX(b), uv.getY(b));
      uv.setXY(b, ux, uy);
    }
    if (color) {
      const cx = color.getX(a),
        cy = color.getY(a),
        cz = color.getZ(a);
      color.setXYZ(a, color.getX(b), color.getY(b), color.getZ(b));
      color.setXYZ(b, cx, cy, cz);
    }
  }
  pos.needsUpdate = true;
  if (norm) norm.needsUpdate = true;
  if (uv) uv.needsUpdate = true;
  if (color) color.needsUpdate = true;
}
