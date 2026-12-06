import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import {
  buildBoundarySegmentPositions,
  buildGreatCirclePoints,
  findCountry,
  latLonToVector3,
  vector3ToLatLon,
  type CountryFeature
} from '../src/three/geo.ts';

function closeTo(actual: number, expected: number, epsilon = 1e-6): void {
  assert.ok(Math.abs(actual - expected) <= epsilon, `${actual} should be within ${epsilon} of ${expected}`);
}

describe('geo utilities', () => {
  it('round-trips latitude and longitude through the sphere mapping', () => {
    const points = [
      [0, 0],
      [18, 8],
      [51.5, -0.12],
      [-33.9, 151.2],
      [64, -170],
      [-75, 120]
    ];

    for (const [lat, lon] of points) {
      const vector = latLonToVector3(lat, lon);
      closeTo(vector.length(), 1, 1e-9);
      const roundTrip = vector3ToLatLon(vector);
      closeTo(roundTrip.lat, lat, 1e-6);
      closeTo(roundTrip.lon, lon, 1e-6);
    }
  });

  it('builds great-circle points above the earth surface', () => {
    const points = buildGreatCirclePoints(51.5, -0.1, 35.7, 139.7, 32, 0.1);
    assert.equal(points.length, 33);
    closeTo(points[0].length(), 1, 1e-6);
    assert.ok(points[16].length() > 1.02);
    closeTo(points[32].length(), 1, 1e-6);
  });

  it('finds a country by geographic containment', () => {
    const square: CountryFeature = {
      type: 'Feature',
      properties: { ADMIN: 'Testland' },
      geometry: {
        type: 'Polygon',
        coordinates: [
          [
            [-5, 4],
            [5, 4],
            [5, -4],
            [-5, -4],
            [-5, 4]
          ]
        ]
      }
    };

    assert.equal(findCountry([square], 0, 0)?.properties.ADMIN, 'Testland');
    assert.equal(findCountry([square], 10, 0), null);
  });

  it('creates finite boundary segment positions and handles the antimeridian', () => {
    const feature: CountryFeature = {
      type: 'Feature',
      properties: { ADMIN: 'Dateline' },
      geometry: {
        type: 'Polygon',
        coordinates: [
          [
            [179, 10],
            [-179, 10],
            [-179, 20],
            [179, 20],
            [179, 10]
          ]
        ]
      }
    };

    const positions = buildBoundarySegmentPositions([feature]);
    assert.ok(positions.length > 0);
    assert.equal(positions.length % 6, 0);
    for (const value of positions) assert.ok(Number.isFinite(value));
    // The two 358-degree longitude jumps must be split; only the vertical sides remain.
    assert.equal(positions.length, 2 * 6);
  });
});
