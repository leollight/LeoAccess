import { useEffect, useRef } from 'react';
import * as THREE from 'three';
import { RoomEnvironment } from 'three/addons/environments/RoomEnvironment.js';
import { RectAreaLightUniformsLib } from 'three/addons/lights/RectAreaLightUniformsLib.js';
import {
  buildLogoAssembly,
  type BackFinishMode,
  type BuiltEmblemAssembly,
} from './emblemBuilder';
import type { ProcessedLogoBundle } from './logoProcessor';

export interface HeroBrandStageProps {
  bundle: ProcessedLogoBundle;
  theme: 'dark' | 'light';
  mode?: 'full' | 'emblem';
  backFinish?: BackFinishMode;
  reducedMotion?: boolean;
  onReady?: () => void;
  onError?: () => void;
  className?: string;
}

function detectSoftwareWebGL(): boolean {
  const probe = document.createElement('canvas');
  const gl = probe.getContext('webgl2');
  if (!gl) return true;
  const ext = gl.getExtension('WEBGL_debug_renderer_info');
  const param = ext ? ext.UNMASKED_RENDERER_WEBGL : gl.RENDERER;
  const gpu = String(gl.getParameter(param));
  gl.getExtension('WEBGL_lose_context')?.loseContext();
  return /SwiftShader|llvmpipe|softpipe|Software|Basic Render/i.test(gpu);
}

/**
 * Drop-in transparent 3D rotating Leo Access brand stage built for the Hero section.
 * Floats seamlessly over both Dark (#03070f) and Light (#f2f8ff) landing page backdrops
 * with pointer-drag inertia, touch-safe scrolling (pan-y), dynamic light/dark gloss tuning,
 * and automatic off-screen pausing.
 */
export function HeroBrandStage({
  bundle,
  theme,
  mode = 'full',
  backFinish = 'double-sided',
  reducedMotion: reducedMotionProp = false,
  onReady,
  onError,
  className = '',
}: HeroBrandStageProps) {
  const mountRef = useRef<HTMLDivElement | null>(null);
  const stateRef = useRef<{
    theme: 'dark' | 'light';
    mode: 'full' | 'emblem';
    backFinish: BackFinishMode;
    reducedMotion: boolean;
    onReady?: () => void;
    onError?: () => void;
    applyTheme?: (t: 'dark' | 'light') => void;
    applyMode?: (m: 'full' | 'emblem') => void;
    applyBack?: (b: BackFinishMode) => void;
  }>({ theme, mode, backFinish, reducedMotion: reducedMotionProp, onReady, onError });

  stateRef.current.theme = theme;
  stateRef.current.mode = mode;
  stateRef.current.backFinish = backFinish;
  stateRef.current.reducedMotion = reducedMotionProp;
  stateRef.current.onReady = onReady;
  stateRef.current.onError = onError;

  useEffect(() => {
    stateRef.current.applyTheme?.(theme);
  }, [theme]);

  useEffect(() => {
    stateRef.current.applyMode?.(mode);
  }, [mode]);

  useEffect(() => {
    stateRef.current.applyBack?.(backFinish);
  }, [backFinish]);

  useEffect(() => {
    const container = mountRef.current;
    if (!container) return;

    const isSoftwareGl = detectSoftwareWebGL();
    const systemReducedMotion = window.matchMedia(
      '(prefers-reduced-motion: reduce)'
    ).matches;

    const width = container.clientWidth || 520;
    const height = container.clientHeight || 520;

    // Transparent WebGLRenderer — floats directly over landing page gradient with zero box border
    let renderer: THREE.WebGLRenderer;
    try {
      renderer = new THREE.WebGLRenderer({
        alpha: true,
        antialias: !isSoftwareGl,
        powerPreference: 'high-performance',
      });
    } catch {
      stateRef.current.onError?.();
      return;
    }
    renderer.setClearColor(0x000000, 0);
    renderer.setSize(width, height);
    renderer.setPixelRatio(
      isSoftwareGl ? 1 : Math.min(window.devicePixelRatio, 2)
    );
    renderer.outputColorSpace = THREE.SRGBColorSpace;
    renderer.toneMapping = THREE.NeutralToneMapping;
    renderer.toneMappingExposure =
      stateRef.current.theme === 'light' ? 1.14 : 1.08;

    const canvas = renderer.domElement;
    canvas.style.width = '100%';
    canvas.style.height = '100%';
    canvas.style.display = 'block';
    canvas.style.cursor = 'grab';
    canvas.style.touchAction = 'pan-y';
    canvas.setAttribute('role', 'img');
    canvas.setAttribute(
      'aria-label',
      'Interactive three-dimensional LEO ACCESS lion emblem and wordmark. Drag to rotate.'
    );
    container.appendChild(canvas);

    const scene = new THREE.Scene();
    scene.background = null;

    // Mandatory studio RoomEnvironment IBL reflections
    const pmrem = new THREE.PMREMGenerator(renderer);
    const envTex = pmrem.fromScene(new RoomEnvironment(), 0.04).texture;
    scene.environment = envTex;
    pmrem.dispose();

    const camera = new THREE.PerspectiveCamera(34, width / height, 0.1, 100);
    camera.position.set(0, 0.12, 7.6);
    camera.lookAt(0, 0, 0);

    // Balanced Front + Back Studio Lighting Rig (dynamically tuned for Dark vs Light theme)
    const hemiLight = new THREE.HemisphereLight(0xaad4ff, 0x0b1730, 0.72);
    scene.add(hemiLight);

    const keyLight = new THREE.DirectionalLight(0xffffff, 2.05);
    keyLight.position.set(4.2, 5.8, 6.2);
    scene.add(keyLight);

    const frontFillLight = new THREE.DirectionalLight(0xf4f9ff, 1.05);
    frontFillLight.position.set(-3.8, -1.2, 5.5);
    scene.add(frontFillLight);

    const rimBlueLight = new THREE.DirectionalLight(0x60c5ff, 1.65);
    rimBlueLight.position.set(-5.2, 2.8, -4.5);
    scene.add(rimBlueLight);

    const rimRearLight = new THREE.DirectionalLight(0xf0fff4, 1.55);
    rimRearLight.position.set(4.2, 2.4, -5.8);
    scene.add(rimRearLight);

    if (!isSoftwareGl) {
      RectAreaLightUniformsLib.init();
      const topSoftbox = new THREE.RectAreaLight(0xffffff, 4.2, 6.2, 1.9);
      topSoftbox.position.set(0, 4.6, 3.6);
      topSoftbox.lookAt(0, 0, 0);
      scene.add(topSoftbox);

      const rearSoftbox = new THREE.RectAreaLight(0xffffff, 3.6, 6.0, 1.8);
      rearSoftbox.position.set(0, 4.4, -3.8);
      rearSoftbox.lookAt(0, 0, 0);
      scene.add(rearSoftbox);
    }

    // Build both Full Lockup (separated Emblem + Wordmark) and Emblem Only assemblies
    const pivot = new THREE.Group();
    scene.add(pivot);

    const fullAssembly: BuiltEmblemAssembly = buildLogoAssembly(
      bundle.emblem,
      bundle.wordmark,
      renderer,
      { backFinish: stateRef.current.backFinish }
    );
    const emblemAssembly: BuiltEmblemAssembly = buildLogoAssembly(
      bundle.emblem,
      null,
      renderer,
      { backFinish: stateRef.current.backFinish }
    );

    pivot.add(fullAssembly.root);
    pivot.add(emblemAssembly.root);

    const measureSpinBounds = (rootObj: THREE.Object3D) => {
      rootObj.updateWorldMatrix(true, true);
      const box = new THREE.Box3().setFromObject(rootObj);
      const maxX = Math.max(Math.abs(box.min.x), Math.abs(box.max.x), 1);
      const maxY = Math.max(Math.abs(box.min.y), Math.abs(box.max.y), 1);
      const maxZ = Math.max(Math.abs(box.min.z), Math.abs(box.max.z), 0.25);
      return {
        // Full 360-degree horizontal sweep radius around Y spin axis
        spinRadiusXZ: Math.hypot(maxX, maxZ),
        halfY: maxY,
      };
    };

    const fullBounds = measureSpinBounds(fullAssembly.root);
    const emblemBounds = measureSpinBounds(emblemAssembly.root);

    let stageWidth = width;
    let stageHeight = height;

    // Exact perspective framing for 360° rotation + bobbing + pitch tilt so nothing ever clips at canvas borders
    const updateCameraFraming = (w: number, h: number) => {
      stageWidth = Math.max(1, w);
      stageHeight = Math.max(1, h);
      const aspect = stageWidth / stageHeight;
      camera.aspect = aspect;

      const bounds =
        stateRef.current.mode === 'emblem' ? emblemBounds : fullBounds;
      const vFovRad = THREE.MathUtils.degToRad(camera.fov);
      const halfVFov = vFovRad * 0.5;
      const halfHFov = Math.atan(Math.tan(halfVFov) * aspect);

      // Account for perspective foreshortening when the wordmark wings swing closest to the camera (+Z)
      // plus generous transparent breathing room so edges blend seamlessly into the page background
      const margin = 1.16;
      const rH = bounds.spinRadiusXZ * margin;
      const distHoriz = rH / Math.sin(Math.min(halfHFov, Math.PI * 0.45));

      const rV = (bounds.halfY + 0.14) * margin;
      const distVert =
        rV / Math.tan(halfVFov) + bounds.spinRadiusXZ * 0.52;

      camera.position.set(0, 0.08, Math.max(distHoriz, distVert));
      camera.lookAt(0, 0, 0);
      camera.updateProjectionMatrix();
      pivot.scale.setScalar(1);
    };

    const applyMode = (m: 'full' | 'emblem') => {
      fullAssembly.root.visible = m === 'full';
      emblemAssembly.root.visible = m === 'emblem';
      updateCameraFraming(stageWidth, stageHeight);
    };

    const applyBack = (b: BackFinishMode) => {
      fullAssembly.setBackFinish(b);
      emblemAssembly.setBackFinish(b);
    };

    const applyTheme = (t: 'dark' | 'light') => {
      const isLight = t === 'light';
      hemiLight.color.setHex(isLight ? 0xffffff : 0xaad4ff);
      hemiLight.groundColor.setHex(isLight ? 0x1e3a5f : 0x0b1730);
      hemiLight.intensity = isLight ? 0.46 : 0.72;

      keyLight.intensity = isLight ? 2.45 : 2.05;
      frontFillLight.intensity = isLight ? 0.72 : 1.05;
      rimBlueLight.color.setHex(isLight ? 0x2563eb : 0x60c5ff);
      rimBlueLight.intensity = isLight ? 2.1 : 1.65;
      rimRearLight.intensity = isLight ? 1.85 : 1.55;
      renderer.toneMappingExposure = isLight ? 1.14 : 1.08;

      fullAssembly.setLightingStyle(isLight);
      emblemAssembly.setLightingStyle(isLight);
    };

    applyMode(stateRef.current.mode);
    applyBack(stateRef.current.backFinish);
    applyTheme(stateRef.current.theme);

    stateRef.current.applyTheme = applyTheme;
    stateRef.current.applyMode = applyMode;
    stateRef.current.applyBack = applyBack;

    if (!isSoftwareGl) {
      renderer.compile(scene, camera);
    }

    updateCameraFraming(width, height);

    // Pointer-drag rotation with smooth inertia (preserves vertical touch scrolling)
    const drag = {
      active: false,
      pointerId: -1,
      lastX: 0,
      lastY: 0,
      targetY: 0,
      targetX: 0,
      velocityY: 0,
      lastInteract: 0,
    };

    const onPointerDown = (e: PointerEvent) => {
      if (e.button !== 0 && e.pointerType === 'mouse') return;
      drag.active = true;
      drag.pointerId = e.pointerId;
      drag.lastX = e.clientX;
      drag.lastY = e.clientY;
      drag.velocityY = 0;
      drag.lastInteract = performance.now();
      canvas.setPointerCapture?.(e.pointerId);
      canvas.style.cursor = 'grabbing';
    };

    const onPointerMove = (e: PointerEvent) => {
      if (!drag.active || e.pointerId !== drag.pointerId) return;
      const dx = e.clientX - drag.lastX;
      const dy = e.clientY - drag.lastY;
      drag.lastX = e.clientX;
      drag.lastY = e.clientY;
      drag.targetY += dx * 0.008;
      drag.velocityY = dx * 0.0065;
      if (e.pointerType !== 'touch') {
        drag.targetX = THREE.MathUtils.clamp(
          drag.targetX + dy * 0.005,
          -0.55,
          0.55
        );
      }
      drag.lastInteract = performance.now();
    };

    const endDrag = (e: PointerEvent) => {
      if (!drag.active || e.pointerId !== drag.pointerId) return;
      drag.active = false;
      drag.pointerId = -1;
      drag.lastInteract = performance.now();
      if (canvas.hasPointerCapture?.(e.pointerId)) {
        canvas.releasePointerCapture(e.pointerId);
      }
      canvas.style.cursor = 'grab';
    };

    canvas.addEventListener('pointerdown', onPointerDown);
    canvas.addEventListener('pointermove', onPointerMove);
    canvas.addEventListener('pointerup', endDrag);
    canvas.addEventListener('pointercancel', endDrag);

    // ResizeObserver for crisp layout transitions
    const resizeObserver = new ResizeObserver((entries) => {
      const entry = entries[0];
      if (!entry) return;
      const rw = Math.max(1, Math.round(entry.contentRect.width));
      const rh = Math.max(1, Math.round(entry.contentRect.height));
      renderer.setSize(rw, rh, false);
      updateCameraFraming(rw, rh);
    });
    resizeObserver.observe(container);

    // Pause loop cleanly when scrolled out of view or tab hidden
    let inView = true;
    let pageVisible = document.visibilityState !== 'hidden';
    const io = new IntersectionObserver(
      (entries) => {
        inView = entries[0]?.isIntersecting ?? true;
      },
      { rootMargin: '120px' }
    );
    io.observe(container);

    const onVisibility = () => {
      pageVisible = document.visibilityState !== 'hidden';
    };
    document.addEventListener('visibilitychange', onVisibility);

    let disposed = false;
    let signaledReady = false;
    let frameId = 0;
    let lastTime = performance.now();
    let elapsed = 0;

    const afterDraw = (cb: () => void) => {
      const gl = renderer.getContext() as WebGL2RenderingContext;
      if (typeof gl.fenceSync !== 'function') {
        frameId = window.setTimeout(cb, 80);
        return;
      }
      const sync = gl.fenceSync(gl.SYNC_GPU_COMMANDS_COMPLETE, 0);
      gl.flush();
      const poll = () => {
        if (disposed) {
          if (sync) gl.deleteSync(sync);
          return;
        }
        const state = sync && gl.getSyncParameter(sync, gl.SYNC_STATUS);
        if (state === gl.UNSIGNALED) {
          frameId = window.setTimeout(poll, 5);
        } else {
          if (sync) gl.deleteSync(sync);
          frameId = window.setTimeout(cb, 80);
        }
      };
      frameId = window.setTimeout(poll, 5);
    };

    const tick = () => {
      if (disposed) return;
      const now = performance.now();
      const dt = Math.min((now - lastTime) / 1000, 0.1);
      lastTime = now;

      if (inView && pageVisible) {
        elapsed += dt;
        const reducedMotion = systemReducedMotion || stateRef.current.reducedMotion;

        if (!drag.active) {
          drag.targetY += drag.velocityY;
          drag.velocityY *= Math.exp(-dt * 4.2);
          if (!reducedMotion && now - drag.lastInteract > 1200) {
            drag.targetY += dt * 0.56;
          }
          // Gently return vertical pitch toward subtle breathing level after drag
          if (now - drag.lastInteract > 1600) {
            drag.targetX = THREE.MathUtils.damp(
              drag.targetX,
              Math.sin(elapsed * 0.85) * 0.055,
              3,
              dt
            );
          }
        }

        pivot.rotation.y = THREE.MathUtils.damp(
          pivot.rotation.y,
          drag.targetY,
          7,
          dt
        );
        pivot.rotation.x = THREE.MathUtils.damp(
          pivot.rotation.x,
          drag.targetX,
          7,
          dt
        );
        if (!reducedMotion) {
          pivot.position.y = Math.sin(elapsed * 1.15) * 0.06;
        }

        if (fullAssembly.parts.haloRing) {
          fullAssembly.parts.haloRing.rotation.z = -elapsed * 0.22;
        }
        if (emblemAssembly.parts.haloRing) {
          emblemAssembly.parts.haloRing.rotation.z = -elapsed * 0.22;
        }

        renderer.render(scene, camera);
        if (!signaledReady) {
          signaledReady = true;
          stateRef.current.onReady?.();
        }
      }

      if (isSoftwareGl) {
        afterDraw(tick);
      } else {
        frameId = requestAnimationFrame(tick);
      }
    };

    const onContextLost = (e: Event) => {
      e.preventDefault();
      cancelAnimationFrame(frameId);
      clearTimeout(frameId);
    };
    const onContextRestored = () => {
      if (!disposed) {
        lastTime = performance.now();
        tick();
      }
    };
    canvas.addEventListener('webglcontextlost', onContextLost, false);
    canvas.addEventListener('webglcontextrestored', onContextRestored, false);

    tick();

    return () => {
      disposed = true;
      cancelAnimationFrame(frameId);
      clearTimeout(frameId);
      resizeObserver.disconnect();
      io.disconnect();
      document.removeEventListener('visibilitychange', onVisibility);
      canvas.removeEventListener('pointerdown', onPointerDown);
      canvas.removeEventListener('pointermove', onPointerMove);
      canvas.removeEventListener('pointerup', endDrag);
      canvas.removeEventListener('pointercancel', endDrag);
      canvas.removeEventListener('webglcontextlost', onContextLost);
      canvas.removeEventListener('webglcontextrestored', onContextRestored);

      fullAssembly.dispose();
      emblemAssembly.dispose();
      envTex.dispose();
      renderer.dispose();

      if (canvas.parentNode === container) {
        container.removeChild(canvas);
      }
    };
  }, [bundle]);

  return (
    <div
      ref={mountRef}
      className={`brand-canvas ${className}`.trim()}
      data-logo-theme={theme}
    />
  );
}
