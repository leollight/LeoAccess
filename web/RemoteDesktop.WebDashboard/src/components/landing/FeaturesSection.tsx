import { FeatureIcon } from './FeatureIcon';
import { FEATURES } from './content';

export function FeaturesSection() {
  return (
    <section id="features" className="section features-section" aria-labelledby="features-title">
      <div className="section-head" data-reveal>
        <span className="section-kicker">
          <span className="kicker-line" />
          EVERY CAPABILITY, ONE APP
        </span>
        <h2 id="features-title">Built for complete control.</h2>
        <p>
          The web is a download page. The app is the command centre — every panel, every
          permission and every remote action in one place.
        </p>
      </div>

      <div className="feature-grid">
        {FEATURES.map((feature, index) => (
          <article className="feature-card glass" key={feature.title} data-reveal>
            <div className="feature-card-top">
              <span className="feature-icon"><FeatureIcon name={feature.icon} size={22} /></span>
              <span className="feature-index">{String(index + 1).padStart(2, '0')}</span>
            </div>
            <h3>{feature.title}</h3>
            <p>{feature.body}</p>
            <span className="feature-line" aria-hidden="true" />
          </article>
        ))}
      </div>

      <div className="feature-footer-note" data-reveal>
        <span className="hud-dot" />
        Server-enforced permissions · host consent ceiling · step-up confirmation
      </div>
    </section>
  );
}
