import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { Dispatch, SetStateAction } from 'react';
import { mediaApi } from '../../services/mediaApi';
import { isMediaApiError } from '../../services/mediaApi.errors';
import { connectedMediaProviderIds } from '../../services/mediaProviders';
import { subscribeToMediaProgressUpdates } from '../../services/mediaProgressEvents';
import {
  formatTimestamp,
  isRemoteCheckStale,
  readStoredValue,
  remoteCheckTimestampKey,
  writeStoredValue,
} from '../../services/mediaRefreshCache';
import type {
  MediaLibraryQueryParams,
  MediaProviderAccountStatusDto,
} from '../../services/mediaApi';
import {
  createInitialMediaLibraryFilters,
  definedMediaLibraryFilterDefaults,
} from './mediaLibraryFilters';
import { libraryCollectionStorageKey } from './libraryCollections';
import { useMediaLibraryData } from './useMediaLibraryData';

const PROVIDER_REFRESH_ERROR = 'Provider sync could not be refreshed. You can still use your saved Cantaro library.';
export type MediaLibraryFilterDefaults = Partial<MediaLibraryQueryParams>;

function serializeFilterDefaults(filterDefaults?: MediaLibraryFilterDefaults) {
  return JSON.stringify(filterDefaults ?? {});
}

function hasActiveMediaLibraryFilters(filters: MediaLibraryQueryParams): boolean {
  return Boolean(
    filters.status
    || filters.format
    || filters.query
    || filters.mediaKind
    || filters.providerListName
    || filters.provider
  );
}

function useFilterDefaults(
  setFilters: Dispatch<SetStateAction<MediaLibraryQueryParams>>,
  filterDefaults?: MediaLibraryFilterDefaults,
) {
  const filterDefaultsKey = serializeFilterDefaults(filterDefaults);

  useEffect(() => {
    if (!filterDefaults) {
      return;
    }

    setFilters((prev) => ({
      ...prev,
      page: 1,
      ...definedMediaLibraryFilterDefaults(filterDefaults),
      pageSize: prev.pageSize ?? 24,
    }));
  }, [filterDefaults, filterDefaultsKey, setFilters]);
}

function useAvailableProviderListNameGuard(
  availableProviderListNames: string[],
  filters: MediaLibraryQueryParams,
  setFilters: Dispatch<SetStateAction<MediaLibraryQueryParams>>,
) {
  useEffect(() => {
    if (!filters.providerListName || availableProviderListNames.length === 0 || availableProviderListNames.includes(filters.providerListName)) {
      return;
    }

    setFilters((prev) => ({ ...prev, providerListName: undefined, page: 1 }));
  }, [availableProviderListNames, filters.providerListName]);
}

function useLibraryFilterActions(setFilters: Dispatch<SetStateAction<MediaLibraryQueryParams>>) {
  const updateFilter = <K extends keyof MediaLibraryQueryParams>(key: K, value: MediaLibraryQueryParams[K]) => {
    setFilters((prev) => (prev[key] || undefined) === (value || undefined) ? prev : { ...prev, [key]: value, page: 1 });
  };

  const toggleSortDir = () => {
    setFilters((prev) => ({
      ...prev,
      sortDir: prev.sortDir === 'asc' ? 'desc' : 'asc',
      page: 1,
    }));
  };

  const updateProviderFilter = (provider: string | undefined) => {
    setFilters((prev) => ({
      ...prev,
      provider,
      providerListName: undefined,
      page: 1,
    }));
  };

  const updateCollection = (collection: string) => {
    writeStoredValue(libraryCollectionStorageKey, collection);
    setFilters((prev) => ({ ...prev, collection, mediaKind: undefined, format: undefined, page: 1 }));
  };

  const clearAdvancedFilters = () => {
    setFilters((prev) => ({ ...prev, status: '', format: undefined, provider: undefined, providerListName: undefined, page: 1 }));
  };

  return { updateFilter, toggleSortDir, updateProviderFilter, updateCollection, clearAdvancedFilters };
}

function useLibraryFilters(filterDefaults?: MediaLibraryFilterDefaults,
  onFiltersChange?: (filters: MediaLibraryQueryParams) => void) {
  const filterDefaultsKey = serializeFilterDefaults(filterDefaults);
  const stableFilterDefaults = useMemo(() => filterDefaults, [filterDefaultsKey]);
  const [internalFilters, setInternalFilters] = useState<MediaLibraryQueryParams>(() => createInitialMediaLibraryFilters(filterDefaults));
  const routeFilters = useMemo(() => createInitialMediaLibraryFilters(stableFilterDefaults), [stableFilterDefaults]);
  const filters = onFiltersChange ? routeFilters : internalFilters;
  const setFilters: Dispatch<SetStateAction<MediaLibraryQueryParams>> = (update) => {
    if (!onFiltersChange) { setInternalFilters(update); return; }
    const next = typeof update === 'function' ? update(filters) : update;
    if (next !== filters) onFiltersChange(next);
  };
  const actions = useLibraryFilterActions(setFilters);

  useFilterDefaults(setInternalFilters, onFiltersChange ? undefined : stableFilterDefaults);

  return {
    filters,
    setFilters,
    ...actions,
    hasActiveFilters: hasActiveMediaLibraryFilters(filters),
  };
}

function useProviderRefresh(reloadLibrary: () => Promise<void>) {
  const [providerStatuses, setProviderStatuses] = useState<MediaProviderAccountStatusDto[]>([]);
  const refreshableProviderIds = useRef<string[]>([]);
  const [syncingProviderIds, setSyncingProviderIds] = useState<string[]>([]);
  const [refreshError, setRefreshError] = useState<string | null>(null);
  const [lastRemoteCheckAt, setLastRemoteCheckAt] = useState<string | null>(null);
  const activeRefresh = useRef<AbortController | null>(null);

  useEffect(() => () => {
    activeRefresh.current?.abort();
    activeRefresh.current = null;
  }, []);

  const refreshProvider = useCallback(async (providerId: string, signal: AbortSignal) => {
    try {
      const event = await mediaApi.importLibraryAndWait(providerId, signal);
      if (signal.aborted) return;
      writeStoredValue(remoteCheckTimestampKey(providerId), event.occurredAt);
      setLastRemoteCheckAt(event.occurredAt);
    } catch (error) {
      if (!signal.aborted && needsProviderReconnect(error)) {
        refreshableProviderIds.current = refreshableProviderIds.current.filter(id => id !== providerId);
        setProviderStatuses(current => current.map(status =>
          status.providerId === providerId ? { ...status, needsReconnect: true } : status));
      }
      throw error;
    } finally {
      if (!signal.aborted) setSyncingProviderIds(current => current.filter(id => id !== providerId));
    }
  }, []);

  const applyRefreshResults = useCallback((results: PromiseSettledResult<void>[]) => {
    if (results.some(result => result.status === 'rejected' && !needsProviderReconnect(result.reason))) {
      setRefreshError(PROVIDER_REFRESH_ERROR);
    }
    if (results.some(result => result.status === 'fulfilled')) {
      void reloadLibrary();
    }
  }, [reloadLibrary]);

  const refreshFromRemote = useCallback(async (providerIds?: string[]) => {
    const providersToRefresh = providerIds ?? refreshableProviderIds.current;
    if (providersToRefresh.length === 0 || activeRefresh.current) return;

    const refresh = new AbortController();
    activeRefresh.current = refresh;
    setSyncingProviderIds(providersToRefresh);
    setRefreshError(null);

    try {
      const results = await Promise.allSettled(providersToRefresh.map(providerId =>
        refreshProvider(providerId, refresh.signal)));
      if (refresh.signal.aborted) return;

      applyRefreshResults(results);
    } finally {
      if (activeRefresh.current === refresh) {
        activeRefresh.current = null;
        setSyncingProviderIds([]);
      }
    }
  }, [applyRefreshResults, refreshProvider]);

  useEffect(() => {
    let isCancelled = false;

    const loadProviderState = async () => {
      try {
        const summary = await mediaApi.getProviderStatuses();
        if (isCancelled) {
          return;
        }

        const connectedIds = connectedMediaProviderIds(summary.statuses.filter(status => !status.needsReconnect));
        refreshableProviderIds.current = connectedIds;
        setProviderStatuses(summary.statuses);
        if (summary.statuses.length === 0 && summary.failedProviderIds.length > 0) {
          setRefreshError(PROVIDER_REFRESH_ERROR);
          return;
        }

        const staleProviderIds = connectedIds.filter((providerId) =>
          isRemoteCheckStale(readStoredValue(remoteCheckTimestampKey(providerId))));
        await refreshFromRemote(staleProviderIds);
      } catch {
        if (!isCancelled) {
          setRefreshError(PROVIDER_REFRESH_ERROR);
        }
      }
    };

    void loadProviderState();

    return () => {
      isCancelled = true;
    };
  }, [refreshFromRemote]);

  return {
    canRefresh: providerStatuses.some(status => status.isConnected && !status.needsReconnect),
    reconnectProviderId: providerStatuses.find(status => status.needsReconnect)?.providerId,
    syncingProviderIds,
    refreshError,
    refreshFromRemote,
    formattedLastRemoteCheckAt: formatTimestamp(lastRemoteCheckAt),
  };
}

function needsProviderReconnect(error: unknown): boolean {
  return isMediaApiError(error) && error.code === 'platform_reconnect_required';
}

export function useMediaLibraryState(filterDefaults?: MediaLibraryFilterDefaults, onFiltersChange?: (filters: MediaLibraryQueryParams) => void) {
  const filterState = useLibraryFilters(filterDefaults, onFiltersChange);
  const { reloadLibrary, ...libraryData } = useMediaLibraryData(filterState.filters);
  useAvailableProviderListNameGuard(libraryData.availableProviderListNames, filterState.filters, filterState.setFilters);

  const { loadLibrary } = libraryData;
  useEffect(() => {
    // The stream opens with an invalidation. Share the initial fetch if it's still running.
    let opening = true;
    return subscribeToMediaProgressUpdates(() => {
      void (opening ? loadLibrary() : reloadLibrary());
      opening = false;
    });
  }, [loadLibrary, reloadLibrary]);

  const providerState = useProviderRefresh(reloadLibrary);

  return {
    ...libraryData,
    ...filterState,
    ...providerState,
  };
}
