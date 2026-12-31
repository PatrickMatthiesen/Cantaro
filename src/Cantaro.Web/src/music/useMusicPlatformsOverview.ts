import {
  platformCatalog,
  platformManager,
  playlistSyncApi,
  syncApi,
  type MusicLibraryPlaylist,
  type MusicSyncJobResponse,
  type PlaylistSyncDetails,
  type SyncStatusResponse,
} from '@cantaro/client-shared/music';
import { useCallback, useEffect, useEffectEvent, useMemo, useRef, useState } from 'react';
import { currentPlaylistStatuses } from './playlistSyncOverview';
import {
  playlistSyncDataRefreshEventName,
  playlistSyncPollDelay,
  requestPlaylistSyncDataRefresh,
} from './playlistSyncProgress';

export function useAddPlatformMenu() {
  const [showAddPlatformMenu, setShowAddPlatformMenu] = useState(false);
  const addPlatformMenuRef = useRef<HTMLDivElement | null>(null);

  useEffect(() => {
    if (!showAddPlatformMenu) return;
    const handleDocumentMouseDown = (event: MouseEvent) => {
      if (addPlatformMenuRef.current && !addPlatformMenuRef.current.contains(event.target as Node)) {
        setShowAddPlatformMenu(false);
      }
    };

    document.addEventListener('mousedown', handleDocumentMouseDown);
    return () => document.removeEventListener('mousedown', handleDocumentMouseDown);
  }, [showAddPlatformMenu]);

  const handleSelectPlatform = useCallback(async (platform: (typeof platformCatalog)[number]) => {
    setShowAddPlatformMenu(false);
    if (!platform.implemented) return;

    try {
      await platformManager.connect(platform.id, {
        route: `/music/platforms/sync?source=${platform.id}`,
        trigger: 'add-platform-menu',
      });
    } catch {
      setShowAddPlatformMenu(false);
    }
  }, []);

  return {
    addPlatformMenuRef,
    showAddPlatformMenu,
    handleSelectPlatform,
    toggleAddPlatformMenu: () => setShowAddPlatformMenu((previous) => !previous),
  };
}

const emptyDetails = new Map<string, PlaylistSyncDetails>();
const overviewDetailRetryDelay = 60_000;

export function useOverviewPlaylistSync(playlists: MusicLibraryPlaylist[]) {
  const [syncStatus, setSyncStatus] = useState<SyncStatusResponse | null>(null);
  const [details, setDetails] = useState<ReadonlyMap<string, PlaylistSyncDetails>>(emptyDetails);
  const refresh = useRef<(() => void) | null>(null);
  const getPlaylists = useEffectEvent(() => playlists);

  useEffect(() => {
    const request = new AbortController();
    const pollAt = new Map<string, number>();
    let status: SyncStatusResponse | null = null;
    let affected = new Set<string>();
    let loaded = emptyDetails;
    let refreshRequested = false;
    let loading = false;
    let timer: number | undefined;

    function isVisible() {
      return document.visibilityState !== 'hidden';
    }

    function schedule() {
      window.clearTimeout(timer);
      if (request.signal.aborted || !isVisible() || loading) return;
      if (refreshRequested) {
        void load();
        return;
      }
      let next = Infinity;
      for (const dueAt of pollAt.values()) next = Math.min(next, dueAt);
      if (Number.isFinite(next)) timer = window.setTimeout(() => void load(), Math.max(0, next - Date.now()));
    }

    function requestedDetails(refreshAll: boolean) {
      const held = new Set(status?.playlists.filter((link) => link.hasHeldOccurrences).map((link) => link.playlistId));
      const previousAffected = affected;
      affected = new Set(currentPlaylistStatuses(getPlaylists(), status?.playlists)
        .filter((playlist) => playlist.services.length > 0
          && (held.has(playlist.id) || playlist.services.some((link) => link.lastSyncStatus !== 'success')))
        .map(({ id }) => id));

      for (const id of pollAt.keys()) {
        if (!affected.has(id)) pollAt.delete(id);
      }
      if ([...loaded.keys()].some((id) => !affected.has(id))) {
        loaded = new Map([...loaded].filter(([id]) => affected.has(id)));
        setDetails(loaded);
      }

      const now = Date.now();
      return [...affected].filter((id) => refreshAll || !previousAffected.has(id) || (pollAt.get(id) ?? Infinity) <= now);
    }

    async function loadBatch(batch: string[]) {
      const results = await Promise.all(batch.map((id) => playlistSyncApi.get(id, request.signal).catch(() => null)));
      if (request.signal.aborted) return;
      const next = new Map(loaded);
      const now = Date.now();
      for (const [index, id] of batch.entries()) {
        const result = results[index];
        if (result) next.set(id, result);
        const latest = next.get(id);
        const delay = (latest ? playlistSyncPollDelay(latest, now) : null)
          ?? (result ? null : overviewDetailRetryDelay);
        if (delay === null) pollAt.delete(id);
        else pollAt.set(id, now + delay);
      }
      loaded = next;
      setDetails(next);
    }

    async function load() {
      if (request.signal.aborted || !isVisible() || loading) return;
      loading = true;
      const refreshAll = refreshRequested;
      refreshRequested = false;
      try {
        const updatedStatus = await syncApi.getSyncStatus(undefined, request.signal).catch(() => null);
        if (request.signal.aborted) return;
        if (updatedStatus) {
          status = updatedStatus;
          setSyncStatus(status);
        }
        const requested = requestedDetails(refreshAll);
        for (let start = 0; start < requested.length; start += 4) {
          if (request.signal.aborted || !isVisible()) return;
          await loadBatch(requested.slice(start, start + 4));
        }
      } finally {
        loading = false;
        schedule();
      }
    }

    function requestRefresh() {
      refreshRequested = true;
      schedule();
    }
    function onVisibilityChange() {
      if (isVisible()) requestRefresh();
      else window.clearTimeout(timer);
    }

    refresh.current = requestRefresh;
    window.addEventListener(playlistSyncDataRefreshEventName, requestRefresh);
    document.addEventListener('visibilitychange', onVisibilityChange);
    return () => {
      request.abort();
      window.clearTimeout(timer);
      refresh.current = null;
      window.removeEventListener(playlistSyncDataRefreshEventName, requestRefresh);
      document.removeEventListener('visibilitychange', onVisibilityChange);
    };
  }, []);

  useEffect(() => { refresh.current?.(); }, [playlists]);

  const latestStatuses = useMemo(() => currentPlaylistStatuses(playlists, syncStatus?.playlists), [playlists, syncStatus]);
  return { syncStatus, latestStatuses, details };
}

export function usePlaylistSyncJobs() {
  const [jobs, setJobs] = useState<MusicSyncJobResponse[]>([]);
  const activeJobIdsRef = useRef<Set<string>>(new Set());
  const activeRequest = useRef<AbortController | null>(null);
  const ignoringSelfRefreshRef = useRef(false);

  const loadJobs = useCallback((background = false) => {
    if (background && activeRequest.current) return;
    activeRequest.current?.abort();
    const request = new AbortController();
    activeRequest.current = request;
    void syncApi.listSyncJobs({ limit: 10 }, request.signal).then(({ items }) => {
      if (request.signal.aborted) return;
      const nextActiveJobIds = new Set(
        items.filter((job) => job.status === 'queued' || job.status === 'running').map((job) => job.id),
      );
      const completedSinceLastLoad = Array.from(activeJobIdsRef.current)
        .some((jobId) => !nextActiveJobIds.has(jobId));
      activeJobIdsRef.current = nextActiveJobIds;
      setJobs(items);
      if (completedSinceLastLoad) {
        ignoringSelfRefreshRef.current = true;
        try {
          requestPlaylistSyncDataRefresh();
        } finally {
          ignoringSelfRefreshRef.current = false;
        }
      }
    }).catch(() => undefined).finally(() => {
      if (activeRequest.current === request) activeRequest.current = null;
    });
  }, []);

  useEffect(() => {
    const handleVisibilityChange = () => {
      if (document.visibilityState === 'visible') loadJobs(true);
    };
    const handleRefreshEvent = () => {
      if (!ignoringSelfRefreshRef.current) loadJobs();
    };
    loadJobs();
    window.addEventListener(playlistSyncDataRefreshEventName, handleRefreshEvent);
    document.addEventListener('visibilitychange', handleVisibilityChange);
    return () => {
      activeRequest.current?.abort();
      activeRequest.current = null;
      window.removeEventListener(playlistSyncDataRefreshEventName, handleRefreshEvent);
      document.removeEventListener('visibilitychange', handleVisibilityChange);
    };
  }, [loadJobs]);

  const hasActiveJob = jobs.some((job) => job.status === 'queued' || job.status === 'running');
  useEffect(() => {
    if (!hasActiveJob) return;
    const intervalId = window.setInterval(() => {
      if (document.visibilityState === 'visible') loadJobs(true);
    }, 2000);
    return () => window.clearInterval(intervalId);
  }, [hasActiveJob, loadJobs]);

  return jobs;
}
