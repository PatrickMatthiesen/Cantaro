import { afterEach, beforeEach, expect, jest, spyOn, test } from 'bun:test';
import { playlistSyncApi, type PlaylistSyncDetails, type PlaylistSyncLink } from '@cantaro/client-shared/music';
import { act } from 'react';
import { createTestRoot } from '../../Cantaro.ClientShared/tests/testDom';
import { playlistSyncDataRefreshEventName } from '../src/music/playlistSyncProgress';
import { usePlaylistSyncDetails } from '../src/music/usePlaylistSyncDetails';

const playlistId = 'playlist';
const idleLink: PlaylistSyncLink = {
  mappingId: 'mapping', service: 'spotify', servicePlaylistId: 'provider-playlist', externalAccountId: 'account',
  syncMode: 'bidirectional', state: 'active', lastSyncStatus: 'success', lastSyncedAt: '2026-12-28T13:00:00Z',
  nextAttemptAt: null, matchingProcessedCount: 0, matchingTotalCount: 0, unresolvedCount: 0, totalCount: 0,
  resolvedCount: 0, lastError: null, pendingName: null, canDeleteRemote: false,
};

function details(changes: Partial<PlaylistSyncLink> = {}, ...otherLinks: PlaylistSyncLink[]): PlaylistSyncDetails {
  return {
    playlistId, name: 'Playlist', syncEnabled: false, nextSyncAt: null, allowDuplicateTracks: false,
    links: [{ ...idleLink, ...changes }, ...otherLinks],
  };
}

function createPollingTest() {
  const { root, container, window, cleanup } = createTestRoot();
  const customEvent = Object.getOwnPropertyDescriptor(globalThis, 'CustomEvent')!;
  Object.defineProperty(globalThis, 'CustomEvent', { configurable: true, value: window.CustomEvent });
  let visibility = 'visible';
  Object.defineProperty(window.document, 'visibilityState', { get: () => visibility });
  jest.useFakeTimers();
  jest.setSystemTime(new Date('2026-12-29T13:00:00Z'));

  const refresh = jest.fn();
  window.addEventListener(playlistSyncDataRefreshEventName, refresh);
  let status = details();
  const respond = Object.assign(async () => Response.json(status), { preconnect: fetch.preconnect });
  const request = spyOn(globalThis, 'fetch').mockImplementation(respond);

  function mount(...action: Parameters<ReturnType<typeof usePlaylistSyncDetails>['perform']>) {
    function Playlist() {
      const { perform, error } = usePlaylistSyncDetails(playlistId);
      return <>
        <button type="button" onClick={() => void perform(...action)}>Run action</button>
        {error ? <p role="alert">{error}</p> : null}
      </>;
    }
    return act(async () => root.render(<Playlist />));
  }

  return {
    mount,
    request,
    refresh,
    error: () => container.querySelector('[role="alert"]')?.textContent,
    setStatus: (...update: Parameters<typeof details>) => { status = details(...update); },
    submit: () => act(async () => container.querySelector('button')!.click()),
    advance: (ms: number) => act(async () => { jest.advanceTimersByTime(ms); }),
    setVisibility: (next: string) => act(async () => {
      visibility = next;
      window.document.dispatchEvent(new window.Event('visibilitychange'));
    }),
    cleanup: async () => {
      try {
        await cleanup();
      } finally {
        window.removeEventListener(playlistSyncDataRefreshEventName, refresh);
        Object.defineProperty(globalThis, 'CustomEvent', customEvent);
        request.mockRestore();
        jest.useRealTimers();
      }
    },
  };
}

let polling: ReturnType<typeof createPollingTest>;
beforeEach(() => { polling = createPollingTest(); });
afterEach(() => polling.cleanup());

test('Sync all polls every two seconds for twelve seconds from acknowledgement and refreshes on completion', async () => {
  const { mount, advance, request, refresh, setStatus, submit } = polling;
  await mount('sync-all', () => playlistSyncApi.run(playlistId, null));
  await advance(60_000);
  expect(request).toHaveBeenCalledTimes(1);

  const queued = { lastSyncStatus: 'pending', nextAttemptAt: new Date().toISOString() };
  const acknowledgement = Promise.withResolvers<Response>();
  request.mockReturnValueOnce(acknowledgement.promise);
  await submit();
  await advance(4_000);
  expect(request).toHaveBeenCalledTimes(2);
  expect(request).toHaveBeenLastCalledWith('/api/music/playlists/playlist/sync/run', expect.objectContaining({
    method: 'POST', body: JSON.stringify({ service: null }),
  }));
  setStatus(queued);
  await act(async () => acknowledgement.resolve(Response.json(details(queued))));
  expect(refresh).not.toHaveBeenCalled();

  for (let poll = 1; poll <= 6; poll++) {
    if (poll === 2) setStatus({ lastSyncStatus: 'running' });
    await advance(1_999);
    expect(request).toHaveBeenCalledTimes(poll + 1);
    await advance(1);
    expect(request).toHaveBeenCalledTimes(poll + 2);
    expect(refresh).not.toHaveBeenCalled();
  }

  setStatus({ lastSyncedAt: new Date().toISOString() });
  await advance(4_999);
  expect(request).toHaveBeenCalledTimes(8);
  await advance(1);
  expect(request).toHaveBeenCalledTimes(9);
  expect(refresh).toHaveBeenCalledTimes(1);

  await advance(60_000);
  expect(request).toHaveBeenCalledTimes(9);
  expect(refresh).toHaveBeenCalledTimes(1);
});

test('a per-link sync refreshes when its acknowledgement already shows completion', async () => {
  const { mount, advance, request, refresh, setStatus, submit } = polling;
  await mount(`sync-${idleLink.mappingId}`, () => playlistSyncApi.run(playlistId, idleLink.service));
  setStatus({ lastSyncedAt: new Date().toISOString() });
  await submit();
  expect(request).toHaveBeenLastCalledWith('/api/music/playlists/playlist/sync/run', expect.objectContaining({
    method: 'POST', body: JSON.stringify({ service: idleLink.service }),
  }));
  expect(refresh).toHaveBeenCalledTimes(1);
  await advance(60_000);
  expect(request).toHaveBeenCalledTimes(2);
  expect(refresh).toHaveBeenCalledTimes(1);
});

test('Sync all refreshes when one link finishes in its acknowledgement and another is still running', async () => {
  const { mount, advance, request, refresh, setStatus, submit } = polling;
  const otherLink: PlaylistSyncLink = { ...idleLink, mappingId: 'other-mapping', service: 'youtube' };
  setStatus({}, otherLink);
  await mount('sync-all', () => playlistSyncApi.run(playlistId, null));
  setStatus({ lastSyncedAt: new Date().toISOString() }, { ...otherLink, lastSyncStatus: 'running' });
  await submit();
  expect(refresh).toHaveBeenCalledTimes(1);
  await advance(2_000);
  expect(request).toHaveBeenCalledTimes(3);
  expect(refresh).toHaveBeenCalledTimes(1);
});

test.each(['pending', 'rate_limited', 'error'])('manual sync with a future %s attempt waits until it is due', async (lastSyncStatus) => {
  const { mount, advance, request, refresh, setStatus, submit } = polling;
  await mount(`sync-${idleLink.mappingId}`, () => playlistSyncApi.run(playlistId, idleLink.service));
  setStatus({ lastSyncStatus, nextAttemptAt: new Date(Date.now() + 30_000).toISOString() });
  await submit();
  await advance(29_999);
  expect(request).toHaveBeenCalledTimes(2);
  expect(refresh).not.toHaveBeenCalled();
  await advance(1);
  expect(request).toHaveBeenCalledTimes(3);
});

test('a running per-link sync pauses polling while hidden and resumes at five seconds after the window expires', async () => {
  const { mount, advance, request, refresh, setStatus, submit, setVisibility } = polling;
  await mount(`sync-${idleLink.mappingId}`, () => playlistSyncApi.run(playlistId, idleLink.service));
  setStatus({ lastSyncStatus: 'running' });
  await submit();
  expect(refresh).not.toHaveBeenCalled();
  await advance(2_000);
  expect(request).toHaveBeenCalledTimes(3);

  await setVisibility('hidden');
  await advance(12_000);
  expect(request).toHaveBeenCalledTimes(3);
  await setVisibility('visible');
  expect(request).toHaveBeenCalledTimes(4);
  await advance(4_999);
  expect(request).toHaveBeenCalledTimes(4);
  await advance(1);
  expect(request).toHaveBeenCalledTimes(5);
});

test('saving an order surfaces the server error when the link shows different guidance', async () => {
  const { mount, error, request, setStatus, submit } = polling;
  const message = 'YouTube moved a song. Check its current position before choosing again.';
  await mount('order', () => playlistSyncApi.resolveOrder(playlistId, idleLink.mappingId, 'platform', 'order-token'));
  setStatus({ lastSyncStatus: 'error', issueCode: 'track_verification', lastError: message, orderDecisionPending: true });
  request.mockResolvedValueOnce(Response.json({ error: message }, { status: 409 }));
  await submit();
  expect(request).toHaveBeenCalledTimes(3);
  expect(error()).toBe(message);
});

test('a successful tokenized merge refreshes playlist data', async () => {
  const { mount, request, refresh, submit } = polling;
  await mount('recording-mapping',
    () => playlistSyncApi.decideRecording(playlistId, idleLink.mappingId, 'entry', 'merge-token', 'merge'));
  await submit();
  expect(request).toHaveBeenLastCalledWith('/api/music/playlists/playlist/sync/links/mapping/recording', expect.objectContaining({
    method: 'POST', body: JSON.stringify({ entryId: 'entry', previewToken: 'merge-token', decision: 'merge' }),
  }));
  expect(refresh).toHaveBeenCalledTimes(1);
});
