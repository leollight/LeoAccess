import { useEffect, useState, type DependencyList } from 'react';
import type { BufferGeometry } from 'three';

export function useDisposableGeometry(
  factory: () => BufferGeometry,
  dependencies: DependencyList
): BufferGeometry | null {
  const [geometry, setGeometry] = useState<BufferGeometry | null>(null);

  useEffect(() => {
    const next = factory();
    setGeometry(next);

    return () => {
      next.dispose();
      setGeometry(null);
    };
    // The factory intentionally uses the dependency list supplied by the caller.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, dependencies);

  return geometry;
}
