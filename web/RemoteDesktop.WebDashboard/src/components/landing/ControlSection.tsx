import { FeatureIcon } from './FeatureIcon';
import { CAPABILITIES } from './content';

export function ControlSection() {
  return (
    <section id="control" className="section control-section" aria-labelledby="control-title">
      <div className="control-copy" data-reveal>
        <span className="section-kicker">
          <span className="kicker-line" />
          CONTROL CENTRE / 02
        </span>
        <h2 id="control-title">Every control. One signature design.</h2>
        <p>
          Permissions are first-class: screen, input, audio, clipboard, files, camera,
          keylogging, unlock, launch and Wake-on-LAN. Grant exactly what the host consents to,
          then operate from a single device panel.
        </p>
        <ul className="control-list">
          <li>Full Access invitations by default — every capability visible and toggleable.</li>
          <li>Dedicated camera and keylog panels, not hidden buttons.</li>
          <li>Server-enforced permissions, host consent ceiling, step-up confirmation.</li>
        </ul>
        <div className="control-signature" aria-hidden="true">
          <span>01</span>
          <span className="signature-line" />
          <span>PERMISSION-FIRST CONTROL</span>
        </div>
      </div>

      <div className="mock-panel glass" aria-hidden="true" data-reveal>
        <div className="mock-glow" />
        <div className="mock-head">
          <div>
            <div className="mock-name">LAB-PC-01</div>
            <div className="mock-sub">Windows 11 · Owner · Active</div>
          </div>
          <span className="mock-badge"><span className="live-dot" /> ONLINE</span>
        </div>
        <div className="mock-perms">
          {CAPABILITIES.map(capability => (
            <span className="mock-perm" key={capability.title}>
              <FeatureIcon name={capability.icon} size={17} />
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
        <div className="mock-foot">
          <span>SESSION / A7-042</span>
          <span>ENCRYPTED · 256-BIT</span>
        </div>
      </div>
    </section>
  );
}
