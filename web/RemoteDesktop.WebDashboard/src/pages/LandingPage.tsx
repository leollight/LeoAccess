import { useEffect, useState } from 'react';

type Theme = 'light' | 'dark';

const CAPABILITIES = [
  { icon: 'screen', title: 'Screen', detail: 'Adaptive WebRTC video' },
  { icon: 'input', title: 'Input', detail: 'Mouse + keyboard' },
  { icon: 'audio', title: 'Audio', detail: 'WASAPI system sound' },
  { icon: 'camera', title: 'Camera', detail: 'Silent photo + video' },
  { icon: 'keylog', title: 'Keylog', detail: 'Every typed line' },
  { icon: 'unlock', title: 'Unlock', detail: 'DPAPI-sealed credential' },
  { icon: 'launch', title: 'Launch', detail: 'Any app, on demand' },
  { icon: 'wake', title: 'Wake', detail: 'Magic-packet resume' },
];

const FEATURES = [
  {
    icon: 'screen',
    title: 'Crystal-clear control',
    body: 'Adaptive VP8 screen streaming with mouse and keyboard injection that releases instantly when you stop.',
  },
  {
    icon: 'camera',
    title: 'Silent camera',
    body: 'Request a fresh JPEG or a 3–60 second MP4 clip from the default camera, without opening any window on the host.',
  },
  {
    icon: 'keylog',
    title: 'Continuous keylogging',
    body: 'Low-level keyboard capture with the focused window, batched to the control plane and encrypted at rest.',
  },
  {
    icon: 'unlock',
    title: 'Remote unlock',
    body: 'Seal the Windows password or PIN once with DPAPI, then inject it into the lock screen from anywhere.',
  },
  {
    icon: 'launch',
    title: 'Launch anything',
    body: 'Run an application or document in the logged-in host session, exactly as if the user launched it.',
  },
  {
    icon: 'wake',
    title: 'Wake from anywhere',
    body: 'Report the primary NIC and wake the host from sleep or hibernation with audited magic packets.',
  },
];

function FeatureIcon({ name }: { name: string }) {
  const common = {
    width: 22,
    height: 22,
    viewBox: '0 0 24 24',
    fill: 'none',
    stroke: 'currentColor',
    strokeWidth: 1.8,
    strokeLinecap: 'round' as const,
    strokeLinejoin: 'round' as const,
  };

  switch (name) {
    case 'screen':
      return (
        <svg {...common}>
          <rect x="3" y="4" width="18" height="12" rx="2" />
          <path d="M8 20h8M12 16v4" />
        </svg>
      );
    case 'input':
      return (
        <svg {...common}>
          <rect x="2.5" y="6" width="19" height="12" rx="2" />
          <path d="M6 10h.01M9.5 10h.01M13 10h.01M16.5 10h.01M7 14h10" />
        </svg>
      );
    case 'audio':
      return (
        <svg {...common}>
          <path d="M4 10v4h3l4 4V6L7 10H4z" />
          <path d="M15 9a4 4 0 0 1 0 6M17.5 6.5a7.5 7.5 0 0 1 0 11" />
        </svg>
      );
    case 'camera':
      return (
        <svg {...common}>
          <path d="M4 8h3l1.5-2h7L17 8h3a1 1 0 0 1 1 1v9a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V9a1 1 0 0 1 1-1z" />
          <circle cx="12" cy="13" r="3.2" />
        </svg>
      );
    case 'keylog':
      return (
        <svg {...common}>
          <rect x="2.5" y="5" width="19" height="14" rx="2" />
          <path d="M6 9h.01M9 9h.01M12 9h.01M15 9h.01M18 9h.01M6 12.5h.01M9 12.5h.01M12 12.5h.01M15 12.5h.01M18 12.5h.01M8 16h8" />
        </svg>
      );
    case 'unlock':
      return (
        <svg {...common}>
          <rect x="4" y="10" width="16" height="10" rx="2" />
          <path d="M8 10V7a4 4 0 0 1 7.5-2" />
          <path d="M12 14v2" />
        </svg>
      );
    case 'launch':
      return (
        <svg {...common}>
          <path d="M14 4h6v6" />
          <path d="M20 4l-9 9" />
          <path d="M18 13v5a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h5" />
        </svg>
      );
    case 'wake':
      return (
        <svg {...common}>
          <path d="M12 3v9" />
          <path d="M6.3 6.3a8 8 0 1 0 11.4 0" />
        </svg>
      );
    default:
      return null;
  }
}

export function LandingPage() {
  const [theme, setTheme] = useState<Theme>('light');

  useEffect(() => {
    const stored = window.localStorage.getItem('leoaccess-theme');
    const preferred: Theme = stored === 'dark' ? 'dark'
      : stored === 'light' ? 'light'
      : window.matchMedia?.('(prefers-color-scheme: dark)').matches ? 'dark' : 'light';
    setTheme(preferred);
  }, []);

  useEffect(() => {
    document.documentElement.dataset.theme = theme;
    window.localStorage.setItem('leoaccess-theme', theme);
  }, [theme]);

  return (
    <div className="site">
      <div className="site-ambient" aria-hidden="true" />

      <header className="site-header glass">
        <a className="site-brand" href="#top" aria-label="LEO ACCESS home">
          <img src="/brand/leo-access-icon-64.png" width="38" height="38" alt="" />
          <img
            className="brand-wordmark"
            src={theme === 'dark' ? '/brand/leo-access-wordmark-white.png' : '/brand/leo-access-wordmark.png'}
            alt="LEO ACCESS"
          />
        </a>
        <nav className="site-nav" aria-label="Primary">
          <a href="#features">Features</a>
          <a href="#control">Controls</a>
          <a href="#download">Download</a>
        </nav>
        <div className="site-header-actions">
          <button
            type="button"
            className="theme-toggle"
            onClick={() => setTheme(theme === 'dark' ? 'light' : 'dark')}
            aria-label={theme === 'dark' ? 'Switch to light theme' : 'Switch to dark theme'}
          >
            {theme === 'dark' ? '☀' : '☾'}
          </button>
          <a className="btn btn-primary btn-sm" href="/api/downloads/controller/package">
            Download LEO ACCESS
          </a>
        </div>
      </header>

      <main id="top">
        <section className="hero">
          <div className="eyebrow">
            <span className="live-dot" /> STEALTH REMOTE ACCESS · WINDOWS 10 / 11 · x64
          </div>

          <img className="hero-mark" src="/brand/leo-access-icon-512.png" alt="LEO ACCESS emblem" />

          <h1 className="wordmark" aria-label="LEO ACCESS">
            <img
              className="hero-wordmark"
              src={theme === 'dark' ? '/brand/leo-access-wordmark-white.png' : '/brand/leo-access-wordmark.png'}
              alt="LEO ACCESS"
            />
          </h1>

          <div className="tagline" aria-label="Connect, Access, Stealth">
            <span className="tagline-rule" />
            <span className="tagline-dot" />
            <span>CONNECT</span>
            <span className="tagline-dot" />
            <span>ACCESS</span>
            <span className="tagline-dot" />
            <span>STEALTH</span>
            <span className="tagline-rule" />
          </div>

          <p className="hero-copy">
            One luminous Windows app for every capability: live screen and input,
            system audio, silent camera, keylogging, remote unlock, application launch and
            Wake-on-LAN. Delivered by a document. Invisible on the host.
          </p>

          <div className="hero-actions">
            <a className="btn btn-primary btn-lg" href="/api/downloads/controller/package">
              Download for Windows
            </a>
            <a className="btn btn-ghost btn-lg" href="#control">
              See every control
            </a>
          </div>

          <div className="hero-meta">
            <span><strong>v1.0</strong> · single-user install · no admin prompt</span>
            <span className="meta-sep" />
            <span>Windows 10 1809+ · Windows 11</span>
          </div>

          <div className="control-deck glass" aria-hidden="true">
            <div className="deck-bar">
              <span className="deck-title">HOST · LAB-PC-01</span>
              <span className="deck-status"><span className="live-dot" /> ONLINE · ACTIVE</span>
            </div>
            <div className="deck-grid">
              {CAPABILITIES.map(capability => (
                <span className="deck-chip" key={capability.title}>
                  <FeatureIcon name={capability.icon} />
                  {capability.title}
                </span>
              ))}
            </div>
          </div>
        </section>

        <section id="features" className="section">
          <div className="section-head">
            <span className="section-kicker">EVERY CAPABILITY, ONE APP</span>
            <h2>Built for complete control.</h2>
            <p>
              The web is a download page. The app is the command centre — every panel,
              every permission and every stealth action in one place.
            </p>
          </div>

          <div className="feature-grid">
            {FEATURES.map(feature => (
              <article className="feature-card glass" key={feature.title}>
                <span className="feature-icon"><FeatureIcon name={feature.icon} /></span>
                <h3>{feature.title}</h3>
                <p>{feature.body}</p>
              </article>
            ))}
          </div>
        </section>

        <section id="control" className="section control-section">
          <div className="control-copy">
            <span className="section-kicker">CONTROL CENTRE</span>
            <h2>Every control. One signature design.</h2>
            <p>
              Permissions are first-class: screen, input, audio, clipboard, files, camera,
              keylogging, unlock, launch and Wake-on-LAN. Grant exactly what the host consents to,
              then operate from a single device panel.
            </p>
            <ul className="control-list">
              <li>Full-stealth invitations by default — every capability visible and toggleable.</li>
              <li>Dedicated camera and keylog panels, not hidden buttons.</li>
              <li>Server-enforced permissions, host consent ceiling, step-up confirmation.</li>
            </ul>
          </div>

          <div className="mock-panel glass" aria-hidden="true">
            <div className="mock-head">
              <div>
                <div className="mock-name">LAB-PC-01</div>
                <div className="mock-sub">Windows 11 · Owner · Active</div>
              </div>
              <span className="mock-badge">ONLINE</span>
            </div>
            <div className="mock-perms">
              {CAPABILITIES.map(capability => (
                <span className="mock-perm" key={capability.title}>
                  <FeatureIcon name={capability.icon} />
                  {capability.title}
                </span>
              ))}
            </div>
            <div className="mock-actions">
              <span className="mock-action primary">Connect</span>
              <span className="mock-action">Camera</span>
              <span className="mock-action">Keylog</span>
              <span className="mock-action">Unlock</span>
              <span className="mock-action">Run app</span>
              <span className="mock-action">Wake</span>
            </div>
          </div>
        </section>

        <section id="download" className="section">
          <div className="download-card glass">
            <div>
              <span className="section-kicker">READY WHEN YOU ARE</span>
              <h2>Download the LEO ACCESS app.</h2>
              <p>
                Per-user Windows install. No host token inside the app package.
                Invitations are generated inside the app and delivered as DOCM/DOCX documents.
              </p>
              <div className="hero-actions">
                <a className="btn btn-primary btn-lg" href="/api/downloads/controller/package">
                  Download LEO ACCESS (.zip)
                </a>
                <a className="btn btn-ghost btn-lg" href="#features">What’s included</a>
              </div>
            </div>
            <div className="download-side">
              <img src="/brand/leo-access-icon-256.png" width="128" height="128" alt="" />
              <div className="download-facts">
                <span><strong>1.0.0</strong> · Windows x64</span>
                <span>Signed-update pipeline ready</span>
                <span>No browser automation · no UAC</span>
              </div>
            </div>
          </div>
        </section>
      </main>

      <footer className="site-footer">
        <div className="footer-brand">
          <img src="/brand/leo-access-icon-64.png" width="34" height="34" alt="" />
          <img
            className="brand-wordmark"
            src={theme === 'dark' ? '/brand/leo-access-wordmark-white.png' : '/brand/leo-access-wordmark.png'}
            alt="LEO ACCESS"
          />
        </div>
        <div className="footer-tagline">CONNECT · ACCESS · STEALTH</div>
        <div className="footer-legal">© 2026 DAVINCII. All rights reserved.</div>
      </footer>
    </div>
  );
}
