import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import { readBrowserFlags, resolveQuality, type QualityEnvironment } from '../src/three/quality.ts';

const desktop: QualityEnvironment = {
  mobile: false,
  cores: 12,
  memory: 16,
  width: 1440,
  reducedMotion: false,
  search: ''
};

describe('quality utilities', () => {
  it('selects high quality on capable desktop devices', () => {
    const result = resolveQuality(desktop);
    assert.equal(result.tier, 'high');
    assert.equal(result.hdTextures, true);
    assert.equal(result.effects, 'full');
  });

  it('uses the mobile texture set and no heavy effects on low tier', () => {
    const result = resolveQuality({
      ...desktop,
      mobile: true,
      cores: 4,
      memory: 4,
      width: 390
    });
    assert.equal(result.tier, 'low');
    assert.equal(result.hdTextures, false);
    assert.equal(result.effects, 'none');
    assert.deepEqual(result.dpr, [1, 1.15]);
  });

  it('honours a forced quality flag', () => {
    assert.equal(resolveQuality(desktop, 'low').tier, 'low');
    assert.equal(resolveQuality({ ...desktop, mobile: true }, 'high').tier, 'high');
  });

  it('parses QA flags', () => {
    assert.deepEqual(readBrowserFlags('?no3d=1&quality=low&motion=off'), {
      no3d: true,
      motionOff: true,
      forcedQuality: 'low'
    });
    assert.deepEqual(readBrowserFlags(''), {
      no3d: false,
      motionOff: false,
      forcedQuality: null
    });
  });
});
