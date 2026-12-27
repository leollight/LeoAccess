interface BrandLogoProps {
  variant?: 'light' | 'dark';
  size?: 'sm' | 'md' | 'lg';
  subtitle?: string;
}

export function BrandLogo({ variant = 'light', size = 'md', subtitle }: BrandLogoProps) {
  const iconPx = size === 'lg' ? 46 : size === 'sm' ? 30 : 36;
  const subColor = variant === 'dark' ? '#94a3b8' : '#64748b';

  return (
    <div style={{ display: 'inline-flex', alignItems: 'center', gap: 11 }}>
      <img
        src="/leo-access-icon.png?v=legacy-20261227"
        width={iconPx}
        height={iconPx}
        alt="Leo Access Lion emblem"
        style={{
          flexShrink: 0,
          borderRadius: Math.round(iconPx * 0.22),
          display: 'block'
        }}
      />
      <div style={{ lineHeight: 1.15 }}>
        <img
          src="/brand/leo-access-wordmark.png"
          alt="LEO ACCESS"
          style={{
            height: iconPx * 0.62,
            width: 'auto',
            display: 'block',
            filter:
              variant === 'dark'
                ? 'drop-shadow(0 0 1px rgba(255,255,255,0.85)) drop-shadow(0 0 6px rgba(110,205,255,0.35))'
                : undefined
          }}
        />
        {subtitle && (
          <div style={{ fontSize: '0.73rem', color: subColor, fontWeight: 500, marginTop: 2 }}>
            {subtitle}
          </div>
        )}
      </div>
    </div>
  );
}
