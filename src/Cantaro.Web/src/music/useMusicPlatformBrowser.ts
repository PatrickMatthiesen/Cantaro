import { useCallback, useEffect, useRef, useState } from 'react';
import {
  isPlatformReconnectRequiredError,
  platformManager,
  type PlatformAccountStatus,
  type PlatformPlaylist,
  type PlatformSong,
  type PlaylistSyncService,
} from '@cantaro/client-shared/music';
import { platformName } from './musicPresentation';

function errorMessage(error: unknown, fallback: string): string {
  return error instanceof Error ? error.message : fallback;
}

function isReconnectRequiredStatus(status: PlatformAccountStatus): boolean {
  return Boolean(status.needsReconnect || status.connectionState === 'reconnect_required');
}

function isReconnectErrorForPlatform(error: unknown, platformId: PlaylistSyncService): boolean {
  return isPlatformReconnectRequiredError(error) && error.platformId === platformId;
}

function useAbortableRequest() {
  const request = useRef<AbortController | null>(null);
  const cancel = useCallback(() => request.current?.abort(), []);
  const start = useCallback(() => {
    cancel();
    const controller = new AbortController();
    request.current = controller;
    return controller.signal;
  }, [cancel]);
  return { start, cancel };
}

type PlaylistLoadError = (error: unknown, fallback: string, clearSelection: () => void) => void;

function usePlatformPlaylistSelection(name: string, onError: PlaylistLoadError, onLoaded: () => void, clearError: () => void) {
  const [selectedPlaylist, setSelectedPlaylist] = useState<PlatformPlaylist | null>(null);
  const [songs, setSongs] = useState<PlatformSong[]>([]);
  const [isLoadingSongs, setIsLoadingSongs] = useState(false);
  const { start, cancel } = useAbortableRequest();

  const clearSelection = useCallback(() => {
    cancel();
    setSelectedPlaylist(null);
    setSongs([]);
    setIsLoadingSongs(false);
  }, [cancel]);

  const selectPlaylist = useCallback(async (playlist: PlatformPlaylist) => {
    const signal = start();
    setSelectedPlaylist(playlist);
    setSongs([]);
    setIsLoadingSongs(true);
    clearError();

    try {
      const loadedSongs = await playlist.songs(false, signal);
      signal.throwIfAborted();
      setSongs(loadedSongs);
      onLoaded();
    } catch (loadError) {
      if (signal.aborted) return;
      setSongs([]);
      onError(loadError, `Could not load this ${name} playlist.`, clearSelection);
    } finally {
      if (!signal.aborted) setIsLoadingSongs(false);
    }
  }, [clearError, clearSelection, name, onError, onLoaded, start]);

  useEffect(() => cancel, [cancel]);

  return { selectedPlaylist, songs, isLoadingSongs, selectPlaylist, clearSelection };
}

function usePlatformConnection(platformId: PlaylistSyncService) {
  const [status, setStatus] = useState<PlatformAccountStatus | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [needsReconnect, setNeedsReconnect] = useState(false);

  const handleLoadError = useCallback<PlaylistLoadError>((loadError, fallback, clearPlaylists) => {
    if (isReconnectErrorForPlatform(loadError, platformId)) {
      platformManager.clearPlatformCache(platformId);
      setNeedsReconnect(true);
      clearPlaylists();
      setError(null);
      return;
    }
    setError(errorMessage(loadError, fallback));
  }, [platformId]);

  const clearError = useCallback(() => setError(null), []);
  const confirmConnected = useCallback(() => {
    setNeedsReconnect(false);
    setError(null);
  }, []);

  const checkConnection = useCallback(async (signal: AbortSignal) => {
    const loadedStatus = await platformManager.status(platformId, signal);
    signal.throwIfAborted();
    setStatus(loadedStatus);
    const reconnectRequired = isReconnectRequiredStatus(loadedStatus);
    setNeedsReconnect(reconnectRequired);
    if (reconnectRequired || !loadedStatus.isConnected) {
      platformManager.clearPlatformCache(platformId);
      return false;
    }
    return true;
  }, [platformId]);

  const connect = useCallback(() => platformManager.connect(platformId, {
    route: `/music/platforms/${platformId}`,
    trigger: needsReconnect ? `${platformId}-page-reconnect` : `${platformId}-page-connect`,
  }), [needsReconnect, platformId]);

  return { status, error, needsReconnect, clearError, confirmConnected, checkConnection, handleLoadError, connect };
}

export function useMusicPlatformBrowser(platformId: PlaylistSyncService) {
  const [playlists, setPlaylists] = useState<PlatformPlaylist[]>([]);
  const [isLoading, setIsLoading] = useState(true);
  const { start, cancel } = useAbortableRequest();
  const name = platformName(platformId);
  const { status, error, needsReconnect, clearError, confirmConnected, checkConnection, handleLoadError, connect } =
    usePlatformConnection(platformId);
  const handlePlaylistError = useCallback<PlaylistLoadError>((loadError, fallback, resetSelection) => {
    handleLoadError(loadError, fallback, () => {
      resetSelection();
      setPlaylists([]);
    });
  }, [handleLoadError]);
  const selection = usePlatformPlaylistSelection(name, handlePlaylistError, confirmConnected, clearError);
  const { clearSelection } = selection;

  const loadPlaylists = useCallback(async (
    load: (signal: AbortSignal) => Promise<PlatformPlaylist[]>,
    fallback: string,
  ) => {
    const signal = start();
    setIsLoading(true);
    clearError();

    try {
      const loadedPlaylists = await load(signal);
      signal.throwIfAborted();
      setPlaylists(loadedPlaylists);
      clearError();
    } catch (loadError) {
      if (!signal.aborted) handlePlaylistError(loadError, fallback, clearSelection);
    } finally {
      if (!signal.aborted) setIsLoading(false);
    }
  }, [clearError, clearSelection, handlePlaylistError, start]);

  const loadInitial = useCallback(() => loadPlaylists(async (signal) => {
    const canRead = await checkConnection(signal);
    signal.throwIfAborted();
    if (canRead) return platformManager.playlists(platformId, signal);
    clearSelection();
    return [];
  }, `Could not load ${name} playlists.`), [checkConnection, clearSelection, loadPlaylists, name, platformId]);

  useEffect(() => {
    void loadInitial();
    return cancel;
  }, [cancel, loadInitial]);

  const refresh = useCallback(() => {
    clearSelection();
    return loadPlaylists(async (signal) => {
      const loadedPlaylists = await platformManager.refreshPlaylists(platformId, signal);
      signal.throwIfAborted();
      confirmConnected();
      return loadedPlaylists;
    }, `Could not refresh ${name} playlists.`);
  }, [clearSelection, confirmConnected, loadPlaylists, name, platformId]);

  return {
    status,
    playlists,
    ...selection,
    isLoading,
    error,
    needsReconnect,
    connect,
    refresh,
  };
}
