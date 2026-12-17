import { useCallback, useEffect, useLayoutEffect, useRef, useState, type Dispatch, type RefObject, type SetStateAction } from 'react';
import { type ShowSnackbar, type SnackbarNotification } from '../../../ui';
import { mediaApi } from '../../services/mediaApi';
import type {
  MediaEntryDetailModel,
  MediaTitleDetailDto,
  MediaViewerProviderBindingDto,
  MediaViewerStateDto,
} from '../../services/mediaApi';
import type { ContinueWatchingState, EpisodeCatalogState, StatusDraft } from './mediaEntryDetailTypes';
import { mergeTitleMetadata } from './mediaEntryDetailModel';

const getErrorMessage = (error: unknown, fallbackMessage: string) =>
  error instanceof Error ? error.message : fallbackMessage;
const getPrefixedErrorMessage = (error: unknown, fallbackMessage: string) =>
  `Error: ${getErrorMessage(error, fallbackMessage)}`;

export function useTimedSnackbar(timeoutMs = 3000) {
  const [snackbar, setSnackbar] = useState<SnackbarNotification | null>(null);
  const timeoutRef = useRef<ReturnType<typeof setTimeout> | null>(null);

  useEffect(() => () => {
    if (timeoutRef.current) {
      clearTimeout(timeoutRef.current);
    }
  }, []);

  const showSnackbar = useCallback((notification: SnackbarNotification) => {
    if (timeoutRef.current) {
      clearTimeout(timeoutRef.current);
    }

    setSnackbar(notification);
    timeoutRef.current = setTimeout(() => {
      setSnackbar(null);
      timeoutRef.current = null;
    }, timeoutMs);
  }, [timeoutMs]);

  return { snackbar, showSnackbar };
}

function getPrimaryBinding(viewer: MediaViewerStateDto | null): MediaViewerProviderBindingDto | undefined {
  if (!viewer) return undefined;
  return viewer.providerBindings.find((binding) => binding.isConnected)
    ?? viewer.providerBindings[0];
}

function composeViewerProjection(viewer: MediaViewerStateDto | null) {
  if (!viewer) {
    return {
      id: '',
      isInLibrary: false,
      status: 'planned',
      score: null,
      providerListNames: [] as string[],
      isConnected: false,
    };
  }

  return {
    id: viewer.id,
    isInLibrary: true,
    status: viewer.status,
    score: viewer.score ?? null,
    providerListNames: viewer.providerBindings.flatMap((binding) => binding.providerListNames),
    progressEpisodes: viewer.progressEpisodes,
    progressChapters: viewer.progressChapters,
    progressVolumes: viewer.progressVolumes,
    isConnected: viewer.providerBindings.some((binding) => binding.isConnected),
    updatedAt: viewer.updatedAt,
  };
}

function composeProviderProjection(
  title: MediaTitleDetailDto,
  primaryBinding: MediaViewerProviderBindingDto | undefined,
) {
  if (primaryBinding) {
    return {
      provider: primaryBinding.provider,
      providerMediaId: primaryBinding.providerMediaId,
      lastSyncedAt: primaryBinding.lastSyncedAt,
      lastRemoteUpdateAt: primaryBinding.lastRemoteUpdateAt,
    };
  }

  const titleProvider = title.providerLinks[0];
  return {
    provider: titleProvider?.provider ?? '',
    providerMediaId: titleProvider?.externalId ?? '',
  };
}

function composeEntry(
  title: MediaTitleDetailDto,
  viewer: MediaViewerStateDto | null,
  viewerStateStatus: MediaEntryDetailModel['viewerStateStatus'] = 'loaded',
): MediaEntryDetailModel {
  const primaryBinding = getPrimaryBinding(viewer);
  const viewerProjection = composeViewerProjection(viewer);
  const providerProjection = composeProviderProjection(title, primaryBinding);
  return {
    ...viewerProjection,
    ...providerProjection,
    mediaTitleId: title.id,
    viewerStateStatus,
    title,
    nextReleaseAt: title.nextReleaseAt,
    nextReleaseLabel: title.nextReleaseLabel,
    updatedAt: viewerProjection.updatedAt ?? title.updatedAt,
    providerLinks: title.providerLinks,
  };
}

async function loadComposedEntry(mediaTitleId: string, signal?: AbortSignal) {
  const [title, viewer] = await Promise.all([
    mediaApi.getMediaTitle(mediaTitleId, signal),
    mediaApi.getViewerState(mediaTitleId, signal),
  ]);
  return composeEntry(title, viewer, 'loaded');
}

async function loadEntryInStages(
  mediaTitleId: string,
  signal: AbortSignal,
  publishTitle: (title: MediaTitleDetailDto) => void,
) {
  const viewerPromise = mediaApi.getViewerState(mediaTitleId, signal).then(
    (viewer) => ({ viewer, status: 'loaded' as const }),
    () => ({ viewer: null, status: 'error' as const }),
  );
  const title = await mediaApi.getMediaTitle(mediaTitleId, signal);
  signal.throwIfAborted();
  publishTitle(title);
  return { title, ...await viewerPromise };
}

function useEntryRequests(mediaTitleId: string) {
  const mediaTitleIdRef = useRef(mediaTitleId);
  const load = useRef<AbortController | null>(null);
  const reload = useRef<AbortController | null>(null);
  const viewer = useRef<AbortController | null>(null);
  const title = useRef<AbortController | null>(null);

  const cancelRequests = useCallback(() => {
    load.current?.abort();
    reload.current?.abort();
    viewer.current?.abort();
    title.current?.abort();
  }, []);

  useLayoutEffect(() => {
    mediaTitleIdRef.current = mediaTitleId;
    return () => {
      mediaTitleIdRef.current = '';
      cancelRequests();
      reload.current = null;
    };
  }, [cancelRequests, mediaTitleId]);

  return { mediaTitleIdRef, load, reload, viewer, title, cancelRequests };
}

function useTitleMetadataRefresh(
  mediaTitleId: string,
  activeTitle: RefObject<string>,
  request: RefObject<AbortController | null>,
  setEntry: Dispatch<SetStateAction<MediaEntryDetailModel | null>>,
) {
  return useCallback(async () => {
    if (activeTitle.current !== mediaTitleId) return;
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    const title = await mediaApi.getMediaTitle(mediaTitleId, controller.signal);
    if (!controller.signal.aborted) {
      setEntry((current) => mergeTitleMetadata(current, title.id, current?.mediaTitleId ?? '', title));
    }
  }, [activeTitle, mediaTitleId, request, setEntry]);
}

function isAbortError(error: unknown): boolean {
  return (error instanceof Error || error instanceof DOMException) && error.name === 'AbortError';
}

function useStatusDraft() {
  const [selectedStatus, setSelectedStatus] = useState('');
  const [progressEpisodes, setProgressEpisodes] = useState<number | undefined>();
  const [progressChapters, setProgressChapters] = useState<number | undefined>();
  const [progressVolumes, setProgressVolumes] = useState<number | undefined>();
  const draftRef = useRef<StatusDraft>({
    selectedStatus,
    progressEpisodes,
    progressChapters,
    progressVolumes,
  });

  useEffect(() => {
    draftRef.current = { selectedStatus, progressEpisodes, progressChapters, progressVolumes };
  }, [selectedStatus, progressEpisodes, progressChapters, progressVolumes]);

  const setDraft = useCallback((draft: StatusDraft) => {
    setSelectedStatus(draft.selectedStatus);
    setProgressEpisodes(draft.progressEpisodes);
    setProgressChapters(draft.progressChapters);
    setProgressVolumes(draft.progressVolumes);
  }, []);

  return {
    draftRef,
    setDraft,
    selectedStatus,
    progressEpisodes,
    progressChapters,
    progressVolumes,
    setSelectedStatus,
    setProgressEpisodes,
    setProgressChapters,
    setProgressVolumes,
  };
}

function useEntryViewerRefresh(
  mediaTitleId: string,
  requests: ReturnType<typeof useEntryRequests>,
  entryRef: RefObject<MediaEntryDetailModel | null>,
  applyRefreshedEntry: (data: MediaEntryDetailModel) => void,
  completeReload: () => void,
) {
  const {
    mediaTitleIdRef,
    load: loadAbortControllerRef,
    reload: reloadControllerRef,
    viewer: viewerRefreshControllerRef,
  } = requests;

  const reloadEntry = useCallback(async () => {
    if (mediaTitleIdRef.current !== mediaTitleId) throw new DOMException('Aborted', 'AbortError');
    reloadControllerRef.current?.abort();
    viewerRefreshControllerRef.current?.abort();
    const controller = new AbortController();
    reloadControllerRef.current = controller;
    try {
      const data = await loadComposedEntry(mediaTitleId, controller.signal);
      controller.signal.throwIfAborted();
      loadAbortControllerRef.current?.abort();
      applyRefreshedEntry(data);
      completeReload();
      return data;
    } finally {
      if (reloadControllerRef.current === controller) reloadControllerRef.current = null;
      controller.abort();
    }
  }, [applyRefreshedEntry, completeReload, loadAbortControllerRef, mediaTitleId, mediaTitleIdRef, reloadControllerRef, viewerRefreshControllerRef]);

  const refreshViewerState = useCallback(async () => {
    const current = entryRef.current;
    if (!current || current.viewerStateStatus === 'loading' || reloadControllerRef.current) return false;
    viewerRefreshControllerRef.current?.abort();
    const controller = new AbortController();
    viewerRefreshControllerRef.current = controller;
    const viewer = await mediaApi.getViewerState(mediaTitleId, controller.signal);
    const entry = entryRef.current;
    if (!entry || controller.signal.aborted) return false;
    applyRefreshedEntry(composeEntry(entry.title, viewer));
    return true;
  }, [applyRefreshedEntry, entryRef, mediaTitleId, reloadControllerRef, viewerRefreshControllerRef]);

  return { reloadEntry, refreshViewerState };
}

function useInitialEntryLoad(
  mediaTitleId: string,
  requests: ReturnType<typeof useEntryRequests>,
  entryRef: RefObject<MediaEntryDetailModel | null>,
  applyEntryData: (data: MediaEntryDetailModel) => void,
) {
  const { load: loadAbortControllerRef, cancelRequests } = requests;
  const [isLoading, setIsLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);

  const loadEntry = useCallback(async () => {
    cancelRequests();
    const controller = new AbortController();
    loadAbortControllerRef.current = controller;

    setIsLoading(true);
    setError(null);

    try {
      const { title, viewer, status } = await loadEntryInStages(mediaTitleId, controller.signal, (title) => {
        applyEntryData(composeEntry(title, null, 'loading'));
        setIsLoading(false);
      });
      if (!controller.signal.aborted) applyEntryData(composeEntry(entryRef.current?.title ?? title, viewer, status));
    } catch (loadError) {
      if (controller.signal.aborted) return;
      setError(getErrorMessage(loadError, 'Failed to load entry'));
      setIsLoading(false);
      controller.abort();
    }
  }, [applyEntryData, cancelRequests, entryRef, loadAbortControllerRef, mediaTitleId]);

  const completeReload = useCallback(() => {
    setError(null);
    setIsLoading(false);
  }, []);
  useEffect(() => {
    void loadEntry();
  }, [loadEntry]);

  return { isLoading, error, loadEntry, completeReload };
}

export function useEntryDetailState(mediaTitleId: string) {
  const [entry, setEntry] = useState<MediaEntryDetailModel | null>(null);
  const { draftRef, setDraft, ...draftState } = useStatusDraft();
  const entryRef = useRef<MediaEntryDetailModel | null>(null);
  const requests = useEntryRequests(mediaTitleId);
  const { mediaTitleIdRef, title: titleRefreshControllerRef } = requests;
  const currentEntry = entry?.mediaTitleId.toLowerCase() === mediaTitleId.toLowerCase() ? entry : null;

  useLayoutEffect(() => {
    entryRef.current = currentEntry;
  }, [currentEntry]);

  const applyEntryData = useCallback((data: MediaEntryDetailModel, preservedDraft?: StatusDraft) => {
    setEntry(data);
    setDraft(preservedDraft ?? {
      selectedStatus: data.status,
      progressEpisodes: data.progressEpisodes,
      progressChapters: data.progressChapters,
      progressVolumes: data.progressVolumes,
    });
  }, [setDraft]);

  const { isLoading, error, loadEntry, completeReload } = useInitialEntryLoad(mediaTitleId, requests, entryRef, applyEntryData);

  const applyRefreshedEntry = useCallback((data: MediaEntryDetailModel) => {
    const entry = entryRef.current;
    const draft = draftRef.current;
    applyEntryData(data, entry && hasStatusChanges(entry, draft) ? draft : undefined);
  }, [applyEntryData, draftRef]);

  const { reloadEntry, refreshViewerState } = useEntryViewerRefresh(
    mediaTitleId, requests, entryRef, applyRefreshedEntry, completeReload,
  );
  const refreshTitleMetadata = useTitleMetadataRefresh(mediaTitleId, mediaTitleIdRef, titleRefreshControllerRef, setEntry);

  return {
    entry: currentEntry,
    setEntry,
    isLoading: isLoading || (entry !== null && currentEntry === null && !error),
    error,
    loadEntry,
    reloadEntry,
    refreshViewerState,
    refreshTitleMetadata,
    ...draftState,
  };
}

export function useContinueWatching(
  entry: MediaEntryDetailModel | null,
  episodeCatalog: EpisodeCatalogState,
): ContinueWatchingState {
  const [state, setState] = useState<ContinueWatchingState>({ status: 'loading' });
  const mediaTitleId = entry?.mediaTitleId;
  const isInLibrary = entry?.isInLibrary;
  const persistedProgress = entry?.progressEpisodes;
  const episodeCatalogValue = episodeCatalog.status === 'loaded' ? episodeCatalog.value : null;

  useEffect(() => {
    if (!mediaTitleId || !isInLibrary || episodeCatalog.status === 'loading') {
      setState({ status: 'loading' });
      return;
    }

    const controller = new AbortController();
    setState({ status: 'loading' });

    void mediaApi.getContinueWatching(mediaTitleId, controller.signal)
      .then((value) => {
        if (!controller.signal.aborted) setState({ status: 'loaded', value });
      })
      .catch(() => {
        if (!controller.signal.aborted) setState({ status: 'error' });
      });

    return () => {
      controller.abort();
    };
  }, [mediaTitleId, isInLibrary, persistedProgress, episodeCatalog.status, episodeCatalogValue]);

  return state;
}

type ReloadableResourceState<TValue, TError> =
  | { status: 'loading' }
  | { status: 'loaded'; value: TValue; refreshStatus?: 'refreshing' | 'error' }
  | TError;

function useReloadableMediaResource<TValue, TError extends { status: 'error' }>(
  mediaTitleId: string | undefined,
  loader: (id: string, signal?: AbortSignal) => Promise<TValue>,
  createErrorState: (error: unknown) => TError,
  preserveLoaded = false,
) {
  type State = ReloadableResourceState<TValue, TError>;
  const [resource, setResource] = useState<{ mediaTitleId: string | undefined; state: State }>({
    mediaTitleId,
    state: { status: 'loading' },
  });
  const requestGenerationRef = useRef(0);
  const abortControllerRef = useRef<AbortController | null>(null);

  const reload = useCallback(() => {
    const requestGeneration = ++requestGenerationRef.current;
    abortControllerRef.current?.abort();
    const controller = new AbortController();
    abortControllerRef.current = controller;

    const setPendingOrFailed = (fallback: State, refreshStatus: 'refreshing' | 'error') => {
      setResource((current) => ({
        mediaTitleId,
        state: preserveLoaded && current.mediaTitleId === mediaTitleId && current.state.status === 'loaded'
          ? { ...current.state, refreshStatus }
          : fallback,
      }));
    };
    if (!mediaTitleId) {
      setResource({ mediaTitleId, state: { status: 'loading' } });
      return;
    }

    setPendingOrFailed({ status: 'loading' }, 'refreshing');
    void loader(mediaTitleId, controller.signal)
      .then((value) => {
        if (!controller.signal.aborted && requestGenerationRef.current === requestGeneration) {
          setResource({ mediaTitleId, state: { status: 'loaded', value } });
        }
      })
      .catch((error) => {
        if (!controller.signal.aborted && !isAbortError(error) && requestGenerationRef.current === requestGeneration) {
          setPendingOrFailed(createErrorState(error), 'error');
        }
      });
  }, [createErrorState, loader, mediaTitleId, preserveLoaded]);

  useEffect(() => {
    reload();
    return () => {
      requestGenerationRef.current += 1;
      abortControllerRef.current?.abort();
      abortControllerRef.current = null;
    };
  }, [reload]);

  const state: State = preserveLoaded && resource.mediaTitleId !== mediaTitleId
    ? { status: 'loading' }
    : resource.state;
  return { state, reload };
}

const loadEpisodeCatalog = (mediaTitleId: string, signal?: AbortSignal) => mediaApi.getEpisodes(mediaTitleId, signal);
const createEpisodeCatalogError = () => ({ status: 'error' as const });
const loadFranchiseGraph = (mediaTitleId: string, signal?: AbortSignal) => mediaApi.getFranchiseGraph(mediaTitleId, signal);
const createFranchiseGraphError = (error: unknown) => ({
  status: 'error' as const,
  error: getErrorMessage(error, 'Failed to load franchise connections'),
});

export function useEpisodeCatalog(entry: MediaEntryDetailModel | null, enabled = true) {
  return useReloadableMediaResource(
    enabled ? entry?.mediaTitleId : undefined,
    loadEpisodeCatalog,
    createEpisodeCatalogError,
    true,
  );
}

export function useFranchiseGraph(
  entry: MediaEntryDetailModel | null,
  franchiseMediaTitleId?: string,
  enabled = true,
) {
  const targetTitleId = entry ? franchiseMediaTitleId ?? entry.mediaTitleId : undefined;
  const [activatedTitleId, setActivatedTitleId] = useState<string | undefined>(
    enabled ? targetTitleId : undefined,
  );

  useEffect(() => {
    if (enabled || !targetTitleId) setActivatedTitleId(targetTitleId);
  }, [enabled, targetTitleId]);

  const activeMediaTitleId = enabled || activatedTitleId === targetTitleId
    ? targetTitleId
    : undefined;

  return useReloadableMediaResource(
    activeMediaTitleId,
    loadFranchiseGraph,
    createFranchiseGraphError,
  );
}

function getStatusChanges(entry: MediaEntryDetailModel, draft: StatusDraft) {
  return {
    statusChanged: draft.selectedStatus !== entry.status,
    progressChanged:
      draft.progressEpisodes !== entry.progressEpisodes
      || draft.progressChapters !== entry.progressChapters
      || draft.progressVolumes !== entry.progressVolumes,
  };
}

function hasStatusChanges(entry: MediaEntryDetailModel, draft: StatusDraft) {
  const changes = getStatusChanges(entry, draft);
  return changes.statusChanged || changes.progressChanged;
}

async function saveStatusChanges(
  mediaTitleId: string,
  draft: StatusDraft,
  changes: ReturnType<typeof getStatusChanges>,
) {
  if (changes.statusChanged) {
    await mediaApi.updateStatus(mediaTitleId, { status: draft.selectedStatus });
  }

  if (changes.progressChanged) {
    await mediaApi.updateProgress(mediaTitleId, {
      progressEpisodes: draft.progressEpisodes,
      progressChapters: draft.progressChapters,
      progressVolumes: draft.progressVolumes,
    });
  }
}

function applySavedStatus(
  current: MediaEntryDetailModel | null,
  draft: StatusDraft,
) {
  return current
    ? {
      ...current,
      status: draft.selectedStatus,
      progressEpisodes: draft.progressEpisodes,
      progressChapters: draft.progressChapters,
      progressVolumes: draft.progressVolumes,
    }
    : current;
}

export function useStatusSaveAction(
  mediaTitleId: string,
  entry: MediaEntryDetailModel | null,
  selectedStatus: string,
  progressEpisodes: number | undefined,
  progressChapters: number | undefined,
  progressVolumes: number | undefined,
  setEntry: Dispatch<SetStateAction<MediaEntryDetailModel | null>>,
  showSnackbar: ShowSnackbar,
) {
  const [isSavingStatus, setIsSavingStatus] = useState(false);

  const handleSaveStatus = useCallback(async () => {
    if (!entry) return;

    const draft = { selectedStatus, progressEpisodes, progressChapters, progressVolumes };
    const changes = getStatusChanges(entry, draft);

    setIsSavingStatus(true);
    try {
      await saveStatusChanges(mediaTitleId, draft, changes);
      setEntry((current) => applySavedStatus(current, draft));
      showSnackbar({ message: 'Saved in Cantaro', variant: 'success' });
    } catch (saveError) {
      showSnackbar({
        message: getPrefixedErrorMessage(saveError, 'Failed to save status'),
        variant: 'error',
      });
    } finally {
      setIsSavingStatus(false);
    }
  }, [
    entry,
    mediaTitleId,
    progressChapters,
    progressEpisodes,
    progressVolumes,
    selectedStatus,
    setEntry,
    showSnackbar,
  ]);

  return { isSavingStatus, handleSaveStatus };
}

function applySavedScore(
  current: MediaEntryDetailModel | null,
  score: number | null,
) {
  return current ? { ...current, score } : current;
}

async function reconcileScoreSaveFailure(
  reloadEntry: () => Promise<MediaEntryDetailModel>,
  score: number | null,
  previousScore: number | null,
  setEntry: Dispatch<SetStateAction<MediaEntryDetailModel | null>>,
  showSnackbar: ShowSnackbar,
  saveError: unknown,
) {
  try {
    const reconciledEntry = await reloadEntry();
    const providerSyncPending = reconciledEntry.isInLibrary && reconciledEntry.score === score;
    showSnackbar(providerSyncPending
      ? {
        message: 'Score saved in Cantaro; provider sync may still be pending.',
        variant: 'info',
      }
      : {
        message: 'Score sync failed; showing the latest saved value.',
        variant: 'error',
      });
  } catch {
    setEntry((current) => applySavedScore(current, previousScore));
    showSnackbar({
      message: getPrefixedErrorMessage(saveError, 'Could not confirm score sync; score reverted'),
      variant: 'error',
    });
  }
}

export function useScoreSaveAction(
  mediaTitleId: string,
  entry: MediaEntryDetailModel | null,
  setEntry: Dispatch<SetStateAction<MediaEntryDetailModel | null>>,
  reloadEntry: () => Promise<MediaEntryDetailModel>,
  showSnackbar: ShowSnackbar,
) {
  const [isSavingScore, setIsSavingScore] = useState(false);

  const handleScoreChange = useCallback(async (score: number | null) => {
    if (!entry || isSavingScore || score === entry.score) return;

    const previousScore = entry.score;
    setEntry((current) => applySavedScore(current, score));
    setIsSavingScore(true);

    try {
      await mediaApi.updateScore(mediaTitleId, { score });
      showSnackbar({ message: 'Score saved in Cantaro', variant: 'success' });
    } catch (saveError) {
      // The API persists the local viewer state before attempting provider sync.
      // Reload first so a provider error cannot erase a score Cantaro already saved.
      await reconcileScoreSaveFailure(
        reloadEntry,
        score,
        previousScore,
        setEntry,
        showSnackbar,
        saveError,
      );
    } finally {
      setIsSavingScore(false);
    }
  }, [entry, isSavingScore, mediaTitleId, reloadEntry, setEntry, showSnackbar]);

  return { isSavingScore, handleScoreChange };
}

export function useProviderUnlinkAction(
  mediaTitleId: string,
  setEntry: Dispatch<SetStateAction<MediaEntryDetailModel | null>>,
  showSnackbar: ShowSnackbar,
) {
  const [unlinkingId, setUnlinkingId] = useState<string | null>(null);

  const handleUnlink = useCallback(async (providerId: string) => {
    setUnlinkingId(providerId);

    try {
      await mediaApi.unlinkProvider(mediaTitleId, providerId);
      setEntry((current) => current
        ? { ...current, providerLinks: current.providerLinks.filter((link) => link.provider !== providerId) }
        : current);
    } catch (unlinkError) {
      showSnackbar({
        message: getPrefixedErrorMessage(unlinkError, 'Failed to unlink'),
        variant: 'error',
      });
    } finally {
      setUnlinkingId(null);
    }
  }, [mediaTitleId, setEntry, showSnackbar]);

  return { unlinkingId, handleUnlink };
}
