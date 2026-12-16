import {
  AdditiveBlending,
  Box3,
  BufferAttribute,
  ClampToEdgeWrapping,
  Color,
  DoubleSide,
  ExtrudeGeometry,
  FrontSide,
  Group,
  LinearMipmapLinearFilter,
  Mesh,
  MeshBasicMaterial,
  MeshPhysicalMaterial,
  SRGBColorSpace,
  Vector3,
  type BufferGeometry,
  type Material,
  type Texture
} from 'three';
import { SVGLoader } from 'three/examples/jsm/loaders/SVGLoader.js';
import { mergeGeometries } from 'three/examples/jsm/utils/BufferGeometryUtils.js';

interface ProjectedTexture {
  width: number;
  height: number;
  sourceX: number;
  sourceY: number;
  sourceWidth: number;
  sourceHeight: number;
  imageWidth: number;
  imageHeight: number;
}

function parseShapes(svgText: string) {
  const parsed = new SVGLoader().parse(svgText);
  return parsed.paths.map(path => ({
    fill: path.color ? `#${path.color.getHexString()}` : null,
    shapes: SVGLoader.createShapes(path)
  }));
}

function applyProjectedUvs(geometry: BufferGeometry, projection: ProjectedTexture): void {
  const position = geometry.getAttribute('position');
  const uvs = new Float32Array(position.count * 2);

  for (let index = 0; index < position.count; index += 1) {
    const sourceX =
      projection.sourceX +
      (position.getX(index) / projection.width) * projection.sourceWidth;
    const sourceY =
      projection.sourceY +
      (position.getY(index) / projection.height) * projection.sourceHeight;
    uvs[index * 2] = sourceX / projection.imageWidth;
    uvs[index * 2 + 1] = 1 - sourceY / projection.imageHeight;
  }

  geometry.setAttribute('uv', new BufferAttribute(uvs, 2));
}

function flipTriangleWinding(geometry: BufferGeometry): void {
  const index = geometry.getIndex();
  if (index) {
    const arr = index.array as Uint16Array | Uint32Array;
    for (let i = 0; i + 2 < arr.length; i += 3) {
      const tmp = arr[i + 1];
      arr[i + 1] = arr[i + 2];
      arr[i + 2] = tmp;
    }
    index.needsUpdate = true;
    return;
  }

  for (const name of Object.keys(geometry.attributes)) {
    const attr = geometry.getAttribute(name);
    const itemSize = attr.itemSize;
    const arr = attr.array as Float32Array;
    for (let i = 0; i + 2 < attr.count; i += 3) {
      for (let k = 0; k < itemSize; k += 1) {
        const bIdx = (i + 1) * itemSize + k;
        const cIdx = (i + 2) * itemSize + k;
        const tmp = arr[bIdx];
        arr[bIdx] = arr[cIdx];
        arr[cIdx] = tmp;
      }
    }
    attr.needsUpdate = true;
  }
}

function buildExtrudedGeometry(
  svgText: string,
  targetWidth: number,
  detail: number,
  depth: number,
  bevel: number,
  projectedTexture: ProjectedTexture
): { geometry: BufferGeometry; size: Vector3 } {
  const shapes = parseShapes(svgText).flatMap(path => path.shapes);
  if (shapes.length === 0)
    throw new Error('Brand SVG contains no filled shapes.');

  const curveSegments = detail > 0.85 ? 5 : detail > 0.65 ? 4 : 3;
  const geometry = new ExtrudeGeometry(shapes, {
    depth,
    bevelEnabled: true,
    bevelThickness: bevel,
    bevelSize: bevel * 0.65,
    bevelSegments: detail > 0.8 ? 3 : 2,
    curveSegments,
    steps: 1
  });

  applyProjectedUvs(geometry, projectedTexture);

  // The source artwork is authored in screen coordinates; mirror it once and preserve outward winding.
  geometry.scale(1, -1, 1);
  flipTriangleWinding(geometry);
  geometry.computeBoundingBox();
  const box = geometry.boundingBox;
  if (!box)
    throw new Error('Unable to measure brand geometry.');

  const center = box.getCenter(new Vector3());
  const size = box.getSize(new Vector3());
  geometry.translate(-center.x, -center.y, -center.z);
  const fitScale = targetWidth / Math.max(size.x, 0.0001);
  geometry.scale(fitScale, fitScale, fitScale);
  geometry.computeBoundingBox();

  return { geometry, size: size.multiplyScalar(fitScale) };
}

interface MaterialTuning {
  metalness?: number;
  roughness?: number;
  clearcoat?: number;
  clearcoatRoughness?: number;
  envMapIntensity?: number;
  bumpMap?: Texture | null;
  bumpScale?: number;
  emissiveMap?: Texture | null;
}

function makeOriginalTextureMaterial(
  texture: Texture,
  emissiveIntensity: number,
  side: typeof FrontSide | typeof DoubleSide = DoubleSide,
  tuning: MaterialTuning = {}
): MeshPhysicalMaterial {
  texture.colorSpace = SRGBColorSpace;
  texture.wrapS = ClampToEdgeWrapping;
  texture.wrapT = ClampToEdgeWrapping;
  texture.minFilter = LinearMipmapLinearFilter;
  texture.anisotropy = 8;
  texture.needsUpdate = true;

  return new MeshPhysicalMaterial({
    map: texture,
    emissiveMap: tuning.emissiveMap ?? texture,
    bumpMap: tuning.bumpMap ?? null,
    bumpScale: tuning.bumpScale ?? 0,
    emissive: new Color('#ffffff'),
    emissiveIntensity,
    metalness: tuning.metalness ?? 0.28,
    roughness: tuning.roughness ?? 0.24,
    clearcoat: tuning.clearcoat ?? 1,
    clearcoatRoughness: tuning.clearcoatRoughness ?? 0.12,
    envMapIntensity: tuning.envMapIntensity ?? 1.28,
    side
  });
}

export interface BrandModel {
  root: Group;
  dispose: () => void;
}

export function buildBrandModel(
  emblemSvg: string,
  baseSvg: string,
  wordmarkSvg: string,
  emblemTexture: Texture,
  wordmarkTexture: Texture,
  detail = 1,
  emblemBumpTexture?: Texture,
  emblemEmissiveTexture?: Texture
): BrandModel {
  const root = new Group();
  const materials = new Set<Material>();
  const geometries = new Set<BufferGeometry>();
  const textures = new Set<Texture>([emblemTexture, wordmarkTexture]);
  if (emblemBumpTexture) {
    emblemBumpTexture.wrapS = ClampToEdgeWrapping;
    emblemBumpTexture.wrapT = ClampToEdgeWrapping;
    emblemBumpTexture.minFilter = LinearMipmapLinearFilter;
    emblemBumpTexture.anisotropy = 8;
    emblemBumpTexture.needsUpdate = true;
    textures.add(emblemBumpTexture);
  }
  if (emblemEmissiveTexture) {
    emblemEmissiveTexture.colorSpace = SRGBColorSpace;
    emblemEmissiveTexture.wrapS = ClampToEdgeWrapping;
    emblemEmissiveTexture.wrapT = ClampToEdgeWrapping;
    emblemEmissiveTexture.minFilter = LinearMipmapLinearFilter;
    emblemEmissiveTexture.anisotropy = 8;
    emblemEmissiveTexture.needsUpdate = true;
    textures.add(emblemEmissiveTexture);
  }

  // Premium metallic + sculptural specular finish keeping the vivid sapphire blue shield,
  // bright white lion face, and glowing electric green arrow readable at every rotation angle.
  const emblemMaterial = makeOriginalTextureMaterial(
    emblemTexture,
    0.58,
    DoubleSide,
    {
      metalness: 0.12,
      roughness: 0.30,
      clearcoat: 0.92,
      clearcoatRoughness: 0.12,
      envMapIntensity: 1.05,
      bumpMap: emblemBumpTexture ?? null,
      bumpScale: emblemBumpTexture ? 0.035 : 0,
      emissiveMap: emblemTexture
    }
  );
  materials.add(emblemMaterial);

  const fullArtboardProjection = {
    width: 1024,
    height: 1024,
    sourceX: 0,
    sourceY: 0,
    sourceWidth: 1024,
    sourceHeight: 1024,
    imageWidth: 1024,
    imageHeight: 1024
  };

  // Solid thick beveled shield + swoosh base fused with raised front relief for the white lion
  // face and green arrow core so 360-degree rotation preserves depth, bevels, and highlights.
  const base = buildExtrudedGeometry(
    baseSvg,
    3.25,
    detail,
    22.0,
    2.2,
    fullArtboardProjection
  );

  const emblem = buildExtrudedGeometry(
    emblemSvg,
    3.25,
    detail,
    10.0,
    1.4,
    fullArtboardProjection
  );

  const baseFrontZ = base.size.z / 2;
  const reliefHeight = Math.max(0.018, base.size.z * 0.24);
  emblem.geometry.translate(0, 0, baseFrontZ + reliefHeight - emblem.size.z / 2);

  const unifiedGeometry = mergeGeometries([base.geometry, emblem.geometry], false);
  if (!unifiedGeometry)
    throw new Error('Unable to fuse the LEO ACCESS emblem geometry.');

  unifiedGeometry.computeBoundingBox();
  const unifiedBox = unifiedGeometry.boundingBox ?? new Box3().setFromBufferAttribute(
    unifiedGeometry.getAttribute('position') as BufferAttribute
  );

  const emblemMesh = new Mesh(unifiedGeometry, emblemMaterial);
  emblemMesh.castShadow = true;
  emblemMesh.receiveShadow = true;

  const emblemWrap = new Group();
  emblemWrap.add(emblemMesh);

  // Subtle rim aura hugging the shield & arrow contour without flattening the 3D bevels.
  const haloMaterial = new MeshBasicMaterial({
    color: new Color('#5be4ff'),
    transparent: true,
    opacity: 0.14,
    blending: AdditiveBlending,
    depthWrite: false,
    side: DoubleSide,
    toneMapped: false
  });
  materials.add(haloMaterial);

  const haloGeometry = base.geometry.clone();
  const halo = new Mesh(haloGeometry, haloMaterial);
  halo.scale.setScalar(1.012);
  halo.position.z = -0.025;
  halo.castShadow = false;
  halo.receiveShadow = false;
  emblemWrap.add(halo);

  base.geometry.dispose();
  emblem.geometry.dispose();

  const wordmarkMaterial = makeOriginalTextureMaterial(wordmarkTexture, 0.48, DoubleSide, {
    metalness: 0.14,
    roughness: 0.26,
    clearcoat: 0.95,
    clearcoatRoughness: 0.1,
    envMapIntensity: 1.1
  });
  materials.add(wordmarkMaterial);

  const wordmarkParsed = parseShapes(wordmarkSvg);
  const wordmarkGroup = new Group();
  const wordmarkCurveSegments = detail > 0.85 ? 5 : detail > 0.65 ? 4 : 3;

  for (const path of wordmarkParsed) {
    if (path.shapes.length === 0) continue;

    const geometry = new ExtrudeGeometry(path.shapes, {
      depth: 13.5,
      bevelEnabled: true,
      bevelThickness: 1.3,
      bevelSize: 0.45,
      bevelSegments: detail > 0.8 ? 3 : 2,
      curveSegments: wordmarkCurveSegments,
      steps: 1
    });

    applyProjectedUvs(geometry, {
      width: 1481,
      height: 280,
      sourceX: 0,
      sourceY: 0,
      sourceWidth: 1481,
      sourceHeight: 280,
      imageWidth: 1481,
      imageHeight: 280
    });
    geometry.scale(1, -1, 1);
    flipTriangleWinding(geometry);
    geometries.add(geometry);

    const mesh = new Mesh(geometry, wordmarkMaterial);
    mesh.castShadow = true;
    mesh.receiveShadow = true;
    wordmarkGroup.add(mesh);
  }

  wordmarkGroup.updateMatrixWorld(true);

  const wordBox = new Box3().setFromObject(wordmarkGroup);
  const wordCenter = wordBox.getCenter(new Vector3());
  const wordSize = wordBox.getSize(new Vector3());
  const wordScale = 4.05 / Math.max(wordSize.x, 0.0001);

  wordmarkGroup.scale.multiplyScalar(wordScale);
  wordmarkGroup.position.copy(wordCenter).multiplyScalar(-wordScale);
  wordmarkGroup.updateMatrixWorld(true);

  const wordmarkWrap = new Group();
  wordmarkWrap.add(wordmarkGroup);

  const emblemSize = unifiedBox.getSize(new Vector3());
  const fittedWordSize = wordSize.clone().multiplyScalar(wordScale);
  const gap = 0.08;

  emblemWrap.position.y = (fittedWordSize.y + gap) / 2;
  wordmarkWrap.position.y = -(emblemSize.y + gap) / 2;

  root.add(emblemWrap);
  root.add(wordmarkWrap);

  root.traverse(object => {
    if (object instanceof Mesh) geometries.add(object.geometry);
  });

  return {
    root,
    dispose: () => {
      for (const geometry of geometries) geometry.dispose();
      for (const material of materials) material.dispose();
      for (const texture of textures) texture.dispose();
      geometries.clear();
      materials.clear();
      textures.clear();
      root.clear();
    }
  };
}
