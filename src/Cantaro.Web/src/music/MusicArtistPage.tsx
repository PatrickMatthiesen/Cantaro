import { Link, Navigate } from '@tanstack/react-router';
import { useEffect, useState, type ReactElement } from 'react';
import { MusicPlatformIcon, MusicUiIcon, musicLibraryApi, type MusicLibraryArtist } from '@cantaro/client-shared/music';
import { ActionButton, actionClassName } from '@cantaro/client-shared/ui';
import { creditRoles } from './artistFilter';
import { MusicArtwork } from './MusicArtwork';
import { useMusicLibraryContext } from './MusicLibraryStateContext';
import { MusicTrackTable } from './MusicCollectionDetailPage';
import { MusicPageShell } from './MusicPageShell';
import { isPlatformId, mapSongToTrack, platformName } from './musicPresentation';
import { useLibraryPlayback } from './playback/useLibraryPlayback';

function ArtistHeader({ artist }: { artist: MusicLibraryArtist }) {
  const inLibrary = artist.songs.some((song) => song.playlists.length);
  const profiles = artist.providers.flatMap(({ provider, profileUrl }) => profileUrl ? [{ provider, profileUrl }] : []);
  return (
    <header className="flex flex-wrap items-center gap-6 border-b border-border-subtle py-8 sm:gap-9">
      <MusicArtwork src={artist.artworkUrl ?? undefined} className="size-32 rounded-full sm:size-48" />
      <div className="min-w-0 flex-1 basis-64">
        <h1 className="text-3xl font-black tracking-tight wrap-anywhere text-content sm:text-5xl">{artist.name}</h1>
        {inLibrary || profiles.length > 0 ? (
          <div className="mt-6 flex flex-wrap gap-3">
            {inLibrary ? (
              <Link to="/music/songs" search={{ artistId: artist.id }} className={actionClassName({ tone: 'personal' })}>
                View in Songs
              </Link>
            ) : null}
            {profiles.map(({ provider, profileUrl }) => (
              <a key={provider} href={profileUrl} target="_blank" rel="noreferrer" className={actionClassName()}>
                {provider === 'musicbrainz' || isPlatformId(provider) ? (
                  <MusicPlatformIcon platformId={provider} className="size-5 shrink-0" />
                ) : null}
                {provider === 'musicbrainz' ? 'MusicBrainz' : platformName(provider)}
                <MusicUiIcon name="externalLink" className="size-4 shrink-0 text-content-muted" />
              </a>
            ))}
          </div>
        ) : null}
      </div>
    </header>
  );
}

function ArtistDetail({ artist }: { artist: MusicLibraryArtist }) {
  const { trackActions } = useLibraryPlayback(artist.songs);
  const tracks = artist.songs.map((song) => ({
    ...mapSongToTrack(song),
    creditRoles: song.artistCredits.filter((credit) => credit.artistId === artist.id).map((credit) => creditRoles[credit.role]),
  }));
  return (
    <>
      <ArtistHeader artist={artist} />
      <h2 className="my-5 text-xl font-bold text-content">Known songs ({tracks.length.toLocaleString()})</h2>
      <MusicTrackTable tracks={tracks} emptyTrackLabel="No known songs" {...trackActions} />
    </>
  );
}

interface ArtistLookupProps {
  artistId: string;
  filteredTracks?: { id: string }[];
  children?: ReactElement;
}

// A merge can invalidate the loaded library while the artist page is open.
// Reload once when the artist's current library memberships differ from the cache.
function RefreshArtistLibrary() {
  const { reload, isLoading } = useMusicLibraryContext();
  const [attempted, setAttempted] = useState(false);
  useEffect(() => {
    void reload().then(() => setAttempted(true));
  }, [reload]);
  if (!attempted || isLoading) return <div role="status" aria-label="Refreshing music library" />;
  return (
    <div role="alert" className="flex items-center gap-4 py-8 text-danger-content">
      Could not refresh songs for this artist.
      <ActionButton tone="secondary" onClick={() => void reload()}>Retry</ActionButton>
    </div>
  );
}

export function ArtistResult({ artistId, artist, filteredTracks, children }: ArtistLookupProps & { artist: MusicLibraryArtist | null }) {
  if (filteredTracks) {
    if (artist && artist.id !== artistId) return <Navigate to="/music/songs" search={{ artistId: artist.id }} replace />;
    const owned = new Set(artist?.songs.filter((song) => song.playlists.length).map((song) => song.id));
    if (owned.size !== filteredTracks.length || filteredTracks.some((track) => !owned.has(track.id))) {
      return <RefreshArtistLibrary />;
    }
    if (owned.size && children) return children;
    return <p className="py-6 text-content-muted">No songs by this artist in your library.</p>;
  }
  if (!artist) return <h1 className="py-12 text-2xl font-bold text-content">Artist not found</h1>;
  if (artist.id !== artistId) return <Navigate to="/music/artists/$artistId" params={{ artistId: artist.id }} replace />;
  return <ArtistDetail artist={artist} />;
}

export function ArtistLookup({ artistId, filteredTracks, children }: ArtistLookupProps) {
  const [artist, setArtist] = useState<MusicLibraryArtist | null | 'error'>();
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    void musicLibraryApi.getArtist(artistId, controller.signal).then(
      (result) => { if (!controller.signal.aborted) setArtist(result); },
      () => { if (!controller.signal.aborted) setArtist('error'); },
    );
    return () => controller.abort();
  }, [artistId, attempt, filteredTracks]);

  if (artist === undefined) {
    return <div role="status" aria-label="Loading artist" className="my-8 h-48 animate-pulse bg-surface-subtle" />;
  }
  if (artist === 'error') {
    return (
      <div role="alert" className="flex items-center gap-4 py-8 text-danger-content">
        Could not load this artist.
        <ActionButton tone="secondary" onClick={() => { setArtist(undefined); setAttempt(attempt + 1); }}>Retry</ActionButton>
      </div>
    );
  }
  return <ArtistResult artistId={artistId} artist={artist} filteredTracks={filteredTracks}>{children}</ArtistResult>;
}

export function MusicArtistPage({ artistId }: { artistId: string }) {
  return (
    <MusicPageShell>
      <div className="mx-auto max-w-360">
        <Link to="/music/songs" className="inline-flex items-center gap-2 py-2 text-sm font-bold text-content-muted hover:text-content">
          <MusicUiIcon name="arrowLeft" className="size-4" /> Songs
        </Link>
        <ArtistLookup key={artistId} artistId={artistId} />
      </div>
    </MusicPageShell>
  );
}
