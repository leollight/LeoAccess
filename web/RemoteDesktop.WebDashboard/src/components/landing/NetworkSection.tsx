import { Suspense, type ReactNode } from 'react';
import type { QualityProfile } from '../../three/quality';
import { useInView } from '../../hooks/useInView';
import { LazyEarthExperience } from './LazyEarth';
import { SceneBoundary } from './SceneBoundary';

interface NetworkSectionProps {
  quality: QualityProfile;
  reducedMotion: boolean;
  no3d: boolean;
  suspended: boolean;
  onExplore: () => void;
}

function NetworkPoster({ label = 'ORBITAL VIEW / STANDBY', children }: { label?: string; children?: ReactNode }) {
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
      <div className="network-poster-label" aria-hidden="true">
        <span className="hud-dot" />
        {label}
      </div>
      {children}
    </div>
  );
}

export function NetworkSection({
  quality,
  reducedMotion,
  no3d,
  suspended,
  onExplore
}: NetworkSectionProps) {
  const [sectionRef, inView] = useInView<HTMLElement>({ rootMargin: '160px', once: true });
  const canRender = inView && !no3d && !suspended;

  return (
    <section id="network" className="network-section" ref={sectionRef} aria-labelledby="network-title">
      <div className="network-canvas-layer" aria-hidden={!canRender}>
        {canRender ? (
          <SceneBoundary label="earth scene" fallback={<NetworkPoster label="STATIC ORBITAL VIEW" />}>
            <Suspense fallback={<NetworkPoster label="LOADING ORBITAL VIEW" />}>
              <LazyEarthExperience
                mode="inline"
                quality={quality}
                reducedMotion={reducedMotion}
                onExplore={onExplore}
              />
            </Suspense>
          </SceneBoundary>
        ) : (
          <NetworkPoster label={suspended ? 'ORBITAL VIEW / PAUSED' : 'ORBITAL VIEW / STANDBY'} />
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
        <p>
          A photoreal Earth rendered in your browser. Rotate the globe, inspect a country and read
          Natural Earth geography — then return to the global view in one motion. No Cesium token,
          map subscription or external API key.
        </p>

        <ul className="network-points">
          <li><span>01</span> 360° orbit, damped zoom and country selection.</li>
          <li><span>02</span> Day / night lighting, clouds, elevation and city lights.</li>
          <li><span>03</span> Connection arcs are decorative — not live telemetry.</li>
        </ul>

        <div className="network-actions">
          <button type="button" className="btn btn-primary btn-lg" onClick={onExplore}>
            <span>Explore Earth</span>
            <span className="btn-arrow" aria-hidden="true">↗</span>
          </button>
          <a href="#features" className="btn btn-ghost btn-lg">
            The capability stack
          </a>
        </div>

        <div className="network-stats" aria-label="Earth view facts">
          <div><strong>177</strong><span>territories in the 1:110m dataset</span></div>
          <div><strong>8</strong><span>capability layers in one controller</span></div>
          <div><strong>0</strong><span>paid map APIs or tokens</span></div>
        </div>

        <p className="network-disclaimer">
          Earth imagery: NASA Blue Marble / Black Marble. Boundaries: Natural Earth.
          <span> Illustrative network visualisation.</span>
        </p>
      </div>
    </section>
  );
}
