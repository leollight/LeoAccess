import { DOWNLOAD_URL } from './content';

export function SiteFooter() {
  return (
    <footer className="site-footer">
      <div className="footer-grid">
        <div className="footer-brand-block">
          <div className="footer-brand">
            <img src="/brand/leo-access-icon-64.png?v=legacy-20261227" width="34" height="34" alt="" />
            <img className="brand-wordmark" src="/brand/leo-access-wordmark.png" alt="LEO ACCESS" />
          </div>
          <p>Connect. Access. Stealth. A single luminous Windows controller for every remote capability.</p>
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
            <a href="/earth/README.md" target="_blank" rel="noreferrer">
              Asset attribution
            </a>
          </div>
        </div>
      </div>

      <div className="footer-bottom">
        <span>© 2026 DAVINCII. All rights reserved.</span>
      </div>
    </footer>
  );
}
