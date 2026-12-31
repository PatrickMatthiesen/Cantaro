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
import { useCallback, useEffect, useRef, useState } from 'react';
import {
  playlistSyncDataRefreshEventName,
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

export function useOverviewSyncStatus() {
  const [syncStatus, setSyncStatus] = useState<SyncStatusResponse | null>(null);
  const activeRequest = useRef<AbortController | null>(null);

  const loadSyncStatus = useCallback(() => {
    activeRequest.current?.abort();
    const request = new AbortController();
    activeRequest.current = request;
    void syncApi.getSyncStatus(undefined, request.signal)
      .then((status) => { if (!request.signal.aborted) setSyncStatus(status); })
      .catch(() => { if (!request.signal.aborted) setSyncStatus(null); });
  }, []);

  useEffect(() => {
    loadSyncStatus();

    function onVisibilityChange() {
      if (document.visibilityState === 'visible') loadSyncStatus();
    }
    window.addEventListener(playlistSyncDataRefreshEventName, loadSyncStatus);
    document.addEventListener('visibilitychange', onVisibilityChange);
    return () => {
      activeRequest.current?.abort();
      window.removeEventListener(playlistSyncDataRefreshEventName, loadSyncStatus);
      document.removeEventListener('visibilitychange', onVisibilityChange);
    };
  }, [loadSyncStatus]);

  return syncStatus;
}

const emptyDetails = new Map<string, PlaylistSyncDetails>();

export function useOverviewPlaylistDetails(playlists: MusicLibraryPlaylist[]) {
  const [loaded, setLoaded] = useState({ playlists, details: emptyDetails });

  useEffect(() => {
    // The library supplies the idle summary. Load per-playlist evidence for
    // current work and issues, including the other links in those sync groups.
    const affected = playlists.filter((playlist) => playlist.services.some((service) => service.lastSyncStatus !== 'success'));
    if (affected.length === 0) return;
    const request = new AbortController();

    async function load() {
      for (let start = 0; start < affected.length && !request.signal.aborted; start += 4) {
        const batch = affected.slice(start, start + 4);
        const results = await Promise.all(batch.map((playlist) => playlistSyncApi.get(playlist.id, request.signal).catch(() => null)));
        if (request.signal.aborted) return;
        setLoaded((previous) => {
          const next = new Map(previous.playlists === playlists ? previous.details : emptyDetails);
          for (const [index, item] of batch.entries()) {
            const status = results[index];
            if (status) next.set(item.id, status);
            else next.delete(item.id);
          }
          return { playlists, details: next };
        });
      }
    }

    let activeLoad: Promise<void> | undefined;
    function refreshVisible() {
      if (document.visibilityState === 'hidden' || activeLoad) return;
      activeLoad = load().finally(() => { activeLoad = undefined; });
    }
    refreshVisible();
    document.addEventListener('visibilitychange', refreshVisible);
    return () => {
      request.abort();
      document.removeEventListener('visibilitychange', refreshVisible);
    };
  }, [playlists]);

  return loaded.playlists === playlists ? loaded.details : emptyDetails;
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
