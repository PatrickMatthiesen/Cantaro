import type { MusicLibrarySong } from '@cantaro/client-shared/music';
import { useCallback, useMemo, useState } from 'react';
import { type UpdateLibrarySong, useMusicLibraryState } from './useMusicLibraryState';

type MusicRoute = { kind: 'home' } | { kind: 'song'; song: MusicLibrarySong };

export function useMusicPage() {
  const [route, setRoute] = useState<MusicRoute>({ kind: 'home' });
  const [query, setQuery] = useState('');
  const libraryState = useMusicLibraryState();
  const { updateSong: updateLibrarySong } = libraryState;
  const liveSong = route.kind === 'song'
    ? libraryState.library?.songs.find(song => song.id === route.song.id)
    : undefined;
  const selectedSong = useMemo(() => {
    if (route.kind !== 'song') return undefined;
    return liveSong ?? { ...route.song, playlists: [] };
  }, [liveSong, route]);

  const updateSong: UpdateLibrarySong = useCallback((songId, update) => {
    updateLibrarySong(songId, update);
    setRoute(current => current.kind === 'song' && current.song.id === songId
      ? { kind: 'song', song: update(current.song) }
      : current);
  }, [updateLibrarySong]);

  const openSong = useCallback((song: MusicLibrarySong) => {
    setRoute({ kind: 'song', song });
  }, []);

  const closeSong = useCallback(() => {
    setRoute({ kind: 'home' });
  }, []);

  const results = useMemo(() => {
    const term = query.trim().toLowerCase();
    if (!libraryState.library) return [];
    return libraryState.library.songs.filter((song) => !term
      || `${song.title} ${song.artist ?? ''} ${song.albums.join(' ')}`.toLowerCase().includes(term)).slice(0, 40);
  }, [libraryState.library, query]);

  return {
    ...libraryState,
    updateSong,
    selectedSong,
    openSong,
    closeSong,
    query,
    setQuery,
    results,
  };
}
