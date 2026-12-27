import { useMemo } from 'react';
import { songArtwork } from './songArtwork';
import type { MusicLibraryPlaylist, MusicLibrarySong } from './services/musicLibraryApi';
import type { PlatformPlaylist } from './platforms/types';

export interface PlaylistCoverSources {
  id: string;
  providers: string[];
  custom?: string;
  songs: string[][];
  platformArtwork?: string[];
}

function remoteImages(urls: (string | null | undefined)[]) {
  return [...new Set(urls.filter((url): url is string => !!url && /^https:\/\//i.test(url)))];
}

export function indexPlatformCovers(platform: string, playlists: MusicLibraryPlaylist[], cover: ReturnType<typeof indexPlaylistCovers>) {
  const links = new Map<string, { playlist: MusicLibraryPlaylist; account: string }>();
  for (const playlist of playlists) {
    for (const service of playlist.services) {
      if (service.service === platform && service.artworkAccountKey) {
        links.set(service.servicePlaylistId, { playlist, account: service.artworkAccountKey });
      }
    }
  }

  return (playlist: Pick<PlatformPlaylist, 'id' | 'thumbnailUrl' | 'artworkAccountKey'>, tracks?: { artworkUrl?: string }[]): PlaylistCoverSources => {
    const linked = links.get(playlist.id);
    const local = linked && linked.account === playlist.artworkAccountKey ? cover(linked.playlist) : undefined;
    return {
      id: local?.id ?? `${platform}:${playlist.id}`,
      providers: remoteImages([playlist.thumbnailUrl, ...(local?.providers ?? [])]),
      custom: local?.custom,
      songs: local?.songs ?? [],
      platformArtwork: tracks && remoteImages(tracks.map(track => track.artworkUrl)),
    };
  };
}

export function indexPlaylistCovers(songs: MusicLibrarySong[]) {
  const groups = new Map<string, { position: number; entryId: string; urls: string[] }[]>();
  for (const song of songs) {
    const { artworkUrl, artworkFallbacks } = songArtwork(song);
    const urls = remoteImages([artworkUrl, ...(artworkFallbacks ?? [])]);
    if (!urls.length) continue;
    for (const { playlistId, position, entryId } of song.playlists) {
      const entries = groups.get(playlistId) ?? [];
      entries.push({ position, entryId, urls });
      groups.set(playlistId, entries);
    }
  }
  for (const entries of groups.values()) {
    entries.sort((a, b) => a.position - b.position || a.entryId.localeCompare(b.entryId));
  }

  return (playlist: MusicLibraryPlaylist): PlaylistCoverSources => ({
    id: playlist.id,
    providers: remoteImages(playlist.services.map(service => service.artworkUrl)),
    custom: playlist.customArtworkVersion
      ? `/api/music/library/playlists/${encodeURIComponent(playlist.id)}/artwork/${encodeURIComponent(playlist.customArtworkVersion)}`
      : undefined,
    songs: (groups.get(playlist.id) ?? []).map(entry => entry.urls),
  });
}

export function usePlaylistCovers(songs: MusicLibrarySong[] | undefined) {
  return useMemo(() => indexPlaylistCovers(songs ?? []), [songs]);
}

// Only the hash influences the SVG. Never embed names or provider IDs.
function generatedCover(id: string) {
  let hash = 0;
  for (const char of id) hash = (Math.imul(hash, 31) + char.charCodeAt(0)) >>> 0;
  const hue = hash % 360;
  const angle = 20 + (hash >>> 10) % 140;
  const svg = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 100 100">
    <rect width="100" height="100" fill="hsl(${hue},55%,24%)"/>
    <g transform="rotate(${angle} 50 50)">
      <rect x="-25" y="12" width="150" height="43" fill="hsl(${(hue + 55) % 360},75%,66%)"/>
      <circle cx="50" cy="50" r="32" fill="hsl(${hue},75%,50%)"/>
      <circle cx="50" cy="50" r="13" fill="white"/>
      <circle cx="50" cy="50" r="4" fill="hsl(${hue},55%,24%)"/>
    </g></svg>`;
  return 'data:image/svg+xml,' + encodeURIComponent(svg);
}

export function selectCover(cover: PlaylistCoverSources, failed: ReadonlySet<string>): string[] {
  const primary = cover.providers.find(url => !failed.has(url)) ?? cover.custom;
  if (primary && !failed.has(primary)) return [primary];

  const tiles = new Set<string>();
  for (const alternatives of cover.songs) {
    const url = alternatives.find(candidate => !failed.has(candidate));
    if (url) tiles.add(url);
    if (tiles.size === 4) break;
  }
  if (tiles.size) return [...tiles];
  // Keep the library mosaic intact while any of its images still work.
  const platformTiles = cover.platformArtwork?.filter(url => !failed.has(url)).slice(0, 4);
  if (platformTiles?.length) return platformTiles;
  const generated = generatedCover(cover.id);
  return failed.has(generated) ? [] : [generated];
}
