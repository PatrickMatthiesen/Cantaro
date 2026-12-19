import { Link, useNavigate } from '@tanstack/react-router';
import {
  MusicPlatformIcon,
  MusicUiIcon,
  platformCatalog,
  platformManager,
  syncApi,
  type PlatformId,
  type PlatformPlaylist,
  type SyncStatusResponse,
} from '@cantaro/client-shared/music';
import { GlassCard, StatusBadge } from '@cantaro/client-shared/ui';
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { MusicPageShell } from './MusicPageShell';
import { writePlaylistSyncActivityFocus } from './playlistSyncProgress';
import { useConnectedMusicPlatforms } from './useConnectedMusicPlatforms';

const platformById = new Map(platformCatalog.map((platform) => [platform.id, platform]));

function getSyncErrorMessage(error: unknown, fallback: string): string {
  return error instanceof Error ? error.message : fallback;
}

function playlistArtwork(playlist: PlatformPlaylist): string | null {
  return playlist.thumbnailUrl || null;
}

function toggleSetValue(previous: Set<string>, value: string): Set<string> {
  const next = new Set(previous);
  if (next.has(value)) {
    next.delete(value);
  } else {
    next.add(value);
  }

  return next;
}

function syncUnavailableMessage(status: SyncStatusResponse | null): string {
  return status?.overall.message ?? 'Cantaro could not confirm that playlist sync can run right now. Please try again.';
}

function selectSourcePlatform(
  requestedPlatformId: PlatformId | null | undefined,
  connectedPlatformIds: PlatformId[],
  fallbackPlatformId: PlatformId,
): PlatformId {
  if (requestedPlatformId && connectedPlatformIds.includes(requestedPlatformId)) {
    return requestedPlatformId;
  }

  return fallbackPlatformId;
}

function SourcePlatformSelector({
  sourcePlatformId,
  connectedPlatformIds,
  selectedPlaylists,
  disabled,
  onChange,
}: {
  sourcePlatformId: PlatformId;
  connectedPlatformIds: PlatformId[];
  selectedPlaylists: PlatformPlaylist[];
  disabled: boolean;
  onChange: (platformId: PlatformId) => void;
}) {
  const connectedSourcePlatforms = platformCatalog.filter((platform) => platform.implemented && connectedPlatformIds.includes(platform.id));

  return (
    <GlassCard className="p-4">
      <div className="grid gap-4 xl:grid-cols-[minmax(0,1fr)_340px]">
        <div>
          <p className="text-xs font-black tracking-[0.18em] text-content-muted uppercase">Source platform</p>
          <div className="mt-3 grid gap-2 sm:grid-cols-2 2xl:grid-cols-4">
            {connectedSourcePlatforms.map((platform) => {
              const isSelected = sourcePlatformId === platform.id;
              return (
                <button
                  key={platform.id}
                  type="button"
                  disabled={disabled}
                  className={`flex items-center gap-3 border px-3 py-3 text-left transition ${
                    isSelected ? 'border-personal-accent bg-surface' : 'border-border-subtle bg-surface/55 hover:bg-surface-hover'
                  } border-x-0 rounded-none`}
                  onClick={() => onChange(platform.id)}
                >
                  <MusicPlatformIcon platformId={platform.iconId} className="h-10 w-10 shrink-0 text-content" />
                  <span className="min-w-0 flex-1">
                    <span className="block truncate text-sm font-black text-content">{platform.name}</span>
                    <span className="block text-xs font-semibold text-success-content">Connected</span>
                  </span>
                  {isSelected ? <MusicUiIcon name="squareCheck" className="h-5 w-5 text-personal-accent-strong" /> : null}
                </button>
              );
            })}
          </div>
        </div>
        <div className="border-t border-border-subtle pt-4 xl:border-t-0 xl:border-l xl:pt-0 xl:pl-4">
          <SyncSetupMetrics selectedPlaylists={selectedPlaylists} />
        </div>
      </div>
      {connectedSourcePlatforms.length === 0 ? (
        <div className="mt-3 border-y border-border-subtle p-4 text-sm font-semibold text-content-muted">
          Connect YouTube or Spotify to import playlists.
        </div>
      ) : null}
    </GlassCard>
  );
}

function SyncSetupMetric({
  icon,
  value,
  label,
}: {
  icon: 'refresh' | 'music';
  value: string;
  label: string;
}) {
  return (
    <div className="flex min-w-0 items-center gap-2 border-l border-border-subtle px-3 py-2.5 first:border-0">
      <MusicUiIcon name={icon} className="h-4 w-4 shrink-0 text-personal-accent-strong" />
      <div className="min-w-0">
        <p className="truncate text-sm font-black text-content">{value}</p>
        <p className="truncate text-[11px] font-semibold text-content-muted">{label}</p>
      </div>
    </div>
  );
}

function SyncSetupMetrics({ selectedPlaylists }: { selectedPlaylists: PlatformPlaylist[] }) {
  const totalSongs = selectedPlaylists.reduce((sum, playlist) => sum + playlist.itemCount, 0);

  return (
    <div>
      <p className="text-xs font-black tracking-[0.18em] text-content-muted uppercase">Import summary</p>
      <div className="mt-3 grid grid-cols-2 gap-2">
        <SyncSetupMetric icon="refresh" value={selectedPlaylists.length.toLocaleString()} label="Source playlists" />
        <SyncSetupMetric icon="music" value={totalSongs.toLocaleString()} label="Total songs" />
      </div>
    </div>
  );
}

function PlaylistPickerHeader({
  sourcePlatformId,
  playlists,
  selectedPlaylistIds,
  isLoading,
  onSelectAll,
}: {
  sourcePlatformId: PlatformId;
  playlists: PlatformPlaylist[];
  selectedPlaylistIds: Set<string>;
  isLoading: boolean;
  onSelectAll: () => void;
}) {
  const hasSelectedEveryPlaylist = playlists.length > 0 && selectedPlaylistIds.size === playlists.length;

  return (
    <div className="flex items-start justify-between gap-2">
      <div className="min-w-0 flex-1">
        <h2 className="text-lg font-black text-content">Source playlists</h2>
        <p className="mt-1 text-sm font-semibold text-content-muted">Choose playlists to import from {platformById.get(sourcePlatformId)?.name}.</p>
      </div>
      <button
        type="button"
        className="min-h-10 shrink-0 border border-border-strong bg-surface px-4 text-sm font-black whitespace-nowrap text-content transition hover:bg-surface-hover hover:text-personal-accent-strong disabled:cursor-not-allowed disabled:text-content-subtle"
        disabled={isLoading || playlists.length === 0}
        onClick={onSelectAll}
      >
        {hasSelectedEveryPlaylist ? 'Clear' : 'Select all'}
      </button>
    </div>
  );
}

function LoadingPlaylistsState() {
  return (
    <div className="flex min-h-56 items-center justify-center border-y border-border-subtle">
      <div className="flex items-center gap-2 text-sm font-semibold text-content-muted">
        <MusicUiIcon name="loader" className="h-4 w-4 animate-spin" />
        Loading playlists
      </div>
    </div>
  );
}

function EmptyPlaylistsState() {
  return (
    <div className="flex min-h-56 flex-col items-center justify-center border-y border-border-subtle text-center">
      <MusicUiIcon name="listMusic" className="h-9 w-9 text-content-subtle" />
      <p className="mt-2 text-sm font-black text-content">No playlists found</p>
      <p className="mt-1 text-xs font-semibold text-content-muted">Refresh the platform connection and try again.</p>
    </div>
  );
}

function PlaylistArtworkThumbnail({ playlist, sourcePlatformId }: { playlist: PlatformPlaylist; sourcePlatformId: PlatformId }) {
  const artwork = playlistArtwork(playlist);

  if (artwork) {
    return <img src={artwork} alt="" className="h-11 w-11 object-cover" />;
  }

  return (
    <span className="flex h-11 w-11 items-center justify-center">
      <MusicPlatformIcon platformId={sourcePlatformId} className="h-9 w-9 text-content" />
    </span>
  );
}

function PlaylistPickerRow({
  playlist,
  sourcePlatformId,
  isSelected,
  onTogglePlaylist,
}: {
  playlist: PlatformPlaylist;
  sourcePlatformId: PlatformId;
  isSelected: boolean;
  onTogglePlaylist: (playlistId: string) => void;
}) {
  return (
    <button
      type="button"
      className={`grid w-full grid-cols-[auto_44px_1fr] items-center gap-3 border-x-0 border px-3 py-2.5 text-left transition ${
        isSelected ? 'border-personal-accent bg-surface' : 'border-border-subtle bg-surface-translucent hover:bg-surface-hover'
      }`}
      onClick={() => onTogglePlaylist(playlist.id)}
    >
      <span className={`flex h-5 w-5 items-center justify-center border ${isSelected ? 'border-personal-accent bg-personal-accent text-personal-accent-content' : 'border-border-strong bg-surface text-transparent'}`}>
        <MusicUiIcon name="squareCheck" className="h-3.5 w-3.5" />
      </span>
      <PlaylistArtworkThumbnail playlist={playlist} sourcePlatformId={sourcePlatformId} />
      <span className="min-w-0">
        <span className="block truncate text-sm font-black text-content">{playlist.title}</span>
        <span className="block text-xs font-semibold text-content-muted">{playlist.itemCount.toLocaleString()} songs</span>
      </span>
    </button>
  );
}

function PlaylistPicker({
  sourcePlatformId,
  playlists,
  selectedPlaylistIds,
  isLoading,
  onTogglePlaylist,
  onSelectAll,
}: {
  sourcePlatformId: PlatformId;
  playlists: PlatformPlaylist[];
  selectedPlaylistIds: Set<string>;
  isLoading: boolean;
  onTogglePlaylist: (playlistId: string) => void;
  onSelectAll: () => void;
}) {
  return (
    <GlassCard className="p-4">
      <PlaylistPickerHeader
        sourcePlatformId={sourcePlatformId}
        playlists={playlists}
        selectedPlaylistIds={selectedPlaylistIds}
        isLoading={isLoading}
        onSelectAll={onSelectAll}
      />

      <div className="mt-4 max-h-[560px] space-y-2 overflow-y-auto pr-1">
        {isLoading ? (
          <LoadingPlaylistsState />
        ) : playlists.length > 0 ? playlists.map((playlist) => {
          const isSelected = selectedPlaylistIds.has(playlist.id);

          return (
            <PlaylistPickerRow
              key={playlist.id}
              playlist={playlist}
              sourcePlatformId={sourcePlatformId}
              isSelected={isSelected}
              onTogglePlaylist={onTogglePlaylist}
            />
          );
        }) : (
          <EmptyPlaylistsState />
        )}
      </div>
    </GlassCard>
  );
}

function PreviewPlaylistList({ selectedPlaylists }: { selectedPlaylists: PlatformPlaylist[] }) {
  if (selectedPlaylists.length === 0) {
    return <div className="border-y border-border-subtle p-4 text-sm font-semibold text-content-muted">Pick at least one playlist to preview the import.</div>;
  }

  return (
    <>
      {selectedPlaylists.slice(0, 4).map((playlist) => (
        <div key={playlist.id} className="flex items-center justify-between gap-3 border-t border-border-subtle px-3 py-2 first:border-0">
          <span className="min-w-0">
            <span className="block truncate text-sm font-black text-content">{playlist.title}</span>
            <span className="block text-xs font-semibold text-content-muted">{playlist.itemCount.toLocaleString()} songs</span>
          </span>
          <span className="text-xs font-black text-success-content">Import</span>
        </div>
      ))}
      {selectedPlaylists.length > 4 ? (
        <p className="text-center text-xs font-black text-personal-accent-strong">+ {selectedPlaylists.length - 4} more playlists</p>
      ) : null}
    </>
  );
}

function SyncPreview({
  sourcePlatformId,
  selectedPlaylists,
  syncStatus,
}: {
  sourcePlatformId: PlatformId;
  selectedPlaylists: PlatformPlaylist[];
  syncStatus: SyncStatusResponse | null;
}) {
  const totalSongs = selectedPlaylists.reduce((sum, playlist) => sum + playlist.itemCount, 0);

  return (
    <GlassCard className="p-4">
      <div className="flex items-center justify-between gap-3">
        <div>
          <h2 className="text-lg font-black text-content">Import preview</h2>
        </div>
        <MusicUiIcon name="cloudSync" className="h-5 w-5 text-personal-accent-strong" />
      </div>

      <div className="mt-4 border-y border-border-subtle p-4">
        <div className="flex items-center gap-3">
          <MusicPlatformIcon platformId={sourcePlatformId} className="h-10 w-10 shrink-0 text-content" />
          <div className="min-w-0 flex-1">
            <p className="text-sm font-black text-content">{platformById.get(sourcePlatformId)?.name} -&gt; Cantaro</p>
            <p className="text-xs font-semibold text-content-muted">{selectedPlaylists.length.toLocaleString()} playlists · {totalSongs.toLocaleString()} songs selected</p>
          </div>
        </div>

      </div>

      <div className="mt-4 grid gap-2">
        <PreviewPlaylistList selectedPlaylists={selectedPlaylists} />
      </div>

      {syncStatus?.overall.message ? (
        <div className="mt-4 border-y border-warning-border bg-warning-surface px-4 py-3 text-sm font-semibold text-warning-content">{syncStatus.overall.message}</div>
      ) : null}
    </GlassCard>
  );
}

function useSourcePlatformSelection(
  initialSourcePlatformId: PlatformId | undefined,
  connectedPlatformIds: PlatformId[],
  isCheckingConnectedAccounts: boolean,
) {
  const firstConnectedSource = platformCatalog.find((platform) => platform.implemented && connectedPlatformIds.includes(platform.id))?.id ?? 'youtube';
  const preferredSource = selectSourcePlatform(initialSourcePlatformId, connectedPlatformIds, firstConnectedSource);
  const [selectedPlatformId, setSelectedPlatformId] = useState<PlatformId | null>(null);

  const sourcePlatformId = selectSourcePlatform(selectedPlatformId, connectedPlatformIds, preferredSource);
  const activeConnectedSource = !isCheckingConnectedAccounts && connectedPlatformIds.includes(sourcePlatformId)
    ? sourcePlatformId
    : null;

  return {
    activeConnectedSource,
    sourcePlatformId,
    setSourcePlatformId: setSelectedPlatformId,
  };
}

function useSyncSetupData(
  sourcePlatformId: PlatformId | null,
  isCheckingConnectedAccounts: boolean,
) {
  const [playlists, setPlaylists] = useState<PlatformPlaylist[]>([]);
  const [selectedPlaylistIds, setSelectedPlaylistIds] = useState<Set<string>>(new Set());
  const [syncStatus, setSyncStatus] = useState<SyncStatusResponse | null>(null);
  const [isLoadingPlaylists, setIsLoadingPlaylists] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [loadedSource, setLoadedSource] = useState<PlatformId | null>(null);

  useEffect(() => {
    if (isCheckingConnectedAccounts) {
      setIsLoadingPlaylists(true);
      return;
    }

    if (!sourcePlatformId) {
      setPlaylists([]);
      setSelectedPlaylistIds(new Set());
      setSyncStatus(null);
      setError(null);
      setLoadedSource(null);
      setIsLoadingPlaylists(false);
      return;
    }

    const controller = new AbortController();
    const targetPlatformId = sourcePlatformId;

    async function loadSetupData() {
      setIsLoadingPlaylists(true);
      setError(null);
      setSelectedPlaylistIds(new Set());

      try {
        const [status, platformPlaylists] = await Promise.all([
          syncApi.getSyncStatus(targetPlatformId, controller.signal),
          platformManager.playlists(targetPlatformId, controller.signal),
        ]);

        if (controller.signal.aborted) return;
        setSyncStatus(status);
        const outboundPlaylistIds = new Set(status?.playlists.filter((playlist) => playlist.syncMode === 'from_cantaro').map((playlist) => playlist.servicePlaylistId));
        setPlaylists(platformPlaylists.filter((playlist) => !outboundPlaylistIds.has(playlist.id)));
      } catch (loadError) {
        if (controller.signal.aborted) return;
        setPlaylists([]);
        setError(getSyncErrorMessage(loadError, 'Failed to load playlists'));
      } finally {
        if (!controller.signal.aborted) {
          setLoadedSource(targetPlatformId);
          setIsLoadingPlaylists(false);
        }
      }
    }

    void loadSetupData();

    return () => {
      controller.abort();
    };
  }, [isCheckingConnectedAccounts, sourcePlatformId]);

  const isCurrentSource = loadedSource === sourcePlatformId;
  return {
    playlists: isCurrentSource ? playlists : [],
    selectedPlaylistIds,
    syncStatus: isCurrentSource ? syncStatus : null,
    isLoadingPlaylists: isLoadingPlaylists || !isCurrentSource,
    error: isCurrentSource ? error : null,
    setError,
    setSelectedPlaylistIds,
    setSyncStatus,
  };
}

async function submitSyncSetup(
  platformId: PlatformId,
  playlistIds: Set<string>,
  signal: AbortSignal,
  publishStatus: (status: SyncStatusResponse | null) => void,
  onStarted: (jobId: string) => void,
): Promise<string | null> {
  const status = await syncApi.getSyncStatus(platformId, signal).catch(() => null);
  signal.throwIfAborted();
  publishStatus(status);
  if (!status?.overall.canSyncNow) return syncUnavailableMessage(status);

  const job = await syncApi.createSyncJob({
    service: platformId,
    servicePlaylistIds: Array.from(playlistIds),
  });
  signal.throwIfAborted();
  onStarted(job.id);
  return null;
}

function useSyncJob({
  selectedPlaylistIds,
  sourcePlatformId,
  setError,
  setIsSyncing,
  setSyncStatus,
}: {
  selectedPlaylistIds: Set<string>;
  sourcePlatformId: PlatformId;
  setError: (message: string | null) => void;
  setIsSyncing: (isSyncing: boolean) => void;
  setSyncStatus: (status: SyncStatusResponse | null) => void;
}) {
  const navigate = useNavigate();
  const activeRequest = useRef<AbortController | null>(null);

  useEffect(() => () => {
    activeRequest.current?.abort();
  }, []);

  return useCallback(async () => {
    if (selectedPlaylistIds.size === 0 || activeRequest.current) return;
    const request = new AbortController();
    activeRequest.current = request;

    setIsSyncing(true);
    setError(null);

    const failure = await submitSyncSetup(sourcePlatformId, selectedPlaylistIds, request.signal, setSyncStatus, (jobId) => {
      writePlaylistSyncActivityFocus(jobId);
      void navigate({ to: '/music/platforms' });
    }).catch((error: unknown) => getSyncErrorMessage(error, 'Failed to import playlists'));
    activeRequest.current = null;
    if (!request.signal.aborted) {
      setError(failure);
      setIsSyncing(false);
    }
  }, [navigate, selectedPlaylistIds, setError, setIsSyncing, setSyncStatus, sourcePlatformId]);
}

function useSyncSetupController(initialSourcePlatformId?: PlatformId) {
  const { connectedPlatformIds, isCheckingConnectedAccounts } = useConnectedMusicPlatforms();
  const sourceSelection = useSourcePlatformSelection(initialSourcePlatformId, connectedPlatformIds, isCheckingConnectedAccounts);
  const setupData = useSyncSetupData(sourceSelection.activeConnectedSource, isCheckingConnectedAccounts);
  const [isSyncing, setIsSyncing] = useState(false);
  const selectedPlaylists = useMemo(
    () => setupData.playlists.filter((playlist) => setupData.selectedPlaylistIds.has(playlist.id)),
    [setupData.playlists, setupData.selectedPlaylistIds],
  );
  const canSync = !!sourceSelection.activeConnectedSource && !setupData.isLoadingPlaylists
    && setupData.selectedPlaylistIds.size > 0 && !isSyncing && Boolean(setupData.syncStatus?.overall.canSyncNow);
  const handleSelectAll = useCallback(() => {
    setupData.setSelectedPlaylistIds((previous) => previous.size === setupData.playlists.length ? new Set() : new Set(setupData.playlists.map((playlist) => playlist.id)));
  }, [setupData]);
  const handleSync = useSyncJob({
    selectedPlaylistIds: setupData.selectedPlaylistIds,
    sourcePlatformId: sourceSelection.sourcePlatformId,
    setError: setupData.setError,
    setIsSyncing,
    setSyncStatus: setupData.setSyncStatus,
  });

  return {
    connectedPlatformIds,
    isCheckingConnectedAccounts,
    ...sourceSelection,
    ...setupData,
    selectedPlaylists,
    isSyncing,
    canSync,
    handleSelectAll,
    handleSync,
  };
}

type SyncSetupController = ReturnType<typeof useSyncSetupController>;

function SyncSetupHeader({
  canSync,
  isSyncing,
  onSync,
}: {
  canSync: boolean;
  isSyncing: boolean;
  onSync: () => void;
}) {
  return (
    <header className="flex flex-wrap items-start justify-between gap-4">
      <div>
        <Link to="/music/platforms" className="inline-flex min-h-10 items-center gap-2 text-sm font-black text-content-muted transition hover:text-personal-accent-strong">
          <MusicUiIcon name="arrowRight" className="h-5 w-5 rotate-180" />
          Back to sync overview
        </Link>
        <h1 className="mt-3 text-4xl font-black text-content">Import playlists</h1>
      </div>
      <div className="flex flex-wrap items-center gap-3">
        <button
          type="button"
          disabled={!canSync}
          onClick={onSync}
          className="inline-flex h-12 items-center gap-2 bg-personal-accent px-5 text-sm font-black text-personal-accent-content transition hover:bg-personal-accent-hover disabled:cursor-not-allowed disabled:bg-surface-subtle disabled:text-content-muted"
        >
          <MusicUiIcon name={isSyncing ? 'loader' : 'refresh'} className={`h-5 w-5 ${isSyncing ? 'animate-spin' : ''}`} />
          {isSyncing ? 'Queuing import' : 'Import playlists'}
        </button>
      </div>
    </header>
  );
}

function SyncSetupGrid({ controller }: { controller: SyncSetupController }) {
  return (
    <div className="grid gap-5 xl:grid-cols-2">
      <PlaylistPicker
        sourcePlatformId={controller.sourcePlatformId}
        playlists={controller.playlists}
        selectedPlaylistIds={controller.selectedPlaylistIds}
        isLoading={controller.isLoadingPlaylists}
        onTogglePlaylist={(playlistId) => controller.setSelectedPlaylistIds((previous) => toggleSetValue(previous, playlistId))}
        onSelectAll={controller.handleSelectAll}
      />
      <SyncPreview
        sourcePlatformId={controller.sourcePlatformId}
        selectedPlaylists={controller.selectedPlaylists}
        syncStatus={controller.syncStatus}
      />
    </div>
  );
}

function ConnectFirstNotice({
  connectedPlatformIds,
  isCheckingConnectedAccounts,
}: {
  connectedPlatformIds: PlatformId[];
  isCheckingConnectedAccounts: boolean;
}) {
  if (isCheckingConnectedAccounts || connectedPlatformIds.length > 0) return null;

  return (
    <GlassCard className="p-5">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h2 className="text-lg font-black text-content">Connect a platform first</h2>
          <p className="mt-1 text-sm font-semibold text-content-muted">Playlist sync needs at least one connected source service.</p>
        </div>
        <StatusBadge status="warning" />
      </div>
    </GlassCard>
  );
}

function SyncSetupSurface({ controller }: { controller: SyncSetupController }) {
  return (
    <MusicPageShell>
      <div className="space-y-6">
        <SyncSetupHeader canSync={controller.canSync} isSyncing={controller.isSyncing} onSync={() => void controller.handleSync()} />
        <SourcePlatformSelector
          sourcePlatformId={controller.sourcePlatformId}
          connectedPlatformIds={controller.connectedPlatformIds}
          selectedPlaylists={controller.selectedPlaylists}
          disabled={controller.isSyncing}
          onChange={controller.setSourcePlatformId}
        />
        {controller.error ? (
          <GlassCard className="border-rose-200 bg-rose-50 p-4 text-sm font-semibold text-rose-700">
            {controller.error}
          </GlassCard>
        ) : null}
        <SyncSetupGrid controller={controller} />
        <ConnectFirstNotice connectedPlatformIds={controller.connectedPlatformIds} isCheckingConnectedAccounts={controller.isCheckingConnectedAccounts} />
      </div>
    </MusicPageShell>
  );
}

export function MusicPlaylistSyncSetupPage({ initialSourcePlatformId }: { initialSourcePlatformId?: PlatformId }) {
  const controller = useSyncSetupController(initialSourcePlatformId);

  return <SyncSetupSurface controller={controller} />;
}
