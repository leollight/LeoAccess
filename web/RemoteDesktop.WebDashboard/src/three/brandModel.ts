import {
  AdditiveBlending,
  Box3,
  BufferAttribute,
  ClampToEdgeWrapping,
  Color,
  DoubleSide,
  ExtrudeGeometry,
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

function buildExtrudedGroup(
  svgText: string,
  targetWidth: number,
  detail: number,
  depth: number,
  bevel: number,
  zStep: number,
  resolveMaterial: (fill: string | null, index: number) => Material,
  projectedTexture: ProjectedTexture | null,
  materialSink: Set<Material>
): { group: Group; size: Vector3 } {
  const group = new Group();
  const parsed = parseShapes(svgText);
  const curveSegments = detail > 0.85 ? 5 : detail > 0.65 ? 4 : 3;

  parsed.forEach((path, index) => {
    if (path.shapes.length === 0) return;

    const geometry = new ExtrudeGeometry(path.shapes, {
      depth,
      bevelEnabled: true,
      bevelThickness: bevel,
      bevelSize: bevel * 0.9,
      bevelSegments: detail > 0.8 ? 3 : 2,
      curveSegments,
      steps: 1
    });

    geometry.translate(0, 0, index * zStep);
    if (projectedTexture) {
      applyProjectedUvs(geometry, projectedTexture);
    }

    const material = resolveMaterial(path.fill, index);
    materialSink.add(material);

    const mesh = new Mesh(geometry, material);
    mesh.castShadow = true;
    mesh.receiveShadow = true;
    group.add(mesh);
  });

  group.scale.set(1, -1, 1);
  group.updateMatrixWorld(true);

  const box = new Box3().setFromObject(group);
  const center = box.getCenter(new Vector3());
  const size = box.getSize(new Vector3());
  group.position.set(-center.x, -center.y, -center.z);

  const fitScale = targetWidth / Math.max(size.x, 0.0001);
  group.scale.multiplyScalar(fitScale);
  group.position.multiplyScalar(fitScale);
  group.updateMatrixWorld(true);

  return { group, size: size.multiplyScalar(fitScale) };
}

function makeOriginalTextureMaterial(texture: Texture, emissiveIntensity: number): MeshPhysicalMaterial {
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
    metalness: 0.24,
    roughness: 0.3,
    clearcoat: 1,
    clearcoatRoughness: 0.16,
    envMapIntensity: 1.15,
    side: DoubleSide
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

  const baseMaterial = new MeshPhysicalMaterial({
    color: new Color('#001344'),
    metalness: 0.72,
    roughness: 0.3,
    clearcoat: 0.9,
    clearcoatRoughness: 0.22,
    emissive: new Color('#001344'),
    emissiveIntensity: 0.12,
    side: DoubleSide
  });
  materials.add(baseMaterial);

  const base = buildExtrudedGroup(
    baseSvg,
    3.05,
    detail,
    7,
    1.6,
    0,
    () => baseMaterial,
    null,
    materials
  );
  // The silhouette is the physical backplate. Keep it fully behind every colour layer so the
  // original artwork remains visible instead of being covered by the structural plate.
  base.group.position.z = -0.17;

  const emblemMaterial = makeOriginalTextureMaterial(emblemTexture, 0.14);
  materials.add(emblemMaterial);

  const emblem = buildExtrudedGroup(
    emblemSvg,
    3.05,
    detail,
    4.2,
    1.1,
    1.7,
    () => emblemMaterial,
    {
      width: 512,
      height: 350,
      sourceX: 41,
      sourceY: 198,
      sourceWidth: 932,
      sourceHeight: 638,
      imageWidth: 1024,
      imageHeight: 1024
    },
    materials
  );

  const emblemWrap = new Group();
  emblemWrap.add(base.group);
  emblemWrap.add(emblem.group);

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

  const halo = base.group.clone(true);
  halo.traverse(child => {
    if (child instanceof Mesh) {
      child.material = haloMaterial;
      child.castShadow = false;
      child.receiveShadow = false;
    }
  });
  halo.scale.multiplyScalar(1.014);
  halo.position.multiplyScalar(1.014);
  halo.position.z -= 0.022;
  emblemWrap.add(halo);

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

  const emblemSize = emblem.size;
  const fittedWordSize = wordSize.clone().multiplyScalar(wordScale);
  const gap = 0.3;

  emblemWrap.position.y = (fittedWordSize.y + gap) / 2;
  wordmarkWrap.position.y = -(emblemSize.y + gap) / 2;

  // Give the rear of the object the same approved artwork. Rotate a wrapper around the
  // shared visual centre so the rear copy stays perfectly aligned with the front copy
  // instead of orbiting around the geometry offset (which would put it beside the logo).
  const rearEmblemWrap = new Group();
  rearEmblemWrap.rotation.y = Math.PI;
  rearEmblemWrap.position.z = -0.28;
  rearEmblemWrap.add(emblem.group.clone(true));
  emblemWrap.add(rearEmblemWrap);

  const rearWordmarkWrap = new Group();
  rearWordmarkWrap.rotation.y = Math.PI;
  rearWordmarkWrap.position.z = -0.028;
  rearWordmarkWrap.add(wordmarkGroup.clone(true));
  wordmarkWrap.add(rearWordmarkWrap);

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
