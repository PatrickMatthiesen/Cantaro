import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react';
import { musicLibraryApi, type MusicLibraryResponse } from '@cantaro/client-shared/music';
import { playlistSyncDataRefreshEventName } from './playlistSyncProgress';
import { MusicLibraryStateContext } from './MusicLibraryStateContext';

export function MusicLibraryProvider({ children }: { children: ReactNode }) {
  const [library, setLibrary] = useState<MusicLibraryResponse | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [isLoading, setIsLoading] = useState(true);
  const activeRequest = useRef<AbortController | null>(null);

  const reload = useCallback(async () => {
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
      if (!controller.signal.aborted) setIsLoading(false);
    }
  }, []);

  useEffect(() => {
    const handlePlaylistSyncDataRefresh = () => {
      void reload();
    };

    window.addEventListener(playlistSyncDataRefreshEventName, handlePlaylistSyncDataRefresh);
    void reload();
    return () => {
      window.removeEventListener(playlistSyncDataRefreshEventName, handlePlaylistSyncDataRefresh);
      activeRequest.current?.abort();
    };
  }, [reload]);

  return (
    <MusicLibraryStateContext.Provider value={{ library, error, isLoading, reload }}>
      {children}
    </MusicLibraryStateContext.Provider>
  );
}
