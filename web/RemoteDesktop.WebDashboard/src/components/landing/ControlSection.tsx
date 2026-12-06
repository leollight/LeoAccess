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
          Controls are first-class: screen, input, audio, clipboard, files, camera,
          keylogging, unlock, launch and Wake-on-LAN. Operate from a single device panel.
        </p>
        <ul className="control-list">
          <li>Full Access with every capability by Default</li>
          <li>Dedicated Camera, Audio and Keylog Panels</li>
        </ul>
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
