import { playlistSyncApi, type PlaylistSyncDetails } from '@cantaro/client-shared/music';
import { useCallback, useEffect, useRef, useState } from 'react';
import { hasCompletedPlaylistLinkSync, isPlaylistLinkSyncPending, requestPlaylistSyncDataRefresh } from './playlistSyncProgress';

type SyncOperation = () => Promise<PlaylistSyncDetails | void>;
type SyncStatusResult = { details: PlaylistSyncDetails | null; error: string | null };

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
  // The mutation can persist its failure on a link before returning an error.
  const { details } = await readStatus(playlistId);
  const error = details?.links.some((link) => link.lastError === failureMessage) ? null : failureMessage;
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

function usePendingSyncPolling(
  details: PlaylistSyncDetails | null,
  busy: boolean,
  reload: (background?: boolean) => Promise<void>,
) {
  const enabled = !busy && Boolean(details?.links.some(isPlaylistLinkSyncPending));
  useEffect(() => {
    if (!enabled) return;
    const timer = window.setInterval(() => {
      if (document.visibilityState === 'visible') void reload(true);
    }, 5000);
    return () => window.clearInterval(timer);
  }, [enabled, reload]);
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
    void reload(false);
    const generationRef = generation;
    const lockedRef = locked;
    return () => {
      generationRef.current++;
      lockedRef.current = false;
      cancelStatusRequest();
    };
  }, [cancelStatusRequest, reload]);

  usePendingSyncPolling(details, isLoading || busy !== null, reload);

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
      if (result.succeeded) requestPlaylistSyncDataRefresh();
      if (current !== generation.current) return false;
      applyStatus(result, !result.succeeded);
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
