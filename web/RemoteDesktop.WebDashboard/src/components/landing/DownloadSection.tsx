import { DOWNLOAD_URL } from './content';

export function DownloadSection() {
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
            Per-user Windows install. No host token inside the app package. Invitations are
            generated inside the app and delivered as DOCM/DOCX documents.
          </p>
          <div className="hero-actions">
            <a className="btn btn-primary btn-lg" href={DOWNLOAD_URL}>
              <span>Download LEO ACCESS (.zip)</span>
              <span className="btn-arrow" aria-hidden="true">↓</span>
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
            <img src="/brand/leo-access-icon-256.png" width="128" height="128" alt="" />
          </div>
          <div className="download-facts">
            <span><strong>1.0.0</strong> · Windows x64</span>
            <span>Signed-update pipeline ready</span>
            <span>No browser automation · no UAC</span>
          </div>
          <span className="download-side-label">LEO ACCESS / CONTROLLER</span>
        </div>
      </div>
    </section>
  );
}
