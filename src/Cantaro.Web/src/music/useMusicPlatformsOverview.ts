import {
  platformCatalog,
  platformManager,
  playlistSyncApi,
  syncApi,
  type MusicLibraryPlaylist,
  type MusicSyncJobResponse,
  type PlaylistSyncDetails,
  type PlaylistSyncInfo,
  type SyncStatusResponse,
} from '@cantaro/client-shared/music';
import { useCallback, useEffect, useEffectEvent, useMemo, useRef, useState } from 'react';
import { currentPlaylistStatuses, overviewDetailEntryCount, playlistOverviewLinkKey } from './playlistSyncOverview';
import {
  hasCompletedPlaylistLinkSync,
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
const overviewSummaryPollDelay = 60_000;
const overviewDetailRetryDelay = 60_000;

function libraryLinkStatuses(playlists: MusicLibraryPlaylist[]): PlaylistSyncInfo[] {
  return playlists.flatMap(({ id, name, services }) =>
    services.map((link) => ({
      ...link, playlistId: id, name, lastSyncedAt: link.lastSyncedAt ?? null, lastSyncStatus: link.lastSyncStatus ?? null,
    })));
}

function overviewSummaryChanges(previousLinks: PlaylistSyncInfo[], currentLinks: PlaylistSyncInfo[]) {
  const remaining = new Map(previousLinks.map((link) => [playlistOverviewLinkKey(link.playlistId, link), link]));
  const changed = new Set<string>();
  let libraryChanged = false;
  for (const link of currentLinks) {
    const key = playlistOverviewLinkKey(link.playlistId, link);
    const before = remaining.get(key);
    remaining.delete(key);
    const syncTimeChanged = before?.lastSyncedAt !== link.lastSyncedAt;
    const sameResult = before?.lastSyncStatus === link.lastSyncStatus
      && Boolean(before.hasHeldOccurrences) === Boolean(link.hasHeldOccurrences);
    if (syncTimeChanged || !sameResult) {
      changed.add(link.playlistId);
      libraryChanged ||= syncTimeChanged || (link.lastSyncStatus === 'success' && !link.hasHeldOccurrences);
    }
  }
  for (const link of remaining.values()) changed.add(link.playlistId);
  return { changed, libraryChanged: libraryChanged || remaining.size > 0 };
}

function overviewDetailLibraryChanged(playlist: MusicLibraryPlaylist | undefined, previous: PlaylistSyncDetails | undefined, current: PlaylistSyncDetails) {
  if (hasCompletedPlaylistLinkSync(previous ?? null, current)) return true;
  if (!playlist) return false;
  const count = overviewDetailEntryCount(playlist, current);
  const previousCount = overviewDetailEntryCount(playlist, previous) ?? playlist.entryCount;
  return count !== undefined && count !== previousCount;
}

export function useOverviewPlaylistSync(playlists: MusicLibraryPlaylist[]) {
  const [syncStatus, setSyncStatus] = useState<SyncStatusResponse | null>(null);
  const [details, setDetails] = useState<ReadonlyMap<string, PlaylistSyncDetails>>(emptyDetails);
  const getPlaylists = useEffectEvent(() => playlists);

  useEffect(() => {
    const request = new AbortController();
    const pollAt = new Map<string, number>();
    let status: SyncStatusResponse | null = null;
    let affected = new Set<string>();
    let loaded = emptyDetails;
    let nextSummaryAt = 0;
    let refreshRequested = false;
    let notifyingLibrary = false;
    let loading = false;
    let timer: number | undefined;

    function isVisible() {
      return document.visibilityState !== 'hidden';
    }

    function schedule() {
      window.clearTimeout(timer);
      if (request.signal.aborted || !isVisible() || loading) return;
      let next = nextSummaryAt;
      for (const dueAt of pollAt.values()) next = Math.min(next, dueAt);
      const delay = next - Date.now();
      if (refreshRequested || delay <= 0) {
        void load();
        return;
      }
      timer = window.setTimeout(() => void load(), delay);
    }

    function requestedDetails(refreshAll: boolean, changed: ReadonlySet<string> | undefined, library: MusicLibraryPlaylist[]) {
      const previousAffected = affected;
      const links = status?.playlists ?? libraryLinkStatuses(library);
      affected = new Set(links.filter((link) => link.hasHeldOccurrences || link.lastSyncStatus !== 'success')
        .map((link) => link.playlistId));

      for (const id of pollAt.keys()) {
        if (!affected.has(id)) pollAt.delete(id);
      }
      // An older detail response must not mask a newer summary if the
      // next request is slow or fails.
      const keep = (id: string) => affected.has(id) && !changed?.has(id);
      if ([...loaded.keys()].some((id) => !keep(id))) {
        loaded = new Map([...loaded].filter(([id]) => keep(id)));
        setDetails(loaded);
      }

      const now = Date.now();
      // Keep requests due if the tab hides before all batches can start.
      for (const id of affected) {
        if (refreshAll || !previousAffected.has(id) || changed?.has(id)) pollAt.set(id, now);
      }
      return [...affected].filter((id) => (pollAt.get(id) ?? Infinity) <= now);
    }

    async function loadBatch(batch: string[], libraryPlaylists: ReadonlyMap<string, MusicLibraryPlaylist>) {
      const results = await Promise.all(batch.map((id) => playlistSyncApi.get(id, request.signal).catch(() => null)));
      if (request.signal.aborted) return false;
      const next = new Map(loaded);
      const now = Date.now();
      let libraryChanged = false;
      for (const [index, id] of batch.entries()) {
        const result = results[index];
        const previous = loaded.get(id);
        if (result) {
          next.set(id, result);
          libraryChanged ||= overviewDetailLibraryChanged(libraryPlaylists.get(id), previous, result);
        }
        const latest = result ?? previous;
        const scheduledDelay = latest ? playlistSyncPollDelay(latest, now) : null;
        const delay = result ? scheduledDelay : Math.min(scheduledDelay ?? Infinity, overviewDetailRetryDelay);
        if (delay === null) pollAt.delete(id);
        else pollAt.set(id, now + delay);
      }
      loaded = next;
      setDetails(next);
      return libraryChanged;
    }

    function notifyLibrary() {
      if (request.signal.aborted) return;
      notifyingLibrary = true;
      try {
        requestPlaylistSyncDataRefresh();
      } finally {
        notifyingLibrary = false;
      }
    }

    async function load() {
      if (request.signal.aborted || !isVisible() || loading) return;
      loading = true;
      const refreshAll = refreshRequested;
      refreshRequested = false;
      let libraryChanged = false;
      try {
        const updatedStatus = await syncApi.getSyncStatus(undefined, request.signal).catch(() => null);
        if (request.signal.aborted) return;
        nextSummaryAt = Date.now() + overviewSummaryPollDelay;
        const library = getPlaylists();
        let changed: ReadonlySet<string> | undefined;
        if (updatedStatus) {
          ({ changed, libraryChanged } = overviewSummaryChanges(status?.playlists ?? libraryLinkStatuses(library), updatedStatus.playlists));
          status = updatedStatus;
          setSyncStatus(status);
        }
        const requested = requestedDetails(refreshAll, changed, library);
        const libraryPlaylists = new Map(library.map((playlist) => [playlist.id, playlist]));
        for (let start = 0; start < requested.length; start += 4) {
          if (request.signal.aborted || !isVisible()) return;
          if (await loadBatch(requested.slice(start, start + 4), libraryPlaylists)) libraryChanged = true;
        }
      } finally {
        if (libraryChanged) notifyLibrary();
        loading = false;
        schedule();
      }
    }

    function requestRefresh() {
      if (notifyingLibrary) return;
      refreshRequested = true;
      schedule();
    }
    function onVisibilityChange() {
      if (isVisible()) nextSummaryAt = 0;
      schedule();
    }

    window.addEventListener(playlistSyncDataRefreshEventName, requestRefresh);
    document.addEventListener('visibilitychange', onVisibilityChange);
    schedule();
    return () => {
      request.abort();
      window.clearTimeout(timer);
      window.removeEventListener(playlistSyncDataRefreshEventName, requestRefresh);
      document.removeEventListener('visibilitychange', onVisibilityChange);
    };
  }, []);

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
