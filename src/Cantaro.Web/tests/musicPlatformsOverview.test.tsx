import { expect, jest, spyOn, test } from 'bun:test';
import { musicLibraryApi, playlistSyncApi, syncApi, type MusicLibraryPlaylist, type PlaylistHeldSong, type PlaylistSyncDetails, type PlaylistSyncLink, type SyncStatusResponse } from '@cantaro/client-shared/music';
import { createMemoryHistory, createRootRoute, createRoute, createRouter, RouterContextProvider } from '@tanstack/react-router';
import { act, type ReactNode } from 'react';
import { createTestRoot } from '../../Cantaro.ClientShared/tests/testDom';
import { AuthContext } from '../src/contexts/AuthContext';
import { MusicLibraryProvider } from '../src/music/MusicLibraryContext';
import { MusicLibraryStateContext } from '../src/music/MusicLibraryStateContext';
import { MusicPlatformsPage } from '../src/music/MusicPlatformsPage';
import { overviewSyncHealth, playlistSyncOverview } from '../src/music/playlistSyncOverview';
import { playlistSyncDataRefreshEventName } from '../src/music/playlistSyncProgress';
import { ConnectedMusicPlatformsContext } from '../src/music/useConnectedMusicPlatforms';
import { useOverviewPlaylistSync } from '../src/music/useMusicPlatformsOverview';

const lastSyncedAt = '2026-12-30T12:00:00Z';
const heldSong: PlaylistHeldSong = {
  position: 0, entryId: 'original', reason: 'recording_conflict', title: 'Rooftop Session', artist: null,
  platformUrl: null, localPosition: 0, otherTitle: 'Rooftop Studio', otherArtist: null, otherPosition: null,
};

function link(service: PlaylistSyncLink['service'], lastSyncStatus: string, changes: Partial<PlaylistSyncLink> = {}): PlaylistSyncLink {
  return {
    mappingId: service, service, servicePlaylistId: 'remote', externalAccountId: 'account', syncMode: 'bidirectional',
    state: 'active', lastSyncStatus, lastSyncedAt, nextAttemptAt: null, matchingProcessedCount: 0, matchingTotalCount: 0,
    unresolvedCount: 0, resolvedCount: 445, totalCount: 445, lastError: null, pendingName: null, canDeleteRemote: false,
    ...changes,
  };
}

function playlist(id: string, ...services: PlaylistSyncLink[]): MusicLibraryPlaylist {
  return {
    id, name: id, entryCount: 445, allowDuplicateTracks: false,
    services: services.map(({ service, servicePlaylistId, lastSyncedAt, lastSyncStatus }) => ({
      service, servicePlaylistId, lastSyncedAt: lastSyncedAt ?? undefined, lastSyncStatus: lastSyncStatus ?? undefined,
    })),
  };
}

function status(playlistId: string, ...links: PlaylistSyncLink[]): PlaylistSyncDetails {
  return { playlistId, name: playlistId, links, syncEnabled: false, nextSyncAt: null, allowDuplicateTracks: false };
}

function summary(playlists: SyncStatusResponse['playlists'] = []): SyncStatusResponse {
  return {
    overall: { lastSyncedAt, needsAutoSync: false, canSyncNow: true, songsSyncedInWindow: 0, remainingSongsInWindow: 1, songSyncLimit: 1, windowMinutes: 1 },
    playlists,
  };
}

function summaryFor(...playlists: MusicLibraryPlaylist[]) {
  return summary(playlists.flatMap(({ id, name, services }) => services.map((service) => ({
    ...service, playlistId: id, name, lastSyncedAt: service.lastSyncedAt ?? null, lastSyncStatus: service.lastSyncStatus ?? null,
  }))));
}

function createOverviewRoot() {
  const dom = createTestRoot();
  const customEvent = Object.getOwnPropertyDescriptor(globalThis, 'CustomEvent')!;
  Object.defineProperty(globalThis, 'CustomEvent', { configurable: true, value: dom.window.CustomEvent });
  return {
    ...dom,
    cleanup: async () => {
      try {
        await dom.cleanup();
      } finally {
        Object.defineProperty(globalThis, 'CustomEvent', customEvent);
      }
    },
  };
}

function makeRouter() {
  const rootRoute = createRootRoute();
  const routes = ['/music/platforms', '/music/platforms/sync', '/music/platforms/$platformId',
    '/music/playlists', '/music/playlists/$playlistId'].map((path) => createRoute({ getParentRoute: () => rootRoute, path }));
  return createRouter({ routeTree: rootRoute.addChildren(routes), history: createMemoryHistory({ initialEntries: ['/music/platforms'] }) });
}

const noop = async () => {};

function OverviewProviders({ children }: { children: ReactNode }) {
  return <RouterContextProvider router={makeRouter()}>
    <AuthContext.Provider value={{ user: null, status: 'signedOut', retrySession: noop, login: noop,
      register: noop, logout: noop, logoutError: null, setProfile: () => {} }}>
      <ConnectedMusicPlatformsContext.Provider value={{ connectedPlatformIds: ['youtube', 'spotify'],
        isCheckingConnectedAccounts: false, ensureLoaded: () => {} }}>
        {children}
      </ConnectedMusicPlatformsContext.Provider>
    </AuthContext.Provider>
  </RouterContextProvider>;
}

test('both overview views show retry times and separate decisions when Spotify is quota limited', async () => {
  const { root, container, window, cleanup } = createOverviewRoot();
  Object.defineProperty(window, 'localStorage', { configurable: true, value: { getItem: () => null, setItem: () => {} } });
  const nextAttemptAt = new Date(Date.now() + 21_511_000).toISOString();
  const spotify = link('spotify', 'quota_limited', {
    nextAttemptAt, unresolvedCount: 173, matchingProcessedCount: 272, matchingTotalCount: 445,
    heldSongs: Array.from({ length: 13 }, (_, position) => ({ ...heldSong, position })), orderDecisionPending: true, totalCount: 433,
  });
  const youtube = link('youtube', 'partial', { unresolvedCount: 9, totalCount: 433 });
  const library = { summary: { songCount: 445, playlistCount: 1 }, songs: [], playlists: [playlist('Test playlist', link('spotify', 'success'), youtube)] };
  const details = spyOn(playlistSyncApi, 'get').mockResolvedValue({ ...status('Test playlist', spotify, youtube), songCount: 433 });
  const jobs = spyOn(syncApi, 'listSyncJobs').mockResolvedValue({ items: [], nextCursor: null });
  const overall = spyOn(syncApi, 'getSyncStatus').mockResolvedValue(summaryFor(playlist('Test playlist', spotify, youtube)));
  function expectStatus() {
    const text = container.textContent;
    expect(text).toContain('Spotify quota reached');
    expect(text).toContain('Matching progress · 272 of 445 checked');
    expect(text).toContain('13 recording matches to review');
    expect(text).toContain('Order decision pending');
    expect(text).toContain('9 unmatched');
    expect(text).toContain('433 songs');
    expect(text).not.toContain('445 songs');
    expect(text).toContain('Needs attention');
    expect(text).not.toContain('Healthy');
    expect(text).not.toContain('173 unmatched');
    const retry = [...container.querySelectorAll('time')].find((item) => item.getAttribute('dateTime') === nextAttemptAt);
    expect(retry?.textContent).toBe(new Date(nextAttemptAt).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'long' }));
  }

  try {
    await act(async () => root.render(<OverviewProviders>
      <MusicLibraryStateContext.Provider value={{ library, error: null, isLoading: false, ensureLoaded: noop, reload: noop }}>
        <MusicPlatformsPage />
      </MusicLibraryStateContext.Provider>
    </OverviewProviders>));
    expectStatus();
    const groups = [...container.querySelectorAll('button')].find((item) => item.textContent?.trim() === 'Sync group');
    expect(groups).toBeDefined();
    await act(async () => groups?.click());
    expectStatus();
  } finally {
    await cleanup();
    details.mockRestore();
    jobs.mockRestore();
    overall.mockRestore();
  }
});

test('overview health recognizes incomplete mappings without playlist detail responses', () => {
  for (const [result, label] of [
    ['quota_limited', 'Waiting to sync'], ['rate_limited', 'Waiting to sync'], ['running', 'Sync in progress'],
    ['partial', 'Needs attention'], ['order_conflict', 'Needs attention'], ['reconnect_required', 'Needs attention'],
    ['initialization_pending', 'Needs attention'], ['awaiting_first_sync', 'First sync pending'],
  ] as const) {
    const groups = playlistSyncOverview([playlist('test', link('spotify', result))], new Map());
    expect(overviewSyncHealth(groups[0].services, true).healthValue).toBe(label);
  }
});

test('overview uses a matching link count even when the group is empty', () => {
  const spotify = link('spotify', 'success', { totalCount: 2 });
  const staleLink = { ...spotify, servicePlaylistId: 'old-remote', totalCount: 433 };
  const playlists = [playlist('test', spotify)];
  const overview = (...links: PlaylistSyncLink[]) => playlistSyncOverview(playlists,
    new Map([['test', { ...status('test', ...links), songCount: 0 }]]))[0];
  expect(overview(staleLink).entryCount).toBe(445);
  expect(overview(staleLink, spotify).entryCount).toBe(0);
});

test('overview loads affected playlists in bounded batches, including links on the same playlist once', async () => {
  const { root, cleanup } = createOverviewRoot();
  const partial = link('youtube', 'partial');
  const affected = Array.from({ length: 6 }, (_, index) => playlist(`affected-${index}`, partial, link('spotify', 'quota_limited')));
  const playlists = [...affected, playlist('healthy', link('youtube', 'success'))];
  const responses = affected.map(() => Promise.withResolvers<PlaylistSyncDetails>());
  const details = spyOn(playlistSyncApi, 'get').mockImplementation((id) => responses[affected.findIndex((item) => item.id === id)].promise);
  const overall = spyOn(syncApi, 'getSyncStatus').mockRejectedValue(new Error('Summary unavailable'));
  function Overview() {
    useOverviewPlaylistSync(playlists);
    return null;
  }

  try {
    await act(async () => root.render(<Overview />));
    expect(details.mock.calls.map(([id]) => id)).toEqual(affected.slice(0, 4).map(({ id }) => id));
    await act(async () => {
      for (const [index, response] of responses.slice(0, 4).entries()) response.resolve(status(affected[index].id, partial));
    });
    expect(details.mock.calls.map(([id]) => id)).toEqual(affected.map(({ id }) => id));
    await act(async () => root.render(null));
    expect(details.mock.calls.every(([, signal]) => signal?.aborted)).toBe(true);
  } finally {
    await cleanup();
    details.mockRestore();
    overall.mockRestore();
  }
});

test('overview reloads recording review after Undo with a successful stored status', async () => {
  const { root, container, window, cleanup } = createOverviewRoot();
  const spotify = link('spotify', 'success');
  const playlists = [playlist('review', spotify), playlist('healthy', link('youtube', 'success'))];
  const stored = summaryFor(...playlists);
  stored.playlists[0].hasHeldOccurrences = true;
  const overall = spyOn(syncApi, 'getSyncStatus').mockResolvedValue(stored);
  const details = spyOn(playlistSyncApi, 'get').mockResolvedValue(status('review', {
    ...spotify, heldSongs: [{ ...heldSong, decision: 'keep' }],
  }));
  function Overview() {
    const { latestStatuses, details } = useOverviewPlaylistSync(playlists);
    const [mapping] = playlistSyncOverview(latestStatuses, details)[0].services;
    return <p>{mapping.label} · {mapping.recordings}</p>;
  }

  try {
    await act(async () => root.render(<Overview />));
    expect(container.textContent).toBe('Synced · 0');
    const undone = Promise.withResolvers<PlaylistSyncDetails>();
    details.mockReturnValueOnce(undone.promise);
    await act(async () => window.dispatchEvent(new window.Event(playlistSyncDataRefreshEventName)));
    expect(container.textContent).toBe('Synced · 0');
    await act(async () => undone.resolve(status('review', { ...spotify, lastSyncStatus: 'partial', heldSongs: [heldSong] })));
    expect(container.textContent).toBe('Cantaro recording matches differ · 1');
    expect(details.mock.calls.map(([id]) => id)).toEqual(['review', 'review']);
  } finally {
    await cleanup();
    details.mockRestore();
    overall.mockRestore();
  }
});

test('overview polls scheduled matching and retry independently and pauses when hidden', async () => {
  const { root, container, window, cleanup } = createOverviewRoot();
  jest.useFakeTimers();
  jest.setSystemTime(new Date('2026-12-30T12:05:00Z'));
  const start = Date.now();
  let visibility = 'visible';
  Object.defineProperty(window.document, 'visibilityState', { get: () => visibility });
  const waiting = link('spotify', 'quota_limited', { nextAttemptAt: new Date(start + 60_000).toISOString() });
  const matching = link('youtube', 'partial', { matchingProcessedCount: 2, matchingTotalCount: 10 });
  const playlists = [playlist('matching', matching), playlist('waiting', waiting), playlist('healthy', link('youtube', 'success'))];
  const overall = spyOn(syncApi, 'getSyncStatus').mockResolvedValue(summaryFor(...playlists));
  let matchStatus: Promise<PlaylistSyncDetails> = Promise.resolve({
    ...status('matching', matching), syncEnabled: true, nextSyncAt: new Date(start + 5_000).toISOString(),
  });
  let waitStatus = status('waiting', waiting);
  const details = spyOn(playlistSyncApi, 'get').mockImplementation((id) => id === 'matching' ? matchStatus : Promise.resolve(waitStatus));
  const reads = () => details.mock.calls.map(([id]) => id);
  const advance = (ms: number) => act(async () => { jest.advanceTimersByTime(ms); });
  const changeVisibility = (next: string) => act(async () => {
    visibility = next;
    window.document.dispatchEvent(new window.Event('visibilitychange'));
  });
  function Overview() {
    const { latestStatuses, details } = useOverviewPlaylistSync(playlists);
    const match = details.get('matching')?.links[0];
    const matchResult = match?.lastSyncStatus ?? latestStatuses[0].services[0].lastSyncStatus;
    return <p>{matchResult} · {match?.matchingProcessedCount ?? 0} · {details.get('waiting')?.links[0].lastSyncStatus}</p>;
  }

  try {
    await act(async () => root.render(<Overview />));
    expect(reads()).toEqual(['matching', 'waiting']);
    expect(container.textContent).toBe('partial · 2 · quota_limited');

    const running = Promise.withResolvers<PlaylistSyncDetails>();
    matchStatus = running.promise;
    await advance(4_999);
    expect(reads()).toEqual(['matching', 'waiting']);
    await advance(1);
    await advance(10_000);
    expect(reads()).toEqual(['matching', 'waiting', 'matching']);
    expect(container.textContent).toBe('partial · 2 · quota_limited');
    await act(async () => running.resolve(status('matching', { ...matching, lastSyncStatus: 'running', matchingProcessedCount: 8 })));
    expect(container.textContent).toBe('running · 8 · quota_limited');

    matchStatus = Promise.resolve(status('matching', link('youtube', 'success', { matchingProcessedCount: 10 })));
    await advance(5_000);
    expect(reads()).toEqual(['matching', 'waiting', 'matching', 'matching']);
    expect(container.textContent).toBe('success · 10 · quota_limited');
    await advance(39_999);
    expect(reads()).toHaveLength(4);
    overall.mockResolvedValue(summaryFor(playlist('matching', { ...matching, lastSyncStatus: 'success' }), ...playlists.slice(1)));
    waitStatus = status('waiting', { ...waiting, lastSyncStatus: 'running', nextAttemptAt: null });
    await advance(1);
    expect(reads()).toEqual(['matching', 'waiting', 'matching', 'matching', 'waiting']);
    expect(container.textContent).toBe('success · 0 · running');

    await changeVisibility('hidden');
    await advance(60_000);
    expect(reads()).toHaveLength(5);
    waitStatus = status('waiting', link('spotify', 'success'));
    await changeVisibility('visible');
    expect(container.textContent).toBe('success · 0 · success');
    expect(reads()).toEqual(['matching', 'waiting', 'matching', 'matching', 'waiting', 'waiting']);
    await advance(60_000);
    expect(reads()).toHaveLength(6);
  } finally {
    await cleanup();
    jest.useRealTimers();
    details.mockRestore();
    overall.mockRestore();
  }
});

test('a visible healthy overview picks up daily sync and refreshes the library once', async () => {
  const { root, container, window, cleanup } = createOverviewRoot();
  Object.defineProperty(window, 'localStorage', { configurable: true, value: { getItem: () => null, setItem: () => {} } });
  let visibility = 'visible';
  Object.defineProperty(window.document, 'visibilityState', { get: () => visibility });
  jest.useFakeTimers();
  jest.setSystemTime(new Date('2026-12-31T12:05:00Z'));
  const before = playlist('Daily playlist', link('spotify', 'success'));
  const after = {
    ...playlist(before.id, link('spotify', 'success', { lastSyncedAt: new Date().toISOString() })), entryCount: 433,
  };
  const libraryResponse = (entry: MusicLibraryPlaylist) => ({
    summary: { songCount: entry.entryCount, playlistCount: 1 }, songs: [], playlists: [entry],
  });
  const library = spyOn(musicLibraryApi, 'getLibrary').mockResolvedValueOnce(libraryResponse(before))
    .mockResolvedValue(libraryResponse(after));
  const overall = spyOn(syncApi, 'getSyncStatus').mockResolvedValueOnce(summaryFor(before)).mockResolvedValue(summaryFor(after));
  const details = spyOn(playlistSyncApi, 'get').mockResolvedValue(status(before.id, link('spotify', 'success')));
  const jobs = spyOn(syncApi, 'listSyncJobs').mockResolvedValue({ items: [], nextCursor: null });
  const advance = (ms: number) => act(async () => { jest.advanceTimersByTime(ms); });
  const changeVisibility = (next: string) => act(async () => {
    visibility = next;
    window.document.dispatchEvent(new window.Event('visibilitychange'));
  });

  try {
    await act(async () => root.render(<OverviewProviders>
      <MusicLibraryProvider><MusicPlatformsPage /></MusicLibraryProvider>
    </OverviewProviders>));
    expect(container.textContent).toContain('Healthy');
    expect(container.textContent).toContain('445 songs');
    await advance(59_999);
    expect(overall).toHaveBeenCalledTimes(1);
    await advance(1);
    expect(container.textContent).toContain('433 songs');
    expect(library).toHaveBeenCalledTimes(2);
    expect(overall).toHaveBeenCalledTimes(2);
    await advance(60_000);
    expect(overall).toHaveBeenCalledTimes(3);
    expect(library).toHaveBeenCalledTimes(2);
    expect(details).not.toHaveBeenCalled();

    await changeVisibility('hidden');
    await advance(120_000);
    expect(overall).toHaveBeenCalledTimes(3);
    const pending = Promise.withResolvers<SyncStatusResponse>();
    overall.mockReturnValueOnce(pending.promise);
    await changeVisibility('visible');
    expect(overall).toHaveBeenCalledTimes(4);
    const signal = overall.mock.calls.at(-1)?.[1];
    expect(signal?.aborted).toBe(false);
    await act(async () => root.render(null));
    expect(signal?.aborted).toBe(true);
    await act(async () => pending.resolve(summaryFor(after)));
    await advance(60_000);
    expect(overall).toHaveBeenCalledTimes(4);
  } finally {
    await cleanup();
    jest.useRealTimers();
    library.mockRestore();
    overall.mockRestore();
    details.mockRestore();
    jobs.mockRestore();
  }
});

test('a summary change refreshes only the affected group before its retry deadline', async () => {
  const { root, container, window, cleanup } = createOverviewRoot();
  jest.useFakeTimers();
  jest.setSystemTime(new Date('2026-12-31T12:05:00Z'));
  const waiting = link('spotify', 'quota_limited', { nextAttemptAt: new Date(Date.now() + 600_000).toISOString() });
  const running = link('spotify', 'running', { totalCount: 433 });
  const healthy = playlist('healthy', link('youtube', 'success'));
  const other = playlist('other', waiting);
  const playlists = [playlist('changed', waiting), other, healthy];
  const overall = spyOn(syncApi, 'getSyncStatus').mockResolvedValue(summaryFor(...playlists));
  const pending = Promise.withResolvers<PlaylistSyncDetails>();
  const details = spyOn(playlistSyncApi, 'get').mockImplementation(async (id) => status(id, waiting));
  const refresh = jest.fn();
  window.addEventListener(playlistSyncDataRefreshEventName, refresh);
  const advance = (ms: number) => act(async () => { jest.advanceTimersByTime(ms); });
  const reads = () => details.mock.calls.map(([id]) => id);
  function Overview() {
    const { latestStatuses, details } = useOverviewPlaylistSync(playlists);
    const group = playlistSyncOverview(latestStatuses, details)[0];
    return <p>{group.entryCount} · {group.services[0].state}</p>;
  }

  try {
    await act(async () => root.render(<Overview />));
    expect(container.textContent).toBe('445 · waiting');
    expect(reads()).toEqual(['changed', 'other']);
    overall.mockResolvedValue(summaryFor(playlist('changed', running), other, healthy));
    details.mockReturnValueOnce(pending.promise);
    await advance(60_000);
    expect(reads()).toEqual(['changed', 'other', 'changed']);
    await advance(120_000);
    expect(overall).toHaveBeenCalledTimes(2);
    expect(reads()).toHaveLength(3);
    const updated = { ...status('changed', running), songCount: 433 };
    details.mockResolvedValue(updated);
    await act(async () => pending.resolve(updated));
    expect(container.textContent).toBe('433 · working');
    expect(refresh).toHaveBeenCalledTimes(1);
    expect(overall).toHaveBeenCalledTimes(3);
    expect(reads()).toHaveLength(3);

    await advance(5_000);
    expect(reads()).toEqual(['changed', 'other', 'changed', 'changed']);
    expect(refresh).toHaveBeenCalledTimes(1);
    overall.mockResolvedValue(summaryFor(...playlists));
    details.mockRejectedValueOnce(new Error('Temporary failure'));
    await advance(5_000);
    expect(container.textContent).toBe('445 · waiting');
    overall.mockResolvedValue(summaryFor(playlist('changed', { ...running, lastSyncStatus: 'success' }), other, healthy));
    await advance(60_000);
    expect(container.textContent).toContain('synced');
    expect(reads()).toHaveLength(5);
    expect(refresh).toHaveBeenCalledTimes(2);
  } finally {
    await cleanup();
    jest.useRealTimers();
    details.mockRestore();
    overall.mockRestore();
  }
});

test('overview retries a failed first detail read without fetching healthy playlists', async () => {
  const { root, container, cleanup } = createOverviewRoot();
  const running = link('spotify', 'running');
  const playlists = [playlist('running', running), playlist('healthy', link('youtube', 'success'))];
  const overall = spyOn(syncApi, 'getSyncStatus').mockResolvedValue(summaryFor(...playlists));
  const details = spyOn(playlistSyncApi, 'get').mockRejectedValueOnce(new Error('Temporary failure'))
    .mockResolvedValue(status('running', { ...running, matchingProcessedCount: 4 }));
  jest.useFakeTimers();
  function Overview() {
    const { details } = useOverviewPlaylistSync(playlists);
    return <p>{details.get('running')?.links[0].matchingProcessedCount}</p>;
  }

  try {
    await act(async () => root.render(<Overview />));
    expect(container.textContent).toBe('');
    await act(async () => { jest.advanceTimersByTime(59_999); });
    expect(details.mock.calls.map(([id]) => id)).toEqual(['running']);
    await act(async () => { jest.advanceTimersByTime(1); });
    expect(details.mock.calls.map(([id]) => id)).toEqual(['running', 'running']);
    expect(container.textContent).toBe('4');
  } finally {
    await cleanup();
    jest.useRealTimers();
    details.mockRestore();
    overall.mockRestore();
  }
});
