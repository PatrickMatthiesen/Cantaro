import { playlistSyncApi, type PlaylistSyncDetails } from '@cantaro/client-shared/music';
import { useCallback, useEffect, useRef, useState } from 'react';
import { hasPlaylistRecordingConflict, playlistLinkIssueGuidance } from './playlistLinkResultLabel';
import { hasCompletedPlaylistLinkSync, isPlaylistLinkSyncPending, playlistSyncPollDelay, requestPlaylistSyncDataRefresh } from './playlistSyncProgress';

type SyncOperation = () => Promise<PlaylistSyncDetails | void>;
type SyncStatusResult = { details: PlaylistSyncDetails | null; error: string | null };
const manualPollWindow = 12_000;

function isQueuedRun(label: string, details: PlaylistSyncDetails | null) {
  return details?.links.some((link) => (label === 'sync-all' || label === `sync-${link.mappingId}`)
    && isPlaylistLinkSyncPending(link)) ?? false;
}

function message(error: unknown) {
  return error instanceof Error ? error.message : 'Playlist sync failed.';
}

function readStatus(playlistId: string, signal?: AbortSignal): Promise<SyncStatusResult> {
  return playlistSyncApi.get(playlistId, signal).then(
    (details) => ({ details, error: null }),
    (error: unknown) => ({ details: null, error: message(error) }),
  );
}

async function loadFailedOperation(playlistId: string, operationError: unknown) {
  const failureMessage = message(operationError);
  const { details } = await readStatus(playlistId);
  // Suppress the operation error only when the link row already displays it.
  const error = details?.links.some((link) => !hasPlaylistRecordingConflict(link)
    && playlistLinkIssueGuidance(link) === failureMessage) ? null : failureMessage;
  return { details, error };
}

async function runOperation(playlistId: string, operation: SyncOperation) {
  try {
    const updated = await operation();
    if (updated) return { details: updated, error: null, succeeded: true };
  } catch (error) {
    return { ...await loadFailedOperation(playlistId, error), succeeded: false };
  }

  // Operations with no response body still succeeded if the status reload fails.
  return { ...await readStatus(playlistId), succeeded: true };
}

function useSyncPolling(
  details: PlaylistSyncDetails | null,
  busy: boolean,
  reload: (background?: boolean) => Promise<void>,
  manualPollUntil: number,
) {
  useEffect(() => {
    if (busy || !details || playlistSyncPollDelay(details, Date.now(), manualPollUntil) === null) return;
    let timer: number | undefined;
    const schedule = () => {
      const delay = playlistSyncPollDelay(details, Date.now(), manualPollUntil);
      if (delay === null || document.visibilityState !== 'visible') return;
      timer = window.setTimeout(() => {
        void reload(true);
        schedule();
      }, delay);
    };
    function handleVisibilityChange() {
      window.clearTimeout(timer);
      if (document.visibilityState === 'visible') void reload(true);
      schedule();
    }
    schedule();
    document.addEventListener('visibilitychange', handleVisibilityChange);
    return () => {
      window.clearTimeout(timer);
      document.removeEventListener('visibilitychange', handleVisibilityChange);
    };
  }, [busy, details, reload, manualPollUntil]);
}

function useSyncStatus() {
  const [details, setDetails] = useState<PlaylistSyncDetails | null>(null);
  const [isLoading, setIsLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const latestDetails = useRef<PlaylistSyncDetails | null>(null);

  const applyStatus = useCallback((result: SyncStatusResult, checkForCompletion: boolean) => {
    setError(result.error);
    setIsLoading(false);
    if (!result.details) return;

    const previous = latestDetails.current;
    if (JSON.stringify(previous) === JSON.stringify(result.details)) return;
    latestDetails.current = result.details;
    setDetails(result.details);
    if (checkForCompletion && hasCompletedPlaylistLinkSync(previous, result.details)) requestPlaylistSyncDataRefresh();
  }, []);

  return { details, isLoading, error, setError, setIsLoading, applyStatus };
}

export function usePlaylistSyncDetails(playlistId: string) {
  const { details, isLoading, error, setError, setIsLoading, applyStatus } = useSyncStatus();
  const [busy, setBusy] = useState<string | null>(null);
  const [manualPollUntil, setManualPollUntil] = useState(0);
  const generation = useRef(0);
  const locked = useRef(false);
  const statusRequest = useRef<AbortController | null>(null);

  const cancelStatusRequest = useCallback(() => {
    statusRequest.current?.abort();
    statusRequest.current = null;
  }, []);

  const reload = useCallback(async (background = false) => {
    if (locked.current || (background && statusRequest.current)) return;
    cancelStatusRequest();
    const request = new AbortController();
    statusRequest.current = request;
    if (!background) setIsLoading(true);
    const result = await readStatus(playlistId, request.signal);
    if (statusRequest.current !== request) return;
    statusRequest.current = null;
    applyStatus(result, true);
  }, [applyStatus, cancelStatusRequest, playlistId, setIsLoading]);

  useEffect(() => {
    setBusy(null);
    setManualPollUntil(0);
    void reload(false);
    const generationRef = generation;
    const lockedRef = locked;
    return () => {
      generationRef.current++;
      lockedRef.current = false;
      cancelStatusRequest();
    };
  }, [cancelStatusRequest, reload]);

  useSyncPolling(details, isLoading || busy !== null, reload, manualPollUntil);

  const perform = useCallback(async (label: string, operation: SyncOperation) => {
    if (locked.current) return false;
    locked.current = true;
    cancelStatusRequest();
    const current = ++generation.current;
    setIsLoading(false);
    setBusy(label);
    setError(null);
    try {
      const result = await runOperation(playlistId, operation);
      // Queueing alone changes no songs. A fast worker may already have finished
      // one link, so still check the response for completed work.
      const queued = result.succeeded && current === generation.current && isQueuedRun(label, result.details);
      if (result.succeeded && !queued) requestPlaylistSyncDataRefresh();
      if (current !== generation.current) return false;
      if (queued) setManualPollUntil(Date.now() + manualPollWindow);
      applyStatus(result, !result.succeeded || queued);
      return result.succeeded;
    } finally {
      if (current === generation.current) {
        locked.current = false;
        setBusy(null);
      }
    }
  }, [applyStatus, cancelStatusRequest, playlistId, setError, setIsLoading]);

  return { details, isLoading, busy, error, setError, reload, perform };
}
