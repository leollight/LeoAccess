import { Canvas } from '@react-three/fiber';
import { AnimatePresence, motion } from 'framer-motion';
import { ACESFilmicToneMapping, SRGBColorSpace } from 'three';
import {
  Component,
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
  type ErrorInfo,
  type MutableRefObject,
  type ReactNode
} from 'react';
import EarthScene, { type EarthControlsApi } from './EarthScene';
import { useEarthTextures } from './textures';
import { isWebGLAvailable, type QualityProfile } from './quality';
import {
  countryCentroid,
  countryIso,
  countryName,
  findCountry,
  formatCompactNumber,
  formatCoordinate,
  formatUsdMillions,
  type CountryCollection,
  type CountryFeature
} from './geo';
import { useInView } from '../hooks/useInView';
import { useMediaQuery, usePageVisible } from '../hooks/useEnvironment';

export type EarthMode = 'inline' | 'overlay';

interface EarthExperienceProps {
  mode: EarthMode;
  quality: QualityProfile;
  reducedMotion: boolean;
  onExplore?: () => void;
  onReady?: () => void;
}

interface SelectedTerritory {
  feature: CountryFeature;
  point: { lat: number; lon: number };
}

const PRESETS = [
  { label: 'Europe · France', admin: 'France' },
  { label: 'North America · United States', admin: 'United States of America' },
  { label: 'South America · Brazil', admin: 'Brazil' },
  { label: 'Africa · Egypt', admin: 'Egypt' },
  { label: 'Middle East · Saudi Arabia', admin: 'Saudi Arabia' },
  { label: 'Asia · Japan', admin: 'Japan' },
  { label: 'Oceania · Australia', admin: 'Australia' },
  { label: 'South Asia · India', admin: 'India' }
];

class CanvasErrorBoundary extends Component<
  { children: ReactNode; fallback: ReactNode; onError?: () => void },
  { failed: boolean }
> {
  state = { failed: false };

  static getDerivedStateFromError() {
    return { failed: true };
  }

  componentDidCatch(error: Error, info: ErrorInfo) {
    console.error('LEO ACCESS 3D scene failed', error, info.componentStack);
    this.props.onError?.();
  }

  render() {
    return this.state.failed ? this.props.fallback : this.props.children;
  }
}

function StaticGlobe({ mode, label }: { mode: EarthMode; label?: string }) {
  return (
    <div className={`earth-static ${mode}`}>
      <div className="earth-static-aura" aria-hidden="true" />
      <img
        className="earth-poster"
        src={mode === 'overlay' ? '/earth/earth-poster.webp' : '/earth/earth-poster-sm.webp'}
        alt=""
        width={mode === 'overlay' ? 1400 : 720}
        height={mode === 'overlay' ? 1400 : 720}
        loading={mode === 'inline' ? 'lazy' : 'eager'}
        decoding="async"
      />
      {label ? (
        <div className="earth-static-message">
          <span className="hud-dot" />
          {label}
        </div>
      ) : null}
    </div>
  );
}

function EarthLoading({ progress, mode }: { progress: number; mode: EarthMode }) {
  return (
    <div className="earth-loading" aria-live="polite">
      <img
        className="earth-poster earth-loading-poster"
        src={mode === 'overlay' ? '/earth/earth-poster.webp' : '/earth/earth-poster-sm.webp'}
        alt=""
        width={mode === 'overlay' ? 1400 : 720}
        height={mode === 'overlay' ? 1400 : 720}
        decoding="async"
      />
      <div className="earth-loading-ring" aria-hidden="true" />
      <div className="earth-loading-copy">
        <span>ASSEMBLING ORBITAL VIEW</span>
        <div className="earth-loading-bar">
          <span style={{ width: `${Math.max(8, Math.round(progress * 100))}%` }} />
        </div>
        <small>{Math.round(progress * 100)}% · NASA BLUE MARBLE / NATURAL EARTH</small>
      </div>
    </div>
  );
}

function CountryPanel({
  selected,
  onReset
}: {
  selected: SelectedTerritory;
  onReset: () => void;
}) {
  const { feature, point } = selected;
  const properties = feature.properties;
  const name = countryName(feature);
  const iso = countryIso(feature);
  const region =
    typeof properties.CONTINENT === 'string'
      ? properties.CONTINENT
      : typeof properties.SUBREGION === 'string'
        ? properties.SUBREGION
        : '—';
  const subregion = typeof properties.SUBREGION === 'string' ? properties.SUBREGION : '—';

  return (
    <motion.aside
      className="earth-country-panel glass"
      initial={{ opacity: 0, y: 18, scale: 0.98 }}
      animate={{ opacity: 1, y: 0, scale: 1 }}
      exit={{ opacity: 0, y: 12, scale: 0.985 }}
      transition={{ duration: 0.28, ease: [0.22, 1, 0.36, 1] }}
      aria-live="polite"
    >
      <div className="country-panel-top">
        <span className="country-iso">{iso}</span>
        <button type="button" className="icon-button" onClick={onReset} aria-label="Close country details">
          <svg viewBox="0 0 24 24" aria-hidden="true">
            <path d="M6 6l12 12M18 6L6 18" />
          </svg>
        </button>
      </div>
      <span className="section-kicker">SELECTED TERRITORY</span>
      <h3>{name}</h3>
      <p className="country-region">{region === subregion ? region : `${region} · ${subregion}`}</p>
      <div className="country-coordinates">
        {formatCoordinate(point.lat, 'lat')} <span>/</span> {formatCoordinate(point.lon, 'lon')}
      </div>
      <dl className="country-facts">
        <div>
          <dt>Population</dt>
          <dd>{formatCompactNumber(properties.POP_EST)}</dd>
        </div>
        <div>
          <dt>GDP</dt>
          <dd>{formatUsdMillions(properties.GDP_MD)}</dd>
        </div>
      </dl>
      <p className="country-source">Natural Earth 1:110m dataset · illustrative selection</p>
      <button type="button" className="btn btn-ghost btn-sm country-reset" onClick={onReset}>
        Return to global view
      </button>
    </motion.aside>
  );
}

function EarthRuntime({
  mode,
  quality,
  reducedMotion,
  onExplore,
  onReady,
  onRetry
}: EarthExperienceProps & { onRetry: () => void }) {
  const texturesState = useEarthTextures(quality.hdTextures);
  const [countries, setCountries] = useState<CountryCollection | null>(null);
  const [countriesError, setCountriesError] = useState(false);
  const [selected, setSelected] = useState<SelectedTerritory | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [canvasReady, setCanvasReady] = useState(false);
  const [canvasFailed, setCanvasFailed] = useState(false);
  const [degraded, setDegraded] = useState(false);
  const [autoRotate, setAutoRotate] = useState(!reducedMotion);
  const controlsRef = useRef<EarthControlsApi | null>(null) as MutableRefObject<EarthControlsApi | null>;
  const [rootRef, runtimeVisible] = useInView<HTMLDivElement>({ rootMargin: '180px' });
  const pageVisible = usePageVisible();
  const isMobile = useMediaQuery('(max-width: 900px)');
  const interactive = mode === 'overlay' || !isMobile;
  const noticeTimer = useRef<number | null>(null);
  const readyRef = useRef(false);

  useEffect(() => {
    const controller = new AbortController();
    fetch('/data/ne_110m_admin_0_countries.json', { signal: controller.signal })
      .then(response => {
        if (!response.ok) throw new Error('Country geometry failed to load');
        return response.json() as Promise<CountryCollection>;
      })
      .then(collection => {
        if (collection?.type === 'FeatureCollection' && Array.isArray(collection.features)) {
          setCountries(collection);
        } else {
          throw new Error('Unexpected country geometry payload');
        }
      })
      .catch(error => {
        if (error instanceof DOMException && error.name === 'AbortError') return;
        setCountriesError(true);
        console.warn('LEO ACCESS country geometry failed', error);
      });

    return () => controller.abort();
  }, []);

  useEffect(() => {
    if (reducedMotion) setAutoRotate(false);
  }, [reducedMotion]);

  useEffect(() => {
    if (canvasReady && !readyRef.current) {
      readyRef.current = true;
      onReady?.();
    }
  }, [canvasReady, onReady]);

  const showNotice = useCallback((message: string) => {
    setNotice(message);
    if (noticeTimer.current) window.clearTimeout(noticeTimer.current);
    noticeTimer.current = window.setTimeout(() => setNotice(null), 3200);
  }, []);

  useEffect(
    () => () => {
      if (noticeTimer.current) window.clearTimeout(noticeTimer.current);
    },
    []
  );

  const resetView = useCallback(() => {
    setSelected(null);
    setNotice(null);
    controlsRef.current?.reset();
  }, []);

  const chooseFeature = useCallback(
    (feature: CountryFeature) => {
      const centroid = countryCentroid(feature);
      if (!centroid) {
        showNotice('This territory has no usable centre point in the dataset.');
        return;
      }
      const [lon, lat] = centroid;
      setSelected({ feature, point: { lat, lon } });
      setAutoRotate(false);
      controlsRef.current?.focusOn(lat, lon, mode === 'overlay' ? 2.55 : 2.9);
    },
    [mode, showNotice]
  );

  const handleSelect = useCallback(
    (lat: number, lon: number) => {
      if (!countries) {
        showNotice('Country boundaries are still loading.');
        return;
      }

      const feature = findCountry(countries.features, lat, lon);
      if (!feature) {
        setSelected(null);
        showNotice('Open water selected — choose a landmass to inspect a country.');
        return;
      }

      setSelected({ feature, point: { lat, lon } });
      setAutoRotate(false);
      controlsRef.current?.focusOn(lat, lon, mode === 'overlay' ? 2.55 : 2.9);
    },
    [countries, mode, showNotice]
  );

  const handlePreset = useCallback(
    (admin: string) => {
      if (!admin || !countries) return;
      const feature = countries.features.find(
        candidate =>
          candidate.properties.ADMIN === admin ||
          candidate.properties.NAME === admin
      );
      if (feature) chooseFeature(feature);
      else showNotice('That territory is not available in the 1:110m dataset.');
    },
    [chooseFeature, countries, showNotice]
  );

  const handleDegrade = useCallback(() => {
    setDegraded(true);
  }, []);

  const sceneQuality = useMemo<QualityProfile>(
    () => (degraded ? { ...quality, effects: 'none', dpr: [1, 1] } : quality),
    [degraded, quality]
  );

  const textureFailed = texturesState.error;
  const failed = textureFailed || canvasFailed;
  const ready = Boolean(texturesState.textures);
  const errorMessage = canvasFailed
    ? 'The WebGL scene stopped unexpectedly.'
    : textureFailed
      ? 'Could not load the orbital textures.'
      : 'The interactive globe could not start on this device.';

  return (
    <div
      ref={rootRef}
      className={`earth-experience ${mode} ${interactive ? 'is-interactive' : 'is-passive'} ${
        degraded ? 'is-degraded' : ''
      }`}
      data-in-view={runtimeVisible ? 'true' : 'false'}
      data-canvas-ready={canvasReady ? 'true' : 'false'}
    >
      <div className="earth-visual" aria-hidden={!interactive}>
        {ready && !failed ? (
          <CanvasErrorBoundary
            fallback={<StaticGlobe mode={mode} label="STATIC ORBITAL VIEW" />}
            onError={() => setCanvasFailed(true)}
          >
            <Canvas
              dpr={degraded ? 1 : sceneQuality.dpr}
              frameloop={(runtimeVisible || mode === 'overlay') && pageVisible ? 'always' : 'never'}
              camera={{ position: [0, 0, mode === 'overlay' ? 3.08 : 3.55], fov: 40, near: 0.1, far: 240 }}
              gl={{
                alpha: false,
                antialias: true,
                powerPreference: 'high-performance',
                preserveDrawingBuffer: false
              }}
              onCreated={({ gl }) => {
                gl.toneMapping = ACESFilmicToneMapping;
                gl.toneMappingExposure = 1.08;
                gl.outputColorSpace = SRGBColorSpace;
                gl.setClearColor('#02050c', 1);
                gl.domElement.addEventListener(
                  'webglcontextlost',
                  event => {
                    event.preventDefault();
                    setCanvasFailed(true);
                  },
                  { once: true }
                );
                setCanvasReady(true);
              }}
            >
              <EarthScene
                textures={texturesState.textures!}
                countries={countries}
                quality={sceneQuality}
                reducedMotion={reducedMotion}
                interactive={interactive}
                overlay={mode === 'overlay'}
                autoRotate={autoRotate}
                selectedFeature={selected?.feature ?? null}
                selectionPoint={selected?.point ?? null}
                onSelect={handleSelect}
                onDegrade={handleDegrade}
                apiRef={controlsRef}
              />
            </Canvas>
          </CanvasErrorBoundary>
        ) : null}

        {!ready && !failed ? <EarthLoading progress={texturesState.progress} mode={mode} /> : null}
        {ready && !failed && !canvasReady ? <EarthLoading progress={1} mode={mode} /> : null}
        {failed ? <StaticGlobe mode={mode} label="STATIC ORBITAL VIEW" /> : null}
      </div>

      {!failed && ready ? (
        <>
          <div className="earth-hud earth-hud-top" aria-hidden="true">
            <span className="hud-dot" />
            <span>ORBITAL VIEW</span>
            <span className="hud-slash">/</span>
            <span>NASA BLUE MARBLE</span>
            <span className="hud-tag">ILLUSTRATIVE NETWORK</span>
          </div>

          <div className="earth-instructions" aria-hidden="true">
            <span className="instruction-line" />
            {interactive ? 'DRAG TO ROTATE · CLICK A COUNTRY' : 'TAP TO EXPLORE'}
          </div>

          {interactive ? (
            <>
              <label className="earth-jump glass">
                <span>JUMP TO</span>
                <select
                  value=""
                  onChange={event => {
                    handlePreset(event.target.value);
                    event.target.value = '';
                  }}
                  aria-label="Jump to a country"
                >
                  <option value="">Country / region</option>
                  {PRESETS.map(preset => (
                    <option key={preset.admin} value={preset.admin}>
                      {preset.label}
                    </option>
                  ))}
                </select>
              </label>

              <div className="earth-controls glass" role="group" aria-label="Earth view controls">
                <button type="button" className="icon-button" onClick={() => controlsRef.current?.zoomBy(-0.28)} aria-label="Zoom in">
                  <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M12 5v14M5 12h14" /></svg>
                </button>
                <button type="button" className="icon-button" onClick={() => controlsRef.current?.zoomBy(0.28)} aria-label="Zoom out">
                  <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M5 12h14" /></svg>
                </button>
                <button type="button" className="icon-button" onClick={resetView} aria-label="Reset to global view">
                  <svg viewBox="0 0 24 24" aria-hidden="true">
                    <path d="M4 11a8 8 0 1 1 2.34 6.66M4 4v7h7" />
                  </svg>
                </button>
                <button
                  type="button"
                  className={`icon-button ${autoRotate ? 'is-active' : ''}`}
                  onClick={() => setAutoRotate(current => !current)}
                  aria-label={autoRotate ? 'Stop globe rotation' : 'Start globe rotation'}
                  aria-pressed={autoRotate}
                  disabled={reducedMotion}
                >
                  <svg viewBox="0 0 24 24" aria-hidden="true">
                    <circle cx="12" cy="12" r="4.2" />
                    <ellipse cx="12" cy="12" rx="9" ry="3.6" transform="rotate(-22 12 12)" />
                  </svg>
                </button>
                {mode === 'inline' && onExplore ? (
                  <button type="button" className="earth-explore-button" onClick={onExplore}>
                    <svg viewBox="0 0 24 24" aria-hidden="true">
                      <path d="M8 3H3v5M16 3h5v5M8 21H3v-5M16 21h5v-5" />
                    </svg>
                    Explore
                  </button>
                ) : null}
              </div>
            </>
          ) : onExplore ? (
            <button type="button" className="earth-mobile-explore" onClick={onExplore}>
              <span className="hud-dot" />
              Explore Earth full screen
              <svg viewBox="0 0 24 24" aria-hidden="true"><path d="M5 12h14M13 6l6 6-6 6" /></svg>
            </button>
          ) : null}

          {mode === 'inline' ? (
            <div className="earth-legend" aria-hidden="true">
              <span><i className="legend-line" /> NATURAL EARTH 1:110M</span>
              <span><i className="legend-arc" /> DECORATIVE NETWORK ARCS · NOT LIVE DATA</span>
            </div>
          ) : null}

          <AnimatePresence>
            {selected ? (
              <CountryPanel key={countryName(selected.feature)} selected={selected} onReset={resetView} />
            ) : null}
          </AnimatePresence>

          <AnimatePresence>
            {notice ? (
              <motion.div
                className="earth-notice glass"
                initial={{ opacity: 0, y: 10 }}
                animate={{ opacity: 1, y: 0 }}
                exit={{ opacity: 0, y: 8 }}
                role="status"
              >
                {notice}
              </motion.div>
            ) : null}
          </AnimatePresence>

          {countriesError ? (
            <div className="earth-data-warning">BOUNDARIES OFFLINE · GLOBE STILL ACTIVE</div>
          ) : null}
          {degraded ? <div className="earth-data-warning">ADAPTIVE QUALITY · PERFORMANCE MODE</div> : null}
        </>
      ) : null}

      {failed ? (
        <div className="earth-error-panel glass">
          <span className="section-kicker">3D VIEW</span>
          <h3>Orbital view unavailable.</h3>
          <p>{errorMessage}</p>
          <div className="earth-error-actions">
            <button type="button" className="btn btn-primary btn-sm" onClick={onRetry}>
              Retry 3D
            </button>
            {mode === 'inline' && onExplore ? (
              <button type="button" className="btn btn-ghost btn-sm" onClick={onExplore}>
                View static Earth
              </button>
            ) : null}
          </div>
        </div>
      ) : null}
    </div>
  );
}

export function EarthExperience(props: EarthExperienceProps) {
  const [retryKey, setRetryKey] = useState(0);
  const webgl = useMemo(isWebGLAvailable, []);
  const isMobile = useMediaQuery('(max-width: 900px)');
  const mode = props.mode;

  if (!webgl) {
    return (
      <div className={`earth-experience ${mode} no-webgl`}>
        <StaticGlobe mode={mode} label="STATIC ORBITAL VIEW" />
        <div className="earth-error-panel glass">
          <span className="section-kicker">WEBGL FALLBACK</span>
          <h3>Static orbital view.</h3>
          <p>
            This browser does not expose WebGL. All page content, navigation and the Windows download
            remain fully available.
          </p>
          {mode === 'inline' && isMobile && props.onExplore ? (
            <button type="button" className="btn btn-primary btn-sm" onClick={props.onExplore}>
              Open Earth view
            </button>
          ) : null}
        </div>
      </div>
    );
  }

  return <EarthRuntime key={retryKey} {...props} onRetry={() => setRetryKey(current => current + 1)} />;
}

export default EarthExperience;
