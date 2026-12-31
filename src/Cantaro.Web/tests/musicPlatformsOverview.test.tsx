import { expect, spyOn, test } from 'bun:test';
import { playlistSyncApi, syncApi, type MusicLibraryPlaylist, type PlaylistHeldSong, type PlaylistSyncDetails, type PlaylistSyncLink } from '@cantaro/client-shared/music';
import { createMemoryHistory, createRootRoute, createRoute, createRouter, RouterContextProvider } from '@tanstack/react-router';
import { act } from 'react';
import { createTestRoot } from '../../Cantaro.ClientShared/tests/testDom';
import { AuthContext } from '../src/contexts/AuthContext';
import { MusicLibraryStateContext } from '../src/music/MusicLibraryStateContext';
import { MusicPlatformsPage } from '../src/music/MusicPlatformsPage';
import { overviewSyncHealth, playlistSyncOverview } from '../src/music/playlistSyncOverview';
import { ConnectedMusicPlatformsContext } from '../src/music/useConnectedMusicPlatforms';
import { useOverviewPlaylistDetails } from '../src/music/useMusicPlatformsOverview';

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

function makeRouter() {
  const rootRoute = createRootRoute();
  const routes = ['/music/platforms', '/music/platforms/sync', '/music/platforms/$platformId',
    '/music/playlists', '/music/playlists/$playlistId'].map((path) => createRoute({ getParentRoute: () => rootRoute, path }));
  return createRouter({ routeTree: rootRoute.addChildren(routes), history: createMemoryHistory({ initialEntries: ['/music/platforms'] }) });
}

test('both overview views show retry times and separate decisions when Spotify is quota limited', async () => {
  const { root, container, window, cleanup } = createTestRoot();
  Object.defineProperty(window, 'localStorage', { configurable: true, value: { getItem: () => null, setItem: () => {} } });
  const nextAttemptAt = new Date(Date.now() + 21_511_000).toISOString();
  const spotify = link('spotify', 'quota_limited', {
    nextAttemptAt, unresolvedCount: 173, matchingProcessedCount: 272, matchingTotalCount: 445,
    heldSongs: Array.from({ length: 13 }, (_, position) => ({ ...heldSong, position })), orderDecisionPending: true,
  });
  const youtube = link('youtube', 'partial', { unresolvedCount: 9 });
  const library = { summary: { songCount: 445, playlistCount: 1 }, songs: [], playlists: [playlist('Test playlist', link('spotify', 'success'), youtube)] };
  const details = spyOn(playlistSyncApi, 'get').mockResolvedValue(status('Test playlist', spotify, youtube));
  const jobs = spyOn(syncApi, 'listSyncJobs').mockResolvedValue({ items: [], nextCursor: null });
  const overall = spyOn(syncApi, 'getSyncStatus').mockResolvedValue({
    overall: { lastSyncedAt, needsAutoSync: false, canSyncNow: true, songsSyncedInWindow: 0, remainingSongsInWindow: 1, songSyncLimit: 1, windowMinutes: 1 },
    playlists: [{ playlistId: 'Test playlist', name: 'Test playlist', service: spotify.service, servicePlaylistId: spotify.servicePlaylistId,
      lastSyncedAt: spotify.lastSyncedAt, lastSyncStatus: spotify.lastSyncStatus }],
  });
  const noop = async () => {};
  function expectStatus() {
    const text = container.textContent;
    expect(text).toContain('Spotify quota reached');
    expect(text).toContain('Matching progress · 272 of 445 checked');
    expect(text).toContain('13 recording matches to review');
    expect(text).toContain('Order decision pending');
    expect(text).toContain('9 unmatched');
    expect(text).toContain('Needs attention');
    expect(text).not.toContain('Healthy');
    expect(text).not.toContain('173 unmatched');
    const retry = [...container.querySelectorAll('time')].find((item) => item.getAttribute('dateTime') === nextAttemptAt);
    expect(retry?.textContent).toBe(new Date(nextAttemptAt).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'long' }));
  }

  try {
    await act(async () => root.render(<RouterContextProvider router={makeRouter()}>
      <AuthContext.Provider value={{ user: null, isAuthenticated: true, isLoading: false, login: noop,
        register: noop, logout: noop, logoutError: null, setProfile: () => {} }}>
        <ConnectedMusicPlatformsContext.Provider value={{ connectedPlatformIds: ['youtube', 'spotify'],
          isCheckingConnectedAccounts: false, ensureLoaded: () => {} }}>
          <MusicLibraryStateContext.Provider value={{ library, error: null, isLoading: false, ensureLoaded: noop, reload: noop }}>
            <MusicPlatformsPage />
          </MusicLibraryStateContext.Provider>
        </ConnectedMusicPlatformsContext.Provider>
      </AuthContext.Provider>
    </RouterContextProvider>));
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

test('overview loads affected playlists in bounded batches, including links on the same playlist once', async () => {
  const { root, cleanup } = createTestRoot();
  const partial = link('youtube', 'partial');
  const affected = Array.from({ length: 6 }, (_, index) => playlist(`affected-${index}`, partial, link('spotify', 'quota_limited')));
  const playlists = [...affected, playlist('healthy', link('youtube', 'success'))];
  const responses = affected.map(() => Promise.withResolvers<PlaylistSyncDetails>());
  const details = spyOn(playlistSyncApi, 'get').mockImplementation((id) => responses[affected.findIndex((item) => item.id === id)].promise);
  function Overview() {
    useOverviewPlaylistDetails(playlists);
    return null;
  }

  try {
    await act(async () => root.render(<Overview />));
    expect(details.mock.calls.map(([id]) => id)).toEqual(affected.slice(0, 4).map(({ id }) => id));
    await act(async () => {
      for (const [index, response] of responses.slice(0, 4).entries()) response.resolve(status(affected[index].id, partial));
    });
    expect(details.mock.calls.map(([id]) => id)).toEqual(affected.map(({ id }) => id));
  } finally {
    await cleanup();
    details.mockRestore();
  }
});
