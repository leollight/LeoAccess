import { Billboard, Line, Stars } from '@react-three/drei';
import { useFrame, useThree } from '@react-three/fiber';
import { Bloom, EffectComposer, Vignette } from '@react-three/postprocessing';
import {
  AdditiveBlending,
  BufferAttribute,
  BufferGeometry,
  CatmullRomCurve3,
  Color,
  DoubleSide,
  Group,
  MathUtils,
  Mesh,
  MeshBasicMaterial,
  MeshStandardMaterial,
  PerspectiveCamera,
  Raycaster,
  Vector2,
  Vector3
} from 'three';
import { useEffect, useMemo, useRef, useState, type MutableRefObject } from 'react';
import type { EarthTextures } from './textures';
import type { QualityProfile } from './quality';
import {
  buildBoundarySegmentPositions,
  buildCountryOutline,
  buildGreatCirclePoints,
  latLonToVector3,
  vector3ToLatLon,
  type CountryCollection,
  type CountryFeature
} from './geo';
import { useDisposableGeometry } from './useDisposableGeometry';
import { Atmosphere } from './Atmosphere';
import type { Theme } from '../hooks/useTheme';

const SUN_DIRECTION = new Vector3(4.6, 2.4, 5.2).normalize();
const TWO_PI = Math.PI * 2;

export interface EarthControlsApi {
  reset: () => void;
  focusOn: (latitude: number, longitude: number, zoom?: number) => void;
  zoomBy: (delta: number) => void;
}

export interface EarthSceneProps {
  textures: EarthTextures;
  countries: CountryCollection | null;
  quality: QualityProfile;
  reducedMotion: boolean;
  theme: Theme;
  interactive: boolean;
  overlay: boolean;
  autoRotate: boolean;
  selectedFeature: CountryFeature | null;
  selectionPoint: { lat: number; lon: number } | null;
  onSelect: (latitude: number, longitude: number) => void;
  onDegrade: () => void;
  apiRef: MutableRefObject<EarthControlsApi | null>;
}

interface Hub {
  name: string;
  lat: number;
  lon: number;
}

const HUBS: Hub[] = [
  { name: 'New York', lat: 40.71, lon: -74.01 },
  { name: 'São Paulo', lat: -23.55, lon: -46.63 },
  { name: 'London', lat: 51.51, lon: -0.13 },
  { name: 'Frankfurt', lat: 50.11, lon: 8.68 },
  { name: 'Dubai', lat: 25.2, lon: 55.27 },
  { name: 'Singapore', lat: 1.35, lon: 103.82 },
  { name: 'Tokyo', lat: 35.68, lon: 139.69 },
  { name: 'Sydney', lat: -33.87, lon: 151.21 },
  { name: 'Cape Town', lat: -33.92, lon: 18.42 },
  { name: 'Los Angeles', lat: 34.05, lon: -118.24 }
];

const ROUTES: Array<[number, number]> = [
  [2, 0],
  [2, 3],
  [0, 9],
  [1, 0],
  [1, 8],
  [3, 4],
  [4, 5],
  [5, 6],
  [6, 7],
  [5, 7],
  [9, 6],
  [0, 7]
];

function useEarthMaterial(textures: EarthTextures): MeshStandardMaterial | null {
  const [material, setMaterial] = useState<MeshStandardMaterial | null>(null);

  useEffect(() => {
    const next = new MeshStandardMaterial({
      map: textures.day,
      bumpMap: textures.elevation,
      bumpScale: 0.02,
      roughnessMap: textures.roughness,
      roughness: 1,
      metalness: 0.02,
      emissiveMap: textures.night,
      emissive: new Color('#ffd39a'),
      emissiveIntensity: 1.4
    });

    next.onBeforeCompile = shader => {
      shader.uniforms.uSunDirection = { value: SUN_DIRECTION.clone() };

      shader.vertexShader = shader.vertexShader
        .replace(
          '#include <common>',
          `#include <common>
           varying vec3 vLeoWorldNormal;`
        )
        .replace(
          '#include <worldpos_vertex>',
          `#include <worldpos_vertex>
           vLeoWorldNormal = normalize(mat3(modelMatrix) * objectNormal);`
        );

      shader.fragmentShader = shader.fragmentShader
        .replace(
          '#include <common>',
          `#include <common>
           uniform vec3 uSunDirection;
           varying vec3 vLeoWorldNormal;`
        )
        .replace(
          '#include <emissivemap_fragment>',
          `#include <emissivemap_fragment>
           float leoNight = smoothstep(0.18, -0.34, dot(normalize(vLeoWorldNormal), normalize(uSunDirection)));
           totalEmissiveRadiance *= leoNight;`
        );

      next.userData.shader = shader;
    };
    next.customProgramCacheKey = () => 'leo-access-earth-night-mask-v1';

    setMaterial(next);
    return () => {
      next.dispose();
      setMaterial(null);
    };
  }, [textures]);

  return material;
}

function EarthSurface({
  textures,
  segments,
  earthMeshRef
}: {
  textures: EarthTextures;
  segments: number;
  earthMeshRef: MutableRefObject<Mesh | null>;
}) {
  const material = useEarthMaterial(textures);

  return (
    <mesh ref={earthMeshRef} renderOrder={0}>
      <sphereGeometry args={[1, segments, segments]} />
      {material ? <primitive object={material} attach="material" /> : null}
    </mesh>
  );
}

function Clouds({
  textures,
  segments,
  reducedMotion
}: {
  textures: EarthTextures;
  segments: number;
  reducedMotion: boolean;
}) {
  const cloudRef = useRef<Mesh>(null);

  useFrame((_, delta) => {
    if (!reducedMotion && cloudRef.current) {
      cloudRef.current.rotation.y += delta * 0.0045;
    }
  });

  return (
    <mesh ref={cloudRef} scale={1.012} renderOrder={1}>
      <sphereGeometry args={[1, segments, segments]} />
      <meshStandardMaterial
        map={textures.clouds}
        color="#dff5ff"
        transparent
        opacity={0.62}
        alphaTest={0.01}
        depthWrite={false}
        roughness={1}
        metalness={0}
      />
    </mesh>
  );
}

function BoundaryLines({ countries }: { countries: CountryCollection | null }) {
  const geometry = useDisposableGeometry(() => {
    const positions = countries ? buildBoundarySegmentPositions(countries.features) : new Float32Array();
    const next = new BufferGeometry();
    next.setAttribute('position', new BufferAttribute(positions, 3));
    return next;
  }, [countries]);

  if (!geometry) return null;

  return (
    <lineSegments geometry={geometry} renderOrder={3} frustumCulled={false}>
      <lineBasicMaterial
        color="#4fd4ff"
        transparent
        opacity={0.3}
        blending={AdditiveBlending}
        depthWrite={false}
        toneMapped={false}
      />
    </lineSegments>
  );
}

function SurfaceMarker({
  lat,
  lon,
  delay,
  color,
  scale = 1,
  animated = true
}: {
  lat: number;
  lon: number;
  delay: number;
  color: string;
  scale?: number;
  animated?: boolean;
}) {
  const ring = useRef<Mesh>(null);
  const position = useMemo(() => latLonToVector3(lat, lon, 1.014), [lat, lon]);

  useFrame(({ clock }) => {
    if (!ring.current || !animated) return;
    const t = (clock.elapsedTime * 0.42 + delay) % 1;
    ring.current.scale.setScalar(0.8 + t * 2.1);
    const material = ring.current.material as MeshBasicMaterial;
    material.opacity = (1 - t) * 0.45;
  });

  return (
    <group position={position}>
      <mesh>
        <sphereGeometry args={[0.0075 * scale, 8, 8]} />
        <meshBasicMaterial color={color} toneMapped={false} />
      </mesh>
      <Billboard>
        <mesh ref={ring} renderOrder={4}>
          <ringGeometry args={[0.014 * scale, 0.0185 * scale, 32]} />
          <meshBasicMaterial
            color={color}
            transparent
            opacity={0.45}
            blending={AdditiveBlending}
            depthWrite={false}
            side={DoubleSide}
            toneMapped={false}
          />
        </mesh>
      </Billboard>
    </group>
  );
}

function CityNodes({ count, animated }: { count: number; animated: boolean }) {
  return (
    <group>
      {HUBS.slice(0, count).map((hub, index) => (
        <SurfaceMarker
          key={hub.name}
          lat={hub.lat}
          lon={hub.lon}
          delay={index * 0.17}
          color={index % 3 === 0 ? '#2ff0a8' : '#5ce7ff'}
          scale={0.85}
          animated={animated}
        />
      ))}
    </group>
  );
}

function ArcParticle({ curve, offset, speed }: { curve: CatmullRomCurve3; offset: number; speed: number }) {
  const particle = useRef<Mesh>(null);

  useFrame(({ clock }) => {
    if (!particle.current) return;
    const t = (clock.elapsedTime * speed + offset) % 1;
    particle.current.position.copy(curve.getPoint(t));
  });

  return (
    <mesh ref={particle} renderOrder={5}>
      <sphereGeometry args={[0.0065, 6, 6]} />
      <meshBasicMaterial color="#a7fff4" toneMapped={false} />
    </mesh>
  );
}

function ConnectionField({ arcCount, reducedMotion }: { arcCount: number; reducedMotion: boolean }) {
  const routes = useMemo(() => ROUTES.slice(0, arcCount), [arcCount]);
  const curves = useMemo(
    () =>
      routes.map(([from, to]) => {
        const start = HUBS[from];
        const end = HUBS[to];
        const points = buildGreatCirclePoints(start.lat, start.lon, end.lat, end.lon, 56, 0.1);
        return new CatmullRomCurve3(points, false, 'centripetal');
      }),
    [routes]
  );

  const geometry = useDisposableGeometry(() => {
    const positions: number[] = [];
    const colors: number[] = [];
    const startColor = new Color('#1a4e9e');
    const endColor = new Color('#71fff0');
    const mixed = new Color();

    for (const curve of curves) {
      const samples = curve.getPoints(44);
      for (let index = 1; index < samples.length; index += 1) {
        const previous = samples[index - 1];
        const current = samples[index];
        const t = index / (samples.length - 1);
        const intensity = Math.sin(Math.PI * t) ** 0.6;

        positions.push(previous.x, previous.y, previous.z, current.x, current.y, current.z);
        mixed.copy(startColor).lerp(endColor, intensity);
        colors.push(mixed.r, mixed.g, mixed.b, mixed.r, mixed.g, mixed.b);
      }
    }

    const next = new BufferGeometry();
    next.setAttribute('position', new BufferAttribute(new Float32Array(positions), 3));
    next.setAttribute('color', new BufferAttribute(new Float32Array(colors), 3));
    return next;
  }, [curves]);

  return (
    <group>
      {geometry ? (
        <lineSegments geometry={geometry} renderOrder={2} frustumCulled={false}>
          <lineBasicMaterial
            vertexColors
            transparent
            opacity={0.46}
            blending={AdditiveBlending}
            depthWrite={false}
            toneMapped={false}
          />
        </lineSegments>
      ) : null}
      {!reducedMotion
        ? curves.map((curve, index) => (
            <ArcParticle
              key={index}
              curve={curve}
              offset={(index * 0.173) % 1}
              speed={0.032 + (index % 4) * 0.006}
            />
          ))
        : null}
    </group>
  );
}

function SelectedTerritory({
  feature,
  point,
  animated
}: {
  feature: CountryFeature | null;
  point: { lat: number; lon: number } | null;
  animated: boolean;
}) {
  const outlines = useMemo(() => buildCountryOutline(feature, 1.018), [feature]);

  return (
    <group>
      {outlines.map((outline, index) => (
        <Line
          key={index}
          points={outline}
          color="#7bffe7"
          lineWidth={1.35}
          transparent
          opacity={0.92}
          depthWrite={false}
          toneMapped={false}
        />
      ))}
      {point ? (
        <SurfaceMarker
          lat={point.lat}
          lon={point.lon}
          delay={0}
          color="#8bffe9"
          scale={2.1}
          animated={animated}
        />
      ) : null}
    </group>
  );
}

function FrameGovernor({ enabled, onDegrade }: { enabled: boolean; onDegrade: () => void }) {
  const sample = useRef({ time: 0, frames: 0, done: false });

  useFrame((_, delta) => {
    if (!enabled || sample.current.done) return;
    const state = sample.current;
    state.time += delta;
    state.frames += 1;

    if (state.time >= 4.5) {
      const fps = state.frames / state.time;
      if (fps < 42) {
        state.done = true;
        onDegrade();
      } else {
        state.time = 0;
        state.frames = 0;
      }
    }
  });

  return null;
}

function EarthEffects({ level, light }: { level: QualityProfile['effects']; light: boolean }) {
  if (level === 'none') return null;

  if (level === 'bloom' || light) {
    return (
      <EffectComposer multisampling={0} enableNormalPass={false}>
        <Bloom
          intensity={light ? 0.28 : 0.34}
          luminanceThreshold={0.3}
          luminanceSmoothing={0.5}
          mipmapBlur
        />
      </EffectComposer>
    );
  }

  return (
    <EffectComposer multisampling={0} enableNormalPass={false}>
      <Bloom intensity={0.55} luminanceThreshold={0.3} luminanceSmoothing={0.5} mipmapBlur />
      <Vignette eskil={false} offset={0.22} darkness={0.58} />
    </EffectComposer>
  );
}

function unwrapAngle(target: number, reference: number): number {
  return target + Math.round((reference - target) / TWO_PI) * TWO_PI;
}

function EarthRig({
  textures,
  countries,
  quality,
  reducedMotion,
  theme,
  interactive,
  overlay,
  autoRotate,
  selectedFeature,
  selectionPoint,
  onSelect,
  onDegrade,
  apiRef
}: EarthSceneProps) {
  const { camera, gl, size } = useThree();
  const light = theme === 'light';
  const backgroundColor = light ? '#e8f2fb' : '#02050c';
  const earthMeshRef = useRef<Mesh | null>(null);
  const pivotRef = useRef<Group>(null);
  const initial = useMemo(() => {
    const zoom = overlay ? 3.08 : 3.55;
    return {
      x: MathUtils.degToRad(18),
      y: -Math.PI / 2 - MathUtils.degToRad(8),
      zoom
    };
  }, [overlay]);

  const targetRef = useRef({ x: initial.x, y: initial.y });
  const zoomTargetRef = useRef(initial.zoom);
  const zoomLimits = overlay ? { min: 1.95, max: 5.3 } : { min: 2.3, max: 5.4 };
  const interaction = useRef({
    dragging: false,
    moved: 0,
    lastX: 0,
    lastY: 0,
    lastInteraction: 0
  });
  const pointers = useRef(new Map<number, { x: number; y: number }>());
  const pinch = useRef({ distance: 0, zoom: initial.zoom, active: false });
  const raycaster = useMemo(() => new Raycaster(), []);
  const pointer = useMemo(() => new Vector2(), []);

  const offsetX = useMemo(() => {
    if (overlay || size.width < 1040) return 0;
    const visibleHeight = 2 * Math.tan(MathUtils.degToRad((camera as PerspectiveCamera).fov * 0.5)) * initial.zoom;
    const visibleWidth = visibleHeight * (size.width / Math.max(size.height, 1));
    return Math.min(visibleWidth * 0.15, 0.92);
  }, [camera, initial.zoom, overlay, size.height, size.width]);

  useEffect(() => {
    const perspective = camera as PerspectiveCamera;
    perspective.position.set(0, 0, initial.zoom);
    perspective.lookAt(0, 0, 0);
    perspective.updateProjectionMatrix();
  }, [camera, initial.zoom]);

  useEffect(() => {
    gl.setClearColor(backgroundColor, 1);
  }, [backgroundColor, gl]);

  useEffect(() => {
    apiRef.current = {
      reset: () => {
        targetRef.current.x = initial.x;
        targetRef.current.y = unwrapAngle(initial.y, targetRef.current.y);
        zoomTargetRef.current = initial.zoom;
        interaction.current.lastInteraction = performance.now();
      },
      focusOn: (latitude, longitude, zoom) => {
        targetRef.current.x = MathUtils.clamp(MathUtils.degToRad(latitude), -1.18, 1.18);
        targetRef.current.y = unwrapAngle(
          -Math.PI / 2 - MathUtils.degToRad(longitude),
          targetRef.current.y
        );
        zoomTargetRef.current = MathUtils.clamp(
          zoom ?? Math.min(zoomTargetRef.current, overlay ? 2.7 : 3.08),
          zoomLimits.min,
          zoomLimits.max
        );
        interaction.current.lastInteraction = performance.now();
      },
      zoomBy: delta => {
        zoomTargetRef.current = MathUtils.clamp(
          zoomTargetRef.current + delta,
          zoomLimits.min,
          zoomLimits.max
        );
        interaction.current.lastInteraction = performance.now();
      }
    };

    return () => {
      apiRef.current = null;
    };
  }, [apiRef, initial.x, initial.y, initial.zoom, overlay, zoomLimits.max, zoomLimits.min]);

  useEffect(() => {
    const canvas = gl.domElement;
    canvas.tabIndex = 0;
    canvas.setAttribute(
      'aria-label',
      'Interactive 3D Earth. Drag to rotate, use plus and minus to zoom, arrow keys to orbit, and Home to reset. Select a country to show geographic information.'
    );
    canvas.style.touchAction = overlay ? 'none' : 'pan-y';
    canvas.style.cursor = interactive ? 'grab' : 'default';

    if (!interactive) return;

    const state = interaction.current;
    const pinchState = pinch.current;
    const activePointers = pointers.current;

    const pointDistance = () => {
      const entries = Array.from(activePointers.values());
      if (entries.length < 2) return 0;
      return Math.hypot(entries[0].x - entries[1].x, entries[0].y - entries[1].y);
    };

    const selectAt = (event: PointerEvent) => {
      if (!earthMeshRef.current) return;
      const rect = canvas.getBoundingClientRect();
      pointer.x = ((event.clientX - rect.left) / rect.width) * 2 - 1;
      pointer.y = -((event.clientY - rect.top) / rect.height) * 2 + 1;
      raycaster.setFromCamera(pointer, camera);
      const hits = raycaster.intersectObject(earthMeshRef.current, false);
      const hit = hits[0];
      if (!hit) return;
      const local = earthMeshRef.current.worldToLocal(hit.point.clone());
      const { lat, lon } = vector3ToLatLon(local);
      onSelect(lat, lon);
    };

    const onPointerDown = (event: PointerEvent) => {
      canvas.focus({ preventScroll: true });
      activePointers.set(event.pointerId, { x: event.clientX, y: event.clientY });
      state.lastInteraction = performance.now();

      if (activePointers.size === 2) {
        pinchState.active = true;
        pinchState.distance = pointDistance();
        pinchState.zoom = zoomTargetRef.current;
        state.dragging = false;
        state.moved = 100;
      } else {
        state.dragging = true;
        state.moved = 0;
        state.lastX = event.clientX;
        state.lastY = event.clientY;
      }

      canvas.setPointerCapture?.(event.pointerId);
      canvas.style.cursor = 'grabbing';
    };

    const onPointerMove = (event: PointerEvent) => {
      if (!activePointers.has(event.pointerId)) return;
      activePointers.set(event.pointerId, { x: event.clientX, y: event.clientY });

      if (pinchState.active && activePointers.size >= 2) {
        const distance = pointDistance();
        if (pinchState.distance > 0) {
          zoomTargetRef.current = MathUtils.clamp(
            pinchState.zoom * (pinchState.distance / distance),
            zoomLimits.min,
            zoomLimits.max
          );
        }
        state.moved = 100;
        state.lastInteraction = performance.now();
        return;
      }

      if (!state.dragging) return;
      const dx = event.clientX - state.lastX;
      const dy = event.clientY - state.lastY;
      state.lastX = event.clientX;
      state.lastY = event.clientY;
      state.moved += Math.abs(dx) + Math.abs(dy);
      targetRef.current.y += dx * 0.0052;
      targetRef.current.x = MathUtils.clamp(targetRef.current.x + dy * 0.0045, -1.18, 1.18);
      state.lastInteraction = performance.now();
    };

    const finishPointer = (event: PointerEvent, cancelled = false) => {
      const wasTap = activePointers.size === 1 && !pinchState.active && state.moved < 8 && !cancelled;
      activePointers.delete(event.pointerId);

      if (activePointers.size < 2) pinchState.active = false;
      if (activePointers.size === 0) {
        state.dragging = false;
        state.lastInteraction = performance.now();
        canvas.style.cursor = 'grab';
      }

      if (wasTap) selectAt(event);
      if (canvas.hasPointerCapture?.(event.pointerId)) {
        canvas.releasePointerCapture(event.pointerId);
      }
    };

    const onPointerUp = (event: PointerEvent) => finishPointer(event);
    const onPointerCancel = (event: PointerEvent) => finishPointer(event, true);

    const onWheel = (event: WheelEvent) => {
      if (!overlay) return;
      event.preventDefault();
      const direction = Math.sign(event.deltaY);
      zoomTargetRef.current = MathUtils.clamp(
        zoomTargetRef.current + direction * 0.24,
        zoomLimits.min,
        zoomLimits.max
      );
      state.lastInteraction = performance.now();
    };

    const onKeyDown = (event: KeyboardEvent) => {
      const key = event.key;
      let handled = true;

      if (key === 'ArrowLeft') targetRef.current.y += 0.12;
      else if (key === 'ArrowRight') targetRef.current.y -= 0.12;
      else if (key === 'ArrowUp') targetRef.current.x = MathUtils.clamp(targetRef.current.x - 0.08, -1.18, 1.18);
      else if (key === 'ArrowDown') targetRef.current.x = MathUtils.clamp(targetRef.current.x + 0.08, -1.18, 1.18);
      else if (key === '+' || key === '=') {
        zoomTargetRef.current = MathUtils.clamp(zoomTargetRef.current - 0.2, zoomLimits.min, zoomLimits.max);
      } else if (key === '-' || key === '_') {
        zoomTargetRef.current = MathUtils.clamp(zoomTargetRef.current + 0.2, zoomLimits.min, zoomLimits.max);
      } else if (key === 'Home') {
        targetRef.current.x = initial.x;
        targetRef.current.y = unwrapAngle(initial.y, targetRef.current.y);
        zoomTargetRef.current = initial.zoom;
      } else {
        handled = false;
      }

      if (handled) {
        event.preventDefault();
        state.lastInteraction = performance.now();
      }
    };

    canvas.addEventListener('pointerdown', onPointerDown);
    canvas.addEventListener('pointermove', onPointerMove);
    canvas.addEventListener('pointerup', onPointerUp);
    canvas.addEventListener('pointercancel', onPointerCancel);
    canvas.addEventListener('pointerleave', onPointerCancel);
    canvas.addEventListener('wheel', onWheel, { passive: false });
    canvas.addEventListener('keydown', onKeyDown);

    return () => {
      canvas.removeEventListener('pointerdown', onPointerDown);
      canvas.removeEventListener('pointermove', onPointerMove);
      canvas.removeEventListener('pointerup', onPointerUp);
      canvas.removeEventListener('pointercancel', onPointerCancel);
      canvas.removeEventListener('pointerleave', onPointerCancel);
      canvas.removeEventListener('wheel', onWheel);
      canvas.removeEventListener('keydown', onKeyDown);
    };
  }, [camera, gl, initial.x, initial.y, initial.zoom, interactive, onSelect, overlay, pointer, raycaster, zoomLimits.max, zoomLimits.min]);

  useFrame((_, delta) => {
    const pivot = pivotRef.current;
    if (!pivot) return;

    const state = interaction.current;
    const now = performance.now();

    if (autoRotate && !state.dragging && !pinch.current.active && !reducedMotion && now - state.lastInteraction > 4800) {
      targetRef.current.y += delta * 0.028;
    }

    pivot.rotation.y = MathUtils.damp(pivot.rotation.y, targetRef.current.y, 6.5, delta);
    pivot.rotation.x = MathUtils.damp(pivot.rotation.x, targetRef.current.x, 7, delta);

    const perspective = camera as PerspectiveCamera;
    perspective.position.x = MathUtils.damp(perspective.position.x, 0, 6, delta);
    perspective.position.y = MathUtils.damp(perspective.position.y, 0, 6, delta);
    perspective.position.z = MathUtils.damp(perspective.position.z, zoomTargetRef.current, 5.2, delta);
    perspective.lookAt(0, 0, 0);
  });

  return (
    <>
      <color attach="background" args={[backgroundColor]} />
      <ambientLight intensity={0.075} />
      <directionalLight position={SUN_DIRECTION.clone().multiplyScalar(12)} intensity={2.65} color="#fff3df" />
      <directionalLight position={[-5, -2, 6]} intensity={0.3} color="#2b6dff" />
      <hemisphereLight args={['#5ecbff', '#01030a', 0.15]} />

      {!light ? (
        <Stars
          radius={90}
          depth={60}
          count={quality.stars}
          factor={3.4}
          saturation={0}
          fade
          speed={reducedMotion ? 0 : 0.24}
        />
      ) : null}

      <group position={[offsetX, 0, 0]}>
        <group ref={pivotRef} rotation={[initial.x, initial.y, 0]}>
          <EarthSurface textures={textures} segments={quality.earthSegments} earthMeshRef={earthMeshRef} />
          <Clouds textures={textures} segments={quality.cloudSegments} reducedMotion={reducedMotion} />
          <BoundaryLines countries={countries} />
          <SelectedTerritory
            feature={selectedFeature}
            point={selectionPoint}
            animated={!reducedMotion}
          />
          <CityNodes count={quality.tier === 'low' ? 6 : HUBS.length} animated={!reducedMotion} />
          <ConnectionField arcCount={quality.arcs} reducedMotion={reducedMotion} />
        </group>

        <Atmosphere segments={quality.cloudSegments} sunDirection={SUN_DIRECTION} />
      </group>

      <FrameGovernor enabled={quality.effects !== 'none' && quality.tier !== 'low'} onDegrade={onDegrade} />
      <EarthEffects level={quality.effects} light={light} />
    </>
  );
}

export default function EarthScene(props: EarthSceneProps) {
  return <EarthRig {...props} />;
}
