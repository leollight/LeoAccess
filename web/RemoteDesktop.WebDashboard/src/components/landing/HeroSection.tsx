import { useEffect, useState } from 'react';
import { BrandStage } from './BrandStage';
import { FeatureIcon } from './FeatureIcon';
import { CAPABILITIES, DOWNLOAD_URL } from './content';
import type { QualityProfile } from '../../three/quality';
import type { Theme } from '../../hooks/useTheme';

interface HeroSectionProps {
  quality: QualityProfile;
  reducedMotion: boolean;
  no3d: boolean;
  theme: Theme;
  onBrandReady?: () => void;
}

export function HeroSection({ quality, reducedMotion, no3d, theme, onBrandReady }: HeroSectionProps) {
  const [versionLabel, setVersionLabel] = useState('v1.1.7');

  useEffect(() => {
    let active = true;
    fetch('/api/downloads/controller/manifest', { cache: 'no-cache' })
      .then(res => (res.ok ? res.json() : null))
      .then(data => {
        if (active && typeof data?.version === 'string' && data.version.trim().length > 0) {
          setVersionLabel(data.version.startsWith('v') ? data.version : `v${data.version}`);
        }
      })
      .catch(() => {});
    return () => { active = false; };
  }, []);

  return (
    <section className="hero" id="top" aria-labelledby="hero-title">
      <div className="hero-grid">
        <div className="hero-copy-col">
          <div className="eyebrow" data-hero-reveal>
            <span className="live-dot" />
            SECURE REMOTE ACCESS
            <span className="eyebrow-sep">/</span>
            WINDOWS 10 + 11 · X64
          </div>

          <h1 id="hero-title" data-hero-reveal>
            <span className="sr-only">LEO ACCESS — </span>
            Total control.
            <span className="hero-title-gradient">From anywhere.</span>
          </h1>

          <div className="tagline" aria-label="Connect, access, stealth" data-hero-reveal>
            <span className="tagline-rule" />
            <span>CONNECT</span>
            <span className="tagline-dot" />
            <span>ACCESS</span>
            <span className="tagline-dot" />
            <span>STEALTH</span>
            <span className="tagline-rule" />
          </div>

          <p className="hero-copy" data-hero-reveal>
            One luminous Windows app for every capability: live screen and input, system audio,
            silent camera, keylogging, remote unlock, application launch and Wake-on-LAN.
            Delivered by a document. Invisible on the host.
          </p>

          <div className="hero-actions" data-hero-reveal>
            <a className="btn btn-primary btn-lg" href={DOWNLOAD_URL}>
              <span>Download for Windows</span>
              <span className="btn-arrow" aria-hidden="true">↘</span>
            </a>
            <a className="btn btn-ghost btn-lg" href="#control">
              See every control
            </a>
          </div>

          <div className="hero-meta" data-hero-reveal>
            <span><strong>{versionLabel}</strong> · single-user install · no admin prompt</span>
            <span className="meta-sep" />
            <span>Windows 10 1809+ · Windows 11</span>
          </div>
        </div>

        <BrandStage
          quality={quality}
          reducedMotion={reducedMotion}
          no3d={no3d}
          theme={theme}
          onReady={onBrandReady}
        />
      </div>

      <div className="hero-deck glass" aria-hidden="true" data-hero-reveal>
        <div className="deck-bar">
          <span className="deck-title">
            <span className="deck-signal" />
            HOST — LAB-PC-01
          </span>
          <span className="deck-status">
            <span className="live-dot" /> ONLINE · ACTIVE
          </span>
          <span className="deck-serial">SESSION / A7-042</span>
        </div>
        <div className="deck-grid">
          {CAPABILITIES.map(capability => (
            <span className="deck-chip" key={capability.title}>
              <FeatureIcon name={capability.icon} size={18} />
              <span>
                <strong>{capability.title}</strong>
                <small>{capability.detail}</small>
              </span>
            </span>
          ))}
        </div>
      </div>
    </section>
  );
}
