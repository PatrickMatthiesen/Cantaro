import type { MusicLibraryResponse, MusicLibrarySong } from '@cantaro/client-shared/music';
import { useCallback, useEffect, useRef, useState } from 'react';
import { loadMusicLibrary } from './musicService';

export type UpdateLibrarySong = (songId: string, update: (song: MusicLibrarySong) => MusicLibrarySong) => void;

export function useMusicLibraryState() {
  const [library, setLibrary] = useState<MusicLibraryResponse | null>(null);
  const [error, setError] = useState<string | null>(null);
  const generation = useRef(0);

  const refreshLibrary = useCallback(async () => {
    const request = ++generation.current;
    const next = await loadMusicLibrary();
    if (request !== generation.current) return;

    setLibrary((current) => {
      const relatedRecordings = new Map(current?.songs.map((song) => [song.id, song.relatedRecordings]));
      return {
        ...next,
        songs: next.songs.map((song) => ({ ...song, relatedRecordings: relatedRecordings.get(song.id) ?? song.relatedRecordings })),
      };
    });
  }, []);

  useEffect(() => {
    let active = true;
    setError(null);
    const generationRef = generation;
    void refreshLibrary()
      .catch((reason: unknown) => {
        if (active) setError(reason instanceof Error ? reason.message : 'Could not load music.');
      });
    return () => {
      active = false;
      generationRef.current++;
    };
  }, [refreshLibrary]);

  const updateSong: UpdateLibrarySong = useCallback((songId, update) => {
    setLibrary(current => current && {
      ...current,
      songs: current.songs.map(song => song.id === songId ? update(song) : song),
    });
  }, []);

  return { library, error, updateSong, refreshLibrary };
}
