import { PlaylistCover, type MusicLibraryResponse, type MusicLibrarySong } from '@cantaro/client-shared/music';
import { useEffect, useState, type ReactNode } from 'react';
import { openCantaroPage } from '../shell/openCantaroPage';
import { loadCanonicalSong, loadPlaylistArtwork } from './musicService';
import { SongLyrics } from './SongLyrics';
import { SongSection } from './SongSection';
import type { UpdateLibrarySong } from './useMusicLibraryState';
import {
  type PlaylistController,
  type PlaylistMembership,
  usePlaylistController,
} from './usePlaylistController';

export function SongDetail({ song, playlists, librarySongs, onSelectSong, onUpdateSong, onRefreshLibrary, onBack }: {
  song: MusicLibrarySong;
  playlists: MusicLibraryResponse['playlists'];
  librarySongs: MusicLibrarySong[];
  onSelectSong: (song: MusicLibrarySong) => void;
  onUpdateSong: UpdateLibrarySong;
  onRefreshLibrary: () => Promise<void>;
  onBack: () => void;
}) {
  useSongDetails(song, onUpdateSong);
  const [openError, setOpenError] = useState(false);
  const controller = usePlaylistController(song, playlists, onRefreshLibrary, librarySongs);
  const openPage = (path: string) => {
    setOpenError(false);
    void openCantaroPage(path).catch(() => setOpenError(true));
  };

  return (
    <article className="p-1">
      <button type="button" onClick={onBack} className="min-h-9 px-2 text-xs font-bold text-content-muted hover:bg-surface-hover hover:text-content">← Back to music</button>
      <SongSummary song={song} />
      <PlatformLinks song={song} />
      <SongLyrics songId={song.id} />
      <RelatedRecordings song={song} onSelect={(id) => {
        const related = librarySongs.find(candidate => candidate.id === id);
        if (related) onSelectSong(related);
        else openPage(songPath(id));
      }} />
      <Identifiers song={song} />
      <MatchStatus song={song} onOpen={openPage} />
      {openError ? <p role="alert" className="px-3 text-xs text-content-muted">Could not open Cantaro.</p> : null}
      <Playlists controller={controller} />
    </article>
  );
}

function useSongDetails(librarySong: MusicLibrarySong, updateSong: UpdateLibrarySong) {
  const [initialSong] = useState(librarySong);
  useEffect(() => {
    if (!initialSong.id.startsWith('track:')) return;
    let active = true;
    void loadCanonicalSong(initialSong.id.slice(6)).then(song => {
      // A playlist edit may have updated the library while the details loaded; keep its memberships while merging canonical details.
      if (active) {
        updateSong(initialSong.id, current => (
          current === initialSong
            ? song
            : { ...song, playlists: current.playlists }
        ));
      }
    }).catch(() => undefined);
    return () => { active = false; };
  }, [initialSong, updateSong]);
}

function MatchStatus({ song, onOpen }: { song: MusicLibrarySong; onOpen: (path: string) => void }) {
  const canonical = song.id.startsWith('track:');
  return (
    <SongSection title="Match status">
      <p className="text-xs capitalize text-content-muted">
        {canonical ? 'Canonical recording' : song.matchStatus?.replace(/[-_]/g, ' ') || 'Needs matching'}
      </p>
      <button type="button" className={songActionClass} onClick={() => onOpen(canonical ? songPath(song.id) : '/music/matching')}>
        {canonical ? 'Open song in Cantaro' : 'Review match in Cantaro'}
      </button>
    </SongSection>
  );
}

function SongSummary({ song }: { song: MusicLibrarySong }) {
  const duration = song.durationSeconds
    ? ` · ${Math.floor(song.durationSeconds / 60)}:${String(song.durationSeconds % 60).padStart(2, '0')}`
    : '';
  return (
    <SongHero artworkUrl={song.thumbnailUrl} credits={song.artistCredits}>
      <div className="min-w-0">
        <h1 className="text-lg font-bold text-content">{song.title}</h1>
        <p className="text-sm text-content-muted">{song.artist || 'Unknown artist'}</p>
        <p className="mt-1 text-xs text-content-muted">{song.albums.join(', ') || 'No album'}{duration}</p>
        {song.versionLabels?.length ? <p className="mt-1 text-xs text-content-muted">{song.versionLabels.join(' · ')}</p> : null}
      </div>
    </SongHero>
  );
}

function SongHero({ artworkUrl, credits, children }: {
  artworkUrl?: string;
  credits: MusicLibrarySong['artistCredits'];
  children: ReactNode;
}) {
  const [failedArtwork, setFailedArtwork] = useState<string>();
  const artwork = artworkUrl !== failedArtwork ? artworkUrl : undefined;
  return (
    <div className="relative isolate mt-1 overflow-hidden border-y border-border-subtle bg-surface-subtle px-3 py-4">
      {artwork ? <img src={artwork} alt="" className="absolute inset-0 -z-20 size-full scale-110 object-cover opacity-15 blur-xl" /> : null}
      <div className="absolute inset-0 -z-10 bg-linear-to-r from-canvas via-canvas/90 to-canvas/60" aria-hidden />
      <div className="flex gap-3">
        {artwork ? <img src={artwork} alt="" onError={() => setFailedArtwork(artwork)} className="size-20 shrink-0 object-cover" />
          : <div aria-hidden className="size-20 shrink-0 bg-surface" />}
        {children}
      </div>
      <ArtistCredits credits={credits} />
    </div>
  );
}

function ArtistCredits({ credits }: { credits: MusicLibrarySong['artistCredits'] }) {
  if (!credits.length) return null;
  const ordered = [...credits].sort((left, right) => left.position - right.position);
  return (
    <dl className="mt-3 space-y-1 text-xs text-content-muted">
      {ordered.map(credit => <div key={`${credit.position}-${credit.role}-${credit.name}`} className="flex gap-2">
        <dt className="capitalize">{credit.role}</dt>
        <dd>{credit.creditedName || credit.name}</dd>
      </div>)}
    </dl>
  );
}

function PlatformLinks({ song }: { song: MusicLibrarySong }) {
  if (song.platformLinks.length === 0) return null;
  return (
    <SongSection title="Listen">
      <div className="flex flex-wrap gap-2">
        {song.platformLinks.map((link) => (
          <a key={`${link.platform}-${link.url}`} href={link.url} target="_blank" rel="noreferrer" className="flex min-h-9 items-center gap-2 border border-border-strong bg-surface px-3 py-2 text-xs font-bold text-content hover:bg-surface-hover hover:text-personal-accent-strong">
            {link.label}
          </a>
        ))}
      </div>
    </SongSection>
  );
}

function Identifiers({ song }: { song: MusicLibrarySong }) {
  if (song.sourceIdentities.length === 0) return null;
  return (
    <SongSection title="Identifiers">
      {song.sourceIdentities.map((identity) => (
        <p key={`${identity.source}-${identity.externalId}`} className="truncate text-xs text-content-muted">
          <b>{identity.source}:</b> {identity.externalId}
        </p>
      ))}
    </SongSection>
  );
}

const songActionClass = 'min-h-9 text-left text-xs font-bold text-personal-accent-strong hover:underline focus-visible:outline-2 focus-visible:outline-focus';

function songPath(id: string) {
  return `/music/songs/${encodeURIComponent(id)}`;
}

function RelatedRecordings({ song, onSelect }: { song: MusicLibrarySong; onSelect: (id: string) => void }) {
  if (!song.relatedRecordings?.length) return null;
  return (
    <SongSection title="Related recordings">
      <ul className="divide-y divide-border-subtle">
        {song.relatedRecordings.map(recording => (
          <li key={recording.id}>
            <button type="button" className={songActionClass} onClick={() => onSelect(recording.id)}>{recording.title}</button>
            <p className="pb-2 text-xs text-content-muted">
              {[recording.artist, ...recording.versionLabels, ...recording.relationshipLabels].filter(Boolean).join(' · ')}
            </p>
          </li>
        ))}
      </ul>
    </SongSection>
  );
}

function Playlists({ controller }: { controller: PlaylistController }) {
  return (
    <SongSection title="Playlists">
      <PlaylistHeader controller={controller} />
      <MembershipList controller={controller} />
      <PlaylistPicker controller={controller} />
      {controller.message ? <p className="mt-2 text-xs text-content-muted" role="status">{controller.message}</p> : null}
    </SongSection>
  );
}

function PlaylistHeader({ controller }: { controller: PlaylistController }) {
  if (!controller.trackId || controller.availablePlaylists.length === 0) return null;
  return (
    <button
      type="button"
      onClick={() => controller.setShowPicker((value) => !value)}
      className="mb-2 flex size-8 items-center justify-center border border-border-strong bg-surface text-lg font-bold text-personal-accent-strong hover:bg-surface-hover"
      aria-label="Add to another playlist"
    >+</button>
  );
}

function MembershipList({ controller }: { controller: PlaylistController }) {
  if (controller.memberships.length === 0) return <p className="text-xs text-content-muted">Not currently in a playlist.</p>;
  return (
    <div className="divide-y divide-border-subtle border-y border-border-subtle">
      {controller.memberships.map((membership) => (
        <MembershipRow key={membership.entryId} membership={membership} controller={controller} />
      ))}
    </div>
  );
}

function MembershipRow({ membership, controller }: {
  membership: PlaylistMembership;
  controller: PlaylistController;
}) {
  const playlist = controller.playlists.find(item => item.id === membership.playlistId);
  const confirming = controller.confirmingRemoval === membership.entryId;
  return (
    <div className="group flex min-h-10 items-center gap-2 px-2 text-sm text-content hover:bg-danger-surface">
      {playlist && <PlaylistCover cover={controller.cover(playlist)} className="size-8" loadCustom={loadPlaylistArtwork} />}
      <span className="min-w-0 flex-1 truncate">{membership.playlistName} <span className="text-xs text-content-subtle">#{membership.position + 1}</span></span>
      {confirming ? <RemovalConfirmation membership={membership} controller={controller} /> : (
        <button
          type="button"
          onClick={() => controller.setConfirmingRemoval(membership.entryId)}
          className="flex size-7 items-center justify-center text-danger-content opacity-0 transition-opacity hover:bg-danger-surface group-hover:opacity-100 focus:opacity-100"
          aria-label={`Remove from ${membership.playlistName}`}
        >×</button>
      )}
    </div>
  );
}

function RemovalConfirmation({ membership, controller }: {
  membership: PlaylistMembership;
  controller: PlaylistController;
}) {
  return (
    <div className="flex items-center gap-1">
      <span className="text-[11px] font-semibold text-danger-content">Remove?</span>
      <button type="button" disabled={controller.busy !== null} onClick={() => void controller.removeFromPlaylist(membership)} className="bg-danger-action px-2 py-1 text-[11px] font-bold text-danger-action-content hover:bg-danger-action-hover">Confirm</button>
      <button type="button" onClick={() => controller.setConfirmingRemoval(null)} className="px-2 py-1 text-[11px] font-bold text-content-muted">Cancel</button>
    </div>
  );
}

function PlaylistPicker({ controller }: { controller: PlaylistController }) {
  if (!controller.showPicker) return null;
  return (
    <div className="mt-3 flex flex-wrap gap-2 border-t border-border-subtle pt-3">
      {controller.availablePlaylists.map((playlist) => (
        <button
          key={playlist.id}
          type="button"
          disabled={controller.busy !== null}
          onClick={() => void controller.addToPlaylist(playlist)}
          className="flex min-h-9 items-center gap-2 border border-border-strong bg-surface px-3 text-xs font-bold text-content hover:bg-surface-hover hover:text-personal-accent-strong disabled:opacity-50"
        >
          <PlaylistCover cover={controller.cover(playlist)} className="size-7" loadCustom={loadPlaylistArtwork} />
          {controller.busy === playlist.id ? 'Adding…' : playlist.name}
        </button>
      ))}
    </div>
  );
}
