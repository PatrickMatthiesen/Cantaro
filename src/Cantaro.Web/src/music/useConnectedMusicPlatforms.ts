import { createContext, useContext, useEffect } from 'react';
import type { PlatformId } from '@cantaro/client-shared/music';

interface ConnectedMusicPlatformsState {
  connectedPlatformIds: PlatformId[];
  isCheckingConnectedAccounts: boolean;
  ensureLoaded: () => void;
}

export const ConnectedMusicPlatformsContext = createContext<ConnectedMusicPlatformsState | null>(null);

export function useConnectedMusicPlatforms(): Omit<ConnectedMusicPlatformsState, 'ensureLoaded'> {
  const context = useContext(ConnectedMusicPlatformsContext);
  const ensureLoaded = context?.ensureLoaded;
  useEffect(() => { ensureLoaded?.(); }, [ensureLoaded]);
  if (!context) {
    throw new Error('useConnectedMusicPlatforms must be used within a ConnectedMusicPlatformsProvider');
  }
  const { connectedPlatformIds, isCheckingConnectedAccounts } = context;
  return { connectedPlatformIds, isCheckingConnectedAccounts };
}
