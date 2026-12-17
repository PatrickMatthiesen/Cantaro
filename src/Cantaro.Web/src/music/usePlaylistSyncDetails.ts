import { playlistSyncApi, type PlaylistSyncDetails } from '@cantaro/client-shared/music';
import { useCallback, useEffect, useRef, useState } from 'react';
import { hasCompletedPlaylistLinkSync, isPlaylistLinkSyncPending, requestPlaylistSyncDataRefresh } from './playlistSyncProgress';

type SyncOperation = () => Promise<PlaylistSyncDetails | void>;
type SyncStatusResult = { details: PlaylistSyncDetails | null; error: string | null };

function message(error: unknown) {
  return error instanceof Error ? error.message : 'Playlist sync failed.';
}

function readStatus(playlistId: string): Promise<SyncStatusResult> {
  return playlistSyncApi.get(playlistId).then(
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

function usePendingSyncPolling(details: PlaylistSyncDetails | null, busy: boolean, reload: () => Promise<void>) {
  const enabled = !busy && details?.links.some(isPlaylistLinkSyncPending);
  useEffect(() => {
    if (!enabled) return;
    const timer = window.setInterval(() => {
      if (document.visibilityState === 'visible') void reload();
    }, 5000);
    return () => window.clearInterval(timer);
  }, [enabled, reload]);
}

export function usePlaylistSyncDetails(playlistId: string) {
  const [details, setDetails] = useState<PlaylistSyncDetails | null>(null);
  const [isLoading, setIsLoading] = useState(true);
  const [busy, setBusy] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const generation = useRef(0);
  const locked = useRef(false);
  const latestDetails = useRef<PlaylistSyncDetails | null>(null);

  const applyStatus = useCallback((current: number, result: SyncStatusResult, checkForCompletion: boolean) => {
    if (current !== generation.current) return false;
    setError(result.error);
    setIsLoading(false);
    if (!result.details) return true;

    const previous = latestDetails.current;
    latestDetails.current = result.details;
    setDetails(result.details);
    if (checkForCompletion && hasCompletedPlaylistLinkSync(previous, result.details)) requestPlaylistSyncDataRefresh();
    return true;
  }, []);

  const reload = useCallback(async () => {
    if (locked.current) return;
    const current = ++generation.current;
    setIsLoading(true);
    applyStatus(current, await readStatus(playlistId), true);
  }, [applyStatus, playlistId]);

  useEffect(() => {
    void reload();
    const generationRef = generation;
    const lockedRef = locked;
    return () => {
      generationRef.current++;
      lockedRef.current = false;
    };
  }, [reload]);

  usePendingSyncPolling(details, isLoading || busy !== null, reload);

  const perform = useCallback(async (label: string, operation: SyncOperation) => {
    if (locked.current) return false;
    locked.current = true;
    const current = ++generation.current;
    setIsLoading(false);
    setBusy(label);
    setError(null);
    const result = await runOperation(playlistId, operation);
    if (result.succeeded) requestPlaylistSyncDataRefresh();
    if (!applyStatus(current, result, !result.succeeded)) return false;

    locked.current = false;
    setBusy(null);
    return result.succeeded;
  }, [applyStatus, playlistId]);

  return { details, isLoading, busy, error, setError, reload, perform };
}
