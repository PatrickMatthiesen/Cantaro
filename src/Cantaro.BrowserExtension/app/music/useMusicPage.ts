import { useMemo, useState } from 'react';
import { useMusicLibraryState } from './useMusicLibraryState';

type MusicRoute = { kind: 'home' } | { kind: 'song'; songId: string };

export function useMusicPage() {
  const [route, setRoute] = useState<MusicRoute>({ kind: 'home' });
  const [query, setQuery] = useState('');
  const libraryState = useMusicLibraryState();
  const selectedSong = route.kind === 'song'
    ? libraryState.library?.songs.find(song => song.id === route.songId)
    : undefined;
  const results = useMemo(() => {
    const term = query.trim().toLowerCase();
    if (!libraryState.library) return [];
    return libraryState.library.songs.filter((song) => !term
      || `${song.title} ${song.artist ?? ''} ${song.albums.join(' ')}`.toLowerCase().includes(term)).slice(0, 40);
  }, [libraryState.library, query]);

  return {
    ...libraryState,
    selectedSong,
    setRoute,
    query,
    setQuery,
    results,
  };
}
