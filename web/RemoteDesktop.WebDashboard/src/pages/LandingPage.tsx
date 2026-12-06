import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useTheme } from '../hooks/useTheme';
import { useReducedMotion } from '../hooks/useEnvironment';
import { useLandingAnimations } from '../hooks/useLandingAnimations';
import {
  detectQualityEnvironment,
  readBrowserFlags,
  resolveQuality
} from '../three/quality';
import { SiteHeader } from '../components/landing/SiteHeader';
import { HeroSection } from '../components/landing/HeroSection';
import { NetworkSection } from '../components/landing/NetworkSection';
import { FeaturesSection } from '../components/landing/FeaturesSection';
import { ControlSection } from '../components/landing/ControlSection';
import { DownloadSection } from '../components/landing/DownloadSection';
import { SiteFooter } from '../components/landing/SiteFooter';
import { ExploreEarthOverlay } from '../components/landing/ExploreEarthOverlay';
import { Preloader } from '../components/landing/Preloader';

const BOOT_KEY = 'leoaccess-booted-v2';

export function LandingPage() {
  const { theme, toggleTheme } = useTheme();
  const rootRef = useRef<HTMLDivElement>(null);
  const systemReducedMotion = useReducedMotion();
  const search = useMemo(() => (typeof window === 'undefined' ? '' : window.location.search), []);
  const flags = useMemo(() => readBrowserFlags(search), [search]);
  const reducedMotion = systemReducedMotion || flags.motionOff;

  const quality = useMemo(() => {
    const environment = detectQualityEnvironment(search);
    return resolveQuality({ ...environment, reducedMotion }, flags.forcedQuality);
  }, [flags.forcedQuality, reducedMotion, search]);

  const [preloaderVisible, setPreloaderVisible] = useState(() => {
    try {
      return window.sessionStorage.getItem(BOOT_KEY) !== '1';
    } catch {
      return true;
    }
  });
  const [exploreOpen, setExploreOpen] = useState(false);

  useLandingAnimations(rootRef, reducedMotion);

  const hidePreloader = useCallback(() => {
    setPreloaderVisible(false);
    try {
      window.sessionStorage.setItem(BOOT_KEY, '1');
    } catch {
      // Storage can be unavailable; the page remains fully usable.
    }
  }, []);

  useEffect(() => {
    if (!preloaderVisible) return;
    const timeout = window.setTimeout(hidePreloader, reducedMotion ? 500 : 1900);
    return () => window.clearTimeout(timeout);
  }, [hidePreloader, preloaderVisible, reducedMotion]);

  const openExplore = useCallback(() => setExploreOpen(true), []);
  const closeExplore = useCallback(() => setExploreOpen(false), []);

  return (
    <div className={`site ${flags.motionOff ? 'motion-off' : ''}`} ref={rootRef}>
      <a className="skip-link" href="#main">Skip to content</a>
      <div className="site-backdrop" aria-hidden="true">
        <span className="backdrop-orb backdrop-orb-a" />
        <span className="backdrop-orb backdrop-orb-b" />
        <span className="backdrop-grid" />
      </div>

      <Preloader visible={preloaderVisible} />
      <SiteHeader theme={theme} onToggleTheme={toggleTheme} />

      <main id="main">
        <HeroSection
          quality={quality}
          reducedMotion={reducedMotion}
          no3d={flags.no3d}
          theme={theme}
          onBrandReady={hidePreloader}
        />
        <NetworkSection
          quality={quality}
          reducedMotion={reducedMotion}
          no3d={flags.no3d}
          theme={theme}
          suspended={exploreOpen}
          onExplore={openExplore}
        />
        <FeaturesSection />
        <ControlSection />
        <DownloadSection />
      </main>

      <SiteFooter />

      <ExploreEarthOverlay
        open={exploreOpen}
        quality={quality}
        reducedMotion={reducedMotion}
        no3d={flags.no3d}
        theme={theme}
        onClose={closeExplore}
      />
    </div>
  );
}
