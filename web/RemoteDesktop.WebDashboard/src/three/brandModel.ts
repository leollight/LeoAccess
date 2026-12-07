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
    bevelSize: bevel * 0.9,
    bevelSegments: detail > 0.8 ? 3 : 2,
    curveSegments,
    steps: 1
  });

  applyProjectedUvs(geometry, projectedTexture);

  // The source artwork is authored in screen coordinates; mirror it once as solid geometry.
  geometry.scale(1, -1, 1);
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
    emissiveMap: texture,
    emissive: new Color('#ffffff'),
    emissiveIntensity,
    metalness: tuning.metalness ?? 0.24,
    roughness: tuning.roughness ?? 0.3,
    clearcoat: tuning.clearcoat ?? 1,
    clearcoatRoughness: tuning.clearcoatRoughness ?? 0.16,
    envMapIntensity: tuning.envMapIntensity ?? 1.15,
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
  detail = 1
): BrandModel {
  const root = new Group();
  const materials = new Set<Material>();
  const geometries = new Set<BufferGeometry>();
  const textures = new Set<Texture>([emblemTexture, wordmarkTexture]);

  // Keep the approved navy/teal/mint artwork readable as colour rather than a dark
  // metallic silhouette; the wordmark keeps its existing brighter material.
  const emblemMaterial = makeOriginalTextureMaterial(
    emblemTexture,
    0.5,
    DoubleSide,
    {
      metalness: 0.05,
      roughness: 0.55,
      clearcoat: 0.15,
      clearcoatRoughness: 0.4,
      envMapIntensity: 0.45
    }
  );
  materials.add(emblemMaterial);

  // The silhouette is authored on the 1024px bleed artboard; the colour relief is authored
  // on the 512px logo artboard. Their projections below resolve to the same texture pixels,
  // so the solid front face and the relief keep the exact approved navy/teal/mint colours.
  const baseProjection = {
    width: 1024,
    height: 1024,
    sourceX: 0,
    sourceY: 0,
    sourceWidth: 1024,
    sourceHeight: 1024,
    imageWidth: 1024,
    imageHeight: 1024
  };
  const emblemProjection = {
    width: 511,
    height: 350.0533,
    sourceX: 41,
    sourceY: 200.1716,
    sourceWidth: 930,
    sourceHeight: 636.0838,
    imageWidth: 1024,
    imageHeight: 1024
  };

  // Build the complete lion as one merged solid: a single silhouette backplate fused with
  // one continuous relief mesh. The relief starts inside the backplate, so front and back
  // can never separate while spinning.
  const base = buildExtrudedGeometry(
    baseSvg,
    3.05,
    detail,
    6.4,
    1.35,
    baseProjection
  );

  const emblem = buildExtrudedGeometry(
    emblemSvg,
    3.05,
    detail,
    5.2,
    1.1,
    emblemProjection
  );

  const baseFrontZ = base.size.z / 2;
  const reliefHeight = Math.max(0.006, base.size.z * 0.18);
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

  // A soft silhouette halo travels with the same solid but never becomes a separate lion layer.
  const haloMaterial = new MeshBasicMaterial({
    color: new Color('#d9f4ff'),
    transparent: true,
    opacity: 0.16,
    blending: AdditiveBlending,
    depthWrite: false,
    side: DoubleSide,
    toneMapped: false
  });
  materials.add(haloMaterial);

  const haloGeometry = base.geometry.clone();
  const halo = new Mesh(haloGeometry, haloMaterial);
  halo.scale.setScalar(1.014);
  halo.position.z = -0.022;
  halo.castShadow = false;
  halo.receiveShadow = false;
  emblemWrap.add(halo);

  base.geometry.dispose();
  emblem.geometry.dispose();

  const wordmarkMaterial = makeOriginalTextureMaterial(wordmarkTexture, 0.2);
  materials.add(wordmarkMaterial);

  const wordmarkParsed = parseShapes(wordmarkSvg);
  const wordmarkGroup = new Group();
  const wordmarkCurveSegments = detail > 0.85 ? 5 : detail > 0.65 ? 4 : 3;

  for (const path of wordmarkParsed) {
    if (path.shapes.length === 0) continue;

    const geometry = new ExtrudeGeometry(path.shapes, {
      depth: 6,
      bevelEnabled: true,
      bevelThickness: 1.5,
      bevelSize: 1.3,
      bevelSegments: detail > 0.8 ? 3 : 2,
      curveSegments: wordmarkCurveSegments,
      steps: 1
    });

    applyProjectedUvs(geometry, {
      width: 1481,
      height: 158,
      sourceX: 0,
      sourceY: 0,
      sourceWidth: 1481,
      sourceHeight: 158,
      imageWidth: 1481,
      imageHeight: 158
    });
    geometries.add(geometry);

    const mesh = new Mesh(geometry, wordmarkMaterial);
    mesh.castShadow = true;
    mesh.receiveShadow = true;
    wordmarkGroup.add(mesh);
  }

  wordmarkGroup.scale.set(1, -1, 1);
  wordmarkGroup.updateMatrixWorld(true);

  const wordBox = new Box3().setFromObject(wordmarkGroup);
  const wordCenter = wordBox.getCenter(new Vector3());
  const wordSize = wordBox.getSize(new Vector3());
  const wordScale = 4.15 / Math.max(wordSize.x, 0.0001);

  wordmarkGroup.scale.multiplyScalar(wordScale);
  wordmarkGroup.position.copy(wordCenter).multiplyScalar(-wordScale);
  wordmarkGroup.updateMatrixWorld(true);

  const wordmarkWrap = new Group();
  wordmarkWrap.add(wordmarkGroup);

  const emblemSize = unifiedBox.getSize(new Vector3());
  const fittedWordSize = wordSize.clone().multiplyScalar(wordScale);
  const gap = 0.3;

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
