import { useEffect, useState } from 'react';
import type { Theme } from '../hooks/useTheme';
import type { QualityProfile } from './quality';
import { HeroBrandStage } from './HeroBrandStage';
import {
  LOGO_ASSET_URL,
  processLogoAsset,
  type ProcessedLogoBundle,
} from './logoProcessor';

export interface HeroBrandSceneProps {
  quality: QualityProfile;
  reducedMotion: boolean;
  theme: Theme;
  onReady?: () => void;
  onError?: () => void;
}

let cachedBundlePromise: Promise<ProcessedLogoBundle> | null = null;

function loadLogoBundle(): Promise<ProcessedLogoBundle> {
  if (!cachedBundlePromise) {
    cachedBundlePromise = processLogoAsset(LOGO_ASSET_URL).catch((err) => {
      cachedBundlePromise = null;
      throw err;
    });
  }
  return cachedBundlePromise;
}

export function HeroBrandScene({
  reducedMotion,
  theme,
  onReady,
  onError,
}: HeroBrandSceneProps) {
  const [bundle, setBundle] = useState<ProcessedLogoBundle | null>(null);

  useEffect(() => {
    let active = true;
    loadLogoBundle()
      .then((result) => {
        if (active) setBundle(result);
      })
      .catch(() => {
        if (active) onError?.();
      });

    return () => {
      active = false;
    };
  }, [onError]);

  if (!bundle) {
    return null;
  }

  return (
    <HeroBrandStage
      bundle={bundle}
      theme={theme}
      mode="full"
      backFinish="double-sided"
      reducedMotion={reducedMotion}
      onReady={onReady}
      onError={onError}
    />
  );
}

export default HeroBrandScene;
