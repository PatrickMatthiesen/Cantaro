import { Link, Navigate } from '@tanstack/react-router';
import { useEffect, useState } from 'react';
import { MusicUiIcon, musicLibraryApi, type MusicLibraryArtist } from '@cantaro/client-shared/music';
import { ActionButton, actionClassName } from '@cantaro/client-shared/ui';
import { creditRoles } from './artistFilter';
import { MusicArtwork } from './MusicArtwork';
import { MusicTrackTable } from './MusicCollectionDetailPage';
import { MusicPageShell } from './MusicPageShell';
import { mapSongToTrack, platformName } from './musicPresentation';
import { useLibraryPlayback } from './playback/useLibraryPlayback';

function ArtistHeader({ artist }: { artist: MusicLibraryArtist }) {
  const inLibrary = artist.songs.some((song) => song.playlists.length);
  return (
    <header className="flex flex-wrap items-center gap-6 border-b border-border-subtle py-8 sm:gap-9">
      <MusicArtwork src={artist.artworkUrl ?? undefined} className="size-32 rounded-full sm:size-48" />
      <div className="min-w-0 flex-1 basis-64">
        <h1 className="text-3xl font-black tracking-tight wrap-anywhere text-content sm:text-5xl">{artist.name}</h1>
        <dl className="mt-5 grid gap-2 text-sm text-content-muted">
          <div className="flex flex-wrap gap-x-3">
            <dt>Cantaro ID</dt>
            <dd className="font-mono break-all">{artist.id}</dd>
          </div>
          {artist.providers.map(({ provider, externalId, profileUrl }) => (
            <div key={provider} className="flex flex-wrap gap-x-3">
              <dt>{provider === 'musicbrainz' ? 'MusicBrainz' : platformName(provider)} ID</dt>
              <dd className="min-w-0 font-mono break-all">
                {profileUrl ? (
                  <a href={profileUrl} target="_blank" rel="noreferrer" className="text-personal-accent-strong hover:underline">
                    {externalId}<MusicUiIcon name="externalLink" className="ml-1 inline size-4" />
                  </a>
                ) : externalId}
              </dd>
            </div>
          ))}
        </dl>
        {inLibrary ? (
          <Link to="/music/songs" search={{ artistId: artist.id }} className={actionClassName({ tone: 'secondary', className: 'mt-6' })}>
            View in Songs
          </Link>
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
  filter?: boolean;
}

export function ArtistResult({ artistId, artist, filter }: ArtistLookupProps & { artist: MusicLibraryArtist | null }) {
  if (filter) {
    return artist && artist.id !== artistId
      ? <Navigate to="/music/songs" search={{ artistId: artist.id }} replace />
      : <p className="py-6 text-content-muted">No songs by this artist in your library.</p>;
  }
  if (!artist) return <h1 className="py-12 text-2xl font-bold text-content">Artist not found</h1>;
  if (artist.id !== artistId) return <Navigate to="/music/artists/$artistId" params={{ artistId: artist.id }} replace />;
  return <ArtistDetail artist={artist} />;
}

export function ArtistLookup({ artistId, filter }: ArtistLookupProps) {
  const [artist, setArtist] = useState<MusicLibraryArtist | null | 'error'>();
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    const controller = new AbortController();
    void musicLibraryApi.getArtist(artistId, controller.signal).then(
      (result) => { if (!controller.signal.aborted) setArtist(result); },
      () => { if (!controller.signal.aborted) setArtist('error'); },
    );
    return () => controller.abort();
  }, [artistId, attempt]);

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
  return <ArtistResult artistId={artistId} artist={artist} filter={filter} />;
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
