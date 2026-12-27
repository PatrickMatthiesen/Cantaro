export interface MusicLibrarySummary {
  songCount: number;
  playlistCount: number;
}

export interface MusicLibrarySongPlaylist {
  entryId: string;
  playlistId: string;
  playlistName: string;
  position: number;
}

export interface MusicLibrarySong {
  id: string;
  title: string;
  artist?: string;
  artistCredits: MusicLibrarySongArtistCredit[];
  albums: string[];
  thumbnailUrl?: string;
  durationSeconds?: number;
  matchStatus?: string;
  sourcePlatforms: string[];
  sourceIdentities: MusicLibrarySongSourceIdentity[];
  platformLinks: MusicLibrarySongPlatformLink[];
  playlists: MusicLibrarySongPlaylist[];
  versionLabels?: string[];
  relatedRecordings?: MusicLibraryRelatedRecording[];
}

export interface MusicLibraryArtist {
  id: string;
  name: string;
  artworkUrl?: string | null;
  providers: { provider: string; externalId: string; profileUrl?: string | null }[];
  songs: MusicLibrarySong[];
}

export interface MusicLibrarySongArtistCredit {
  joinPhrase?: string | null;
  artistId?: string | null;
  name: string;
  creditedName: string;
  role: 'primary' | 'featured' | 'producer' | 'remixer';
  position: number;
  musicBrainzArtistId?: string;
}

export interface MusicLibrarySongSourceIdentity {
  source: string;
  externalId: string;
}

export interface MusicLibrarySongPlatformLink {
  platform: string;
  label: string;
  url: string;
  source: string;
  externalId: string;
}

export interface MusicLibraryRelatedRecording {
  id: string;
  title: string;
  artist?: string;
  thumbnailUrl?: string;
  durationSeconds?: number;
  artistCredits?: MusicLibrarySongArtistCredit[];
  relationshipLabels: string[];
  versionLabels: string[];
  inLibrary: boolean;
}

export interface MusicLibraryPlaylistService {
  service: string;
  servicePlaylistId: string;
  artworkAccountKey?: string | null;
  artworkUrl?: string | null;
  lastSyncedAt?: string;
  lastSyncStatus?: string;
}

export interface MusicLibraryPlaylist {
  id: string;
  name: string;
  description?: string;
  entryCount: number;
  allowDuplicateTracks: boolean;
  customArtworkVersion?: string | null;
  services: MusicLibraryPlaylistService[];
}

export interface MusicLibraryResponse {
  summary: MusicLibrarySummary;
  songs: MusicLibrarySong[];
  playlists: MusicLibraryPlaylist[];
}

export type LyricsState = 'available' | 'instrumental' | 'unavailable' | 'ambiguous' | 'disabled' | 'provider_error';

export interface LyricsResult {
  state: LyricsState;
  matchStatus: string;
  provider: string;
  providerRecordId?: string;
  plainLyrics?: string;
  syncedLyrics?: string;
  confidence?: number;
  attribution: string;
  explanation?: string;
  candidates?: LyricsCandidate[];
}

export interface LyricsCandidate extends Omit<LyricsResult, 'candidates'> {
  label: string;
}

function canonicalTrackId(songId: string): string {
  return songId.startsWith('track:') ? songId.slice(6) : songId;
}

function playlistMutationError(method: 'POST' | 'DELETE', body: { error?: string } | null): Error {
  const fallback = method === 'POST' ? 'Could not add this song.' : 'Could not remove this song.';
  return new Error(body?.error ?? fallback);
}

class MusicLibraryApiClient {
  async getLibrary(signal?: AbortSignal): Promise<MusicLibraryResponse> {
    const response = await fetch('/api/music/library', {
      credentials: 'include',
      signal,
      headers: {
        'Content-Type': 'application/json',
      },
    });

    if (!response.ok) {
      const error = await response.json().catch(() => ({ error: 'Failed to load music library' }));
      throw new Error(error.error || 'Failed to load music library');
    }

    return response.json();
  }

  async getArtist(artistId: string, signal?: AbortSignal): Promise<MusicLibraryArtist | null> {
    const response = await fetch(`/api/music/library/artists/${encodeURIComponent(artistId)}`, {
      credentials: 'include',
      signal,
    });
    if (response.status === 404) return null;
    if (!response.ok) throw new Error('Failed to load artist details');
    return response.json();
  }

  async getCanonicalSong(songId: string, signal?: AbortSignal): Promise<MusicLibrarySong> {
    const trackId = canonicalTrackId(songId);
    const response = await fetch(`/api/music/library/songs/${encodeURIComponent(trackId)}`, {
      credentials: 'include',
      signal,
    });
    if (!response.ok) throw new Error('Failed to load song details');
    return response.json() as Promise<MusicLibrarySong>;
  }

  async getLyrics(songId: string, signal?: AbortSignal): Promise<LyricsResult> {
    const trackId = canonicalTrackId(songId);
    const response = await fetch(`/api/music/tracks/${encodeURIComponent(trackId)}/lyrics`, {
      credentials: 'include',
      signal,
    });

    if (response.status === 404) throw new Error('This song is not available in Cantaro.');
    if (!response.ok) throw new Error('Lyrics could not be loaded right now.');
    return response.json() as Promise<LyricsResult>;
  }

  async updatePlaylistArtwork(playlistId: string, image: File | null): Promise<void> {
    const body = new FormData();
    if (image) body.set('image', image);
    const response = await fetch('/api/music/library/playlists/' + encodeURIComponent(playlistId) + '/artwork', {
      credentials: 'include',
      method: image ? 'PUT' : 'DELETE',
      body: image ? body : undefined,
    });
    if (!response.ok) {
      const result = await response.json().catch(() => null);
      throw new Error(result?.error ?? 'Could not update the playlist cover.');
    }
  }

  async addSongToPlaylist(songId: string, playlistId: string): Promise<void> {
    const trackId = canonicalTrackId(songId);
    await this.mutatePlaylist('POST', playlistId, `songs/${encodeURIComponent(trackId)}`);
  }

  async removePlaylistEntry(playlistId: string, entryId: string): Promise<void> {
    await this.mutatePlaylist('DELETE', playlistId, `entries/${encodeURIComponent(entryId)}`);
  }

  private async mutatePlaylist(method: 'POST' | 'DELETE', playlistId: string, entryPath: string): Promise<void> {
    const response = await fetch(`/api/music/library/playlists/${encodeURIComponent(playlistId)}/${entryPath}`, {
      method,
      credentials: 'include',
    });
    if (!response.ok) {
      const body = await response.json().catch(() => null) as { error?: string } | null;
      throw playlistMutationError(method, body);
    }
  }
}

export const musicLibraryApi = new MusicLibraryApiClient();
