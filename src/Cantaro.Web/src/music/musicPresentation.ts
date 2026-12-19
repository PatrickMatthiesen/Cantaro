import { platformCatalog, type MusicLibraryPlaylist, type MusicLibrarySong, type PlatformId } from '@cantaro/client-shared/music';

const fallbackArtwork = [
  'https://images.unsplash.com/photo-1493225457124-a3eb161ffa5f?auto=format&fit=crop&w=640&q=80',
  'https://images.unsplash.com/photo-1516280440614-37939bbacd81?auto=format&fit=crop&w=640&q=80',
  'https://images.unsplash.com/photo-1511379938547-c1f69419868d?auto=format&fit=crop&w=640&q=80',
  'https://images.unsplash.com/photo-1524650359799-842906ca1c06?auto=format&fit=crop&w=640&q=80',
  'https://images.unsplash.com/photo-1458560871784-56d23406c091?auto=format&fit=crop&w=640&q=80',
  'https://images.unsplash.com/photo-1508700115892-45ecd05ae2ad?auto=format&fit=crop&w=640&q=80',
];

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

export function visiblePlatformIds(song: MusicLibrarySong): PlatformId[] {
  return song.sourcePlatforms.filter(isPlatformId);
}

export function isYouTubeVideoId(value: string): boolean {
  return /^[A-Za-z0-9_-]{11}$/.test(value);
}

export function youtubeSongArtworkUrls(song: MusicLibrarySong): string[] {
  return song.sourceIdentities
    .filter(({ source, externalId }) => (source === 'youtube' || source === 'youtube-music') && isYouTubeVideoId(externalId))
    .map(({ externalId }) => `https://i.ytimg.com/vi/${externalId}/mqdefault.jpg`);
}

export function songArtwork(song: MusicLibrarySong): { artworkUrl?: string; artworkFallbacks?: string[] } {
  const urls = youtubeSongArtworkUrls(song);
  if (song.thumbnailUrl) urls.push(song.thumbnailUrl);
  const [artworkUrl, ...fallbacks] = [...new Set(urls)];
  return { artworkUrl, artworkFallbacks: fallbacks.length ? fallbacks : undefined };
}

export function isYouTubeThumbnailPlaceholder(src: string, width: number, height: number): boolean {
  // YouTube serves a decodable 120×90 placeholder with a 404 for missing medium thumbnails.
  return width === 120 && height === 90
    && /^https:\/\/i\.ytimg\.com\/vi\/[A-Za-z0-9_-]{11}\/mqdefault\.jpg$/.test(src);
}

export function playlistArtwork(playlist: MusicLibraryPlaylist, index = 0): string {
  const seed = playlist.services.at(0)?.servicePlaylistId ?? playlist.id;
  const hash = Array.from(seed).reduce((total, char) => total + char.charCodeAt(0), index);
  return fallbackArtwork[hash % fallbackArtwork.length];
}

export function songArtist(song: MusicLibrarySong): string {
  return song.artist || 'Unknown artist';
}
