import { useEffect, useState } from 'react';
import { DOWNLOAD_URL } from './content';

interface ReleaseInfo {
  version?: string;
  releaseNotes?: string;
}

export function DownloadSection() {
  const [release, setRelease] = useState<ReleaseInfo | null>(null);

  useEffect(() => {
    let active = true;
    fetch('/api/downloads/controller/manifest', { cache: 'no-cache' })
      .then(response => (response.ok ? response.json() : null))
      .then(data => {
        if (active && data?.version) {
          setRelease(data);
          return;
        }
        return fetch('/api/updates/latest', { cache: 'no-cache' })
          .then(res => (res.ok ? res.json() : null))
          .then(fallback => { if (active) setRelease(fallback); });
      })
      .catch(() => { if (active) setRelease(null); });
    return () => { active = false; };
  }, []);

  const version = release?.version ?? 'Latest';
  const releaseNotes = release?.releaseNotes?.trim();
  return (
    <section id="download" className="section download-section" aria-labelledby="download-title">
      <div className="download-card glass" data-reveal>
        <div className="download-copy">
          <span className="section-kicker">
            <span className="kicker-line" />
            READY WHEN YOU ARE / 03
          </span>
          <h2 id="download-title">Download the LEO ACCESS app.</h2>
          <p>
            Per-user Windows install. Invitations are generated inside the app and delivered as
            PDF/DOC/DOCX or DOCM documents.
          </p>
          <div className="hero-actions">
            <a className="btn btn-primary btn-lg" href={DOWNLOAD_URL}>
              <span>DOWNLOAD</span>
              <span className="btn-arrow" aria-hidden="true">
                <svg viewBox="0 0 24 24">
                  <path d="M12 4v15M6 13l6 6 6-6" />
                </svg>
              </span>
            </a>
            <a className="btn btn-ghost btn-lg" href="#features">What&apos;s included</a>
          </div>
          <div className="download-hashline" aria-hidden="true">
            <span>CONTROLLER PACKAGE</span>
            <span className="hashline" />
            <span>WINDOWS X64</span>
          </div>
        </div>

        <div className="download-side">
          <div className="download-icon-wrap">
            <div className="download-icon-glow" aria-hidden="true" />
            <img src="/brand/leo-access-icon-256.png?v=legacy-20261227" width="128" height="128" alt="" />
          </div>
          <div className="download-facts">
            <span><strong>{version}</strong> · Windows x64</span>
            <span title={releaseNotes ?? undefined}>Verified update feed</span>
            <span>No browser automation · no UAC</span>
          </div>
          <span className="download-side-label">LEO ACCESS / CONTROLLER</span>
        </div>
      </div>
    </section>
  );
}
