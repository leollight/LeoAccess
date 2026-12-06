import { AnimatePresence, motion } from 'framer-motion';
import { Suspense, useEffect, useRef } from 'react';
import type { QualityProfile } from '../../three/quality';
import { LazyEarthExperience } from './LazyEarth';
import { SceneBoundary } from './SceneBoundary';

interface ExploreEarthOverlayProps {
  open: boolean;
  quality: QualityProfile;
  reducedMotion: boolean;
  no3d: boolean;
  onClose: () => void;
}

function OverlayPoster({ label }: { label: string }) {
  return (
    <div className="explore-poster">
      <img src="/earth/earth-poster.webp" width="1400" height="1400" alt="" decoding="async" />
      <div className="explore-poster-label">
        <span className="hud-dot" />
        {label}
      </div>
    </div>
  );
}

export function ExploreEarthOverlay({
  open,
  quality,
  reducedMotion,
  no3d,
  onClose
}: ExploreEarthOverlayProps) {
  const closeRef = useRef<HTMLButtonElement>(null);
  const previousFocus = useRef<Element | null>(null);

  useEffect(() => {
    if (!open) return;

    previousFocus.current = document.activeElement;
    const previousOverflow = document.body.style.overflow;
    document.body.style.overflow = 'hidden';
    window.setTimeout(() => closeRef.current?.focus(), 40);

    const onKeyDown = (event: KeyboardEvent) => {
      if (event.key === 'Escape') {
        event.preventDefault();
        onClose();
      }
    };

    document.addEventListener('keydown', onKeyDown);
    return () => {
      document.body.style.overflow = previousOverflow;
      document.removeEventListener('keydown', onKeyDown);
      if (previousFocus.current instanceof HTMLElement) {
        previousFocus.current.focus();
      }
    };
  }, [onClose, open]);

  return (
    <AnimatePresence>
      {open ? (
        <motion.div
          className="explore-overlay"
          role="dialog"
          aria-modal="true"
          aria-label="Explore Earth in full screen"
          initial={{ opacity: 0 }}
          animate={{ opacity: 1 }}
          exit={{ opacity: 0 }}
          transition={{ duration: 0.3, ease: [0.22, 1, 0.36, 1] }}
        >
          <div className="explore-canvas">
            {no3d ? (
              <OverlayPoster label="STATIC ORBITAL VIEW · 3D DISABLED" />
            ) : (
              <SceneBoundary label="full-screen earth" fallback={<OverlayPoster label="STATIC ORBITAL VIEW" />}>
                <Suspense fallback={<OverlayPoster label="LOADING ORBITAL VIEW" />}>
                  <LazyEarthExperience
                    mode="overlay"
                    quality={quality}
                    reducedMotion={reducedMotion}
                  />
                </Suspense>
              </SceneBoundary>
            )}
          </div>

          <header className="explore-header">
            <div className="explore-identity">
              <img src="/brand/leo-access-icon-64.png" width="36" height="36" alt="" />
              <div>
                <span>LEO ACCESS / ORBITAL EXPLORER</span>
                <small>COUNTRY INTELLIGENCE · ILLUSTRATIVE NETWORK</small>
              </div>
            </div>
            <button ref={closeRef} type="button" className="explore-close" onClick={onClose}>
              <span>Close</span>
              <kbd>ESC</kbd>
              <svg viewBox="0 0 24 24" aria-hidden="true">
                <path d="M6 6l12 12M18 6L6 18" />
              </svg>
            </button>
          </header>

          <footer className="explore-footer" aria-hidden="true">
            <span>NASA BLUE MARBLE / BLACK MARBLE</span>
            <span>NATURAL EARTH 1:110M</span>
            <span>DRAG · PINCH · SCROLL TO ZOOM · SELECT A COUNTRY</span>
            <span>DECORATIVE ARCS · NOT LIVE DATA</span>
          </footer>
        </motion.div>
      ) : null}
    </AnimatePresence>
  );
}
