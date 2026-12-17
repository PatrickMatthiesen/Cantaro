import { useCallback, useEffect, useLayoutEffect, useRef } from 'react';

export function useMatchingPageLoader<T>(
  read: (signal: AbortSignal) => Promise<T>,
  enabled = true,
) {
  const currentReader = useRef<typeof read | null>(null);
  const pendingRequest = useRef<AbortController | null>(null);

  const load = useCallback(async (background = false): Promise<T | undefined> => {
    const reader = currentReader.current;
    if (!reader || (background && pendingRequest.current)) return;
    pendingRequest.current?.abort();
    const request = new AbortController();
    pendingRequest.current = request;
    try {
      return await reader(request.signal);
    } finally {
      if (pendingRequest.current === request) pendingRequest.current = null;
    }
  }, []);

  // Mutation handlers keep the same reload callback after the user changes pages.
  useLayoutEffect(() => {
    currentReader.current = enabled ? read : null;
    return () => {
      currentReader.current = null;
      pendingRequest.current?.abort();
      pendingRequest.current = null;
    };
  }, [enabled, read]);

  useEffect(() => {
    if (enabled) void load();
  }, [enabled, load, read]);

  return load;
}
