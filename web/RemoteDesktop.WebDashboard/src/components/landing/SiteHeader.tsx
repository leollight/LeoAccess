import { AnimatePresence, motion } from 'framer-motion';
import { useState } from 'react';
import type { Theme } from '../../hooks/useTheme';
import { DOWNLOAD_URL } from './content';

interface SiteHeaderProps {
  theme: Theme;
  onToggleTheme: () => void;
}

const NAV_LINKS = [
  { href: '#network', label: 'Network' },
  { href: '#features', label: 'Features' },
  { href: '#control', label: 'Controls' },
  { href: '#download', label: 'Download' }
];

function SunIcon() {
  return (
    <svg viewBox="0 0 24 24" aria-hidden="true">
      <circle cx="12" cy="12" r="4" />
      <path d="M12 2v2M12 20v2M4.93 4.93l1.42 1.42M17.66 17.66l1.41 1.41M2 12h2M20 12h2M4.93 19.07l1.42-1.42M17.66 6.34l1.41-1.41" />
    </svg>
  );
}

function MoonIcon() {
  return (
    <svg viewBox="0 0 24 24" aria-hidden="true">
      <path d="M20 15.2A8.5 8.5 0 0 1 8.8 4 8.5 8.5 0 1 0 20 15.2z" />
    </svg>
  );
}

export function SiteHeader({ theme, onToggleTheme }: SiteHeaderProps) {
  const [menuOpen, setMenuOpen] = useState(false);
  const closeMenu = () => setMenuOpen(false);
  const wordmark = '/brand/leo-access-wordmark.png';

  return (
    <header className="site-header">
      <a className="site-brand" href="#top" aria-label="LEO ACCESS home">
        <img src="/brand/leo-access-icon-64.png?v=legacy-20261227" width="40" height="40" alt="" />
        <img className="brand-wordmark" src={wordmark} alt="LEO ACCESS" />
      </a>

      <nav className="site-nav" aria-label="Primary">
        {NAV_LINKS.map(link => (
          <a key={link.href} href={link.href}>
            {link.label}
          </a>
        ))}
      </nav>

      <div className="site-header-actions">
        <span className="header-status" aria-hidden="true">
          <span className="live-dot" />
          SYSTEM ONLINE
        </span>
        <button
          type="button"
          className="theme-toggle"
          onClick={onToggleTheme}
          aria-label={theme === 'dark' ? 'Switch to light theme' : 'Switch to dark theme'}
          title={theme === 'dark' ? 'Switch to light theme' : 'Switch to dark theme'}
        >
          {theme === 'dark' ? <SunIcon /> : <MoonIcon />}
        </button>
        <a className="btn btn-primary btn-sm header-download" href={DOWNLOAD_URL}>
          Download
        </a>
        <button
          type="button"
          className={`menu-toggle ${menuOpen ? 'is-open' : ''}`}
          onClick={() => setMenuOpen(open => !open)}
          aria-label={menuOpen ? 'Close navigation menu' : 'Open navigation menu'}
          aria-expanded={menuOpen}
          aria-controls="mobile-navigation"
        >
          <span />
          <span />
        </button>
      </div>

      <AnimatePresence>
        {menuOpen ? (
          <motion.nav
            id="mobile-navigation"
            className="mobile-nav glass"
            aria-label="Mobile navigation"
            initial={{ opacity: 0, y: -10 }}
            animate={{ opacity: 1, y: 0 }}
            exit={{ opacity: 0, y: -8 }}
            transition={{ duration: 0.22, ease: [0.22, 1, 0.36, 1] }}
          >
            {NAV_LINKS.map(link => (
              <a key={link.href} href={link.href} onClick={closeMenu}>
                {link.label}
                <span aria-hidden="true">↗</span>
              </a>
            ))}
            <a className="btn btn-primary btn-sm" href={DOWNLOAD_URL} onClick={closeMenu}>
              Download LEO ACCESS
            </a>
          </motion.nav>
        ) : null}
      </AnimatePresence>
    </header>
  );
}
