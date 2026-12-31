import type { MusicLibraryPlaylist, PlaylistSyncDetails, PlaylistSyncInfo, PlaylistSyncLink } from '@cantaro/client-shared/music';
import {
  hasPlaylistOrderDecision, pendingPlaylistRecordingCount, playlistLinkMatchingProgress,
  playlistLinkMatchResult, playlistLinkNeedsReconnect, playlistLinkResultLabel, playlistLinkRetryAt, playlistLinkSyncActivity,
} from './playlistLinkResultLabel';

const waitingIssues = new Set(['linked_read_incomplete', 'verification_pending']);
const statesByStatus = new Map<string, 'waiting' | 'working' | 'synced' | 'firstSync'>([
  ['rate_limited', 'waiting'], ['quota_limited', 'waiting'],
  ['creating', 'working'], ['initializing', 'working'], ['pending', 'working'], ['running', 'working'],
  ['success', 'synced'], ['awaiting_first_sync', 'firstSync'], ['', 'firstSync'],
] as const);

type PlaylistService = MusicLibraryPlaylist['services'][number];

export function playlistOverviewLinkKey(playlistId: string, link: Pick<PlaylistService, 'service' | 'servicePlaylistId'>) {
  return JSON.stringify([playlistId, link.service, link.servicePlaylistId]);
}

export function currentPlaylistStatuses(playlists: MusicLibraryPlaylist[], statuses: PlaylistSyncInfo[] | undefined) {
  if (!statuses?.length) return playlists;
  const byLink = new Map(statuses.map((status) => [playlistOverviewLinkKey(status.playlistId, status), status]));
  const updated = playlists.map((playlist) => {
    const services = playlist.services.map((service) => {
      const current = byLink.get(playlistOverviewLinkKey(playlist.id, service));
      if (!current) return service;
      const lastSyncedAt = current.lastSyncedAt ?? undefined;
      const lastSyncStatus = current.lastSyncStatus ?? undefined;
      return service.lastSyncedAt === lastSyncedAt && service.lastSyncStatus === lastSyncStatus
        ? service : { ...service, lastSyncedAt, lastSyncStatus };
    });
    return services.some((service, index) => service !== playlist.services[index]) ? { ...playlist, services } : playlist;
  });
  return updated.some((playlist, index) => playlist !== playlists[index]) ? updated : playlists;
}

function mappingState(link: Parameters<typeof playlistLinkResultLabel>[0], retryAt: number | null) {
  if (playlistLinkNeedsReconnect(link)) return 'attention';
  if (retryAt !== null || playlistLinkSyncActivity(link) === 'waiting' || waitingIssues.has(link.issueCode ?? '')) return 'waiting';
  const state = statesByStatus.get(link.lastSyncStatus ?? '') ?? 'attention';
  return link.state === 'active' || state === 'working' || state === 'waiting' ? state : 'attention';
}

function overviewMapping(service: PlaylistService, detail: PlaylistSyncLink | undefined) {
  const link = detail ?? {
    service: service.service, state: 'active', lastSyncStatus: service.lastSyncStatus ?? null,
    lastSyncedAt: service.lastSyncedAt ?? null, nextAttemptAt: null, unresolvedCount: 0,
    matchingProcessedCount: 0, matchingTotalCount: 0, heldSongs: null,
  };
  const retryAt = playlistLinkRetryAt(link);
  const label = playlistLinkResultLabel(link);
  const state = label === null ? 'synced' : mappingState(link, retryAt);
  const recordings = pendingPlaylistRecordingCount(link);
  const orderDecision = hasPlaylistOrderDecision(link);
  const unmatched = playlistLinkMatchResult(link) === 'count' ? link.unresolvedCount : 0;
  return {
    service: service.service,
    servicePlaylistId: service.servicePlaylistId,
    lastSyncedAt: link.lastSyncedAt,
    label: label ?? 'Recording choices saved',
    state,
    retryAt,
    progress: playlistLinkMatchingProgress(link),
    recordings,
    orderDecision,
    unmatched,
    needsAttention: [state === 'attention', recordings, orderDecision, unmatched].some(Boolean),
  };
}

export type PlaylistOverviewMapping = ReturnType<typeof overviewMapping>;

function matchingDetailLink(service: PlaylistService, details: PlaylistSyncDetails | undefined) {
  return details?.links.find((link) => link.service === service.service && link.servicePlaylistId === service.servicePlaylistId);
}

export function overviewDetailEntryCount(playlist: MusicLibraryPlaylist, details: PlaylistSyncDetails | undefined) {
  if (details?.playlistId !== playlist.id) return undefined;
  for (const service of playlist.services) {
    const count = matchingDetailLink(service, details)?.totalCount;
    if (count != null) return count;
  }
}

export function playlistSyncOverview(playlists: MusicLibraryPlaylist[], details: ReadonlyMap<string, PlaylistSyncDetails>) {
  return playlists.filter((playlist) => playlist.services.length > 0).map((playlist) => {
    const detail = details.get(playlist.id);
    return {
      id: playlist.id,
      name: playlist.name,
      entryCount: overviewDetailEntryCount(playlist, detail) ?? playlist.entryCount,
      services: playlist.services.map((service) => overviewMapping(service, matchingDetailLink(service, detail))),
    };
  });
}

export type PlaylistOverview = ReturnType<typeof playlistSyncOverview>[number];

export function overviewSyncHealth(mappings: PlaylistOverviewMapping[], canSyncNow: boolean | undefined) {
  const counts = {
    attention: mappings.filter((mapping) => mapping.needsAttention).length,
    waiting: mappings.filter((mapping) => mapping.state === 'waiting').length,
    working: mappings.filter((mapping) => mapping.state === 'working').length,
    firstSync: mappings.filter((mapping) => mapping.state === 'firstSync').length,
  };
  const states = [
    { applies: counts.attention, healthValue: 'Needs attention', healthTone: 'amber' },
    { applies: counts.waiting || canSyncNow === false && mappings.length, healthValue: 'Waiting to sync', healthTone: 'amber' },
    { applies: counts.working, healthValue: 'Sync in progress', healthTone: 'violet' },
    { applies: counts.firstSync, healthValue: 'First sync pending', healthTone: 'violet' },
    { applies: mappings.length, healthValue: 'Healthy', healthTone: 'emerald' },
  ] as const;
  const current = states.find((state) => state.applies);
  return { counts, healthValue: current?.healthValue ?? 'Ready', healthTone: current?.healthTone ?? 'violet' } as const;
}
