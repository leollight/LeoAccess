import { Canvas, useFrame, useThree } from '@react-three/fiber';
import { Environment, Lightformer, Stars } from '@react-three/drei';
import {
  AdditiveBlending,
  ACESFilmicToneMapping,
  Group,
  MathUtils,
  SRGBColorSpace,
  TextureLoader
} from 'three';
import { useCallback, useEffect, useRef, useState } from 'react';
import { buildBrandModel, type BrandModel } from './brandModel';
import type { QualityProfile } from './quality';
import { usePageVisible } from '../hooks/useEnvironment';
import { useInView } from '../hooks/useInView';

interface HeroBrandSceneProps {
  quality: QualityProfile;
  reducedMotion: boolean;
  onReady?: () => void;
  onError?: () => void;
}

interface SceneProps {
  quality: QualityProfile;
  reducedMotion: boolean;
  onModelReady: (model: BrandModel | null) => void;
  onError: () => void;
  onDecline: () => void;
}

function HeroGovernor({ onDecline }: { onDecline: () => void }) {
  const sample = useRef({ time: 0, frames: 0, done: false });

  useFrame((_, delta) => {
    if (sample.current.done) return;
    sample.current.time += delta;
    sample.current.frames += 1;

    if (sample.current.time >= 4.5) {
      const fps = sample.current.frames / sample.current.time;
      if (fps < 42) {
        sample.current.done = true;
        onDecline();
      } else {
        sample.current.time = 0;
        sample.current.frames = 0;
      }
    }
  });

  return null;
}

function useBrandModel(onReady: (model: BrandModel | null) => void, onError: () => void) {
  const [model, setModel] = useState<BrandModel | null>(null);
  const modelRef = useRef<BrandModel | null>(null);
  const errorRef = useRef(false);

  useEffect(() => {
    let cancelled = false;
    const controller = new AbortController();
    const load = async () => {
      try {
        const textureLoader = new TextureLoader();
        const [emblemSvg, baseSvg, wordmarkSvg, emblemTexture, wordmarkTexture] = await Promise.all([
          fetch('/brand/3d/emblem-simple.svg', { signal: controller.signal, cache: 'force-cache' }).then(response => {
            if (!response.ok) throw new Error('Emblem SVG failed');
            return response.text();
          }),
          fetch('/brand/3d/emblem-base.svg', { signal: controller.signal, cache: 'force-cache' }).then(response => {
            if (!response.ok) throw new Error('Emblem base SVG failed');
            return response.text();
          }),
          fetch('/brand/3d/wordmark-shape.svg', { signal: controller.signal, cache: 'force-cache' }).then(response => {
            if (!response.ok) throw new Error('Wordmark SVG failed');
            return response.text();
          }),
          textureLoader.loadAsync('/brand/3d/emblem-bleed.webp'),
          textureLoader.loadAsync('/brand/3d/wordmark-bleed.webp')
        ]);

        if (cancelled) {
          emblemTexture.dispose();
          wordmarkTexture.dispose();
          return;
        }

        const built = buildBrandModel(
          emblemSvg,
          baseSvg,
          wordmarkSvg,
          emblemTexture,
          wordmarkTexture,
          1
        );
        modelRef.current = built;
        setModel(built);
        onReady(built);
      } catch (error) {
        if (cancelled || errorRef.current) return;
        if (error instanceof DOMException && error.name === 'AbortError') return;
        errorRef.current = true;
        onError();
      }
    };

    void load();

    return () => {
      cancelled = true;
      controller.abort();
      modelRef.current?.dispose();
      modelRef.current = null;
      setModel(null);
      onReady(null);
    };
  }, [onError, onReady]);

  return model;
}

function BrandRig({
  quality,
  reducedMotion,
  onModelReady,
  onError,
  onDecline
}: SceneProps) {
  const model = useBrandModel(onModelReady, onError);
  const modelGroup = useRef<Group>(null);
  const ringA = useRef<Group>(null);
  const ringB = useRef<Group>(null);
  const interaction = useRef({
    dragging: false,
    pointerId: -1,
    lastX: 0,
    lastY: 0,
    targetX: 0,
    targetY: 0,
    velocityY: 0,
    lastInteraction: 0
  });
  const { gl, size } = useThree();

  useEffect(() => {
    const canvas = gl.domElement;
    const state = interaction.current;

    const onPointerDown = (event: PointerEvent) => {
      if (event.button !== 0 && event.pointerType === 'mouse') return;
      state.dragging = true;
      state.pointerId = event.pointerId;
      state.lastX = event.clientX;
      state.lastY = event.clientY;
      state.velocityY = 0;
      state.lastInteraction = performance.now();
      canvas.setPointerCapture?.(event.pointerId);
      canvas.style.cursor = 'grabbing';
    };

    const onPointerMove = (event: PointerEvent) => {
      if (!state.dragging || event.pointerId !== state.pointerId) return;
      const dx = event.clientX - state.lastX;
      const dy = event.clientY - state.lastY;
      state.lastX = event.clientX;
      state.lastY = event.clientY;
      state.targetY += dx * 0.007;
      state.velocityY = dx * 0.007;
      if (event.pointerType !== 'touch') {
        state.targetX = MathUtils.clamp(state.targetX + dy * 0.005, -0.6, 0.6);
      }
      state.lastInteraction = performance.now();
    };

    const endDrag = (event: PointerEvent) => {
      if (!state.dragging || event.pointerId !== state.pointerId) return;
      state.dragging = false;
      state.pointerId = -1;
      state.lastInteraction = performance.now();
      if (canvas.hasPointerCapture?.(event.pointerId)) {
        canvas.releasePointerCapture(event.pointerId);
      }
      canvas.style.cursor = 'grab';
    };

    const onPointerLeave = () => {
      if (!state.dragging) canvas.style.cursor = 'grab';
    };

    canvas.style.cursor = 'grab';
    canvas.style.touchAction = 'pan-y';
    canvas.addEventListener('pointerdown', onPointerDown);
    canvas.addEventListener('pointermove', onPointerMove);
    canvas.addEventListener('pointerup', endDrag);
    canvas.addEventListener('pointercancel', endDrag);
    canvas.addEventListener('pointerleave', onPointerLeave);

    return () => {
      canvas.removeEventListener('pointerdown', onPointerDown);
      canvas.removeEventListener('pointermove', onPointerMove);
      canvas.removeEventListener('pointerup', endDrag);
      canvas.removeEventListener('pointercancel', endDrag);
      canvas.removeEventListener('pointerleave', onPointerLeave);
    };
  }, [gl]);

  useFrame(({ clock }, delta) => {
    const group = modelGroup.current;
    if (!group) return;

    const state = interaction.current;
    const now = performance.now();
    const idleFor = now - state.lastInteraction;

    if (!state.dragging) {
      state.targetY += state.velocityY;
      state.velocityY *= Math.exp(-delta * 4.2);
      if (!reducedMotion && idleFor > 3200) {
        state.targetY += delta * 0.075;
      }
    }

    group.rotation.y = MathUtils.damp(group.rotation.y, state.targetY, 7, delta);
    group.rotation.x = MathUtils.damp(group.rotation.x, state.targetX, 8, delta);

    if (!reducedMotion) {
      group.position.y = Math.sin(clock.elapsedTime * 0.72) * 0.035;
      if (ringA.current) ringA.current.rotation.z += delta * 0.035;
      if (ringB.current) ringB.current.rotation.z -= delta * 0.02;
    }
  });

  const responsiveScale = MathUtils.clamp(size.width / 640, 0.7, 1.08);

  return (
    <>
      <ambientLight intensity={0.62} />
      <hemisphereLight args={['#9fe8ff', '#020712', 0.5]} />
      <directionalLight
        position={[4.5, 5.5, 6]}
        intensity={3.1}
        castShadow={quality.shadows}
        shadow-mapSize-width={1024}
        shadow-mapSize-height={1024}
        shadow-camera-near={0.1}
        shadow-camera-far={20}
        shadow-camera-left={-4}
        shadow-camera-right={4}
        shadow-camera-top={4}
        shadow-camera-bottom={-4}
        shadow-bias={-0.0004}
      />
      <pointLight position={[-4.2, -2.4, 3.2]} color="#2ff0a8" intensity={18} distance={12} decay={2} />
      <pointLight position={[3.8, -3.4, -2.6]} color="#1468ff" intensity={26} distance={14} decay={2} />
      <pointLight position={[0, 4, -4]} color="#8fe8ff" intensity={16} distance={14} decay={2} />
      <pointLight position={[0, -1.5, -3.8]} color="#2d7dff" intensity={20} distance={12} decay={2} />

      <Environment resolution={128} frames={1}>
        <Lightformer intensity={2.6} color="#dff7ff" position={[0, 4, 6]} scale={[8, 3, 1]} />
        <Lightformer intensity={1.8} color="#2ff0a8" position={[-5, -2, 3]} scale={[3, 4, 1]} />
        <Lightformer intensity={2.2} color="#1c5cff" position={[5, 1, -2]} scale={[4, 4, 1]} />
        <Lightformer intensity={1.4} color="#8deaff" position={[0, -4, 2]} scale={[6, 2, 1]} />
      </Environment>

      <Stars
        radius={38}
        depth={26}
        count={Math.round(quality.stars * 0.45)}
        factor={2.3}
        saturation={0}
        fade
        speed={reducedMotion ? 0 : 0.35}
      />

      {quality.tier !== 'low' ? <HeroGovernor onDecline={onDecline} /> : null}

      <group scale={responsiveScale} position={[0, 0.02, 0]}>
        <group ref={modelGroup}>
          {model ? <primitive object={model.root} /> : null}
        </group>

        <group ref={ringA} rotation={[1.12, 0.18, 0.25]} position={[0, 0.12, -0.35]}>
          <mesh>
            <torusGeometry args={[2.62, 0.004, 6, 180]} />
            <meshBasicMaterial
              color="#3ddcff"
              transparent
              opacity={0.38}
              blending={AdditiveBlending}
              depthWrite={false}
              toneMapped={false}
            />
          </mesh>
        </group>
        <group ref={ringB} rotation={[1.44, -0.28, -0.32]} position={[0, 0.12, -0.5]}>
          <mesh>
            <torusGeometry args={[2.98, 0.003, 6, 180]} />
            <meshBasicMaterial
              color="#2ef0a4"
              transparent
              opacity={0.2}
              blending={AdditiveBlending}
              depthWrite={false}
              toneMapped={false}
            />
          </mesh>
        </group>
      </group>
    </>
  );
}

export default function HeroBrandScene({ quality, reducedMotion, onReady, onError }: HeroBrandSceneProps) {
  const [ref, inView] = useInView<HTMLDivElement>({ rootMargin: '140px' });
  const pageVisible = usePageVisible();
  const [canvasReady, setCanvasReady] = useState(false);
  const [modelReady, setModelReady] = useState(false);
  const [dpr, setDpr] = useState<number | [number, number]>(quality.dpr);
  const readyRef = useRef(false);
  const errorRef = useRef(false);

  useEffect(() => {
    setDpr(quality.dpr);
  }, [quality.dpr]);

  const handleModelReady = useCallback((model: BrandModel | null) => {
    setModelReady(Boolean(model));
  }, []);

  const handleDecline = useCallback(() => {
    setDpr(1);
  }, []);

  const handleError = useCallback(() => {
    if (errorRef.current) return;
    errorRef.current = true;
    onError?.();
  }, [onError]);

  const handleCreated = useCallback(() => {
    setCanvasReady(true);
  }, []);

  useEffect(() => {
    if (!readyRef.current && canvasReady && modelReady) {
      readyRef.current = true;
      onReady?.();
    }
  }, [canvasReady, modelReady, onReady]);

  return (
    <div ref={ref} className="brand-canvas">
      <Canvas
        dpr={dpr}
        shadows={quality.shadows}
        frameloop={inView && pageVisible ? 'always' : 'never'}
        camera={{ position: [0, 0.12, 6.7], fov: 34, near: 0.1, far: 100 }}
        gl={{
          alpha: true,
          antialias: true,
          powerPreference: 'high-performance',
          preserveDrawingBuffer: false
        }}
        onCreated={({ gl }) => {
          gl.toneMapping = ACESFilmicToneMapping;
          gl.toneMappingExposure = 1.12;
          gl.outputColorSpace = SRGBColorSpace;
          gl.setClearColor(0x000000, 0);
          gl.domElement.setAttribute('role', 'img');
          gl.domElement.setAttribute(
            'aria-label',
            'Interactive three-dimensional LEO ACCESS lion emblem and wordmark. Drag to rotate.'
          );
          gl.domElement.addEventListener(
            'webglcontextlost',
            event => {
              event.preventDefault();
              handleError();
            },
            { once: true }
          );
          handleCreated();
        }}
        style={{ touchAction: 'pan-y' }}
      >
        <BrandRig
          quality={quality}
          reducedMotion={reducedMotion}
          onModelReady={handleModelReady}
          onError={handleError}
          onDecline={handleDecline}
        />
      </Canvas>
    </div>
  );
}
