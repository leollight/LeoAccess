import { useEffect, useState } from 'react';
import {
  ClampToEdgeWrapping,
  LinearFilter,
  LinearMipmapLinearFilter,
  NoColorSpace,
  RepeatWrapping,
  SRGBColorSpace,
  Texture,
  TextureLoader
} from 'three';

export interface EarthTextures {
  day: Texture;
  night: Texture;
  clouds: Texture;
  elevation: Texture;
  roughness: Texture;
}

export interface EarthTextureState {
  textures: EarthTextures | null;
  progress: number;
  error: boolean;
}

const EMPTY_STATE: EarthTextureState = {
  textures: null,
  progress: 0,
  error: false
};

interface TextureDefinition {
  key: keyof EarthTextures;
  file: string;
  colorSpace: typeof SRGBColorSpace | typeof NoColorSpace;
}

const TEXTURE_DEFINITIONS: TextureDefinition[] = [
  { key: 'day', file: 'day.webp', colorSpace: SRGBColorSpace },
  { key: 'night', file: 'night.webp', colorSpace: SRGBColorSpace },
  { key: 'clouds', file: 'clouds.webp', colorSpace: SRGBColorSpace },
  { key: 'elevation', file: 'elevation.webp', colorSpace: NoColorSpace },
  { key: 'roughness', file: 'roughness.webp', colorSpace: NoColorSpace }
];

export function useEarthTextures(hdTextures: boolean): EarthTextureState {
  const [state, setState] = useState<EarthTextureState>(EMPTY_STATE);

  useEffect(() => {
    let disposed = false;
    const loader = new TextureLoader();
    const layer = hdTextures ? 'hd' : 'sd';
    const owned: Texture[] = [];
    const loaded: Partial<EarthTextures> = {};
    let completed = 0;
    let failed = false;

    setState(EMPTY_STATE);

    const fail = () => {
      if (disposed || failed) return;
      failed = true;
      setState({ textures: null, progress: completed / TEXTURE_DEFINITIONS.length, error: true });
    };

    for (const definition of TEXTURE_DEFINITIONS) {
      loader.load(
        `/earth/${layer}/${definition.file}`,
        texture => {
          if (disposed || failed) {
            texture.dispose();
            return;
          }

          texture.colorSpace = definition.colorSpace;
          texture.wrapS = RepeatWrapping;
          texture.wrapT = ClampToEdgeWrapping;
          texture.minFilter = LinearMipmapLinearFilter;
          texture.magFilter = LinearFilter;
          texture.anisotropy = 8;
          texture.needsUpdate = true;

          loaded[definition.key] = texture;
          owned.push(texture);
          completed += 1;

          if (completed === TEXTURE_DEFINITIONS.length) {
            setState({
              textures: loaded as EarthTextures,
              progress: 1,
              error: false
            });
          } else {
            setState(previous => ({
              ...previous,
              progress: completed / TEXTURE_DEFINITIONS.length,
              error: false
            }));
          }
        },
        undefined,
        fail
      );
    }

    return () => {
      disposed = true;
      for (const texture of owned) texture.dispose();
      owned.length = 0;
    };
  }, [hdTextures]);

  return state;
}
