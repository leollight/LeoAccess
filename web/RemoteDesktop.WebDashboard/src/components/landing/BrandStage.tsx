import { Suspense, lazy, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { isWebGLAvailable, type QualityProfile } from '../../three/quality';
import { SceneBoundary } from './SceneBoundary';

const LazyHeroBrandScene = lazy(() => import('../../three/HeroBrandScene'));

interface BrandStageProps {
  quality: QualityProfile;
  reducedMotion: boolean;
  no3d: boolean;
  onReady?: () => void;
}

function StaticBrand({ live = false }: { live?: boolean }) {
  return (
    <div className={`brand-fallback ${live ? 'is-live' : ''}`} aria-hidden={live}>
      <img
        className="brand-fallback-logo"
        src="/brand/leo-access-logo.png"
        width="1536"
        height="1024"
        alt="LEO ACCESS"
        decoding="async"
      />
    </div>
  );
}

export function BrandStage({ quality, reducedMotion, no3d, onReady }: BrandStageProps) {
  const webgl = useMemo(isWebGLAvailable, []);
  const [failed, setFailed] = useState(false);
  const [live, setLive] = useState(false);
  const readyRef = useRef(false);

  const markReady = useCallback(() => {
    if (readyRef.current) return;
    readyRef.current = true;
    onReady?.();
  }, [onReady]);

  const handleLive = useCallback(() => {
    setLive(true);
    markReady();
  }, [markReady]);

  const handleFailure = useCallback(() => {
    setFailed(true);
    markReady();
  }, [markReady]);

  useEffect(() => {
    if (no3d || !webgl || failed) markReady();
  }, [failed, markReady, no3d, webgl]);

  const show3d = webgl && !no3d && !failed;

  return (
    <div className={`brand-stage ${show3d ? 'has-3d' : 'has-fallback'}`}>
      <div className="stage-grid" aria-hidden="true" />
      <div className="stage-glow" aria-hidden="true" />
      <div className="stage-orbit stage-orbit-a" aria-hidden="true" />
      <div className="stage-orbit stage-orbit-b" aria-hidden="true" />
      <div className="stage-hud stage-hud-tl" aria-hidden="true">
        <span>LEO / BRAND SYSTEM</span>
        <small>EMBLEM + WORDMARK</small>
      </div>
      <div className="stage-hud stage-hud-tr" aria-hidden="true">
        <span className="hud-dot" />
        REALTIME 3D
      </div>
      <div className="stage-hud stage-hud-bl" aria-hidden="true">
        <span>EST. 2026</span>
        <small>DAVINCII</small>
      </div>
      <div className="stage-hud stage-hud-br" aria-hidden="true">
        <span>AA / 01</span>
        <small>FACE THE FUTURE</small>
      </div>

      <StaticBrand live={live} />

      {show3d ? (
        <div className={`brand-canvas-layer ${live ? 'is-live' : ''}`}>
          <SceneBoundary label="brand scene" fallback={<StaticBrand live />} onError={handleFailure}>
            <Suspense fallback={null}>
              <LazyHeroBrandScene
                quality={quality}
                reducedMotion={reducedMotion}
                onReady={handleLive}
                onError={handleFailure}
              />
            </Suspense>
          </SceneBoundary>
        </div>
      ) : null}

      <div className={`brand-drag-hint ${live ? 'is-visible' : ''}`} aria-hidden="true">
        <span className="drag-icon">
          <svg viewBox="0 0 24 24">
            <path d="M8 11V7a2 2 0 0 1 4 0v4M12 11V6a2 2 0 0 1 4 0v5M16 11V8a2 2 0 0 1 4 0v7a6 6 0 0 1-6 6h-2.4a6 6 0 0 1-4.9-2.5L4 15.4a2 2 0 0 1 3-2.6L8 14" />
          </svg>
        </span>
        DRAG TO ROTATE
      </div>
    </div>
  );
}
