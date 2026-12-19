import { useCallback, useEffect, useRef, useState } from 'react';
import type { Dispatch, MutableRefObject, SetStateAction } from 'react';
import { mediaApi } from '../../services/mediaApi';
import { clearStoredValue, remoteCheckTimestampKey, writeStoredValue } from '../../services/mediaRefreshCache';
import type {
  MediaImportDto,
  MediaImportRequestDto,
  MediaInitialSyncApplyResultDto,
  MediaInitialSyncPreviewDto,
  MediaLibraryImportEventDto,
  MediaProviderAccountStatusDto,
} from '../../services/mediaApi';

function shouldAutoPreviewAfterConnect(providerId: string): boolean {
  const search = new URLSearchParams(window.location.search);
  return search.get('connected') === 'true' && search.get('provider') === providerId;
}

function clearConnectSearchParams(): void {
  const url = new URL(window.location.href);
  url.searchParams.delete('connected');
  url.searchParams.delete('provider');
  url.searchParams.delete('trigger');
  window.history.replaceState({}, '', `${url.pathname}${url.search}${url.hash}`);
}

function toMediaImportDto(event: MediaLibraryImportEventDto): MediaImportDto {
  return {
    providerId: event.providerId,
    importedCount: event.importedCount,
    createdTitles: event.createdTitles,
    createdEntries: event.createdEntries,
    updatedEntries: event.updatedEntries,
    importedAt: event.occurredAt,
  };
}

const importFailedMessage = 'The provider could not be refreshed. Try again when the provider is available.';
const importReconnectMessage = 'Reconnect this provider in Settings to refresh its library.';
function providerImportError(error: unknown): string {
  return (error as { code?: string } | null)?.code === 'platform_reconnect_required'
    ? importReconnectMessage
    : importFailedMessage;
}

function useProviderStatus(providerId: string) {
  const [status, setStatus] = useState<MediaProviderAccountStatusDto | null>(null);
  const [isLoadingStatus, setIsLoadingStatus] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const abortControllerRef = useRef<AbortController | null>(null);

  const loadStatus = useCallback(async () => {
    abortControllerRef.current?.abort();
    const controller = new AbortController();
    abortControllerRef.current = controller;
    setIsLoadingStatus(true);
    setError(null);

    try {
      const nextStatus = await mediaApi.getProviderStatus(providerId, controller.signal);
      if (!controller.signal.aborted) {
        setStatus(nextStatus);
      }
    } catch {
      if (!controller.signal.aborted) {
        setError('Cantaro couldn’t check this connection. Retry when the provider is available.');
      }
    } finally {
      if (!controller.signal.aborted) {
        setIsLoadingStatus(false);
      }
    }
  }, [providerId]);

  useEffect(() => {
    void loadStatus();
    return () => {
      abortControllerRef.current?.abort();
      abortControllerRef.current = null;
    };
  }, [loadStatus]);

  return {
    status,
    setStatus,
    isLoadingStatus,
    error,
    setError,
    reloadStatus: loadStatus,
  };
}

function useProviderImport(
  providerId: string,
  isConnected: boolean,
  setError: (error: string | null) => void,
) {
  const [isWaitingForImport, setIsWaitingForImport] = useState(false);
  const [monitorRevision, setMonitorRevision] = useState(0);
  const [isObservedImportRunning, setIsObservedImportRunning] = useState(false);
  const [lastImport, setLastImport] = useState<MediaImportDto | null>(null);
  const importAbortControllerRef = useRef<AbortController | null>(null);
  const stopMonitoringRef = useRef<(() => void) | null>(null);

  const recordCompletedImport = useCallback((event: MediaLibraryImportEventDto) => {
    setLastImport(toMediaImportDto(event));
    writeStoredValue(remoteCheckTimestampKey(providerId), event.occurredAt);
  }, [providerId]);

  const applyObservedImport = useCallback((event: MediaLibraryImportEventDto) => {
    switch (event.status) {
      case 'running':
        setIsObservedImportRunning(true);
        break;
      case 'completed':
        recordCompletedImport(event);
        setIsObservedImportRunning(false);
        break;
      case 'failed':
        setError(importFailedMessage);
        setIsObservedImportRunning(false);
        break;
      case 'reconnect_required':
        setError(importReconnectMessage);
        setIsObservedImportRunning(false);
        break;
    }
  }, [recordCompletedImport, setError]);

  useEffect(() => {
    if (!isConnected || importAbortControllerRef.current) return;

    const controller = new AbortController();
    let retryTimer: ReturnType<typeof setTimeout>;
    let retryDelay = 1_000;
    const retry = () => {
      if (controller.signal.aborted) return;
      setIsObservedImportRunning(false);
      retryTimer = setTimeout(connect, retryDelay);
      retryDelay = Math.min(retryDelay * 2, 30_000);
    };
    const connect = () => {
      void mediaApi.subscribeToImportEvents(providerId, undefined, (event) => {
        if (controller.signal.aborted) return;
        retryDelay = 1_000;
        applyObservedImport(event);
      }, retry, controller.signal).catch(retry);
    };
    const stop = () => {
      controller.abort();
      clearTimeout(retryTimer);
    };
    stopMonitoringRef.current = stop;
    connect();

    return () => {
      stop();
      stopMonitoringRef.current = null;
    };
  }, [applyObservedImport, isConnected, monitorRevision, providerId]);

  useEffect(() => {
    if (isConnected) return;
    importAbortControllerRef.current?.abort();
    setIsObservedImportRunning(false);
  }, [isConnected]);

  useEffect(() => () => {
    importAbortControllerRef.current?.abort();
    importAbortControllerRef.current = null;
  }, [providerId]);

  const handleImport = useCallback(async (): Promise<MediaImportRequestDto | null> => {
    if (importAbortControllerRef.current) return null;
    // The import-scoped stream can replay a completion that arrives before it opens.
    stopMonitoringRef.current?.();
    const controller = new AbortController();
    importAbortControllerRef.current = controller;
    setIsObservedImportRunning(false);
    setIsWaitingForImport(true);
    setError(null);

    try {
      const event = await mediaApi.importLibraryAndWait(providerId, controller.signal);
      controller.signal.throwIfAborted();
      recordCompletedImport(event);
      return { providerId, importId: event.importId, status: event.status };
    } catch (error) {
      if (!controller.signal.aborted) setError(providerImportError(error));
      return null;
    } finally {
      if (importAbortControllerRef.current === controller) {
        importAbortControllerRef.current = null;
        setIsWaitingForImport(false);
        setMonitorRevision((revision) => revision + 1);
      }
    }
  }, [providerId, recordCompletedImport, setError]);

  return {
    isImporting: isWaitingForImport || isObservedImportRunning,
    lastImport,
    setLastImport,
    handleImport,
  };
}

function useProviderInitialSync(
  providerId: string,
  isConnected: boolean,
  handleImport: () => Promise<MediaImportRequestDto | null>,
  setError: (error: string | null) => void,
  hasTriggeredConnectedPreview: MutableRefObject<boolean>,
) {
  const [initialSyncPreview, setInitialSyncPreview] = useState<MediaInitialSyncPreviewDto | null>(null);
  const [initialSyncResult, setInitialSyncResult] = useState<MediaInitialSyncApplyResultDto | null>(null);
  const [isPreviewingInitialSync, setIsPreviewingInitialSync] = useState(false);
  const [isApplyingInitialSync, setIsApplyingInitialSync] = useState(false);
  const previewRequestVersion = useRef(0);
  const previewAbortController = useRef<AbortController | null>(null);

  const handlePreviewInitialSync = useCallback(async () => {
    const requestVersion = ++previewRequestVersion.current;
    previewAbortController.current?.abort();
    const abortController = new AbortController();
    previewAbortController.current = abortController;
    setIsPreviewingInitialSync(true);
    setInitialSyncResult(null);
    setError(null);

    try {
      const preview = await mediaApi.previewInitialSync(providerId, abortController.signal);
      if (requestVersion !== previewRequestVersion.current) {
        return null;
      }
      setInitialSyncPreview(preview);
      return preview;
    } catch (error) {
      if ((error as { name?: string }).name === 'AbortError') {
        return null;
      }
      if (requestVersion === previewRequestVersion.current) {
        setError('Cantaro couldn’t prepare this sync. Your provider libraries have not been changed.');
      }
      return null;
    } finally {
      if (requestVersion === previewRequestVersion.current) {
        setIsPreviewingInitialSync(false);
        previewAbortController.current = null;
      }
    }
  }, [providerId, setError]);

  useEffect(() => {
    if (initialSyncPreview?.status !== 'settling') {
      return;
    }

    const timeoutId = window.setTimeout(() => {
      void handlePreviewInitialSync();
    }, 1500);
    return () => window.clearTimeout(timeoutId);
  }, [handlePreviewInitialSync, initialSyncPreview]);

  useEffect(() => {
    if (!isConnected || hasTriggeredConnectedPreview.current || !shouldAutoPreviewAfterConnect(providerId)) {
      return;
    }

    hasTriggeredConnectedPreview.current = true;
    void handlePreviewInitialSync().then(async (preview) => {
      if (preview?.status !== 'import-required') {
        return;
      }

      await handleImport();
      setInitialSyncPreview(null);
      clearConnectSearchParams();
    });
  }, [handleImport, handlePreviewInitialSync, hasTriggeredConnectedPreview, isConnected, providerId]);

  useEffect(() => {
    const batchId = initialSyncResult?.status === 'queued' ? initialSyncResult.batchId : undefined;
    if (!batchId) {
      return;
    }

    let isCancelled = false;
    let timeoutId: number | undefined;
    // fallow-ignore-next-line complexity
    const poll = async () => {
      if (isCancelled) {
        return;
      }
      try {
        const progress = await mediaApi.getInitialSyncProgress(providerId, batchId);
        if (isCancelled) {
          return;
        }
        if (progress.status === 'completed') {
          setInitialSyncResult((current) => current ? { ...current, status: 'completed' } : current);
          return;
        }
        if (progress.status === 'failed') {
          setInitialSyncResult((current) => current ? {
            ...current,
            status: 'failed',
            failedOperations: progress.failedOperations,
          } : current);
          return;
        }
        timeoutId = window.setTimeout(() => void poll(), 2000);
      } catch {
        if (!isCancelled) {
          timeoutId = window.setTimeout(() => void poll(), 5000);
        }
      }
    };

    void poll();
    return () => {
      isCancelled = true;
      if (timeoutId !== undefined) {
        window.clearTimeout(timeoutId);
      }
    };
  }, [initialSyncResult?.batchId, initialSyncResult?.status, providerId]);

  useEffect(() => {
    if (isConnected) {
      return;
    }

    previewRequestVersion.current++;
    previewAbortController.current?.abort();
    previewAbortController.current = null;
    setInitialSyncPreview(null);
    setInitialSyncResult(null);
    setIsPreviewingInitialSync(false);
    setIsApplyingInitialSync(false);
  }, [isConnected]);

  const handleApplyInitialSync = useCallback(async () => {
    if (!initialSyncPreview || initialSyncPreview.status !== 'ready' || !initialSyncPreview.fingerprint) {
      setError('This comparison is no longer current. Prepare a new preview before syncing.');
      return null;
    }

    setIsApplyingInitialSync(true);
    setError(null);
    try {
      const result = await mediaApi.applyInitialSync(providerId, {
        fingerprint: initialSyncPreview.fingerprint,
      });
      setInitialSyncResult(result);
      clearConnectSearchParams();
      return result;
    } catch (error) {
      if ((error as { status?: number }).status === 409) {
        void handlePreviewInitialSync();
      } else {
        setError('Cantaro couldn’t start this sync. Nothing new was sent to the provider.');
      }
      return null;
    } finally {
      setIsApplyingInitialSync(false);
    }
  }, [handlePreviewInitialSync, initialSyncPreview, providerId, setError]);

  const handleDismissInitialSync = useCallback(() => {
    previewRequestVersion.current++;
    previewAbortController.current?.abort();
    previewAbortController.current = null;
    setInitialSyncPreview(null);
    setInitialSyncResult(null);
    setIsPreviewingInitialSync(false);
    clearConnectSearchParams();
  }, []);

  return {
    initialSyncPreview,
    initialSyncResult,
    isPreviewingInitialSync,
    isApplyingInitialSync,
    handlePreviewInitialSync,
    handleApplyInitialSync,
    handleDismissInitialSync,
  };
}

function useProviderDisconnect(
  providerId: string,
  setError: (error: string | null) => void,
  setStatus: Dispatch<SetStateAction<MediaProviderAccountStatusDto | null>>,
  setLastImport: (value: MediaImportDto | null) => void,
  hasTriggeredConnectedPreview: MutableRefObject<boolean>,
) {
  const [isDisconnecting, setIsDisconnecting] = useState(false);

  const handleDisconnect = useCallback(async () => {
    setIsDisconnecting(true);
    setError(null);
    hasTriggeredConnectedPreview.current = false;

    try {
      await mediaApi.disconnectProvider(providerId);
      setStatus((previous) => (previous ? { ...previous, isConnected: false, displayName: undefined } : null));
      setLastImport(null);
      clearStoredValue(remoteCheckTimestampKey(providerId));
    } catch {
      setError('Cantaro couldn’t disconnect this provider. Please try again.');
    } finally {
      setIsDisconnecting(false);
    }
  }, [hasTriggeredConnectedPreview, providerId, setError, setLastImport, setStatus]);

  return {
    isDisconnecting,
    handleDisconnect,
  };
}

export function useProviderPanelState(providerId: string) {
  const hasTriggeredConnectedPreview = useRef(false);
  const { status, setStatus, isLoadingStatus, error, setError, reloadStatus } = useProviderStatus(providerId);
  const isConnected = Boolean(status?.isConnected);
  const { isImporting, lastImport, setLastImport, handleImport } = useProviderImport(providerId, isConnected, setError);
  const initialSync = useProviderInitialSync(
    providerId,
    isConnected,
    handleImport,
    setError,
    hasTriggeredConnectedPreview,
  );
  const { isDisconnecting, handleDisconnect } = useProviderDisconnect(
    providerId,
    setError,
    setStatus,
    setLastImport,
    hasTriggeredConnectedPreview,
  );

  const handleConnect = useCallback(() => {
    mediaApi.connectProvider(providerId, {
      route: window.location.pathname,
      trigger: 'media-providers-page',
    });
  }, [providerId]);

  return {
    status,
    isLoadingStatus,
    error,
    isImporting,
    isDisconnecting,
    lastImport,
    handleConnect,
    handleDisconnect,
    handleImport,
    reloadStatus,
    ...initialSync,
  };
}
