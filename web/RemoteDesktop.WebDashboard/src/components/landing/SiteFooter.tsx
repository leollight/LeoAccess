import { DOWNLOAD_URL } from './content';

export function SiteFooter() {
  return (
    <footer className="site-footer">
      <div className="footer-grid">
        <div className="footer-brand-block">
          <div className="footer-brand">
            <img src="/brand/leo-access-icon-64.png" width="34" height="34" alt="" />
            <img className="brand-wordmark" src="/brand/leo-access-wordmark.png" alt="LEO ACCESS" />
          </div>
          <p>Connect. Access. Control. A single luminous Windows controller for every remote capability.</p>
          <div className="footer-tagline">CONNECT <span>·</span> ACCESS <span>·</span> STEALTH</div>
        </div>

        <div className="footer-links">
          <div>
            <span className="footer-heading">EXPLORE</span>
            <a href="#network">Global network</a>
            <a href="#features">Features</a>
            <a href="#control">Controls</a>
            <a href="#download">Download</a>
          </div>
          <div>
            <span className="footer-heading">RESOURCES</span>
            <a href={DOWNLOAD_URL}>Controller package</a>
            <a href="https://visibleearth.nasa.gov/collection/1484/blue-marble" target="_blank" rel="noreferrer">
              NASA Blue Marble
            </a>
            <a href="https://www.naturalearthdata.com/" target="_blank" rel="noreferrer">
              Natural Earth
            </a>
            <a href="/earth/README.md" target="_blank" rel="noreferrer">
              Asset attribution
            </a>
          </div>
        </div>
      </div>

      <div className="footer-bottom">
        <span>© 2026 DAVINCII. All rights reserved.</span>
        <span className="footer-legal-links">
          <span>NASA imagery · Natural Earth boundaries</span>
          <span className="footer-dot" />
          <span>Illustrative network arcs are not live telemetry</span>
        </span>
      </div>
    </footer>
  );
}
