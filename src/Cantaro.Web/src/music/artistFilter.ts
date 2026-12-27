import type { MusicLibrarySong, MusicLibrarySongArtistCredit } from '@cantaro/client-shared/music';

export function artistOptions(songs: MusicLibrarySong[]) {
  const names = new Map<string, string>();
  for (const song of songs) {
    for (const { artistId, name, creditedName } of song.artistCredits) {
      if (artistId && (!names.has(artistId) || name !== creditedName)) names.set(artistId, name || creditedName);
    }
  }
  const counts = new Map<string, number>();
  for (const name of names.values()) counts.set(name, (counts.get(name) ?? 0) + 1);
  return Array.from(names, ([id, name]) => ({
    id,
    label: counts.get(name) === 1 ? name : `${name} · ${id.slice(0, 8)}`,
  })).sort((a, b) => a.label.localeCompare(b.label));
}

export function songsByArtist(songs: MusicLibrarySong[], artistId?: string) {
  return artistId ? songs.filter((song) => song.artistCredits.some((credit) => credit.artistId === artistId)) : songs;
}

export const creditRoles: Record<MusicLibrarySongArtistCredit['role'], string> = {
  primary: 'Artist',
  featured: 'Featured artist',
  producer: 'Producer',
  remixer: 'Remixer',
};
