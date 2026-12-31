import type { PlaylistSyncLink } from '@cantaro/client-shared/music';
import { platformName } from './musicPresentation';

type LinkStatus = Pick<PlaylistSyncLink, 'state' | 'lastSyncStatus' | 'reconnectRequired' | 'issueCode' | 'nextAttemptAt' | 'heldSongs'> & { service: string } & Partial<Pick<PlaylistSyncLink, 'syncMode' | 'unresolvedCount'>>;

const syncIssues = new Map([
  ['recording_conflict', { label: 'Sync paused to protect saved matches', guidance: 'Cantaro found conflicting matches for the same songs.' }],
  ['duplicate_match', { label: 'Sync paused to keep separate entries', guidance: 'A new match would combine two playlist entries.' }],
  ['track_verification', { label: 'Couldn’t verify playlist tracks', guidance: 'Check the songs in the linked playlist, then retry sync.' }],
  ['playlist_changed', { label: 'Playlist changed during sync', guidance: 'Retry sync to use the latest playlist.' }],
  ['sync_interrupted', { label: 'Sync interrupted', guidance: 'Retry sync to check the latest playlist before sending changes.' }],
  ['write_uncertain', { label: 'Playlist update could not be verified', guidance: 'Check the playlist on the platform before retrying.' }],
  ['sync_failed', { label: 'Sync failed', guidance: null }],
]);

const recoveryGuidance = new Map([
  ['creation_uncertain', 'Check whether the platform already created this playlist before linking it.'],
]);

const unavailableSpotifyItems = 'This Spotify playlist contains local files or unavailable items.';
const recordingIssues = new Set(['recording_conflict', 'duplicate_match']);
const partialIssueLabels = new Map([
  ['automatic_paused', 'Automatic sync paused'],
  ['linked_write_uncertain', 'Another playlist has an unverified update'],
  ['unavailable_items', 'Local or unavailable items preserved'],
  ['verification_pending', 'Waiting for song details'],
  ['repeated_items', 'Repeated songs kept in place'],
  ['linked_recording_conflict', 'Related recordings preserved'],
]);
const linkedReadLabels = new Map([['spotify', 'Waiting for YouTube'], ['youtube', 'Waiting for Spotify']]);

export function pendingPlaylistRecordingCount(link: Pick<PlaylistSyncLink, 'heldSongs'>) {
  return link.heldSongs?.filter((song) => song.decision !== 'keep').length ?? 0;
}

export function hasPendingPlaylistRecordingDecisions(link: Pick<PlaylistSyncLink, 'heldSongs'>) {
  return pendingPlaylistRecordingCount(link) > 0;
}

export function hasPlaylistOrderDecision(link: Pick<PlaylistSyncLink, 'orderDecisionPending' | 'lastSyncStatus'>) {
  return link.orderDecisionPending ?? link.lastSyncStatus === 'order_conflict';
}

export function allPlaylistRecordingDecisionsSaved(link: Pick<PlaylistSyncLink, 'heldSongs'>) {
  return Boolean(link.heldSongs?.length) && !hasPendingPlaylistRecordingDecisions(link);
}

export function playlistLinkNeedsReconnect(link: LinkStatus) {
  return link.reconnectRequired || link.state === 'reconnect_required' || link.lastSyncStatus === 'reconnect_required';
}

function isActiveSyncError(link: LinkStatus) {
  return link.state === 'active' && link.lastSyncStatus === 'error';
}

export function playlistLinkRetryAt(link: LinkStatus) {
  if (playlistLinkNeedsReconnect(link) || !link.nextAttemptAt) return null;
  if (link.state !== 'missing' && link.lastSyncStatus !== 'error' && !isPlaylistProviderCooldown(link.lastSyncStatus)) return null;
  const retryAt = Date.parse(link.nextAttemptAt);
  return Number.isFinite(retryAt) ? retryAt : null;
}

export function canQueuePlaylistLinkSync(link: LinkStatus, now: number) {
  const retryAt = playlistLinkRetryAt(link);
  return link.state === 'active' && !playlistLinkNeedsReconnect(link) && playlistLinkSyncActivity(link) === 'idle'
    && (retryAt === null || retryAt <= now);
}

export function canRecheckPlaylistLink(link: LinkStatus, now: number) {
  const retryAt = playlistLinkRetryAt(link);
  return link.state === 'missing' && !playlistLinkNeedsReconnect(link) && (retryAt === null || retryAt <= now);
}

export function playlistLinkSyncActivity(link: LinkStatus) {
  if (playlistLinkNeedsReconnect(link) || link.state !== 'active') return 'idle';
  if (link.lastSyncStatus === 'running') return 'syncing';
  if (link.lastSyncStatus === 'pending') {
    if (link.service === 'youtube' && link.issueCode === 'awaiting_playlist') return 'waiting';
    if (link.issueCode === 'verifying_changes') return 'verifying';
  }
  // The server retains an unresolved order decision when queuing a fresh read.
  const refreshingOrder = link.lastSyncStatus === 'order_conflict' && Number.isFinite(Date.parse(link.nextAttemptAt ?? ''));
  return link.lastSyncStatus === 'pending' || refreshingOrder ? 'queued' : 'idle';
}

export function playlistLinkSyncButton(link: LinkStatus, requesting: boolean) {
  const activity = playlistLinkSyncActivity(link);
  if (link.state === 'missing') return { label: 'Check and sync', spinning: requesting };
  if (activity === 'syncing') return { label: 'Syncing', spinning: true };
  if (requesting) return { label: 'Queuing...', spinning: true };
  if (activity === 'queued') return { label: 'Queued', spinning: false };
  return { label: isActiveSyncError(link) ? 'Retry sync' : 'Sync now', spinning: false };
}

export function isPlaylistProviderCooldown(status: string | null | undefined) {
  return status === 'rate_limited' || status === 'quota_limited';
}

function partialLabel(link: LinkStatus) {
  const issue = link.issueCode ?? '';
  if (issue === 'linked_read_incomplete') return linkedReadLabels.get(link.service) ?? 'Waiting for linked playlist';
  const label = partialIssueLabels.get(issue);
  if (label) return label;
  const recordingIssue = recordingIssues.has(issue);
  if ((!issue || recordingIssue) && allPlaylistRecordingDecisionsSaved(link))
    return link.unresolvedCount === 0 ? null : 'Partially synced';
  if (recordingIssue || hasPendingPlaylistRecordingDecisions(link)) return recordingReviewLabel(link);
  return 'Partially synced';
}

function recordingReviewLabel(link: LinkStatus) {
  if (link.service === 'spotify') return 'Cantaro recording matches differ';
  return pendingPlaylistRecordingCount(link) === 1 ? 'Possible duplicate' : 'Possible duplicates';
}

function partialGuidance(link: LinkStatus) {
  const platform = platformName(link.service);
  switch (link.issueCode) {
    case 'automatic_paused': return link.syncMode === 'import_only'
      ? `Choose Sync now to check for changes on ${platform}.` : 'Choose Sync now to finish manually.';
    case 'unavailable_items': return link.syncMode === 'import_only' || allPlaylistRecordingDecisionsSaved(link)
      ? null : 'New songs can still be added to Spotify.';
    case 'repeated_items': return 'Turn on Allow duplicate tracks in Settings to manage each copy.';
    case 'linked_read_incomplete':
    case 'linked_write_uncertain':
    case 'verification_pending': return null;
    default: return recordingGuidance(link);
  }
}

function recordingGuidance(link: LinkStatus) {
  if (link.syncMode === 'import_only' || allPlaylistRecordingDecisionsSaved(link)) return null;
  const issue = link.issueCode ?? '';
  return (recordingIssues.has(issue) || issue === 'linked_recording_conflict' || hasPendingPlaylistRecordingDecisions(link))
    ? 'Other songs can still be added, moved, or removed.' : null;
}

export function playlistLinkOrderBlockReason(link: LinkStatus) {
  if (link.service !== 'spotify' || link.lastSyncStatus !== 'order_conflict') return null;
  if (link.issueCode === 'unavailable_items') {
    if (link.syncMode === 'import_only' || allPlaylistRecordingDecisionsSaved(link)) return unavailableSpotifyItems;
    return `${unavailableSpotifyItems} New songs can still be added to Spotify.`;
  }
  if (link.issueCode === 'verification_pending') return 'Cantaro is waiting for Spotify to verify some songs.';
  return null;
}

function waitingLabel(link: LinkStatus) {
  return link.lastSyncStatus === 'quota_limited' && link.service === 'spotify'
    ? 'Spotify quota reached'
    : `Waiting for ${platformName(link.service)}`;
}

export function playlistLinkResultLabel(link: LinkStatus) {
  if (playlistLinkNeedsReconnect(link)) return 'Reconnect required';
  const activity = playlistLinkSyncActivity(link);
  if (activity === 'waiting') return waitingLabel(link);
  if (activity === 'verifying') return `Checking changes on ${platformName(link.service)}`;
  if (isActiveSyncError(link)) return syncIssueLabel(link);
  const stateLabels: Record<string, string> = {
    missing: 'Playlist unavailable',
    creation_uncertain: 'Playlist creation needs review', creating: 'Creating playlist',
    creation_failed: isPlaylistProviderCooldown(link.lastSyncStatus) ? waitingLabel(link) : 'Playlist creation failed',
  };
  const stateLabel = stateLabels[link.state];
  if (stateLabel) return stateLabel;
  if (link.lastSyncStatus === 'partial') return partialLabel(link);
  const syncLabels: Record<string, string> = {
    success: 'Synced', pending: 'Sync queued',
    running: 'Syncing', rate_limited: waitingLabel(link),
    quota_limited: waitingLabel(link),
    order_conflict: playlistLinkOrderBlockReason(link) ? 'Order choices on hold' : 'Order needs review',
    initialization_pending: 'First sync needs review', initializing: 'Starting first sync',
    awaiting_first_sync: 'Pending first sync', partial_failure: 'Partially synced', error: 'Sync failed',
  };
  const fallbackLabels: Record<string, string> = { active: 'Pending first sync' };
  return syncLabels[link.lastSyncStatus ?? ''] ?? fallbackLabels[link.state] ?? link.state.replaceAll('_', ' ');
}

function syncIssueLabel(link: LinkStatus) {
  const issue = syncIssues.get(link.issueCode ?? '');
  if (playlistLinkRetryAt(link) !== null && (!issue || link.issueCode === 'sync_failed')) return 'Waiting to retry';
  return issue?.label ?? 'Sync failed';
}

export function playlistLinkIssueGuidance(link: LinkStatus & Pick<PlaylistSyncLink, 'lastError'>) {
  if (playlistLinkNeedsReconnect(link) || playlistLinkRetryAt(link) !== null) return null;
  if (link.state === 'missing') return `Check that you can open the playlist on ${platformName(link.service)}.`;
  if (link.state === 'active' && link.lastSyncStatus === 'partial') return partialGuidance(link);
  if (!isActiveSyncError(link)) return recoveryGuidance.get(link.state) ?? null;
  return failureGuidance(link);
}

function failureGuidance(link: LinkStatus & Pick<PlaylistSyncLink, 'lastError'>) {
  const issue = syncIssues.get(link.issueCode ?? '');
  if (!issue) return null;
  if (link.issueCode === 'track_verification') return issue.guidance;
  if (link.issueCode === 'sync_interrupted' && link.syncMode === 'import_only') return 'Retry sync to check the latest playlist.';
  if (link.issueCode === 'sync_failed' && (!link.lastError || link.lastError === "Cantaro couldn't sync this playlist.")) {
    return `Check that you can open the playlist on ${platformName(link.service)}, then retry sync.`;
  }
  return link.lastError?.trim() || issue.guidance;
}

export function hasPlaylistRecordingConflict(link: LinkStatus) {
  return isActiveSyncError(link) && !playlistLinkNeedsReconnect(link) && recordingIssues.has(link.issueCode ?? '');
}

export function playlistLinkMatchResult(link: LinkStatus & Pick<PlaylistSyncLink, 'unresolvedCount'>) {
  if (link.unresolvedCount <= 0 || link.state !== 'active' || playlistLinkNeedsReconnect(link)) return null;
  const activity = playlistLinkSyncActivity(link);
  if (activity === 'waiting' || activity === 'verifying') return null;
  const showCount = !hasPendingPlaylistRecordingDecisions(link)
    && (link.lastSyncStatus === 'success' || link.lastSyncStatus === 'partial')
    && !['linked_write_uncertain', 'linked_read_incomplete', 'verification_pending', 'automatic_paused'].includes(link.issueCode ?? '');
  return showCount ? 'count' : 'review';
}

export function playlistLinkMatchingProgress(link: LinkStatus & Pick<PlaylistSyncLink, 'matchingProcessedCount' | 'matchingTotalCount'>) {
  if (link.state !== 'active' || playlistLinkNeedsReconnect(link) || link.matchingTotalCount <= 0) return null;
  const activity = playlistLinkSyncActivity(link);
  const count = `${link.matchingProcessedCount.toLocaleString()} of ${link.matchingTotalCount.toLocaleString()}`;
  if (activity === 'syncing') return `Matching ${count}`;
  if (isPlaylistProviderCooldown(link.lastSyncStatus) || (activity === 'queued' && link.lastSyncStatus === 'pending'))
    return `Matching progress · ${count} checked`;
  return null;
}
