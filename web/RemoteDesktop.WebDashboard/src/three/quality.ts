export type QualityTier = 'high' | 'medium' | 'low';

export interface QualityProfile {
  tier: QualityTier;
  hdTextures: boolean;
  dpr: [number, number];
  earthSegments: number;
  cloudSegments: number;
  stars: number;
  arcs: number;
  effects: 'full' | 'bloom' | 'none';
  shadows: boolean;
  logoDetail: number;
}

export interface QualityEnvironment {
  mobile: boolean;
  cores: number;
  memory: number;
  width: number;
  reducedMotion: boolean;
  search: string;
}

export interface BrowserFlags {
  no3d: boolean;
  motionOff: boolean;
  forcedQuality: QualityTier | null;
}

export function readBrowserFlags(search = ''): BrowserFlags {
  const params = new URLSearchParams(search);
  const quality = params.get('quality');
  const forcedQuality: QualityTier | null =
    quality === 'high' || quality === 'medium' || quality === 'low' ? quality : null;

  return {
    no3d: params.get('no3d') === '1' || params.get('no3d') === 'true',
    motionOff: params.get('motion') === 'off',
    forcedQuality
  };
}

export function detectQualityEnvironment(search = ''): QualityEnvironment {
  if (typeof window === 'undefined') {
    return { mobile: false, cores: 8, memory: 8, width: 1440, reducedMotion: false, search };
  }

  const nav = navigator as Navigator & { deviceMemory?: number };
  const coarse = window.matchMedia?.('(pointer: coarse)').matches ?? false;

  return {
    mobile: coarse || window.innerWidth < 820,
    cores: nav.hardwareConcurrency || 4,
    memory: nav.deviceMemory || 8,
    width: window.innerWidth,
    reducedMotion: window.matchMedia?.('(prefers-reduced-motion: reduce)').matches ?? false,
    search
  };
}

export function resolveQuality(env: QualityEnvironment, forced: QualityTier | null = null): QualityProfile {
  const tier: QualityTier =
    forced ??
    (env.reducedMotion || env.mobile || env.cores < 4 || env.width < 720
      ? 'low'
      : env.cores >= 8 && env.memory >= 8 && env.width >= 1180
        ? 'high'
        : 'medium');

  switch (tier) {
    case 'high':
      return {
        tier,
        hdTextures: true,
        dpr: [1, 1.75],
        earthSegments: 128,
        cloudSegments: 64,
        stars: 3000,
        arcs: 12,
        effects: 'full',
        shadows: true,
        logoDetail: 1
      };
    case 'medium':
      return {
        tier,
        hdTextures: true,
        dpr: [1, 1.4],
        earthSegments: 96,
        cloudSegments: 48,
        stars: 1800,
        arcs: 8,
        effects: 'bloom',
        shadows: false,
        logoDetail: 0.8
      };
    default:
      return {
        tier,
        hdTextures: false,
        dpr: [1, 1.15],
        earthSegments: 64,
        cloudSegments: 32,
        stars: 900,
        arcs: 5,
        effects: 'none',
        shadows: false,
        logoDetail: 0.6
      };
  }
}

export function isWebGLAvailable(): boolean {
  if (typeof window === 'undefined' || typeof document === 'undefined') return false;

  try {
    const canvas = document.createElement('canvas');
    const gl =
      canvas.getContext('webgl2', { failIfMajorPerformanceCaveat: false }) ||
      canvas.getContext('webgl', { failIfMajorPerformanceCaveat: false });

    if (!gl) return false;

    const extension = (gl as WebGLRenderingContext).getExtension('WEBGL_lose_context');
    extension?.loseContext();
    return true;
  } catch {
    return false;
  }
}
