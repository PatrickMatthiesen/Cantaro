import { describe, expect, spyOn, test } from 'bun:test';
import { createMemoryHistory, createRootRoute, createRoute, createRouter, RouterContextProvider } from '@tanstack/react-router';
import { createElement, type ComponentProps } from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { playlistSyncApi, type PlaylistSyncDetails, type PlaylistSyncLink } from '../../Cantaro.ClientShared/src/music/services/playlistSyncApi';
import type { MusicSyncJobResponse, PlaylistSyncInfo, SyncStatusResponse } from '../../Cantaro.ClientShared/src/music/services/syncApi';
import { MusicPlaylistOutboundSync } from '../src/music/MusicPlaylistOutboundSync';
import { importBlockReason, isPlaylistBusy, jobFailureMessage, pendingPlaylistIds, syncMappings } from '../src/music/platformPlaylistSyncState';
import { hasCompletedPlaylistLinkSync, playlistSyncPollDelay } from '../src/music/playlistSyncProgress';
import { ConnectedMusicPlatformsContext } from '../src/music/useConnectedMusicPlatforms';

function mapping(service: string, servicePlaylistId: string, syncMode: string): PlaylistSyncInfo {
  return {
    playlistId: `${service}-${servicePlaylistId}`,
    name: 'Playlist',
    service,
    servicePlaylistId,
    syncMode,
    lastSyncedAt: null,
    lastSyncStatus: 'success',
  };
}

function status(playlists: PlaylistSyncInfo[]): SyncStatusResponse {
  return { playlists, overall: { canSyncNow: true } } as SyncStatusResponse;
}

function job(jobStatus: MusicSyncJobResponse['status'], results: MusicSyncJobResponse['results'] = []): MusicSyncJobResponse {
  return { status: jobStatus, results, failureCount: results.filter((result) => !result.success).length } as MusicSyncJobResponse;
}

describe('platform playlist sync state', () => {
  test('filters mappings by service even when external IDs match', () => {
    const youtube = mapping('youtube', 'shared-id', 'import_only');
    const spotify = mapping('spotify', 'shared-id', 'from_cantaro');
    const mappings = syncMappings(status([youtube, spotify]), 'youtube');

    expect(mappings.size).toBe(1);
    expect(mappings.get('shared-id')).toEqual(youtube);
  });

  test('blocks import of a Cantaro export and when status cannot be loaded', () => {
    const currentStatus = status([]);
    expect(importBlockReason(currentStatus, null, mapping('spotify', 'playlist', 'from_cantaro'))).toContain('cannot be imported');
    expect(importBlockReason(currentStatus, null, undefined, true)).toContain('Wait');
    expect(importBlockReason(null, 'Status request failed', undefined)).toBe('Status request failed');
    expect(importBlockReason(currentStatus, null, mapping('spotify', 'playlist', 'import_only'))).toBeNull();
  });

  test('keeps an immediate second click and a queued job pending', () => {
    const jobs = new Map<string, MusicSyncJobResponse>();
    const submitting = new Set(['playlist']);
    expect(isPlaylistBusy('playlist', submitting, jobs)).toBe(true);
    submitting.clear();
    jobs.set('playlist', job('queued'));
    expect(isPlaylistBusy('playlist', submitting, jobs)).toBe(true);
    expect(pendingPlaylistIds(submitting, jobs).has('playlist')).toBe(true);
    jobs.set('playlist', job('completed'));
    expect(isPlaylistBusy('playlist', submitting, jobs)).toBe(false);
    expect(pendingPlaylistIds(submitting, jobs).has('playlist')).toBe(false);
  });

  test('shows a failed playlist result even if the terminal job says completed', () => {
    const failed = job('completed', [{
      servicePlaylistId: 'playlist', playlistName: 'Playlist', success: false,
      errorMessage: 'Track has no match.', retryable: true,
    }]);
    failed.failureCount = 0;
    expect(jobFailureMessage(failed, 'playlist')).toBe('Track has no match.');
    expect(jobFailureMessage(job('completed'), 'playlist')).toBeNull();
  });
});

function mockSyncRequest() {
  const respond = Object.assign(async () => Response.json({ playlistId: 'joined', links: [] }), { preconnect: fetch.preconnect });
  return spyOn(globalThis, 'fetch').mockImplementation(respond);
}

test('posts one full playlist sync request with a null service and preserves service-specific requests', async () => {
  const request = mockSyncRequest();
  try {
    await playlistSyncApi.run('joined', null);
    expect(request).toHaveBeenCalledTimes(1);
    expect(request).toHaveBeenLastCalledWith('/api/music/playlists/joined/sync/run', expect.objectContaining({
      method: 'POST', body: JSON.stringify({ service: null }),
    }));

    await playlistSyncApi.run('joined', 'spotify');
    expect(request).toHaveBeenLastCalledWith('/api/music/playlists/joined/sync/run', expect.objectContaining({
      method: 'POST', body: JSON.stringify({ service: 'spotify' }),
    }));
  } finally {
    request.mockRestore();
  }
});

test('posts the required order preview token for either order choice', async () => {
  const request = mockSyncRequest();
  try {
    for (const use of ['cantaro', 'platform'] as const) {
      await playlistSyncApi.resolveOrder('joined', 'mapping', use, 'order-preview-token');
      expect(request).toHaveBeenLastCalledWith('/api/music/playlists/joined/sync/links/mapping/order', expect.objectContaining({
        method: 'POST', body: JSON.stringify({ use, previewToken: 'order-preview-token' }),
      }));
    }
  } finally {
    request.mockRestore();
  }
});

describe('playlist sync header', () => {
  const youtube: PlaylistSyncLink = {
    mappingId: 'youtube', service: 'youtube', servicePlaylistId: 'youtube-copy', externalAccountId: 'youtube-account',
    state: 'active', syncMode: 'bidirectional', lastSyncStatus: 'success', lastSyncedAt: null, nextAttemptAt: null,
    matchingProcessedCount: 0, matchingTotalCount: 0, unresolvedCount: 0, totalCount: 0, resolvedCount: 0,
    lastError: null, pendingName: null, canDeleteRemote: false,
  };
  const spotify: PlaylistSyncLink = { ...youtube, mappingId: 'spotify', service: 'spotify', servicePlaylistId: 'spotify-copy', externalAccountId: 'spotify-account' };

  function renderHeader(links: PlaylistSyncLink[], busy: string | null = null) {
    const rootRoute = createRootRoute();
    const platformPlaylist = createRoute({ getParentRoute: () => rootRoute, path: '/music/platforms/$platformId/playlists/$playlistId' });
    const router = createRouter({ routeTree: rootRoute.addChildren([platformPlaylist]), history: createMemoryHistory() });
    const state: ComponentProps<typeof MusicPlaylistOutboundSync>['state'] = {
      details: { playlistId: 'joined', name: 'Playlist', syncEnabled: false, nextSyncAt: null, allowDuplicateTracks: false, links },
      isLoading: false, error: null, busy, perform: async () => true, reload: async () => {}, setError: () => {},
    };
    const panel = createElement(MusicPlaylistOutboundSync, { state, songsByEntryId: new Map() });
    const children = createElement(ConnectedMusicPlatformsContext.Provider, {
      value: { connectedPlatformIds: links.map((link) => link.service), isCheckingConnectedAccounts: false, ensureLoaded: () => {} },
    }, panel);
    return renderToStaticMarkup(createElement(RouterContextProvider, { router, children }));
  }

  function syncAllButton(markup: string) {
    return markup.match(/<button[^>]*>Sync all<\/button>/)?.[0];
  }

  test('offers sync all with automatic sync off alongside row actions and status refresh', () => {
    const markup = renderHeader([youtube, spotify]);
    expect(syncAllButton(markup)).toBeDefined();
    expect(syncAllButton(markup)).not.toContain('disabled=""');
    expect(markup.match(/Sync now<\/button>/g)).toHaveLength(2);
    expect(markup).toContain('aria-label="Refresh sync status"');
    expect(syncAllButton(renderHeader([youtube]))).toBeUndefined();
    expect(renderHeader([youtube, spotify], 'sync-all')).toMatch(/<button[^>]*disabled=""[^>]*aria-busy="true"[^>]*>Queuing…<\/button>/);
  });

  test('shows aggregate and row progress through queueing, queued and running states', () => {
    const cooldown = { ...spotify, lastSyncStatus: 'quota_limited', nextAttemptAt: new Date(Date.now() + 60_000).toISOString() };
    const submitting = renderHeader([youtube, cooldown], 'sync-all');
    expect(submitting.match(/Queuing\.\.\.<\/button>/g)).toHaveLength(1);
    expect(submitting).toContain('Spotify quota reached');
    const queued = renderHeader([{ ...youtube, lastSyncStatus: 'pending' }, cooldown]);
    expect(queued).toMatch(/<button[^>]*disabled=""[^>]*>Sync queued<\/button>/);
    expect(queued).toMatch(/<button[^>]*disabled=""[^>]*><svg[^]*?<\/svg>Queued<\/button>/);
    const running = renderHeader([youtube, { ...spotify, lastSyncStatus: 'running' }]);
    expect(running).toMatch(/<button[^>]*disabled=""[^>]*aria-busy="true"[^>]*>Syncing…<\/button>/);
    expect(running).toMatch(/<button[^>]*disabled=""[^>]*aria-busy="true"[^>]*><svg[^]*?<\/svg>Syncing<\/button>/);
  });

  test('allows Sync all for a ready service alongside a reconnect or cooldown', () => {
    const now = Date.now();
    for (const blocked of [
      { reconnectRequired: true }, { state: 'reconnect_required' },
      { lastSyncStatus: 'quota_limited', nextAttemptAt: new Date(now + 60_000).toISOString() },
    ]) {
      const markup = renderHeader([youtube, { ...spotify, ...blocked }]);
      expect(syncAllButton(markup)).toBeDefined();
      expect(syncAllButton(markup)).not.toContain('disabled=""');
      expect(markup).not.toContain('Next retry');
    }
    const due = { ...spotify, lastSyncStatus: 'quota_limited', nextAttemptAt: new Date(now - 1).toISOString() };
    expect(syncAllButton(renderHeader([youtube, due]))).not.toContain('disabled=""');
  });

  test('keeps Sync all disabled and announces YouTube confirmation once in the platform row', () => {
    for (const [issueCode, status] of [
      ['awaiting_playlist', 'Waiting for YouTube'],
      ['verifying_changes', 'Checking changes on YouTube'],
    ] as const) {
      const waiting = { ...youtube, lastSyncStatus: 'pending', issueCode };
      const markup = renderHeader([waiting, spotify]);
      expect(syncAllButton(markup)).toContain('disabled=""');
      expect(markup.split(status)).toHaveLength(2);
      expect(markup).toContain(`>${status}</span>`);
      expect(markup).not.toContain('Sync queued');
    }
  });

  test('shows the earliest retry when neither service is ready', () => {
    const now = Date.now();
    const earliest = new Date(now + 60_000).toISOString();
    const latest = new Date(now + 120_000).toISOString();
    const waiting = renderHeader([
      { ...youtube, lastSyncStatus: 'rate_limited', nextAttemptAt: latest },
      { ...spotify, lastSyncStatus: 'quota_limited', nextAttemptAt: earliest },
    ]);
    expect(syncAllButton(waiting)).toContain('disabled=""');
    expect(waiting).toContain(`Next retry <time dateTime="${earliest}"`);
  });
});

describe('playlist link sync completion', () => {
  function details(links: Array<Pick<PlaylistSyncLink, 'mappingId' | 'state' | 'lastSyncStatus' | 'lastSyncedAt'> & Partial<PlaylistSyncLink>>): PlaylistSyncDetails {
    return { playlistId: 'joined', syncEnabled: false, nextSyncAt: null, links } as PlaylistSyncDetails;
  }

  test('detects a single completion while another link is still waiting', () => {
    const first = { mappingId: 'first', state: 'active', lastSyncStatus: 'running', lastSyncedAt: null };
    const second = { mappingId: 'second', state: 'active', lastSyncStatus: 'rate_limited', lastSyncedAt: null };
    const finished = { ...first, lastSyncStatus: 'partial' };
    const afterFirst = details([second, finished]);

    expect(hasCompletedPlaylistLinkSync(details([first, second]), afterFirst)).toBe(true);
    expect(hasCompletedPlaylistLinkSync(afterFirst, details([finished, second]))).toBe(false);
    expect(hasCompletedPlaylistLinkSync(afterFirst, details([finished, { ...second, lastSyncStatus: 'success' }]))).toBe(true);
  });

  test('detects a completed sync that started and finished between polls', () => {
    const first = { mappingId: 'first', state: 'active', lastSyncStatus: 'success', lastSyncedAt: '2026-12-12T10:00:00Z' };
    const second = { mappingId: 'second', state: 'active', lastSyncStatus: 'success', lastSyncedAt: first.lastSyncedAt };
    const after = details([{ ...first, lastSyncedAt: '2026-12-12T10:00:03Z' }, second]);

    expect(hasCompletedPlaylistLinkSync(details([first, second]), after)).toBe(true);
    expect(hasCompletedPlaylistLinkSync(null, after)).toBe(false);
    expect(hasCompletedPlaylistLinkSync({ ...after, playlistId: 'another' }, after)).toBe(false);
  });

  test('follows a manual read while an order choice is open and automatic sync is off', () => {
    const now = Date.parse('2026-12-28T18:00:00Z');
    const link = { mappingId: 'first', state: 'active', lastSyncStatus: 'order_conflict', lastSyncedAt: null };
    const queued = details([{ ...link, nextAttemptAt: new Date(now).toISOString() }]);
    expect(playlistSyncPollDelay(queued, now)).toBe(5_000);
    expect(hasCompletedPlaylistLinkSync(queued, details([link]))).toBe(true);
    expect(playlistSyncPollDelay(details([link]), now)).toBeNull();
    const observed = details([{ ...link, sourceObservedAt: new Date(now).toISOString() }]);
    expect(hasCompletedPlaylistLinkSync(details([link]), observed)).toBe(true);
    expect(hasCompletedPlaylistLinkSync(observed, observed)).toBe(false);
  });

  test('waits for retry deadlines, then reloads until the retry completes', () => {
    const now = Date.parse('2026-12-28T18:00:00Z');
    const failed = { mappingId: 'first', state: 'active', lastSyncStatus: 'error', lastSyncedAt: null };
    const waiting = { ...failed, nextAttemptAt: '2026-12-28T18:30:00Z' };
    const cooldown = { ...failed, mappingId: 'second', lastSyncStatus: 'quota_limited', nextAttemptAt: '2026-12-28T18:50:00Z' };
    const terminal = details([failed]);
    const deferred = details([waiting, cooldown]);

    expect(playlistSyncPollDelay(terminal, now)).toBeNull();
    expect(playlistSyncPollDelay(deferred, now)).toBe(30 * 60_000);
    expect(playlistSyncPollDelay(deferred, now + 30 * 60_000)).toBe(5_000);
    expect(playlistSyncPollDelay(deferred, now + 31 * 60_000)).toBe(60_000);
    expect(playlistSyncPollDelay(details([waiting, { ...cooldown, lastSyncStatus: 'running' }]), now)).toBe(5_000);
    expect(hasCompletedPlaylistLinkSync(deferred, terminal)).toBe(true);
    expect(hasCompletedPlaylistLinkSync(deferred, details([{ ...waiting, lastSyncStatus: 'running' }, cooldown]))).toBe(false);
  });

  test('polls for a new YouTube playlist independently of automatic sync settings', () => {
    const now = Date.parse('2026-12-28T18:00:00Z');
    const link = { mappingId: 'first', service: 'youtube' as const, state: 'active', lastSyncStatus: 'pending', lastSyncedAt: null,
      issueCode: 'awaiting_playlist', nextAttemptAt: '2026-12-28T18:01:00Z' };
    const waiting = details([link]);
    expect(playlistSyncPollDelay(waiting, now)).toBe(60_000);
    expect(playlistSyncPollDelay(waiting, now + 60_000)).toBe(5_000);
    expect(playlistSyncPollDelay(details([{ ...link, nextAttemptAt: null }]), now)).toBe(5_000);
    expect(playlistSyncPollDelay(details([{ ...link, reconnectRequired: true }]), now)).toBeNull();
  });

  test('a recent manual sync only accelerates ready links, without moving scheduled checks', () => {
    const now = Date.parse('2026-12-28T18:00:00Z');
    const until = now + 12_000;
    const waiting = { mappingId: 'youtube', service: 'youtube' as const, state: 'active', lastSyncStatus: 'pending',
      issueCode: 'verifying_changes', lastSyncedAt: null, nextAttemptAt: new Date(now + 9_000).toISOString() };
    const active = { mappingId: 'spotify', service: 'spotify' as const, state: 'active', lastSyncStatus: 'running', lastSyncedAt: null };
    expect(playlistSyncPollDelay(details([waiting]), now, until)).toBe(9_000);
    expect(playlistSyncPollDelay(details([{ ...waiting, issueCode: null }]), now, until)).toBe(9_000);
    expect(playlistSyncPollDelay(details([waiting, active]), now, until)).toBe(2_000);
    expect(playlistSyncPollDelay(details([waiting, active]), now + 8_000, until)).toBe(1_000);
    expect(playlistSyncPollDelay(details([waiting]), now + 9_000, until)).toBe(5_000);
    expect(playlistSyncPollDelay(details([active]), until, until)).toBe(5_000);
    expect(playlistSyncPollDelay(details([{ ...active, reconnectRequired: true }]), now, until)).toBeNull();
  });

  test('polls for automatic sync after import and slows down if its deadline stays overdue', () => {
    const due = Date.parse('2026-12-28T18:00:30Z');
    const link = { mappingId: 'imported', state: 'active', lastSyncStatus: 'awaiting_first_sync', lastSyncedAt: null };
    const scheduled = { ...details([link]), syncEnabled: true, nextSyncAt: new Date(due).toISOString() };

    expect(playlistSyncPollDelay(scheduled, due - 30_000)).toBe(30_000);
    expect(playlistSyncPollDelay(scheduled, due - 1)).toBe(1);
    expect(playlistSyncPollDelay(scheduled, due)).toBe(5_000);
    expect(playlistSyncPollDelay(scheduled, due + 29_999)).toBe(5_000);
    expect(playlistSyncPollDelay(scheduled, due + 30_000)).toBe(60_000);
    expect(playlistSyncPollDelay({ ...scheduled, syncEnabled: false }, due)).toBeNull();
    expect(playlistSyncPollDelay({ ...scheduled, nextSyncAt: null }, due)).toBeNull();
  });

  test('refreshes idle automatic playlists every minute while a daily sync is still far away', () => {
    const now = Date.parse('2026-12-28T18:00:00Z');
    const link = { mappingId: 'linked', state: 'active', lastSyncStatus: 'success', lastSyncedAt: new Date(now).toISOString() };
    const daily = { ...details([link]), syncEnabled: true, nextSyncAt: '2026-12-29T18:00:00Z' };
    expect(playlistSyncPollDelay(daily, now)).toBe(60_000);
    expect(playlistSyncPollDelay({ ...daily, nextSyncAt: '2026-12-28T18:00:30Z' }, now)).toBe(30_000);
    expect(playlistSyncPollDelay({ ...daily, links: [{ ...daily.links[0], lastSyncStatus: 'running' }] }, now)).toBe(5_000);
    expect(playlistSyncPollDelay({ ...daily, links: [{ ...daily.links[0], reconnectRequired: true }] }, now)).toBeNull();
    expect(playlistSyncPollDelay({ ...daily, links: [...daily.links, { ...daily.links[0], mappingId: 'offline', reconnectRequired: true }] }, now)).toBe(60_000);
    expect(playlistSyncPollDelay({ ...daily, syncEnabled: false }, now)).toBeNull();
  });

  test('defers automatic sync polling for link cooldowns and waits for reconnect without polling', () => {
    const due = Date.parse('2026-12-28T18:00:30Z');
    const retryAt = due + 60_000;
    const link = { mappingId: 'imported', state: 'active', lastSyncStatus: 'quota_limited', lastSyncedAt: null, nextAttemptAt: new Date(retryAt).toISOString() };
    const scheduled = { ...details([link]), syncEnabled: true, nextSyncAt: new Date(due).toISOString() };

    expect(playlistSyncPollDelay(scheduled, due - 1)).toBe(60_001);
    expect(playlistSyncPollDelay(scheduled, retryAt - 1)).toBe(1);
    expect(playlistSyncPollDelay(scheduled, retryAt)).toBe(5_000);
    expect(playlistSyncPollDelay({ ...scheduled, links: [...scheduled.links, { ...scheduled.links[0], mappingId: 'ready', lastSyncStatus: 'success', nextAttemptAt: null }] }, due - 1)).toBe(1);
    expect(playlistSyncPollDelay({ ...scheduled, links: [{ ...scheduled.links[0], reconnectRequired: true }] }, due)).toBeNull();

    const daily = { ...scheduled, nextSyncAt: '2026-12-29T18:00:00Z' };
    expect(playlistSyncPollDelay(daily, due - 1)).toBe(60_001);
    expect(playlistSyncPollDelay({ ...daily, links: [{ ...daily.links[0], lastSyncStatus: 'pending' }] }, due - 1)).toBe(60_001);
  });
});
