import { Suspense } from 'react';
import type { QualityProfile } from '../../three/quality';
import type { Theme } from '../../hooks/useTheme';
import { useInView } from '../../hooks/useInView';
import { LazyEarthExperience } from './LazyEarth';
import { SceneBoundary } from './SceneBoundary';

interface NetworkSectionProps {
  quality: QualityProfile;
  reducedMotion: boolean;
  no3d: boolean;
  theme: Theme;
  suspended: boolean;
  onExplore: () => void;
}

function NetworkPoster() {
  return (
    <div className="network-poster">
      <div className="network-poster-aura" aria-hidden="true" />
      <div className="network-poster-ring network-poster-ring-a" aria-hidden="true" />
      <div className="network-poster-ring network-poster-ring-b" aria-hidden="true" />
      <img
        src="/earth/earth-poster-sm.webp"
        width="720"
        height="720"
        alt=""
        loading="lazy"
        decoding="async"
      />
    </div>
  );
}

export function NetworkSection({
  quality,
  reducedMotion,
  no3d,
  theme,
  suspended,
  onExplore
}: NetworkSectionProps) {
  const [sectionRef, inView] = useInView<HTMLElement>({ rootMargin: '160px', once: true });
  const canRender = inView && !no3d && !suspended;

  return (
    <section id="network" className="network-section" ref={sectionRef} aria-labelledby="network-title">
      <div className="network-canvas-layer" aria-hidden={!canRender}>
        {canRender ? (
          <SceneBoundary label="earth scene" fallback={<NetworkPoster />}>
            <Suspense fallback={<NetworkPoster />}>
              <LazyEarthExperience
                mode="inline"
                quality={quality}
                reducedMotion={reducedMotion}
                theme={theme}
                onExplore={onExplore}
              />
            </Suspense>
          </SceneBoundary>
        ) : (
          <NetworkPoster />
        )}
      </div>

      <div className="network-copy" data-reveal>
        <span className="section-kicker">
          <span className="kicker-line" />
          GLOBAL NETWORK / 01
        </span>
        <h2 id="network-title">
          One control plane.
          <span>Every horizon.</span>
        </h2>

        <div className="network-actions">
          <button type="button" className="btn btn-primary btn-lg" onClick={onExplore}>
            <span>Explore Earth</span>
            <span className="btn-arrow" aria-hidden="true">↗</span>
          </button>
          <a href="#features" className="btn btn-ghost btn-lg">
            The capability stack
          </a>
        </div>
      </div>
    </section>
  );
}
