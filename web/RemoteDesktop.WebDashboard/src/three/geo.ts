import { geoCentroid, geoContains } from 'd3-geo';
import { MathUtils, Vector3 } from 'three';

export const EARTH_RADIUS = 1;

export interface CountryProperties {
  NAME?: string;
  ADMIN?: string;
  ISO_A2?: string;
  ISO_A2_EH?: string;
  ISO_A3?: string;
  ISO_A3_EH?: string;
  WB_A2?: string;
  ADM0_A3?: string;
  CONTINENT?: string;
  SUBREGION?: string;
  POP_EST?: number;
  GDP_MD?: number;
  [key: string]: unknown;
}

export interface CountryFeature {
  type: 'Feature';
  properties: CountryProperties;
  geometry: {
    type: 'Polygon' | 'MultiPolygon' | string;
    coordinates: unknown;
  };
}

export interface CountryCollection {
  type: 'FeatureCollection';
  features: CountryFeature[];
}

type Position = [number, number];

const DEG2RAD = Math.PI / 180;
const RAD2DEG = 180 / Math.PI;

export function normalizeLongitude(value: number): number {
  let longitude = value;
  while (longitude < -180) longitude += 360;
  while (longitude > 180) longitude -= 360;
  return longitude;
}

/**
 * Matches the UV layout of an equirectangular texture on a three.js sphere.
 * Longitude 0 sits on +X, east is -Z, and latitude is +Y.
 */
export function latLonToVector3(latitude: number, longitude: number, radius = EARTH_RADIUS): Vector3 {
  const phi = (longitude + 180) * DEG2RAD;
  const theta = (90 - latitude) * DEG2RAD;
  const sinTheta = Math.sin(theta);

  return new Vector3(
    -radius * Math.cos(phi) * sinTheta,
    radius * Math.cos(theta),
    radius * Math.sin(phi) * sinTheta
  );
}

export function vector3ToLatLon(vector: Vector3): { lat: number; lon: number } {
  const normalized = vector.clone().normalize();
  const lat = Math.asin(MathUtils.clamp(normalized.y, -1, 1)) * RAD2DEG;
  const lon = normalizeLongitude(Math.atan2(normalized.z, -normalized.x) * RAD2DEG - 180);

  return { lat, lon };
}

export function findCountry(
  features: CountryFeature[],
  latitude: number,
  longitude: number
): CountryFeature | null {
  const point: Position = [normalizeLongitude(longitude), latitude];

  for (const feature of features) {
    if (geoContains(feature as never, point)) return feature;
  }

  return null;
}

export function countryName(feature: CountryFeature | null | undefined): string {
  if (!feature) return '';
  const properties = feature.properties;
  return (
    (typeof properties.ADMIN === 'string' && properties.ADMIN) ||
    (typeof properties.NAME === 'string' && properties.NAME) ||
    'Unknown territory'
  );
}

export function countryIso(feature: CountryFeature | null | undefined): string {
  if (!feature) return '—';
  const properties = feature.properties;
  const candidates = [properties.ISO_A2_EH, properties.ISO_A2, properties.WB_A2];

  for (const candidate of candidates) {
    if (typeof candidate === 'string' && /^[A-Z]{2}$/.test(candidate)) return candidate;
  }

  return '—';
}

export function countryCentroid(feature: CountryFeature | null | undefined): Position | null {
  if (!feature) return null;
  const centroid = geoCentroid(feature as never);
  if (!Number.isFinite(centroid[0]) || !Number.isFinite(centroid[1])) return null;
  return [normalizeLongitude(centroid[0]), centroid[1]];
}

export function formatCompactNumber(value: number | null | undefined): string {
  if (typeof value !== 'number' || !Number.isFinite(value)) return '—';
  return new Intl.NumberFormat('en-US', {
    notation: 'compact',
    maximumFractionDigits: 1
  }).format(value);
}

export function formatUsdMillions(value: number | null | undefined): string {
  if (typeof value !== 'number' || !Number.isFinite(value)) return '—';
  if (value >= 1_000_000) return `$${(value / 1_000_000).toFixed(1)}T`;
  if (value >= 1_000) return `$${(value / 1_000).toFixed(1)}B`;
  return `$${value.toFixed(0)}M`;
}

export function formatCoordinate(value: number, axis: 'lat' | 'lon'): string {
  const direction = axis === 'lat' ? (value >= 0 ? 'N' : 'S') : value >= 0 ? 'E' : 'W';
  return `${Math.abs(value).toFixed(2)}° ${direction}`;
}

type Ring = Position[];

function eachPolygon(feature: CountryFeature, callback: (rings: Ring[]) => void): void {
  const { geometry } = feature;
  if (!geometry || !geometry.coordinates) return;

  if (geometry.type === 'Polygon') {
    const rings = geometry.coordinates as unknown;
    if (Array.isArray(rings)) callback(rings as Ring[]);
    return;
  }

  if (geometry.type === 'MultiPolygon') {
    const polygons = geometry.coordinates as unknown;
    if (!Array.isArray(polygons)) return;
    for (const polygon of polygons) {
      if (Array.isArray(polygon)) callback(polygon as Ring[]);
    }
  }
}

function addRingSegments(ring: Ring, output: number[], radius: number): void {
  if (!Array.isArray(ring) || ring.length < 2) return;

  let previous: { lon: number; lat: number; point: Vector3 } | null = null;

  for (const coordinate of ring) {
    if (!Array.isArray(coordinate) || coordinate.length < 2) continue;
    const [lon, lat] = coordinate;
    if (!Number.isFinite(lon) || !Number.isFinite(lat)) continue;

    const current = { lon, lat, point: latLonToVector3(lat, lon, radius) };

    if (previous && Math.abs(current.lon - previous.lon) <= 180) {
      output.push(previous.point.x, previous.point.y, previous.point.z);
      output.push(current.point.x, current.point.y, current.point.z);
    }

    previous = current;
  }
}

export function buildBoundarySegmentPositions(
  features: CountryFeature[],
  radius = EARTH_RADIUS * 1.005
): Float32Array {
  const positions: number[] = [];

  for (const feature of features) {
    eachPolygon(feature, rings => {
      for (const ring of rings) addRingSegments(ring, positions, radius);
    });
  }

  return new Float32Array(positions);
}

export function buildCountryOutline(
  feature: CountryFeature | null | undefined,
  radius = EARTH_RADIUS * 1.012
): Array<Array<[number, number, number]>> {
  if (!feature) return [];

  const outlines: Array<Array<[number, number, number]>> = [];

  eachPolygon(feature, rings => {
    for (const ring of rings) {
      if (!Array.isArray(ring) || ring.length < 2) continue;

      let current: Array<[number, number, number]> = [];
      let previousLon: number | null = null;

      for (const coordinate of ring) {
        if (!Array.isArray(coordinate) || coordinate.length < 2) continue;
        const [lon, lat] = coordinate;
        if (!Number.isFinite(lon) || !Number.isFinite(lat)) continue;

        if (previousLon !== null && Math.abs(lon - previousLon) > 180) {
          if (current.length > 1) outlines.push(current);
          current = [];
        }

        const point = latLonToVector3(lat, lon, radius);
        current.push([point.x, point.y, point.z]);
        previousLon = lon;
      }

      if (current.length > 1) outlines.push(current);
    }
  });

  return outlines;
}

export function buildGreatCirclePoints(
  startLat: number,
  startLon: number,
  endLat: number,
  endLon: number,
  steps = 48,
  lift = 0.12
): Vector3[] {
  const start = latLonToVector3(startLat, startLon).normalize();
  const end = latLonToVector3(endLat, endLon).normalize();
  const angle = start.angleTo(end);
  const axis = new Vector3().crossVectors(start, end);

  if (axis.lengthSq() < 1e-8) {
    return [start.clone(), end.clone()];
  }

  axis.normalize();
  const points: Vector3[] = [];

  for (let index = 0; index <= steps; index += 1) {
    const t = index / steps;
    const arcPoint = start.clone().applyAxisAngle(axis, angle * t);
    const altitude = EARTH_RADIUS + Math.sin(Math.PI * t) * (lift + angle * 0.32);
    points.push(arcPoint.multiplyScalar(altitude));
  }

  return points;
}
