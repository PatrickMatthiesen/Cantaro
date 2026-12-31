import { Link } from '@tanstack/react-router';
import {
  MusicPlatformIcon,
  MusicUiIcon,
  platformCatalog,
  syncApi,
  type MusicLibraryResponse,
  type MusicSyncJobResponse,
  type PlatformId,
  type SyncStatusResponse,
} from '@cantaro/client-shared/music';
import { GlassCard, SegmentedSwitch, StatusBadge, type SegmentedSwitchOption } from '@cantaro/client-shared/ui';
import { useEffect, useMemo, useRef, useState, type RefObject } from 'react';
import { MusicLibraryPanel } from './MusicLibraryPanel';
import { MusicPageShell } from './MusicPageShell';
import { MusicRetryTime } from './MusicRelativeTime';
import { formatRelativeTime, isPlatformId, latestTimestamp, platformName } from './musicPresentation';
import { currentPlaylistStatuses, overviewSyncHealth, playlistSyncOverview, type PlaylistOverview, type PlaylistOverviewMapping } from './playlistSyncOverview';
import {
  consumePlaylistSyncActivityFocus,
  progressFromSyncJob,
  requestPlaylistSyncDataRefresh,
  writePlaylistSyncActivityFocus,
  type PlaylistSyncProgress,
} from './playlistSyncProgress';
import { useConnectedMusicPlatforms } from './useConnectedMusicPlatforms';
import { useAddPlatformMenu, useOverviewPlaylistDetails, useOverviewSyncStatus, usePlaylistSyncJobs } from './useMusicPlatformsOverview';
import { usePlaylistRetryClock } from './usePlaylistRetryClock';

type SyncOverviewView = 'platform' | 'syncGroup';

const syncOverviewViewOptions: ReadonlyArray<SegmentedSwitchOption<SyncOverviewView>> = [
  { value: 'platform', label: 'Platform' },
  { value: 'syncGroup', label: 'Sync group' },
];

interface AddPlatformMenuProps {
  menuRef: RefObject<HTMLDivElement | null>;
  isOpen: boolean;
  platformsToAdd: typeof platformCatalog;
  onToggle: () => void;
  onSelectPlatform: (platform: (typeof platformCatalog)[number]) => void;
}

function serviceName(service: string): string {
  return platformName(service);
}

function asPlatformId(service: string): PlatformId | null {
  return isPlatformId(service) ? service : null;
}

function AddPlatformMenu({ menuRef, isOpen, platformsToAdd, onToggle, onSelectPlatform }: AddPlatformMenuProps) {
  return (
    <div ref={menuRef} className="relative">
      <button
        type="button"
        aria-expanded={isOpen}
        aria-haspopup="menu"
        onClick={onToggle}
        className="inline-flex min-h-11 items-center gap-2 border border-border-strong bg-surface px-4 text-sm font-bold text-content transition-colors hover:bg-surface-hover focus-visible:outline-2 focus-visible:outline-focus"
      >
        <MusicUiIcon name="plus" className="h-5 w-5" />
        Add platform
      </button>
      {isOpen ? (
        <div className="absolute right-0 z-20 mt-2 w-64 border border-border-strong bg-surface p-2 shadow-lg">
          {platformsToAdd.length === 0 ? (
            <p className="px-3 py-2 text-xs font-semibold text-content-muted">All platforms are already added.</p>
          ) : (
            platformsToAdd.map((platform) => (
              <button
                key={platform.id}
                type="button"
            className="flex w-full items-center gap-3 px-3 py-2 text-left text-sm font-semibold text-content transition hover:bg-surface-subtle disabled:cursor-not-allowed disabled:opacity-60"
                disabled={!platform.implemented}
                onClick={() => onSelectPlatform(platform)}
              >
                <MusicPlatformIcon platformId={platform.iconId} className="h-8 w-8 shrink-0 text-content" />
                <span className="min-w-0 flex-1">
                  <span className="block truncate">{platform.name}</span>
                  <span className="block text-xs font-semibold text-content-subtle">{platform.implemented ? 'Available' : 'Coming soon'}</span>
                </span>
              </button>
            ))
          )}
        </div>
      ) : null}
    </div>
  );
}

function MetricCard({
  icon,
  label,
  value,
  detail,
  tone = 'violet',
}: {
  icon: Parameters<typeof MusicUiIcon>[0]['name'];
  label: string;
  value: string;
  detail?: string;
  tone?: 'violet' | 'emerald' | 'amber' | 'rose';
}) {
  const toneClass = {
    violet: 'bg-surface-subtle text-personal-accent-strong',
    emerald: 'bg-success-surface text-success-content',
    amber: 'bg-warning-surface text-warning-content',
    rose: 'bg-danger-surface text-danger-content',
  }[tone];

  return (
    <div className="border-b border-border-subtle py-4">
      <div className="flex items-center gap-4">
        <span className={`flex h-11 w-11 items-center justify-center ${toneClass}`}>
          <MusicUiIcon name={icon} className="h-5 w-5" />
        </span>
        <div className="min-w-0">
          <p className="text-sm text-content-muted">{label}</p>
          <p className="mt-1 text-2xl font-black text-content">{value}</p>
          {detail ? <p className="text-xs font-semibold text-content-muted">{detail}</p> : null}
        </div>
      </div>
    </div>
  );
}

function MappingStatus({ mapping, entryCount }: { mapping: PlaylistOverviewMapping; entryCount?: number }) {
  const now = usePlaylistRetryClock(mapping.retryAt);
  const { label, retryAt, progress, lastSyncedAt } = mapping;
  const summary = [
    entryCount === undefined ? null : `${entryCount.toLocaleString()} songs`,
    label,
    label === 'Synced' && lastSyncedAt ? formatRelativeTime(lastSyncedAt) : null,
  ].filter(Boolean).join(' · ');
  return <span className="block text-xs font-semibold text-content-muted">
    <span className="block">{summary}</span>
    {progress ? <span className="block">{progress}</span> : null}
    {retryAt !== null ? <span className="block"><MusicRetryTime timestamp={retryAt} now={now} /></span> : null}
    <MappingReviewDetails mapping={mapping} />
  </span>;
}

function MappingReviewDetails({ mapping: { recordings, orderDecision, unmatched, label } }: { mapping: PlaylistOverviewMapping }) {
  const showOrder = orderDecision && !['Order needs review', 'Order choices on hold'].includes(label);
  return <>
    {recordings > 0 ? <span className="block">{recordings.toLocaleString()} recording {recordings === 1 ? 'match' : 'matches'} to review</span> : null}
    {showOrder ? <span className="block">Order decision pending</span> : null}
    {unmatched > 0 ? <span className="block">{unmatched.toLocaleString()} unmatched</span> : null}
  </>;
}

function PlaylistStatusIcon({ mapping }: { mapping: PlaylistOverviewMapping }) {
  const status = mapping.needsAttention || mapping.state === 'waiting' ? 'warning' : mapping.state;
  const appearance = {
    warning: ['warning', 'bg-warning-surface text-warning-content'],
    synced: ['squareCheck', 'bg-success-surface text-success-content'],
  } as const;
  const [icon, color] = status === 'warning' || status === 'synced' ? appearance[status] : ['clock', 'bg-surface-subtle text-content-muted'] as const;

  return (
    <span className={`flex h-8 w-8 items-center justify-center ${color}`}>
      <MusicUiIcon name={icon} className="h-4 w-4" />
    </span>
  );
}

function PlatformGroupedView({
  playlists,
  connectedPlatformIds,
}: {
  playlists: PlaylistOverview[];
  connectedPlatformIds: PlatformId[];
}) {
  const connectedPlatformIdSet = new Set(connectedPlatformIds);

  return (
    <div className="grid gap-x-8 gap-y-6 lg:grid-cols-2">
      {platformCatalog.map((platform) => {
        const mappings = playlists.flatMap((playlist) => playlist.services
          .filter((service) => service.service === platform.id)
          .map((mapping) => ({ playlist, mapping })));
        const isConnected = connectedPlatformIdSet.has(platform.id);

        return (
          <GlassCard key={platform.id} className="flex min-h-[260px] flex-col border-x-0 p-4">
            <div className="mb-4 flex items-start gap-3">
              <MusicPlatformIcon platformId={platform.iconId} className="h-12 w-12 shrink-0 text-content" />
              <div className="min-w-0 flex-1">
                <div className="flex items-center justify-between gap-2">
                  <h3 className="truncate font-black text-content">{platform.name}</h3>
                  <StatusBadge status={isConnected ? 'connected' : platform.implemented ? 'available' : 'warning'} />
                </div>
                <p className="mt-1 text-xs font-semibold text-content-muted">
                  {mappings.length.toLocaleString()} playlist {mappings.length === 1 ? 'link' : 'links'}
                </p>
              </div>
            </div>

            <div className="min-h-0 flex-1 space-y-2">
              {mappings.filter(({ mapping }, index) => index < 5 || mapping.needsAttention || mapping.state !== 'synced').map(({ playlist, mapping }) => (
                  <Link
                    key={`${playlist.id}-${mapping.servicePlaylistId}`}
                    to="/music/playlists/$playlistId"
                    params={{ playlistId: playlist.id }}
                    className="grid grid-cols-[1fr_auto] items-center gap-3 border-t border-border-subtle px-1 py-2.5 transition-colors hover:bg-surface-hover"
                  >
                    <span className="min-w-0">
                      <span className="block truncate text-sm font-black text-content">{playlist.name}</span>
                      <MappingStatus mapping={mapping} entryCount={playlist.entryCount} />
                    </span>
                    <PlaylistStatusIcon mapping={mapping} />
                  </Link>
              ))}
              {mappings.length === 0 ? (
                <div className="flex min-h-32 flex-col items-center justify-center border-y border-border-subtle px-4 text-center">
                  <MusicUiIcon name="cloudSync" className="h-8 w-8 text-content-subtle" />
                  <p className="mt-2 text-sm font-black text-content">No linked playlists</p>
                  <p className="mt-1 text-xs font-semibold text-content-muted">Create a sync to pull playlists into Cantaro.</p>
                </div>
              ) : null}
            </div>
          </GlassCard>
        );
      })}
    </div>
  );
}

function SyncGroupView({ playlists }: { playlists: PlaylistOverview[] }) {
  if (playlists.length === 0) {
    return (
      <GlassCard className="border-x-0 p-8 text-center">
        <MusicUiIcon name="repeat" className="mx-auto h-10 w-10 text-accent" />
        <h3 className="mt-3 text-xl font-black text-content">No sync groups yet</h3>
        <p className="mx-auto mt-2 max-w-xl text-sm leading-6 font-semibold text-content-muted">
          A sync group appears when Cantaro has a canonical playlist connected to at least one external platform playlist.
        </p>
      </GlassCard>
    );
  }

  return (
    <div className="grid gap-4 xl:grid-cols-2">
      {playlists.map((playlist) => {
        const lastSync = latestTimestamp(playlist.services.map((service) => service.lastSyncedAt));

        return (
          <GlassCard key={playlist.id} className="border-x-0 p-4">
            <div className="flex items-start justify-between gap-3">
              <div className="min-w-0">
                <Link to="/music/playlists/$playlistId" params={{ playlistId: playlist.id }} className="text-lg font-black text-content transition hover:text-accent-strong">
                  {playlist.name}
                </Link>
                <p className="mt-1 text-sm font-semibold text-content-muted">
                  {playlist.entryCount.toLocaleString()} songs · last sync {formatRelativeTime(lastSync)}
                </p>
              </div>
            </div>

            <div className="mt-4 grid gap-2 sm:grid-cols-2">
              {playlist.services.map((service) => {
                const platformId = asPlatformId(service.service);
                return (
                  <div key={`${playlist.id}-${service.service}-${service.servicePlaylistId}`} className="flex items-center gap-3 border-t border-border-subtle px-1 py-2.5">
                    {platformId
                      ? <MusicPlatformIcon platformId={platformId} className="h-8 w-8 shrink-0 text-content" />
                      : <MusicUiIcon name="cable" className="h-8 w-8 shrink-0 p-1.5 text-content-muted" />}
                    <span className="min-w-0 flex-1">
                      <span className="block truncate text-sm font-black text-content">{serviceName(service.service)}</span>
                      <MappingStatus mapping={service} />
                    </span>
                  </div>
                );
              })}
            </div>
          </GlassCard>
        );
      })}
    </div>
  );
}

function progressStatusClassName(phase: PlaylistSyncProgress['phase']): string {
  const statusStyles = {
    syncing: 'bg-info-surface text-info-content',
    completed: 'bg-success-surface text-success-content',
    failed: 'bg-danger-surface text-danger-content',
  };

  return statusStyles[phase];
}

function progressStatusLabel(phase: PlaylistSyncProgress['phase']): string {
  const statusLabels = {
    syncing: 'Syncing now',
    completed: 'Completed',
    failed: 'Needs review',
  };

  return statusLabels[phase];
}

function progressDetail(progress: PlaylistSyncProgress): string {
  if (progress.phase === 'failed' && progress.errorMessage) {
    return progress.errorMessage;
  }

  const processedPlaylists = progress.processedPlaylistCount ?? 0;
  const processedSongs = progress.processedSongCount ?? 0;
  return `${processedPlaylists.toLocaleString()}/${progress.playlistCount.toLocaleString()} playlists · ${processedSongs.toLocaleString()}/${progress.songCount.toLocaleString()} songs`;
}

function ProgressSpinner({ phase }: { phase: PlaylistSyncProgress['phase'] }) {
  if (phase !== 'syncing') return null;

  return (
    <span className="absolute -top-1 -right-1 flex h-4 w-4 items-center justify-center rounded-full bg-action text-action-content">
      <MusicUiIcon name="loader" className="h-3 w-3 animate-spin" />
    </span>
  );
}

function ProgressPlaylistNames({ names }: { names: string[] }) {
  if (names.length === 0) return null;

  return (
    <span className="mt-1 block truncate text-[11px] font-semibold text-content-muted">
      {names.join(', ')}
    </span>
  );
}

function ProgressCurrentSong({ progress }: { progress: PlaylistSyncProgress }) {
  if (!progress.currentSongName) {
    return <ProgressPlaylistNames names={progress.playlistNames} />;
  }

  const verb = progress.direction === 'export' ? 'Updating' : 'Matching';
  const activity = progress.currentPlaylistName
    ? `${verb} ${progress.currentSongName} · ${progress.currentPlaylistName}`
    : `${verb} ${progress.currentSongName}`;

  return (
    <span className="mt-1 block truncate text-[11px] font-semibold text-content-muted" title={activity}>
      {activity}
    </span>
  );
}

function retryFailedSyncJob(job: MusicSyncJobResponse, failedResults: MusicSyncJobResponse['results']) {
  if (job.direction === 'export') {
    return syncApi.createOutboundSyncJob({
      service: job.service as 'youtube' | 'spotify',
      cantaroPlaylistId: job.cantaroPlaylistId!,
    });
  }
  return syncApi.createSyncJob({
    service: job.service,
    servicePlaylistIds: failedResults.map((result) => result.servicePlaylistId),
  });
}

function useJobRetry(job: MusicSyncJobResponse) {
  const [isRetrying, setIsRetrying] = useState(false);
  const [retryError, setRetryError] = useState<string | null>(null);
  const failedResults = job.results.filter((result) => !result.success && result.retryable);
  const canRetry = (job.status === 'failed' || job.failureCount > 0) && failedResults.length > 0
    && (job.direction !== 'export' || Boolean(job.cantaroPlaylistId));

  async function retry() {
    if (!canRetry || isRetrying) return;
    setIsRetrying(true);
    setRetryError(null);
    try {
      const nextJob = await retryFailedSyncJob(job, failedResults);
      writePlaylistSyncActivityFocus(nextJob.id);
      requestPlaylistSyncDataRefresh();
    } catch (error) {
      setRetryError(error instanceof Error ? error.message : 'Could not retry playlist sync.');
    } finally {
      setIsRetrying(false);
    }
  }
  return { canRetry, isRetrying, retryError, retry };
}

function ProgressActivityBody({ progress, retryError }: { progress: PlaylistSyncProgress; retryError: string | null }) {
  const sourcePlatformName = serviceName(progress.sourcePlatformId);
  const activityLabel = progress.direction === 'export'
    ? `syncing to ${sourcePlatformName}`
    : `importing from ${sourcePlatformName}`;

  return (
    <span className="min-w-0">
        <span className="block truncate text-sm font-black text-content">
          {progress.playlistCount.toLocaleString()} playlist{progress.playlistCount === 1 ? '' : 's'} {activityLabel}
        </span>
        <span className={`block text-xs font-semibold text-content-muted ${progress.phase === 'failed' && progress.errorMessage ? 'whitespace-normal break-words' : 'truncate'}`}>
          {progressDetail(progress)}
        </span>
        <ProgressCurrentSong progress={progress} />
        {retryError ? <span className="mt-1 block break-words text-xs font-semibold text-danger-content" role="alert">{retryError}</span> : null}
    </span>
  );
}

function ProgressActivityActions({ phase, retryState }: { phase: PlaylistSyncProgress['phase']; retryState: ReturnType<typeof useJobRetry> }) {
  return (
    <span className="flex flex-col items-end gap-2">
      <span className={`px-3 py-1.5 text-right text-xs font-bold ${progressStatusClassName(phase)}`}>{progressStatusLabel(phase)}</span>
      {retryState.canRetry ? (
        <button type="button" onClick={() => void retryState.retry()} disabled={retryState.isRetrying} className="text-xs font-bold text-accent-strong underline-offset-2 hover:underline focus-visible:outline-2 focus-visible:outline-focus disabled:opacity-50">
          {retryState.isRetrying ? 'Queuing...' : 'Retry'}
        </button>
      ) : null}
    </span>
  );
}

function ProgressActivityRow({ job }: { job: MusicSyncJobResponse }) {
  const progress = progressFromSyncJob(job);
  const retryState = useJobRetry(job);
  return (
    <div className="grid grid-cols-[auto_1fr_auto] items-center gap-3 border-y border-info-border bg-info-surface px-3 py-3">
      <span className="relative flex h-10 w-10 shrink-0 items-center justify-center">
        <MusicPlatformIcon platformId={progress.sourcePlatformId} className="h-8 w-8 text-content" />
        <ProgressSpinner phase={progress.phase} />
      </span>
      <ProgressActivityBody progress={progress} retryError={retryState.retryError} />
      <ProgressActivityActions phase={progress.phase} retryState={retryState} />
    </div>
  );
}

function ActivityPanel({ playlists, syncJobs }: { playlists: PlaylistOverview[]; syncJobs: MusicSyncJobResponse[] }) {
  const activities = useMemo(() => playlists.flatMap((playlist) => playlist.services.map((mapping) => ({
    id: `${playlist.id}-${mapping.service}-${mapping.servicePlaylistId}`,
    playlistName: playlist.name,
    service: mapping.service,
    lastSyncedAt: mapping.lastSyncedAt,
  })))
      .filter((activity) => activity.lastSyncedAt)
      .sort((left, right) => new Date(right.lastSyncedAt ?? 0).getTime() - new Date(left.lastSyncedAt ?? 0).getTime())
      .slice(0, 5), [playlists]);

  return (
    <GlassCard className="border-x-0 p-5">
      <div className="flex items-center justify-between gap-3">
        <div>
          <h2 className="text-lg font-black text-content">Recent sync activity</h2>
        </div>
        <MusicUiIcon name="activity" className="h-5 w-5 text-accent" />
      </div>

      <div className="mt-4 space-y-2">
        {syncJobs.slice(0, 5).map((job) => <ProgressActivityRow key={job.id} job={job} />)}
        {activities.length > 0 ? activities.map((activity) => {
          const platformId = asPlatformId(activity.service);
          return (
            <div key={activity.id} className="grid grid-cols-[auto_1fr_auto] items-center gap-3 border-t border-border-subtle px-1 py-2.5">
              {platformId
                ? <MusicPlatformIcon platformId={platformId} className="h-8 w-8 shrink-0 text-content" />
                : <MusicUiIcon name="cable" className="h-8 w-8 shrink-0 p-1.5 text-content-muted" />}
              <span className="min-w-0">
                <span className="block truncate text-sm font-black text-content">{activity.playlistName}</span>
                <span className="block truncate text-xs font-semibold text-content-muted">
                  Last sync with {serviceName(activity.service)}
                </span>
              </span>
              <span className="text-right text-xs font-black text-content-muted">{formatRelativeTime(activity.lastSyncedAt)}</span>
            </div>
          );
        }) : syncJobs.length === 0 ? (
          <div className="border-y border-border-subtle py-4 text-sm font-semibold text-content-muted">No sync activity yet.</div>
        ) : null}
      </div>
    </GlassCard>
  );
}

function HealthPanel({ counts, syncStatus }: { counts: ReturnType<typeof overviewSyncHealth>['counts']; syncStatus: SyncStatusResponse | null }) {
  const rateWindow = syncStatus?.overall;
  const healthRows = [
    { label: 'Playlist links needing attention', value: counts.attention.toLocaleString() },
    { label: 'Waiting to sync', value: counts.waiting.toLocaleString() },
    { label: 'Sync in progress', value: counts.working.toLocaleString() },
    { label: 'Awaiting first sync', value: counts.firstSync.toLocaleString() },
    ...(rateWindow ? [{ label: 'Rate window remaining', value: rateWindow.remainingSongsInWindow.toLocaleString() }] : []),
  ];

  return (
    <GlassCard className="border-x-0 p-5">
      <div className="flex items-center justify-between gap-3">
        <div>
          <h2 className="text-lg font-black text-content">Sync health</h2>
        </div>
        <MusicUiIcon name="shieldCheck" className="h-5 w-5 text-content-muted" />
      </div>

      <div className="mt-4 divide-y divide-border-subtle">
        {healthRows.map((row) => (
          <div key={row.label} className="flex items-center justify-between gap-3 py-3 text-sm">
            <span className="font-semibold text-content-muted">{row.label}</span>
            <span className="font-black text-content">{row.value}</span>
          </div>
        ))}
      </div>
    </GlassCard>
  );
}

function OverviewHeader({
  platformsToAdd,
  menuRef,
  showAddPlatformMenu,
  onToggleAddPlatformMenu,
  onSelectPlatform,
}: {
  platformsToAdd: typeof platformCatalog;
  menuRef: RefObject<HTMLDivElement | null>;
  showAddPlatformMenu: boolean;
  onToggleAddPlatformMenu: () => void;
  onSelectPlatform: (platform: (typeof platformCatalog)[number]) => void;
}) {
  return (
    <header className="flex flex-wrap items-end justify-between gap-5 border-b border-border-subtle pb-7">
      <div>
        <h1 className="text-3xl font-black tracking-[-0.03em] text-content sm:text-4xl">Playlist sync</h1>
        <p className="mt-2 max-w-3xl text-sm leading-6 font-semibold text-content-muted">
          Cantaro keeps the canonical playlist copy here, then tracks which connected platforms have a mapped version.
        </p>
      </div>
      <div className="flex flex-wrap items-center gap-3">
        <Link
          to="/music/platforms/sync"
          className="inline-flex min-h-11 items-center gap-2 bg-personal-accent px-4 text-sm font-bold text-personal-accent-content transition-colors hover:bg-personal-accent-hover focus-visible:outline-2 focus-visible:outline-focus"
        >
          <MusicUiIcon name="refresh" className="h-5 w-5" />
          Add playlist sync
        </Link>
        <AddPlatformMenu
          menuRef={menuRef}
          isOpen={showAddPlatformMenu}
          platformsToAdd={platformsToAdd}
          onToggle={onToggleAddPlatformMenu}
          onSelectPlatform={onSelectPlatform}
        />
      </div>
    </header>
  );
}

function OverviewMetrics({
  isCheckingConnectedAccounts,
  connectedPlatformCount,
  syncedPlaylistCount,
  totalPlaylistCount,
  healthValue,
  healthTone,
  statusMessage,
  lastSync,
}: {
  isCheckingConnectedAccounts: boolean;
  connectedPlatformCount: number;
  syncedPlaylistCount: number;
  totalPlaylistCount: number;
  healthValue: string;
  healthTone: 'emerald' | 'amber' | 'violet';
  statusMessage?: string;
  lastSync: string | null;
}) {
  return (
    <section className="grid grid-cols-2 gap-x-6 md:grid-cols-4">
      <MetricCard icon="cable" label="Connected platforms" value={isCheckingConnectedAccounts ? '...' : connectedPlatformCount.toString()} detail={`${platformCatalog.length} platforms configured`} />
      <MetricCard icon="listMusic" label="Linked playlists" value={syncedPlaylistCount.toString()} detail={`${totalPlaylistCount.toLocaleString()} total Cantaro playlists`} />
      <MetricCard icon="shieldCheck" label="Sync health" value={healthValue} detail={statusMessage} tone={healthTone} />
      <MetricCard icon="clock" label="Last sync" value={formatRelativeTime(lastSync)} detail="Across all mapped playlists" />
    </section>
  );
}

function MusicPlatformsOverview({ library }: { library: MusicLibraryResponse }) {
  const [view, setView] = useState<SyncOverviewView>('platform');
  const activitySectionRef = useRef<HTMLElement | null>(null);
  const syncStatus = useOverviewSyncStatus();
  const latestStatuses = useMemo(() => currentPlaylistStatuses(library.playlists, syncStatus?.playlists), [library.playlists, syncStatus]);
  const details = useOverviewPlaylistDetails(latestStatuses);
  const syncJobs = usePlaylistSyncJobs();
  const {
    addPlatformMenuRef,
    showAddPlatformMenu,
    handleSelectPlatform,
    toggleAddPlatformMenu,
  } = useAddPlatformMenu();
  const { connectedPlatformIds, isCheckingConnectedAccounts } = useConnectedMusicPlatforms();
  const connectedPlatformIdSet = new Set(connectedPlatformIds);
  const connectedPlatforms = platformCatalog.filter((platform) => connectedPlatformIdSet.has(platform.id));
  const platformsToAdd = platformCatalog.filter((platform) => !connectedPlatformIdSet.has(platform.id));
  const playlists = useMemo(() => playlistSyncOverview(latestStatuses, details), [latestStatuses, details]);
  const mappings = playlists.flatMap((playlist) => playlist.services);
  const lastSync = latestTimestamp(mappings.map((mapping) => mapping.lastSyncedAt));
  const { counts, healthValue, healthTone } = overviewSyncHealth(mappings, syncStatus?.overall.canSyncNow);

  useEffect(() => {
    if (syncJobs.length === 0 || !consumePlaylistSyncActivityFocus(new Set(syncJobs.map((job) => job.id)))) return;

    window.setTimeout(() => {
      activitySectionRef.current?.scrollIntoView({ behavior: 'smooth', block: 'start' });
    }, 120);
  }, [syncJobs]);

  return (
    <MusicPageShell library={library}>
      <div className="space-y-7">
        <OverviewHeader
          platformsToAdd={platformsToAdd}
          menuRef={addPlatformMenuRef}
          showAddPlatformMenu={showAddPlatformMenu}
          onToggleAddPlatformMenu={toggleAddPlatformMenu}
          onSelectPlatform={handleSelectPlatform}
        />

        <OverviewMetrics
          isCheckingConnectedAccounts={isCheckingConnectedAccounts}
          connectedPlatformCount={connectedPlatforms.length}
          syncedPlaylistCount={playlists.length}
          totalPlaylistCount={library.summary.playlistCount}
          healthValue={healthValue}
          healthTone={healthTone}
          statusMessage={syncStatus?.overall.canSyncNow === false ? syncStatus.overall.message : undefined}
          lastSync={lastSync}
        />

        <section className="flex flex-wrap items-center justify-between gap-3">
          <div>
            <h2 className="text-xl font-black text-content">Linked playlists</h2>
          </div>
          <SegmentedSwitch
            label="View by"
            value={view}
            options={syncOverviewViewOptions}
            onChange={setView}
          />
        </section>

        {view === 'platform' ? (
          <PlatformGroupedView playlists={playlists} connectedPlatformIds={connectedPlatformIds} />
        ) : (
          <SyncGroupView playlists={playlists} />
        )}

        <section ref={activitySectionRef} className="grid scroll-mt-28 gap-5 xl:grid-cols-[minmax(0,1fr)_460px]">
          <ActivityPanel playlists={playlists} syncJobs={syncJobs} />
          <HealthPanel counts={counts} syncStatus={syncStatus} />
        </section>
      </div>
    </MusicPageShell>
  );
}

export function MusicPlatformsPage() {
  return (
    <MusicLibraryPanel>
      {(library) => <MusicPlatformsOverview library={library} />}
    </MusicLibraryPanel>
  );
}
