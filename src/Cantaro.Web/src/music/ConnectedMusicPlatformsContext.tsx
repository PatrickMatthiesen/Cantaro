import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { platformCatalog, platformManager, type PlatformId } from '@cantaro/client-shared/music';
import { musicPlatformConnectionChangeEventName } from './playlistSyncProgress';
import { ConnectedMusicPlatformsContext } from './useConnectedMusicPlatforms';

const implementedPlatforms = platformCatalog.filter((platform) => platform.implemented);

async function fetchConnectedPlatformIds(signal: AbortSignal): Promise<PlatformId[]> {
  const statuses = await Promise.all(
    implementedPlatforms.map(async (platform) => {
      try {
        const status = await platformManager.status(platform.id, signal);
        return status.isConnected ? platform.id : null;
      } catch {
        return null;
      }
    }),
  );

  return statuses.filter((platformId): platformId is PlatformId => platformId !== null);
}

export function ConnectedMusicPlatformsProvider({ children }: { children: ReactNode }) {
  const [connectedPlatformIds, setConnectedPlatformIds] = useState<PlatformId[]>([]);
  const [isCheckingConnectedAccounts, setIsCheckingConnectedAccounts] = useState(true);
  const controllerRef = useRef<AbortController | null>(null);
  const hasRequested = useRef(false);

  const loadConnectedPlatforms = useCallback(async () => {
    hasRequested.current = true;
    controllerRef.current?.abort();
    const controller = new AbortController();
    controllerRef.current = controller;
    try {
      const ids = await fetchConnectedPlatformIds(controller.signal);
      if (!controller.signal.aborted) setConnectedPlatformIds(ids);
    } finally {
      if (controllerRef.current === controller) {
        controllerRef.current = null;
        setIsCheckingConnectedAccounts(false);
      }
    }
  }, []);

  const ensureLoaded = useCallback(() => {
    if (!hasRequested.current) void loadConnectedPlatforms();
  }, [loadConnectedPlatforms]);

  useEffect(() => {
    const handleRefresh = () => {
      if (hasRequested.current) void loadConnectedPlatforms();
    };

    window.addEventListener(musicPlatformConnectionChangeEventName, handleRefresh);
    return () => {
      window.removeEventListener(musicPlatformConnectionChangeEventName, handleRefresh);
      controllerRef.current?.abort();
      controllerRef.current = null;
      hasRequested.current = false;
    };
  }, [loadConnectedPlatforms]);

  const value = useMemo(
    () => ({ connectedPlatformIds, isCheckingConnectedAccounts, ensureLoaded }),
    [connectedPlatformIds, isCheckingConnectedAccounts, ensureLoaded],
  );

  return (
    <ConnectedMusicPlatformsContext.Provider value={value}>
      {children}
    </ConnectedMusicPlatformsContext.Provider>
  );
}
