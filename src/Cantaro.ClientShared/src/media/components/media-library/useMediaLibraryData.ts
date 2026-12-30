import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import { mediaApi } from '../../services/mediaApi';
import type { MediaLibraryListItemDto, MediaLibraryPageDto, MediaLibraryQueryParams } from '../../services/mediaApi';
import { toMediaApiError, type MediaApiError } from '../../services/mediaApi.errors';

type LibraryRequestKind = 'load' | 'append';

interface LibraryRequest {
  kind: LibraryRequestKind;
  controller: AbortController;
  promise: Promise<void>;
  queuedReload?: Promise<void>;
}

interface LibraryDataState {
  queryKey: string | null;
  data: MediaLibraryPageDto | null;
  requestKind: LibraryRequestKind | null;
  error: MediaApiError | null;
  loadMoreError: MediaApiError | null;
}

const EMPTY_STATE: LibraryDataState = {
  queryKey: null,
  data: null,
  requestKind: null,
  error: null,
  loadMoreError: null,
};

function serializeLibraryQuery(params: MediaLibraryQueryParams): string {
  return JSON.stringify(
    Object.entries(params)
      .filter(([, value]) => value !== undefined)
      .sort(([left], [right]) => left.localeCompare(right)),
  );
}

function appendUniqueItems(
  items: MediaLibraryListItemDto[],
  incoming: MediaLibraryListItemDto[],
): MediaLibraryListItemDto[] {
  const ids = new Set(items.map(item => item.id));
  const result = [...items];
  for (const item of incoming) {
    if (!ids.has(item.id)) {
      ids.add(item.id);
      result.push(item);
    }
  }
  return result;
}

async function loadLibraryPages(
  query: MediaLibraryQueryParams,
  lastLoadedPage: number,
  signal: AbortSignal,
): Promise<MediaLibraryPageDto> {
  let page = query.page ?? 1;
  let result = await mediaApi.getLibrary(query, signal);
  const items = [...result.items];

  // Replace the visible pages together after all of them have been refreshed.
  while (!signal.aborted && page < Math.min(lastLoadedPage, result.totalPages)) {
    page += 1;
    result = await mediaApi.getLibrary({ ...query, page }, signal);
    items.push(...result.items);
  }

  return { ...result, page, items: appendUniqueItems([], items) };
}

export function useMediaLibraryData(filters: MediaLibraryQueryParams) {
  const queryKey = serializeLibraryQuery(filters);
  const filtersRef = useRef(filters);
  const activeRequest = useRef<LibraryRequest | null>(null);
  const stateRef = useRef(EMPTY_STATE);
  const [state, setState] = useState(EMPTY_STATE);

  const updateState = useCallback((changes: Partial<LibraryDataState>) => {
    const next = { ...stateRef.current, ...changes };
    stateRef.current = next;
    setState(next);
  }, []);

  useLayoutEffect(() => {
    filtersRef.current = filters;
  }, [filters]);

  useLayoutEffect(() => {
    updateState({ ...EMPTY_STATE, queryKey });
    return () => {
      const request = activeRequest.current;
      activeRequest.current = null;
      stateRef.current = EMPTY_STATE;
      request?.controller.abort();
    };
  }, [queryKey, updateState]);

  const runRequest = useCallback((
    kind: LibraryRequestKind,
    fetchData: (signal: AbortSignal) => Promise<MediaLibraryPageDto>,
  ) => {
    const controller = new AbortController();
    const { signal } = controller;
    const promise = Promise.resolve().then(async () => {
      if (signal.aborted) return;
      try {
        const data = await fetchData(signal);
        if (!signal.aborted) updateState({ data, requestKind: null });
      } catch (error) {
        if (signal.aborted) return;
        const failure = toMediaApiError(error, 'Cantaro could not load your library.');
        updateState(kind === 'load'
          ? { error: failure, requestKind: null }
          : { loadMoreError: failure, requestKind: null });
      } finally {
        if (activeRequest.current?.controller === controller) activeRequest.current = null;
      }
    });
    activeRequest.current = { kind, controller, promise };
    updateState({ requestKind: kind, error: null, loadMoreError: null });
    return promise;
  }, [updateState]);

  const loadLibrary = useCallback(async () => {
    const { queryKey, data } = stateRef.current;
    if (!queryKey) return;
    const query = filtersRef.current;

    const request = activeRequest.current;
    if (request?.kind === 'load') return request.promise;

    request?.controller.abort();
    return runRequest('load', signal => loadLibraryPages(query, data?.page ?? query.page ?? 1, signal));
  }, [runRequest]);

  const loadNextPage = useCallback(async () => {
    const current = stateRef.current;
    const { data } = current;
    if (current.queryKey !== queryKey || activeRequest.current || current.error || !data || data.page >= data.totalPages) return;

    const query = filtersRef.current;
    const page = data.page + 1;
    return runRequest('append', async signal => {
      const result = await mediaApi.getLibrary({ ...query, page }, signal);
      return { ...result, page, items: appendUniqueItems(data.items, result.items) };
    });
  }, [queryKey, runRequest]);

  const reloadLibrary = useCallback(() => {
    const request = activeRequest.current;
    if (request?.kind !== 'load') return loadLibrary();

    // Events can arrive after an in-flight reload has already read a page.
    const { queryKey } = stateRef.current;
    request.queuedReload ??= request.promise.then(async () => {
      if (request.controller.signal.aborted || stateRef.current.queryKey !== queryKey) return;
      await loadLibrary();
    });
    return request.queuedReload;
  }, [loadLibrary]);

  useEffect(() => {
    void loadLibrary();
  }, [queryKey, loadLibrary]);

  const currentState = state.queryKey === queryKey ? state : EMPTY_STATE;
  const { data, error, loadMoreError, requestKind } = currentState;
  const hasCurrentData = data !== null;

  return {
    items: data?.items ?? [],
    availableProviderListNames: data?.availableProviderListNames ?? [],
    isLoading: requestKind === 'load' || (!hasCurrentData && !error),
    error,
    hasCurrentData,
    hasNextPage: !!data && !error && data.page < data.totalPages,
    loadNextPage,
    isLoadingMore: requestKind === 'append',
    loadMoreError,
    loadLibrary,
    reloadLibrary,
  };
}
