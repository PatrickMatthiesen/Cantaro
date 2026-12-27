import { indexPlatformCovers, usePlaylistCovers, type PlatformId } from '@cantaro/client-shared/music';
import { useEffect, useMemo } from 'react';
import { useMusicLibraryContext } from './MusicLibraryStateContext';

export function usePlatformCovers(platform: PlatformId) {
  const { library, ensureLoaded } = useMusicLibraryContext();
  useEffect(() => { void ensureLoaded(); }, [ensureLoaded]);
  const cover = usePlaylistCovers(library?.songs);
  return useMemo(() => indexPlatformCovers(platform, library?.playlists ?? [], cover), [platform, library, cover]);
}
