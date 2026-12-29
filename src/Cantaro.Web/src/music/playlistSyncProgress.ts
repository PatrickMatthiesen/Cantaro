import type { MusicSyncJobResponse, PlatformId, PlaylistSyncDetails, PlaylistSyncLink } from '@cantaro/client-shared/music';
import { playlistLinkNeedsReconnect, playlistLinkRetryAt, playlistLinkSyncActivity } from './playlistLinkResultLabel';

const playlistSyncFocusKey = 'cantaro.playlistSyncFocusJob.v1';

export const playlistSyncDataRefreshEventName = 'cantaro-playlist-sync-data-refresh';
export const musicPlatformConnectionChangeEventName = 'cantaro-music-platform-connection-change';

const pendingSyncStatuses = new Set(['creating', 'initializing', 'rate_limited', 'quota_limited']);
const manualSyncPollInterval = 2_000;
const syncPollInterval = 5_000;
const idleSyncPollInterval = 60_000;
export const maxPlaylistSyncTimerDelay = 2_147_483_647;

export function isPlaylistLinkSyncPending(link: PlaylistSyncLink): boolean {
  return !playlistLinkNeedsReconnect(link) && (link.state === 'creating'
    || playlistLinkSyncActivity(link) !== 'idle' || pendingSyncStatuses.has(link.lastSyncStatus ?? '') || playlistLinkRetryAt(link) !== null);
}

function scheduledPollDelay(dueAt: number, now: number) {
  if (dueAt > now) return dueAt - now;
  // Give the scheduler time to claim due work, then check less often if it stays deferred.
  return now - dueAt < 30_000 ? syncPollInterval : idleSyncPollInterval;
}

function linkPollDelay(link: PlaylistSyncLink, now: number, recentManualSync: boolean) {
  const retryAt = playlistLinkRetryAt(link);
  if (retryAt !== null) return scheduledPollDelay(retryAt, now);
  const nextAttemptAt = Date.parse(link.nextAttemptAt ?? '');
  const activity = playlistLinkSyncActivity(link);
  if ((activity === 'queued' || activity === 'waiting' || activity === 'verifying') && nextAttemptAt > now) return nextAttemptAt - now;
  if (recentManualSync && (activity === 'queued' || activity === 'syncing')) return manualSyncPollInterval;
  return syncPollInterval;
}

function automaticSyncPollDelay(details: PlaylistSyncDetails, now: number): number | null {
  const nextSyncAt = Date.parse(details.nextSyncAt ?? '');
  if (!details.syncEnabled || !Number.isFinite(nextSyncAt)) return null;

  const activeLinks = details.links.filter((link) => link.state === 'active' || link.state === 'reconnect_required');
  const connectedLinks = activeLinks.filter((link) => link.state === 'active' && !playlistLinkNeedsReconnect(link));
  if (activeLinks.length > 0 && connectedLinks.length === 0) return null;
  const nextLinkAttemptAt = Math.min(...connectedLinks.map((link) => Date.parse(link.nextAttemptAt ?? '') || now));
  if (Number.isFinite(nextLinkAttemptAt) && nextLinkAttemptAt > now)
    return scheduledPollDelay(Math.max(nextSyncAt, nextLinkAttemptAt), now);
  // Background matching can bring a daily sync forward.
  return Math.min(scheduledPollDelay(nextSyncAt, now), idleSyncPollInterval);
}

export function playlistSyncPollDelay(details: PlaylistSyncDetails, now: number, manualPollUntil = 0): number | null {
  const delays = details.links.filter(isPlaylistLinkSyncPending).map((link) => linkPollDelay(link, now, now < manualPollUntil));
  const automaticDelay = automaticSyncPollDelay(details, now);
  if (automaticDelay !== null) delays.push(automaticDelay);
  return delays.length > 0 ? Math.min(...delays, maxPlaylistSyncTimerDelay) : null;
}

export function hasCompletedPlaylistLinkSync(previous: PlaylistSyncDetails | null, current: PlaylistSyncDetails): boolean {
  if (previous?.playlistId !== current.playlistId) return false;
  const previousLinks = new Map(previous.links.map((link) => [link.mappingId, link]));

  return current.links.some((link) => {
    const previousLink = previousLinks.get(link.mappingId);
    if (!previousLink) return false;
    const syncedSinceLastLoad = link.lastSyncedAt !== null && link.lastSyncedAt !== previousLink.lastSyncedAt;
    const newMembership = link.sourceObservedAt != null && link.sourceObservedAt !== previousLink.sourceObservedAt;
    return syncedSinceLastLoad || ((isPlaylistLinkSyncPending(previousLink) || newMembership) && !isPlaylistLinkSyncPending(link));
  });
}

type PlaylistSyncProgressPhase = 'syncing' | 'completed' | 'failed';

export interface PlaylistSyncProgress {
  jobId: string;
  phase: PlaylistSyncProgressPhase;
  sourcePlatformId: PlatformId;
  direction: 'import' | 'export';
  playlistCount: number;
  songCount: number;
  targetCount: number;
  playlistNames: string[];
  startedAt: string;
  updatedAt: string;
  successCount?: number;
  failureCount?: number;
  errorMessage?: string;
  processedPlaylistCount?: number;
  processedSongCount?: number;
  currentPlaylistName?: string;
  currentSongName?: string;
}

function progressPhase(status: MusicSyncJobResponse['status']): PlaylistSyncProgressPhase {
  if (status === 'completed') return 'completed';
  if (status === 'failed') return 'failed';
  return 'syncing';
}

function optionalText(value: string | null | undefined): string | undefined {
  return value ?? undefined;
}

function syncErrorMessage(job: MusicSyncJobResponse): string | undefined {
  const failedResult = job.results.find((result) => !result.success);
  return optionalText(failedResult?.errorMessage ?? job.errorMessage);
}

export function progressFromSyncJob(job: MusicSyncJobResponse): PlaylistSyncProgress {
  return {
    jobId: job.id,
    phase: progressPhase(job.status),
    sourcePlatformId: job.service as PlatformId,
    direction: job.direction ?? 'import',
    playlistCount: job.playlistCount,
    songCount: job.songCount,
    targetCount: 0,
    playlistNames: job.playlistNames,
    startedAt: optionalText(job.startedAt) ?? job.createdAt,
    updatedAt: job.updatedAt,
    successCount: job.successCount,
    failureCount: job.failureCount,
    errorMessage: syncErrorMessage(job),
    processedPlaylistCount: job.processedPlaylistCount,
    processedSongCount: job.processedSongCount,
    currentPlaylistName: optionalText(job.currentPlaylistName),
    currentSongName: optionalText(job.currentSongName),
  };
}

export function writePlaylistSyncActivityFocus(jobId: string): void {
  window.sessionStorage.setItem(playlistSyncFocusKey, jobId);
}

export function consumePlaylistSyncActivityFocus(jobIds: ReadonlySet<string>): boolean {
  try {
    const jobId = window.sessionStorage.getItem(playlistSyncFocusKey);
    if (!jobId || !jobIds.has(jobId)) return false;
    window.sessionStorage.removeItem(playlistSyncFocusKey);
    return true;
  } catch {
    return false;
  }
}

export function requestPlaylistSyncDataRefresh(): void {
  window.dispatchEvent(new CustomEvent(playlistSyncDataRefreshEventName));
}
