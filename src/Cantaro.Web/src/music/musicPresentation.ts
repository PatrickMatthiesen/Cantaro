import type { MusicCollectionTrack } from './MusicCollectionDetailPage';
import { platformCatalog, songArtwork, type MusicLibraryPlaylist, type MusicLibrarySong, type PlatformId } from '@cantaro/client-shared/music';

export { isYouTubeThumbnailPlaceholder, isYouTubeVideoId, songArtwork } from '@cantaro/client-shared/music';

export function formatDuration(seconds?: number): string {
  if (!seconds) return '0:00';
  const minutes = Math.floor(seconds / 60);
  const remainingSeconds = seconds % 60;
  return `${minutes}:${String(remainingSeconds).padStart(2, '0')}`;
}

function hasTrackDuration(seconds: number | null | undefined): seconds is number {
  return typeof seconds === 'number' && Number.isInteger(seconds) && seconds > 0;
}

export function formatTrackDuration(seconds?: number | null): string | undefined {
  return hasTrackDuration(seconds) ? formatDuration(seconds) : undefined;
}

export function getCollectionDurationLabel(tracks: readonly { durationSeconds?: number | null }[]): string | undefined {
  if (tracks.length === 0) return undefined;

  let totalSeconds = 0;
  for (const { durationSeconds } of tracks) {
    if (!hasTrackDuration(durationSeconds)) return undefined;
    totalSeconds += durationSeconds;
  }

  const totalMinutes = Math.round(totalSeconds / 60);
  const hours = Math.floor(totalMinutes / 60);
  const minutes = totalMinutes % 60;
  return hours > 0 ? `${hours}h ${minutes}m` : `${minutes}m`;
}

export function formatTimestamp(value?: string): string | null {
  if (!value) return null;
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return null;
  return date.toLocaleDateString(undefined, { month: 'short', day: 'numeric' });
}

export function formatRelativeTime(value?: string | null, emptyLabel = 'Never synced'): string {
  if (!value) return emptyLabel;

  const date = new Date(value);
  const diffMs = Date.now() - date.getTime();
  const diffMinutes = Math.max(0, Math.round(diffMs / 60000));

  if (diffMinutes < 1) return 'Just now';
  if (diffMinutes < 60) return `${diffMinutes}m ago`;

  const diffHours = Math.round(diffMinutes / 60);
  if (diffHours < 24) return `${diffHours}h ago`;

  return `${Math.round(diffHours / 24)}d ago`;
}

export function latestTimestamp(values: Array<string | undefined | null>): string | null {
  const timestamps = values
    .filter((value): value is string => Boolean(value))
    .map((value) => new Date(value).getTime())
    .filter(Number.isFinite);

  if (timestamps.length === 0) return null;
  return new Date(Math.max(...timestamps)).toISOString();
}

export function isPlatformId(value: string): value is PlatformId {
  return platformCatalog.some((platform) => platform.id === value);
}

export function platformName(platformId: string): string {
  return platformCatalog.find((platform) => platform.id === platformId)?.name ?? platformId;
}

export function playlistLastSyncedAt(playlist: MusicLibraryPlaylist): string | null {
  return latestTimestamp(playlist.services.map((service) => service.lastSyncedAt));
}

function visiblePlatformIds(song: MusicLibrarySong): PlatformId[] {
  return song.sourcePlatforms.filter(isPlatformId);
}

export function songArtist(song: MusicLibrarySong): string {
  return song.artist || 'Unknown artist';
}

export function mapSongToTrack(song: MusicLibrarySong): MusicCollectionTrack {
  return {
    id: song.id,
    detailSongId: song.id,
    title: song.title,
    artist: songArtist(song),
    artistCredits: song.artistCredits,
    albums: song.albums,
    ...songArtwork(song),
    durationSeconds: song.durationSeconds,
    platformIds: visiblePlatformIds(song),
  };
}
