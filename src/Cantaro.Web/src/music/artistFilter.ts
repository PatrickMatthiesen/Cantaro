import type { MusicLibrarySong, MusicLibrarySongArtistCredit } from '@cantaro/client-shared/music';

export function artistOptions(songs: MusicLibrarySong[]) {
  const names = new Map<string, { name: string; title: string }>();
  for (const song of songs) {
    for (const { artistId, name, creditedName } of song.artistCredits) {
      if (artistId && (!names.has(artistId) || name !== creditedName)) {
        names.set(artistId, { name: name || creditedName, title: song.title });
      }
    }
  }
  const counts = new Map<string, number>();
  for (const { name } of names.values()) counts.set(name, (counts.get(name) ?? 0) + 1);
  const labels = new Map<string, number>();
  return Array.from(names, ([id, { name, title }]) => {
    const label = counts.get(name) === 1 ? name : `${name} · ${title}`;
    const occurrence = (labels.get(label) ?? 0) + 1;
    labels.set(label, occurrence);
    return { id, label: occurrence === 1 ? label : `${label} · ${occurrence}` };
  }).sort((a, b) => a.label.localeCompare(b.label));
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
