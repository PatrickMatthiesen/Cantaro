import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { musicLibraryApi, type MusicLibraryResponse } from '@cantaro/client-shared/music';
import { playlistSyncDataRefreshEventName } from './playlistSyncProgress';
import { MusicLibraryStateContext } from './MusicLibraryStateContext';

export function MusicLibraryProvider({ children }: { children: ReactNode }) {
  const [library, setLibrary] = useState<MusicLibraryResponse | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [isLoading, setIsLoading] = useState(false);
  const activeRequest = useRef<AbortController | null>(null);
  const hasRequested = useRef(false);

  const reload = useCallback(async () => {
    hasRequested.current = true;
    activeRequest.current?.abort();
    const controller = new AbortController();
    activeRequest.current = controller;
    setIsLoading(true);
    setError(null);

    try {
      const response = await musicLibraryApi.getLibrary(controller.signal);
      if (!controller.signal.aborted) setLibrary(response);
    } catch (loadError) {
      if (!controller.signal.aborted) setError(loadError instanceof Error ? loadError.message : 'Failed to load music library');
    } finally {
      if (activeRequest.current === controller) {
        activeRequest.current = null;
        setIsLoading(false);
      }
    }
  }, []);

  const ensureLoaded = useCallback(async () => {
    if (hasRequested.current) return;
    await reload();
  }, [reload]);

  useEffect(() => {
    const handlePlaylistSyncDataRefresh = () => {
      if (hasRequested.current) {
        void reload();
      }
    };

    window.addEventListener(playlistSyncDataRefreshEventName, handlePlaylistSyncDataRefresh);
    return () => {
      window.removeEventListener(playlistSyncDataRefreshEventName, handlePlaylistSyncDataRefresh);
      activeRequest.current?.abort();
      activeRequest.current = null;
      hasRequested.current = false;
    };
  }, [reload]);

  const value = useMemo(
    () => ({ library, error, isLoading, ensureLoaded, reload }),
    [library, error, isLoading, ensureLoaded, reload],
  );

  return (
    <MusicLibraryStateContext.Provider value={value}>
      {children}
    </MusicLibraryStateContext.Provider>
  );
}
