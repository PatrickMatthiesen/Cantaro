import { Link, useNavigate } from '@tanstack/react-router';
import { MusicPlatformIcon, platformManager, playlistSyncApi, type PlaylistCreateCandidate, type PlaylistOrderComparison, type PlaylistRecordingDecision, type PlaylistSyncDetails, type PlaylistSyncLink } from '@cantaro/client-shared/music';
import { useId, useRef, useState, type Dispatch, type ReactNode, type RefObject, type SetStateAction } from 'react';
import { ArrowUpRight, Check, ChevronDown, Ellipsis, RefreshCw } from 'lucide-react';
import { MusicDateTime, MusicRelativeTime } from './MusicRelativeTime';
import { MusicPlaylistNameProposal } from './MusicPlaylistNameProposal';
import { MusicPlaylistInitializationRetry } from './MusicPlaylistInitializationRetry';
import { MusicPlaylistAttach, MusicPlaylistAttachForm } from './MusicPlaylistAttach';
import { PlaylistCreatePanel, PlaylistCreateTrigger } from './MusicPlaylistCreateReview';
import { usePlaylistCreateReview, type PlaylistCreateReviewState } from './usePlaylistCreateReview';
import { MusicPlaylistMatchReview } from './MusicPlaylistMatchReview';
import { MusicPlaylistHeldSongs, type PlaylistSongsByEntryId } from './MusicPlaylistHeldSongs';
import { platformName } from './musicPresentation';
import { allPlaylistRecordingDecisionsSaved, canQueuePlaylistLinkSync, canRecheckPlaylistLink, hasPendingPlaylistRecordingDecisions, hasPlaylistRecordingConflict, playlistLinkIssueGuidance, playlistLinkMatchResult, playlistLinkNeedsReconnect, playlistLinkOrderBlockReason, playlistLinkResultLabel, playlistLinkRetryAt, playlistLinkSyncActivity, playlistLinkSyncButton } from './playlistLinkResultLabel';
import { usePlaylistRetryClock } from './usePlaylistRetryClock';
import { useDismissiblePanel } from './useDismissiblePanel';

type LinkAction = (label: string, operation: () => Promise<PlaylistSyncDetails | void>) => Promise<boolean>;

function modeLabel(link: PlaylistSyncLink) {
  const labels: Record<string, string> = {
    import_only: `${platformName(link.service)} to Cantaro`,
    from_cantaro: `Cantaro to ${platformName(link.service)}`,
  };
  return labels[link.syncMode] ?? 'Two-way';
}

type ReviewTrigger = { reviewOpen: boolean; reviewId: string; reviewRef: RefObject<HTMLButtonElement | null>; onReview: () => void };

function RetryStatus({ link, now }: { link: PlaylistSyncLink; now: number }) {
  const retryAt = playlistLinkRetryAt(link);
  if (retryAt === null) return null;
  return <span>{retryAt > now ? 'Retry at' : 'Retry due since'} <MusicDateTime timestamp={retryAt} /></span>;
}

function MatchProgress({ link }: { link: PlaylistSyncLink }) {
  const activity = playlistLinkSyncActivity(link);
  if (link.state === 'missing' || activity === 'waiting' || activity === 'verifying') return null;
  if (!['pending', 'running', 'rate_limited', 'quota_limited'].includes(link.lastSyncStatus ?? '') || link.matchingTotalCount <= 0) return null;
  return <span>Matching {link.matchingProcessedCount} of {link.matchingTotalCount}</span>;
}

function UnmatchedResult({ link, reviewOpen, reviewId, reviewRef, onReview }: { link: PlaylistSyncLink } & ReviewTrigger) {
  const result = playlistLinkMatchResult(link);
  if (!result && !reviewOpen) return null;
  const reviewLabel = hasPendingPlaylistRecordingDecisions(link) || hasPlaylistRecordingConflict(link) ? 'Other unmatched songs' : 'Review matches';
  return <button ref={reviewRef} type="button" aria-expanded={reviewOpen} aria-controls={reviewId} onClick={onReview} className="inline-flex min-h-11 items-center text-left text-warning-content underline underline-offset-4 hover:text-content focus-visible:outline-2 focus-visible:outline-focus sm:min-h-8">{result === 'count' ? `${link.unresolvedCount} unmatched` : reviewLabel}</button>;
}

function playlistCheckedAt(link: PlaylistSyncLink) {
  if (playlistLinkNeedsReconnect(link) || link.state !== 'active') return null;
  if (!['success', 'partial', 'order_conflict'].includes(link.lastSyncStatus ?? '')) return null;
  const observedAt = link.sourceObservedAt;
  return observedAt && Number.isFinite(Date.parse(observedAt)) ? observedAt : null;
}

function SourceSnapshot({ link, checkedAt }: { link: PlaylistSyncLink; checkedAt: string | null }) {
  if (!checkedAt) return null;
  const count = link.sourceCount;
  return <>
    {count != null ? <span>{count.toLocaleString()} {count === 1 ? 'item' : 'items'} on {platformName(link.service)}</span> : null}
    <span>Checked <MusicRelativeTime value={checkedAt} /></span>
  </>;
}

function LinkResult({ link, now, heldSongsTrigger, reviewOpen, reviewId, reviewRef, onReview }: { link: PlaylistSyncLink; now: number; heldSongsTrigger: ReactNode } & ReviewTrigger) {
  const status = playlistLinkResultLabel(link);
  const checkedAt = playlistCheckedAt(link);
  return <div className="flex flex-wrap items-center gap-x-4 text-xs text-content-muted">
    {status || checkedAt ? <p className="flex flex-col gap-x-3 gap-y-0.5 sm:flex-row sm:flex-wrap sm:items-center">
      {status ? <span role="status" className="inline-flex items-center gap-1 font-medium text-content">
        {status === 'Synced' ? <Check className="size-3.5 text-success-content" aria-hidden /> : null}
        {status}
      </span> : null}
      <SourceSnapshot link={link} checkedAt={checkedAt} />
      <RetryStatus link={link} now={now} />
      <MatchProgress link={link} />
    </p> : null}
    {heldSongsTrigger}
    <UnmatchedResult link={link} reviewOpen={reviewOpen} reviewId={reviewId} reviewRef={reviewRef} onReview={onReview} />
  </div>;
}

function LinkSummary({ link, now, heldSongsTrigger, reviewOpen, reviewId, reviewRef, onReview }: { link: PlaylistSyncLink; now: number; heldSongsTrigger: ReactNode } & ReviewTrigger) {
  return <div className="flex min-w-0 items-center gap-3">
    <MusicPlatformIcon platformId={link.service} className="mt-0.5 size-6 shrink-0 self-start" />
    <div className="min-w-0">
      <p className="text-sm font-semibold text-content">{!link.servicePlaylistId.startsWith('pending:') ? <Link to="/music/platforms/$platformId/playlists/$playlistId" params={{ platformId: link.service, playlistId: link.servicePlaylistId }} aria-label={`Open linked ${platformName(link.service)} playlist`} className="inline-flex min-h-7 items-center gap-1.5 hover:underline focus-visible:outline-2 focus-visible:outline-focus">{platformName(link.service)}<ArrowUpRight className="size-3.5 text-content-muted" aria-hidden /></Link> : platformName(link.service)}</p>
      <LinkResult link={link} now={now} heldSongsTrigger={heldSongsTrigger} reviewOpen={reviewOpen} reviewId={reviewId} reviewRef={reviewRef} onReview={onReview} />
      {!link.heldSongs?.length && hasPlaylistRecordingConflict(link) && playlistLinkRetryAt(link) === null
        ? <p role="status" className="mt-1 max-w-prose text-sm leading-relaxed text-content">{playlistLinkIssueGuidance(link)}</p> : null}
    </div>
  </div>;
}

function UnlinkReview({ playlistId, link, isLast, busy, onAction, onClose }: {
  playlistId: string;
  link: PlaylistSyncLink;
  isLast: boolean;
  busy: boolean;
  onAction: LinkAction;
  onClose: () => void;
}) {
  const navigate = useNavigate();
  const [deleteRemote, setDeleteRemote] = useState(false);
  const [deleteLocal, setDeleteLocal] = useState(false);
  async function unlink() {
    const succeeded = await onAction(`unlink-${link.mappingId}`, () => playlistSyncApi.unlink(playlistId, link.mappingId, deleteRemote, deleteLocal));
    if (succeeded && deleteLocal) void navigate({ to: '/music/playlists' });
    if (succeeded) onClose();
  }
  return <div className="mt-3 space-y-2 border border-warning-border bg-warning-surface p-3 text-sm text-content">
    <p className="font-bold">Unlink {platformName(link.service)}?</p>
    {link.canDeleteRemote ? <label className="flex items-center gap-2"><input type="checkbox" checked={deleteRemote} onChange={(event) => setDeleteRemote(event.target.checked)} />Delete the {platformName(link.service)} playlist</label> : null}
    {isLast ? <label className="flex items-center gap-2"><input type="checkbox" checked={deleteLocal} onChange={(event) => setDeleteLocal(event.target.checked)} />Delete the Cantaro playlist too</label> : null}
    <div className="flex gap-2">
      <button type="button" disabled={busy} onClick={() => void unlink()} className="min-h-11 bg-danger-action px-4 font-bold text-danger-action-content disabled:opacity-50">Confirm unlink</button>
      <button type="button" disabled={busy} onClick={onClose} className="min-h-11 px-2 font-semibold underline">Cancel</button>
    </div>
  </div>;
}

function OrderComparisonSong({ entryId, position, songsByEntryId }: {
  entryId: string;
  position: number;
  songsByEntryId: PlaylistSongsByEntryId;
}) {
  const song = songsByEntryId.get(entryId);
  return <td className="px-2 py-1.5 align-top wrap-anywhere">
    <p className="text-xs text-content-muted">{`Position ${position + 1}`}</p>
    <p className="font-semibold">{song?.title || 'Unknown song'}{song?.artist ? <span className="font-normal text-content-muted"> · {song.artist}</span> : null}</p>
  </td>;
}

function OrderComparison({ platform, differences, songsByEntryId }: {
  platform: string;
  differences: PlaylistOrderComparison['differences'];
  songsByEntryId: PlaylistSongsByEntryId;
}) {
  return <details className="mt-2 min-w-0 text-sm text-content">
    <summary aria-label={`Compare song order with ${platform}`} className="min-h-11 w-fit cursor-pointer py-3 font-semibold underline underline-offset-4 focus-visible:outline-2 focus-visible:outline-focus">Compare song order</summary>
    <div role="region" aria-label={`${platform} song order comparison`} tabIndex={0} className="max-h-64 overflow-y-auto border border-border-subtle bg-surface-raised focus-visible:outline-2 focus-visible:outline-focus">
      <table className="w-full table-fixed text-left">
        <thead className="sticky top-0 bg-surface-raised">
          <tr><th scope="col" className="px-2 py-1.5">Cantaro</th><th scope="col" className="px-2 py-1.5">{platform}</th></tr>
        </thead>
        <tbody>
          {differences.map(({ cantaroEntryId, cantaroPosition, platformEntryId, platformPosition }) =>
            <tr key={`${cantaroPosition}-${platformPosition}`} className="border-t border-border-subtle">
              <OrderComparisonSong entryId={cantaroEntryId} position={cantaroPosition} songsByEntryId={songsByEntryId} />
              <OrderComparisonSong entryId={platformEntryId} position={platformPosition} songsByEntryId={songsByEntryId} />
            </tr>,
          )}
        </tbody>
      </table>
    </div>
  </details>;
}

function orderReviewBlockReason(link: PlaylistSyncLink, busy: boolean, canRefresh: boolean) {
  if (playlistLinkNeedsReconnect(link)) return 'Reconnect to refresh the order comparison.';
  if (link.state === 'missing') return 'Check and sync to refresh the order comparison.';
  const providerReason = playlistLinkOrderBlockReason(link);
  if (providerReason) return providerReason;
  if (playlistLinkSyncActivity(link) !== 'idle') return 'Wait for sync to finish before choosing an order.';
  if (busy) return 'Wait for the current playlist action to finish.';
  if (!canRefresh) return 'Order choices are on hold until the playlist can sync.';
  if (link.lastSyncStatus === 'order_conflict' && link.orderComparison?.previewToken?.trim()) return null;
  return `Choose ${playlistLinkSyncButton(link, false).label} to refresh the order comparison.`;
}

function orderReviewGuidance(link: PlaylistSyncLink) {
  if (link.issueCode === 'linked_read_incomplete' || link.issueCode === 'linked_write_uncertain')
    return 'Another playlist still needs to finish syncing.';
  if (link.syncMode === 'import_only') return null;
  const decisionsSaved = allPlaylistRecordingDecisionsSaved(link);
  if (link.issueCode === 'repeated_items') return decisionsSaved ? 'Repeated songs stay in place.'
    : 'New songs can still be added. Repeated songs stay in place.';
  if (decisionsSaved) return null;
  if (hasPendingPlaylistRecordingDecisions(link) || link.issueCode === 'linked_recording_conflict')
    return 'New songs can still be added. Protected recordings stay in place.';
  return 'New songs can still be added while order is under review.';
}

function OrderConflictReview({ playlistId, link, busy, canRefresh, onAction, songsByEntryId }: {
  playlistId: string;
  link: PlaylistSyncLink;
  busy: boolean;
  canRefresh: boolean;
  onAction: LinkAction;
  songsByEntryId: PlaylistSongsByEntryId;
}) {
  const pending = link.orderDecisionPending ?? link.lastSyncStatus === 'order_conflict';
  if (!pending) return null;
  const platform = platformName(link.service);
  const differences = link.orderComparison?.differences;
  const blocked = orderReviewBlockReason(link, busy, canRefresh);
  const token = blocked ? undefined : link.orderComparison?.previewToken;
  const guidance = blocked ?? orderReviewGuidance(link);
  function resolveOrder(use: 'cantaro' | 'platform') {
    if (!token) return;
    void onAction('order', () => playlistSyncApi.resolveOrder(playlistId, link.mappingId, use, token));
  }
  return <>
    {differences?.length ? <OrderComparison platform={platform} differences={differences} songsByEntryId={songsByEntryId} /> : null}
    <div role="group" aria-label="Playlist order choices" className="mt-2 space-y-2 text-sm">
      {guidance ? <p role={blocked ? 'status' : undefined} className="max-w-prose text-content-muted">{guidance}</p> : null}
      {!blocked ? <p className="max-w-prose text-content-muted">
        Keep the order in Cantaro or use {platform}’s order here. The chosen order may sync to linked platforms that accept changes.
      </p> : null}
      <div className="flex flex-wrap gap-2 text-warning-content">
        <button type="button" disabled={!token} onClick={() => resolveOrder('cantaro')} className="min-h-11 border border-warning-border px-3 font-bold focus-visible:outline-2 focus-visible:outline-focus disabled:opacity-50">Use Cantaro order</button>
        <button type="button" disabled={!token} onClick={() => resolveOrder('platform')} className="min-h-11 border border-warning-border px-3 font-bold focus-visible:outline-2 focus-visible:outline-focus disabled:opacity-50">Use {platform} order</button>
      </div>
    </div>
  </>;
}

function CreationRecovery({ playlistId, playlistName, link, busy, onAction }: {
  playlistId: string;
  playlistName: string;
  link: PlaylistSyncLink;
  busy: boolean;
  onAction: LinkAction;
}) {
  if (link.state === 'creation_uncertain') return <div className="mt-2 flex flex-wrap"><MusicPlaylistAttach playlistId={playlistId} playlistName={playlistName} service={link.service} busy={busy} onAttached={(operation) => onAction('recover-link', operation)} /></div>;
  return null;
}

function PlatformOptions({ link, busy, onUnlink }: { link: PlaylistSyncLink; busy: boolean; onUnlink: () => void }) {
  const { open, setOpen, triggerRef, panelRef, panelId } = useDismissiblePanel();
  return <div className="relative justify-self-end">
    <button type="button" ref={triggerRef} aria-label={`${platformName(link.service)} options`} title={`${platformName(link.service)} options`} aria-expanded={open} aria-controls={panelId} onClick={() => setOpen(!open)} className="flex size-11 items-center justify-center text-content-muted hover:bg-surface-hover hover:text-content focus-visible:outline-2 focus-visible:outline-focus"><Ellipsis className="size-5" aria-hidden /></button>
    {open ? <div ref={panelRef} id={panelId} className="absolute top-0 right-full z-10 mr-2 w-52 border border-border-strong bg-surface-raised p-1">
      <p className="px-3 py-2 text-xs text-content-muted">{modeLabel(link)} sync</p>
      <button type="button" disabled={busy} onClick={() => { setOpen(false); onUnlink(); }} className="min-h-11 w-full px-3 text-left text-sm text-danger-content hover:bg-surface-hover focus-visible:outline-2 focus-visible:outline-focus disabled:opacity-50">Unlink playlist</button>
    </div> : null}
  </div>;
}

function LinkPrimaryAction({ link, now, busy, requesting, onClick, create, createOpen, createTriggerRef, createPanelId }: {
  link: PlaylistSyncLink; now: number; busy: boolean; requesting: boolean; onClick: (() => Promise<boolean>) | null; create: PlaylistCreateReviewState;
  createOpen: boolean; createTriggerRef: RefObject<HTMLButtonElement | null>; createPanelId: string;
}) {
  const retryAt = playlistLinkRetryAt(link);
  if (link.state === 'creation_failed') return <PlaylistCreateTrigger label="Retry create" state={create} open={createOpen} busy={busy || playlistLinkNeedsReconnect(link) || (retryAt !== null && retryAt > now)} triggerRef={createTriggerRef} panelId={createPanelId} />;
  const { label, spinning } = playlistLinkSyncButton(link, requesting);
  return <button type="button" disabled={busy || !onClick} aria-busy={spinning} onClick={() => void onClick?.()} className="inline-flex min-h-11 items-center justify-center gap-2 border border-border-strong px-3 text-sm font-semibold text-content hover:bg-surface-hover focus-visible:outline-2 focus-visible:outline-focus disabled:opacity-50"><RefreshCw className={`size-4 shrink-0 ${spinning ? 'motion-safe:animate-spin' : ''}`} aria-hidden />{label}</button>;
}

function LinkError({ playlistId, link, busy, onAction }: { playlistId: string; link: PlaylistSyncLink; busy: boolean; onAction: LinkAction }) {
  const reconnect = playlistLinkNeedsReconnect(link);
  const guidance = reconnect ? `Reconnect ${platformName(link.service)} to allow playlist syncing.` : playlistLinkIssueGuidance(link);
  if (!guidance || hasPlaylistRecordingConflict(link)) return null;
  if (!reconnect && link.lastSyncStatus === 'partial') {
    return <p role="status" className="mt-1 ml-9 max-w-prose text-sm leading-relaxed text-content-muted">{guidance}</p>;
  }
  return <div className="mt-2 ml-9 flex flex-wrap items-center gap-x-3 gap-y-1">
      <p role="alert" className="min-w-0 text-sm leading-relaxed wrap-anywhere text-danger-content">{guidance}</p>
      {reconnect ? <button type="button" disabled={busy} onClick={() => void onAction(`reconnect-${link.mappingId}`, () => platformManager.connect(link.service, { route: `/music/playlists/${playlistId}`, trigger: 'playlist-sync-reconnect' }))} className="min-h-11 shrink-0 border border-border-strong px-3 text-sm font-semibold text-content hover:bg-surface-hover focus-visible:outline-2 focus-visible:outline-focus disabled:opacity-50">Reconnect</button> : null}
    </div>;
}

function LinkAttachPanel({ playlistId, playlistName, link, busy, onAction, open, setOpen,
  panelRef, panelId, preselected, triggerRef }: {
  playlistId: string; playlistName: string; link: PlaylistSyncLink; busy: boolean; onAction: LinkAction;
  open: boolean; setOpen: Dispatch<SetStateAction<boolean>>;
  panelRef: RefObject<HTMLDivElement | null>; panelId: string;
  preselected: PlaylistCreateCandidate | undefined; triggerRef: RefObject<HTMLButtonElement | null>;
}) {
  if (!open || !preselected) return null;
  function closeAttach() { setOpen(false); triggerRef.current?.focus(); }
  return <div ref={panelRef} id={panelId} className="pt-3" onKeyDown={(event) => {
      if (event.key !== 'Escape') return;
      event.stopPropagation();
      closeAttach();
    }}><MusicPlaylistAttachForm key={preselected.servicePlaylistId} playlistId={playlistId} playlistName={playlistName} service={link.service} busy={busy} preselected={preselected} onAttached={(operation) => onAction('recover-link', operation)} onClose={closeAttach} /></div>;
}

function LinkReviewPanels({ playlistId, link, linkCount, busy, onAction, onSync, reviewOpen, reviewId, closeReview, unlinkOpen, closeUnlink }: {
  playlistId: string; link: PlaylistSyncLink; linkCount: number; busy: boolean; onAction: LinkAction;
  onSync: (() => Promise<boolean>) | null;
  reviewOpen: boolean; reviewId: string; closeReview: () => void; unlinkOpen: boolean; closeUnlink: () => void;
}) {
  return <>
    {reviewOpen ? <MusicPlaylistMatchReview playlistId={playlistId} link={link} busy={busy} panelId={reviewId} onClose={closeReview} onSync={onSync} /> : null}
    {unlinkOpen ? <UnlinkReview playlistId={playlistId} link={link} isLast={linkCount === 1} busy={busy} onAction={onAction} onClose={closeUnlink} /> : null}
  </>;
}

function useRecordingReview(playlistId: string, link: PlaylistSyncLink, onAction: LinkAction) {
  const [open, setOpen] = useState(false);
  const panelId = useId();
  const triggerRef = useRef<HTMLButtonElement>(null);
  function close() {
    setOpen(false);
    triggerRef.current?.focus();
  }
  function decide(entryId: string, previewToken: string, decision: PlaylistRecordingDecision) {
    void onAction(`recording-${link.mappingId}`, () => playlistSyncApi.decideRecording(playlistId, link.mappingId, entryId, previewToken, decision));
  }
  return { open, setOpen, panelId, triggerRef, close, decide };
}

type RecordingReview = ReturnType<typeof useRecordingReview>;

function RecordingReviewTrigger({ link, review: { open, setOpen, panelId, triggerRef, close } }: {
  link: PlaylistSyncLink; review: RecordingReview;
}) {
  const songs = link.heldSongs;
  if (!songs?.length) return null;
  const saved = songs.filter((song) => song.decision === 'keep').length;
  const pending = songs.length - saved;
  const label = [pending && `Compare ${pending} ${pending === 1 ? 'match' : 'matches'}`,
    saved && `${saved} saved ${saved === 1 ? 'choice' : 'choices'}`].filter(Boolean).join(' · ');
  return <button type="button" ref={triggerRef}
    aria-expanded={open} aria-controls={panelId} aria-label={`${label} in ${platformName(link.service)} sync`}
    onClick={() => setOpen(!open)} onKeyDown={(event) => {
      if (event.key !== 'Escape' || !open) return;
      event.stopPropagation();
      close();
    }}
    className="inline-flex min-h-11 items-center gap-1 text-left font-medium text-content underline underline-offset-4 hover:text-content-muted focus-visible:outline-2 focus-visible:outline-focus sm:min-h-8">
    <ChevronDown className={`size-3.5 shrink-0 ${open ? 'rotate-180' : ''}`} aria-hidden />
    {label}
  </button>;
}

function RecordingReviewPanel({ link, review, busy, canRefresh, songsByEntryId }: {
  link: PlaylistSyncLink; review: RecordingReview; busy: boolean; canRefresh: boolean; songsByEntryId: PlaylistSongsByEntryId;
}) {
  const songs = link.heldSongs;
  if (!songs?.length) return null;
  if (!review.open) return <div id={review.panelId} hidden />;
  const canDecide = link.state === 'active' && !playlistLinkNeedsReconnect(link) && playlistLinkSyncActivity(link) !== 'syncing';
  const refreshLabel = canRefresh ? playlistLinkSyncButton(link, false).label : undefined;
  return <MusicPlaylistHeldSongs service={link.service} songs={songs} songsByEntryId={songsByEntryId}
    panelId={review.panelId} onClose={review.close} busy={busy || !canDecide} refreshLabel={refreshLabel} onDecision={review.decide} />;
}

export function MusicPlaylistLinkRow({ playlistId, playlistName, link, linkCount, busy, queueRequest, rechecking = false, onAction, songsByEntryId }: {
  playlistId: string;
  playlistName: string;
  link: PlaylistSyncLink;
  linkCount: number;
  busy: boolean;
  queueRequest: 'all' | 'single' | null;
  rechecking?: boolean;
  onAction: LinkAction;
  songsByEntryId: PlaylistSongsByEntryId;
}) {
  const [unlinkOpen, setUnlinkOpen] = useState(false);
  const [reviewOpen, setReviewOpen] = useState(false);
  const showingReview = reviewOpen && playlistLinkSyncActivity(link) !== 'verifying';
  const recordingReview = useRecordingReview(playlistId, link, onAction);
  const now = usePlaylistRetryClock(playlistLinkRetryAt(link));
  const sync = canQueuePlaylistLinkSync(link, now)
    ? () => onAction(`sync-${link.mappingId}`, () => playlistSyncApi.run(playlistId, link.service))
    : null;
  const recheck = canRecheckPlaylistLink(link, now)
    ? () => onAction(`recheck-${link.mappingId}`, () => playlistSyncApi.recheckLink(playlistId, link.mappingId))
    : null;
  const queuing = queueRequest === 'single' || (queueRequest === 'all' && sync !== null);
  const reviewId = useId();
  const reviewRef = useRef<HTMLButtonElement>(null);
  const { open: createOpen, setOpen: setCreateOpen, triggerRef: createTriggerRef, panelRef: createPanelRef, panelId: createPanelId } = useDismissiblePanel();
  const create = usePlaylistCreateReview(playlistId, link.service, (operation) => onAction('retry-create', operation), createOpen, setCreateOpen);
  const [preselected, setPreselected] = useState<PlaylistCreateCandidate | undefined>();
  const { open: attaching, setOpen: setAttaching, panelRef: attachPanelRef, panelId: attachPanelId } = useDismissiblePanel();
  function closeReview() { setReviewOpen(false); reviewRef.current?.focus(); }
  return <div className="border-t border-border-subtle py-4">
    <div className="grid items-center gap-3 sm:grid-cols-[minmax(0,1fr)_15rem]">
      <LinkSummary link={link} now={now} heldSongsTrigger={<RecordingReviewTrigger link={link} review={recordingReview} />} reviewOpen={showingReview} reviewId={reviewId} reviewRef={reviewRef} onReview={() => setReviewOpen(!reviewOpen)} />
      <div className="grid grid-cols-[minmax(0,1fr)_auto] items-center gap-2 max-sm:ml-9">
        <LinkPrimaryAction link={link} now={now} busy={busy} requesting={rechecking || queuing} onClick={recheck ?? sync} create={create} createOpen={createOpen} createTriggerRef={createTriggerRef} createPanelId={createPanelId} />
        <PlatformOptions link={link} busy={busy} onUnlink={() => setUnlinkOpen(true)} />
      </div>
    </div>
    <RecordingReviewPanel link={link} review={recordingReview} busy={busy} canRefresh={sync !== null} songsByEntryId={songsByEntryId} />
    <PlaylistCreatePanel open={createOpen} panelRef={createPanelRef} panelId={createPanelId} service={link.service} state={create} onSelect={(candidate) => { create.close(); setPreselected(candidate); setAttaching(true); }} />
    <LinkAttachPanel playlistId={playlistId} playlistName={playlistName} link={link} busy={busy} onAction={onAction} open={attaching} setOpen={setAttaching} panelRef={attachPanelRef} panelId={attachPanelId} preselected={preselected} triggerRef={createTriggerRef} />
    <LinkError playlistId={playlistId} link={link} busy={busy} onAction={onAction} />
    <OrderConflictReview playlistId={playlistId} link={link} busy={busy} canRefresh={sync !== null} onAction={onAction} songsByEntryId={songsByEntryId} />
    <CreationRecovery playlistId={playlistId} playlistName={playlistName} link={link} busy={busy} onAction={onAction} />
    <MusicPlaylistInitializationRetry playlistId={playlistId} link={link} busy={busy} onAction={onAction} />
    <MusicPlaylistNameProposal playlistId={playlistId} link={link} busy={busy} onAction={onAction} />
    <LinkReviewPanels playlistId={playlistId} link={link} linkCount={linkCount} busy={busy} onAction={onAction} onSync={sync} reviewOpen={showingReview} reviewId={reviewId} closeReview={closeReview} unlinkOpen={unlinkOpen} closeUnlink={() => setUnlinkOpen(false)} />
  </div>;
}
