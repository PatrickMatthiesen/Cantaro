import type { MusicLibraryResponse, MusicLibrarySong } from '@cantaro/client-shared/music';
import { useCallback, useEffect, useState } from 'react';
import { loadMusicLibrary } from './musicService';

export type UpdateLibrarySong = (songId: string, update: (song: MusicLibrarySong) => MusicLibrarySong) => void;

export function useMusicLibraryState() {
  const [library, setLibrary] = useState<MusicLibraryResponse | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let active = true;
    setError(null);
    void loadMusicLibrary()
      .then((nextLibrary) => {
        if (active) setLibrary(nextLibrary);
      })
      .catch((reason: unknown) => {
        if (active) setError(reason instanceof Error ? reason.message : 'Could not load music.');
      });
    return () => { active = false; };
  }, []);

  const updateSong: UpdateLibrarySong = useCallback((songId, update) => {
    setLibrary(current => current && {
      ...current,
      songs: current.songs.map(song => song.id === songId ? update(song) : song),
    });
  }, []);

  return { library, error, updateSong };
}
