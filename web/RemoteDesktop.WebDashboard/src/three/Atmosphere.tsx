import { AdditiveBlending, BackSide, Vector3 } from 'three';
import { useMemo } from 'react';

interface AtmosphereProps {
  sunDirection: Vector3;
  segments?: number;
}

const vertexShader = /* glsl */ `
  varying vec3 vViewNormal;
  varying vec3 vWorldNormal;

  void main() {
    vViewNormal = normalize(normalMatrix * normal);
    vWorldNormal = normalize(mat3(modelMatrix) * normal);
    gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0);
  }
`;

const fragmentShader = /* glsl */ `
  uniform vec3 uColor;
  uniform vec3 uSunDirection;
  varying vec3 vViewNormal;
  varying vec3 vWorldNormal;

  void main() {
    float rim = pow(max(0.68 - dot(normalize(vViewNormal), vec3(0.0, 0.0, 1.0)), 0.0), 2.8);
    float sun = smoothstep(-0.35, 0.55, dot(normalize(vWorldNormal), normalize(uSunDirection)));
    vec3 color = uColor * rim * (0.42 + 1.05 * sun);
    gl_FragColor = vec4(color, rim * 0.92);
  }
`;

export function Atmosphere({ sunDirection, segments = 64 }: AtmosphereProps) {
  const uniforms = useMemo(
    () => ({
      uColor: { value: new Vector3(0.16, 0.52, 1.0) },
      uSunDirection: { value: sunDirection.clone() }
    }),
    [sunDirection]
  );

  return (
    <mesh scale={1.08} renderOrder={2}>
      <sphereGeometry args={[1, segments, segments]} />
      <shaderMaterial
        uniforms={uniforms}
        vertexShader={vertexShader}
        fragmentShader={fragmentShader}
        side={BackSide}
        transparent
        depthWrite={false}
        blending={AdditiveBlending}
        toneMapped={false}
      />
    </mesh>
  );
}
