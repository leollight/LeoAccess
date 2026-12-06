import { Suspense, lazy, useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { isWebGLAvailable, type QualityProfile } from '../../three/quality';
import type { Theme } from '../../hooks/useTheme';
import { SceneBoundary } from './SceneBoundary';

const LazyHeroBrandScene = lazy(() => import('../../three/HeroBrandScene'));

interface BrandStageProps {
  quality: QualityProfile;
  reducedMotion: boolean;
  no3d: boolean;
  theme: Theme;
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

export function BrandStage({ quality, reducedMotion, no3d, theme, onReady }: BrandStageProps) {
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
      <StaticBrand live={live} />

      {show3d ? (
        <div className={`brand-canvas-layer ${live ? 'is-live' : ''}`}>
          <SceneBoundary label="brand scene" fallback={<StaticBrand live />} onError={handleFailure}>
            <Suspense fallback={null}>
              <LazyHeroBrandScene
                quality={quality}
                reducedMotion={reducedMotion}
                theme={theme}
                onReady={handleLive}
                onError={handleFailure}
              />
            </Suspense>
          </SceneBoundary>
        </div>
      ) : null}
    </div>
  );
}
