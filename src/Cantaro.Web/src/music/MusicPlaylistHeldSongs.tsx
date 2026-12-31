import type { MusicLibrarySong, PlaylistHeldSong, PlaylistRecordingDecision, PlaylistSyncService } from '@cantaro/client-shared/music';
import { Link } from '@tanstack/react-router';
import { ArrowUpRight, X } from 'lucide-react';
import { useEffect, useRef } from 'react';
import { platformName } from './musicPresentation';

type SongPage = Pick<MusicLibrarySong, 'id' | 'title' | 'artist'>;
export type PlaylistSongsByEntryId = ReadonlyMap<string, SongPage>;
type DecideRecording = (entryId: string, token: string, decision: PlaylistRecordingDecision) => void;

const recordingDecisionButton = 'min-h-11 border border-border-strong px-3 font-semibold text-content hover:bg-surface-hover focus-visible:outline-2 focus-visible:outline-focus aria-disabled:opacity-50';
const mergeEffect = 'Merge these two entries into one in Cantaro. No songs will be removed from linked playlists.';

const recordingUrls = {
  spotify: /^https:\/\/open\.spotify\.com\/track\/[A-Za-z0-9]{22}$/,
  youtube: /^https:\/\/www\.youtube\.com\/watch\?v=[A-Za-z0-9_-]{11}$/,
} satisfies Record<PlaylistSyncService, RegExp>;

function CantaroRecording({ label, song, title, artist, position, version }: {
  label: string;
  song: SongPage | undefined;
  title: string | null;
  artist: string | null;
  position: number | null;
  version?: string | null;
}) {
  const name = song?.title || title || 'Unknown song';
  const credit = song?.artist || artist;
  const details = <>{name}{credit ? <span className="font-normal text-content-muted"> · {credit}</span> : null}</>;
  return <div className="min-w-0">
    <p className="text-xs text-content-muted">{label}{version ? ` · ${version}` : null}{position != null ? ` · Cantaro position ${position + 1}` : null}</p>
    {song ? <Link to="/music/songs/$songId" params={{ songId: song.id }}
      className="inline-flex min-h-11 max-w-full items-center py-1 font-semibold text-content underline underline-offset-2 focus-visible:outline-2 focus-visible:outline-focus">
      <span className="wrap-anywhere">{details}<span className="sr-only"> ({label}, opens in Cantaro)</span></span>
    </Link> : <p className="pt-1 font-semibold wrap-anywhere text-content">{details}</p>}
  </div>;
}

function ProviderRecording({ song, service, duplicate }: { song: PlaylistHeldSong; service: PlaylistSyncService; duplicate: boolean }) {
  const platform = platformName(service);
  const position = song.position + 1;
  const url = song.platformUrl;
  return <div className="flex flex-wrap items-center justify-between gap-x-3">
    <p className="font-semibold text-content">{duplicate ? `Possible duplicate · ${platform} position ${position}` : `${platform} position ${position}`}</p>
    {url && recordingUrls[service].test(url) ? <a href={url} target="_blank" rel="noopener noreferrer"
      className="inline-flex min-h-11 max-w-full items-center gap-1.5 text-content underline underline-offset-2 focus-visible:outline-2 focus-visible:outline-focus">
      <span>Open on {platform}<span className="sr-only"> (playlist position {position}, opens in a new tab)</span></span>
      <ArrowUpRight className="size-3.5 shrink-0" aria-hidden />
    </a> : null}
  </div>;
}

function RecordingDecision({ song, title, service, busy, onDecision }: {
  song: PlaylistHeldSong; title: string; service: PlaylistSyncService; busy: boolean; onDecision: DecideRecording;
}) {
  const decided = song.decision === 'keep';
  const labels = decisionLabels[service];
  const saved = decided ? <span className="text-xs font-medium text-content">{labels.saved}</span> : null;
  const token = song.previewToken;
  if (!token?.trim()) return saved;

  const recording = `${title} at ${platformName(service)} position ${song.position + 1}`;
  const actionLabel = decided ? 'Undo' : labels.keep;
  const merge = service === 'youtube' ? <YouTubeMergeChoice song={song} recording={recording} busy={busy}
    onMerge={() => onDecision(song.entryId, token, 'merge')} /> : null;

  return <div className="flex flex-wrap items-center gap-x-3 gap-y-2">
    {saved}
    <button type="button" aria-disabled={busy || undefined}
      onClick={() => { if (!busy) onDecision(song.entryId, token, decided ? 'undo' : 'keep'); }}
      aria-label={`${actionLabel} for ${recording}`} className={recordingDecisionButton}>{actionLabel}</button>
    {merge}
  </div>;
}

function YouTubeMergeChoice({ song, recording, busy, onMerge }: {
  song: PlaylistHeldSong; recording: string; busy: boolean; onMerge: () => void;
}) {
  if (song.canMerge === false && song.decision !== 'keep') {
    return <p className="order-first w-full text-content-muted">Merge is unavailable for this match. You can leave it under review.</p>;
  }
  if (!song.canMerge) return null;
  function confirmMerge() {
    if (!busy && window.confirm(`Merge this match in Cantaro? ${mergeEffect}`)) onMerge();
  }
  return <>
    <p className="order-first w-full text-content-muted">{mergeEffect}</p>
    <button type="button" aria-disabled={busy || undefined}
      onClick={confirmMerge} aria-label={`Merge in Cantaro for ${recording}`}
      className={recordingDecisionButton}>Merge in Cantaro</button>
  </>;
}

const decisionLabels = {
  spotify: { reason: 'recording_conflict', keep: 'Keep saved match', saved: 'Saved match kept' },
  youtube: { reason: 'duplicate_match', keep: 'Keep separate', saved: 'Kept separate' },
} satisfies Record<PlaylistSyncService, { reason: string; keep: string; saved: string }>;

function ComparedRecording({ song, service, songsByEntryId, duplicate }: {
  song: PlaylistHeldSong; service: PlaylistSyncService; songsByEntryId: PlaylistSongsByEntryId; duplicate: boolean;
}) {
  const other = song.otherEntryId ? songsByEntryId.get(song.otherEntryId) : undefined;
  const { otherTitle, otherArtist, otherPosition } = song;
  const spotify = service === 'spotify';
  const hasLocalPosition = other !== undefined || otherPosition != null;
  if (!spotify && !hasLocalPosition && !otherTitle && !otherArtist) return null;
  const label = spotify ? 'Catalog match in Cantaro'
    : duplicate && hasLocalPosition ? 'Already in this playlist' : 'Another possible recording';
  return <CantaroRecording label={label} song={other} title={otherTitle} artist={otherArtist} position={otherPosition} version={song.otherVersionLabel} />;
}

function HeldSong({ song, service, songsByEntryId, busy, onDecision }: {
  song: PlaylistHeldSong; service: PlaylistSyncService; songsByEntryId: PlaylistSongsByEntryId;
  busy: boolean; onDecision: DecideRecording;
}) {
  const saved = songsByEntryId.get(song.entryId);
  const reviewable = song.reason === decisionLabels[service].reason;
  const duplicate = reviewable && service === 'youtube';
  return <li className="space-y-2 border-t border-border-subtle px-1 py-3 text-sm">
    <ProviderRecording song={song} service={service} duplicate={duplicate && song.decision !== 'keep'} />
    <div className="grid gap-x-6 gap-y-2 sm:grid-cols-2">
      <CantaroRecording label={service === 'spotify' ? 'Saved match in Cantaro' : 'Saved song'} song={saved} title={song.title} artist={song.artist} position={song.localPosition} version={song.versionLabel} />
      <ComparedRecording song={song} service={service} songsByEntryId={songsByEntryId} duplicate={duplicate} />
    </div>
    {reviewable ? <RecordingDecision song={song} title={saved?.title || song.title} service={service} busy={busy} onDecision={onDecision} /> : null}
  </li>;
}

export function MusicPlaylistHeldSongs({ service, songs, songsByEntryId, panelId, onClose, busy, refreshLabel, onDecision }: {
  service: PlaylistSyncService;
  songs: PlaylistHeldSong[];
  songsByEntryId: PlaylistSongsByEntryId;
  panelId: string;
  onClose: () => void;
  busy: boolean;
  refreshLabel?: string;
  onDecision: DecideRecording;
}) {
  const headingRef = useRef<HTMLHeadingElement>(null);
  useEffect(() => { headingRef.current?.focus(); }, []);
  const platform = platformName(service);
  const headingId = `${panelId}-heading`;
  const needsRefresh = refreshLabel && songs.some((song) => song.reason === decisionLabels[service].reason
    && song.decision !== 'keep' && !song.previewToken?.trim());
  return <section id={panelId} aria-labelledby={headingId} className="mt-3 min-w-0 border border-border-subtle bg-surface-raised px-3" onKeyDown={(event) => {
    if (event.key !== 'Escape') return;
    event.stopPropagation();
    onClose();
  }}>
    <div className="flex items-start justify-between gap-3">
      <h3 ref={headingRef} id={headingId} tabIndex={-1} className="py-3 text-sm font-semibold text-content focus-visible:outline-2 focus-visible:outline-focus">{platform} recording decisions</h3>
      <button type="button" aria-label={`Close ${platform} recording comparison`} onClick={onClose} className="flex size-11 shrink-0 items-center justify-center text-content-muted hover:bg-surface-hover focus-visible:outline-2 focus-visible:outline-focus"><X className="size-4" aria-hidden /></button>
    </div>
    {service === 'spotify' ? <p className="pb-2 text-sm text-content-muted">
      Choose Keep saved match if the saved recording is correct. This leaves Spotify unchanged. Undo reopens the comparison.
    </p> : null}
    {needsRefresh ? <p className="pb-2 text-xs text-content-muted">Use {refreshLabel} to refresh the comparison.</p> : null}
    <ul className="max-h-96 overflow-y-auto overscroll-contain focus-visible:outline-2 focus-visible:outline-focus" tabIndex={0} aria-labelledby={headingId}>
      {[...songs].sort((a, b) => a.position - b.position).map((song) => <HeldSong key={`${song.entryId}-${song.position}`} song={song} service={service} songsByEntryId={songsByEntryId} busy={busy} onDecision={onDecision} />)}
    </ul>
  </section>;
}
