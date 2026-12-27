import type { LyricsResult, MusicLibraryResponse, MusicLibrarySong } from '@cantaro/client-shared/music';
import { cantaroApiClient } from '../../platform/api/cantaroApiClient';

export function loadPlaylistArtwork(path: string, signal: AbortSignal): Promise<Blob> {
  return cantaroApiClient.request(path, { headers: { Accept: 'image/*' }, signal });
}

export async function loadMusicLibrary(): Promise<MusicLibraryResponse> {
  return cantaroApiClient.request('/api/music/library');
}

export async function loadCanonicalSong(trackId: string): Promise<MusicLibrarySong> {
  return cantaroApiClient.request(`/api/music/library/songs/${encodeURIComponent(trackId)}`);
}

export async function addSongToPlaylist(trackId: string, playlistId: string) {
  await cantaroApiClient.request(`/api/music/library/playlists/${encodeURIComponent(playlistId)}/songs/${encodeURIComponent(trackId)}`, {
    method: 'POST',
  });
}

export async function removePlaylistEntry(playlistId: string, entryId: string) {
  await cantaroApiClient.request(`/api/music/library/playlists/${encodeURIComponent(playlistId)}/entries/${encodeURIComponent(entryId)}`, {
    method: 'DELETE',
  });
}

export async function loadSongLyrics(songId: string, signal?: AbortSignal): Promise<LyricsResult> {
  const lookupId = songId.startsWith('track:') ? songId.slice(6) : songId;
  return cantaroApiClient.request(`/api/music/tracks/${encodeURIComponent(lookupId)}/lyrics`, { signal });
}
