import { expect, jest, spyOn, test } from 'bun:test';
import type { PlaylistHeldSong, PlaylistSyncDetails, PlaylistSyncLink } from '@cantaro/client-shared/music';
import { createMemoryHistory, createRootRoute, createRoute, createRouter, RouterContextProvider } from '@tanstack/react-router';
import { act } from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { createTestRoot } from '../../Cantaro.ClientShared/tests/testDom';
import { MusicPlaylistLinkRow } from '../src/music/MusicPlaylistLinkRow';
import { MusicPlaylistHeldSongs } from '../src/music/MusicPlaylistHeldSongs';
import { MusicPlaylistOutboundSync } from '../src/music/MusicPlaylistOutboundSync';
import { playlistSyncDataRefreshEventName } from '../src/music/playlistSyncProgress';
import { ConnectedMusicPlatformsContext } from '../src/music/useConnectedMusicPlatforms';
import { usePlaylistSyncDetails } from '../src/music/usePlaylistSyncDetails';

const legacyBindingError = 'The playlist binding changed during its read. Cantaro will refresh before syncing.';
const sourceObservedAt = '2026-12-28T15:00:00Z';
const erroredLink: PlaylistSyncLink = {
  mappingId: 'mapping', service: 'youtube', servicePlaylistId: 'provider-playlist', externalAccountId: 'account',
  syncMode: 'bidirectional', state: 'active', lastSyncStatus: 'error', issueCode: 'track_verification',
  lastSyncedAt: '2026-12-27T18:00:00Z', nextAttemptAt: null, matchingProcessedCount: 0, matchingTotalCount: 0,
  unresolvedCount: 173, resolvedCount: 272, totalCount: 445, lastError: legacyBindingError,
  pendingName: null, canDeleteRemote: false,
};
const heldSong: PlaylistHeldSong = {
  position: 6, entryId: 'original-entry', reason: 'duplicate_match', title: 'Rooftop Session', artist: 'Noon Chorus',
  platformUrl: 'https://www.youtube.com/watch?v=example-_12', localPosition: 0,
  otherTitle: 'Rooftop Studio', otherArtist: 'Noon Band', otherPosition: 4, otherEntryId: 'other-entry',
};
const emptyOrderComparison = { previewToken: 'order-preview-token', differences: [] };
const songsByEntryId = new Map([
  ['original-entry', { id: 'observation:saved-song', title: 'Rooftop Session', artist: 'Noon Chorus' }],
  ['other-entry', { id: 'track:other-song', title: 'Rooftop Studio', artist: 'Noon Band' }],
]);

function makeRouter() {
  const rootRoute = createRootRoute();
  const songRoute = createRoute({ getParentRoute: () => rootRoute, path: '/music/songs/$songId' });
  const playlist = createRoute({ getParentRoute: () => rootRoute, path: '/music/platforms/$platformId/playlists/$playlistId' });
  return createRouter({ routeTree: rootRoute.addChildren([songRoute, playlist]), history: createMemoryHistory() });
}

function renderRow(changes: Partial<PlaylistSyncLink>, busy = false) {
  return renderToStaticMarkup(
    <RouterContextProvider router={makeRouter()}>
      <MusicPlaylistLinkRow playlistId="playlist" playlistName="Playlist" link={{ ...erroredLink, ...changes }} linkCount={2} busy={busy} queueRequest={null} onAction={async () => true} songsByEntryId={songsByEntryId} />
    </RouterContextProvider>,
  );
}

function renderComparison(service: PlaylistSyncLink['service'], songs: PlaylistHeldSong[]) {
  return renderToStaticMarkup(<RouterContextProvider router={makeRouter()}>
    <MusicPlaylistHeldSongs service={service} songs={songs} songsByEntryId={songsByEntryId} panelId="held" onClose={() => undefined} busy={false} onDecision={() => undefined} />
  </RouterContextProvider>);
}

function button(html: string, label: string) {
  return html.match(/<button\b[^>]*>.*?<\/button>/g)?.find((markup) => markup.endsWith(`>${label}</button>`));
}

test('unavailable linked playlists offer a scoped check for both providers', () => {
  for (const [service, platform] of [['spotify', 'Spotify'], ['youtube', 'YouTube']] as const) {
    const changes = { service, state: 'missing', matchingProcessedCount: 1, matchingTotalCount: 5 };
    const html = renderRow({ ...changes, lastSyncStatus: 'success' });
    expect(html).toContain('Playlist unavailable');
    expect(html).toContain(`Check that you can open the playlist on ${platform}.`);
    expect(html).not.toContain('Synced');
    expect(html).not.toContain(legacyBindingError);
    expect(button(html, 'Check and sync')).toBeDefined();
    expect(button(html, 'Check and sync')).not.toContain('disabled=""');
    expect(button(html, 'Check and sync')).not.toContain('aria-busy="true"');
    expect(button(html, 'Sync now')).toBeUndefined();
    expect(button(renderRow(changes, true), 'Check and sync')).toContain('disabled=""');

    const disconnected = renderRow({ ...changes, reconnectRequired: true });
    expect(disconnected).toContain('Reconnect required');
    expect(button(disconnected, 'Reconnect')).toBeDefined();
    expect(button(disconnected, 'Check and sync')).toContain('disabled=""');

    const cooldown = renderRow({ ...changes, lastSyncStatus: 'rate_limited', nextAttemptAt: new Date(Date.now() + 60_000).toISOString() });
    expect(cooldown).toContain('Retry at');
    expect(button(cooldown, 'Check and sync')).toContain('disabled=""');

    const due = renderRow({ ...changes, lastSyncStatus: 'rate_limited', nextAttemptAt: new Date(Date.now() - 1).toISOString() });
    expect(button(due, 'Check and sync')).not.toContain('disabled=""');
  }
});

test('a just-created YouTube playlist shows a wait without prompting another sync', () => {
  const html = renderRow({ lastSyncStatus: 'pending', issueCode: 'awaiting_playlist', nextAttemptAt: new Date(Date.now() + 60_000).toISOString(), matchingProcessedCount: 1, matchingTotalCount: 5 });
  expect(html).toContain('Waiting for YouTube');
  expect(button(html, 'Sync now')).toContain('disabled=""');
  for (const text of ['Matching 1 of 5', 'failed', 'queued', 'Check and sync', 'role="alert"']) expect(html).not.toContain(text);
});

test('checking a missing link sends one request and reloads status when the check fails', async () => {
  const { root, container, window, cleanup } = createTestRoot();
  const customEvent = Object.getOwnPropertyDescriptor(globalThis, 'CustomEvent')!;
  Object.defineProperty(globalThis, 'CustomEvent', { configurable: true, value: window.CustomEvent });
  const missing = { ...erroredLink, state: 'missing', unresolvedCount: 0 };
  function details(link: PlaylistSyncLink): PlaylistSyncDetails {
    return { playlistId: 'playlist', name: 'Playlist', syncEnabled: false, nextSyncAt: null, allowDuplicateTracks: false, links: [link] };
  }
  const initialStatus = Promise.withResolvers<Response>();
  const checkResult = Promise.withResolvers<Response>();
  const cooldown = { ...missing, lastSyncStatus: 'rate_limited', nextAttemptAt: new Date(Date.now() + 60_000).toISOString() };
  const request = spyOn(globalThis, 'fetch')
    .mockReturnValueOnce(initialStatus.promise)
    .mockReturnValueOnce(checkResult.promise)
    .mockResolvedValueOnce(Response.json(details(missing)))
    .mockRejectedValueOnce(new TypeError('Failed to fetch'))
    .mockResolvedValueOnce(Response.json(details(cooldown)));
  function Playlist() {
    const state = usePlaylistSyncDetails('playlist');
    return <MusicPlaylistOutboundSync state={state} songsByEntryId={songsByEntryId} />;
  }
  function checkButton() {
    return [...container.querySelectorAll('button')].find((item) => item.textContent?.trim() === 'Check and sync');
  }

  try {
    await act(async () => root.render(<RouterContextProvider router={makeRouter()}>
      <ConnectedMusicPlatformsContext.Provider value={{ connectedPlatformIds: ['youtube'], isCheckingConnectedAccounts: false, ensureLoaded: () => {} }}>
        <Playlist />
      </ConnectedMusicPlatformsContext.Provider>
    </RouterContextProvider>));
    expect(container.textContent).toContain('Loading playlist links...');
    expect(checkButton()).toBeUndefined();
    await act(async () => initialStatus.resolve(Response.json(details(missing))));
    expect(checkButton()?.disabled).toBe(false);

    await act(async () => { checkButton()?.click(); checkButton()?.click(); });
    expect(request).toHaveBeenCalledTimes(2);
    expect(request).toHaveBeenLastCalledWith('/api/music/playlists/playlist/sync/links/mapping/recheck', expect.objectContaining({ method: 'POST', body: undefined }));
    expect(checkButton()?.disabled).toBe(true);
    expect(checkButton()?.getAttribute('aria-busy')).toBe('true');

    const unavailable = 'Cantaro still can’t open this playlist.';
    await act(async () => checkResult.resolve(Response.json({ code: 'playlist_unavailable', error: unavailable }, { status: 409 })));
    expect(container.textContent).toContain(unavailable);
    expect(container.textContent).toContain('Playlist unavailable');
    expect(container.textContent).not.toContain('Sync queued');
    expect(container.textContent).not.toContain('Synced');
    expect(checkButton()?.disabled).toBe(false);

    await act(async () => checkButton()?.click());
    expect(request).toHaveBeenCalledTimes(5);
    expect(request).toHaveBeenLastCalledWith('/api/music/playlists/playlist/sync', expect.objectContaining({ method: 'GET' }));
    expect(container.textContent).toContain('Refresh sync status before trying again.');
    expect(container.textContent).toContain('Playlist unavailable');
    expect(container.textContent).toContain('Retry at');
    expect(checkButton()?.disabled).toBe(true);
    expect(checkButton()?.getAttribute('aria-busy')).toBe('false');
  } finally {
    request.mockRestore();
    Object.defineProperty(globalThis, 'CustomEvent', customEvent);
    await cleanup();
  }
});

test.each([
  ['youtube', 'YouTube', 'spotify'],
  ['spotify', 'Spotify', 'youtube'],
] as const)('%s recheck resumes polling on return and shows the confirmed partial result', async (service, platform, otherService) => {
  const { root, container, window, cleanup } = createTestRoot();
  const customEvent = Object.getOwnPropertyDescriptor(globalThis, 'CustomEvent')!;
  Object.defineProperty(globalThis, 'CustomEvent', { configurable: true, value: window.CustomEvent });
  let visibility = 'visible';
  Object.defineProperty(window.document, 'visibilityState', { get: () => visibility });
  const refresh = jest.fn();
  window.addEventListener(playlistSyncDataRefreshEventName, refresh);
  jest.useFakeTimers();

  const now = Date.now();
  const missing = { ...erroredLink, service, state: 'missing' };
  const queued = { ...missing, state: 'active', lastSyncStatus: 'pending', issueCode: null, nextAttemptAt: new Date(now).toISOString() };
  const verifying = { ...queued, issueCode: 'verifying_changes', nextAttemptAt: new Date(now + 25_000).toISOString(),
    matchingProcessedCount: 5, matchingTotalCount: 5, sourceCount: 2, sourceObservedAt };
  const partial = { ...verifying, lastSyncStatus: 'partial', issueCode: null, nextAttemptAt: null, lastError: null,
    totalCount: 5, resolvedCount: 4, unresolvedCount: 1, sourceCount: 4, sourceObservedAt: new Date(now + 26_000).toISOString() };
  const otherLink: PlaylistSyncLink = { ...erroredLink, mappingId: otherService, service: otherService, lastSyncStatus: 'success',
    issueCode: null, lastError: null, unresolvedCount: 0 };
  function details(link: PlaylistSyncLink): Response {
    const result: PlaylistSyncDetails = { playlistId: 'playlist', name: 'Playlist', syncEnabled: false, nextSyncAt: null, allowDuplicateTracks: false, links: [link, otherLink] };
    return Response.json(result);
  }
  const request = spyOn(globalThis, 'fetch')
    .mockResolvedValueOnce(details(missing))
    .mockResolvedValueOnce(details(queued))
    .mockResolvedValueOnce(details(queued))
    .mockResolvedValueOnce(details(verifying))
    .mockResolvedValueOnce(details(verifying))
    .mockResolvedValueOnce(details(partial));
  function Playlist() {
    const state = usePlaylistSyncDetails('playlist');
    return <MusicPlaylistOutboundSync state={state} songsByEntryId={songsByEntryId} />;
  }
  function findButton(label: string) {
    return [...container.querySelectorAll('button')].find((item) => item.textContent?.trim() === label);
  }
  function setVisibility(next: string) {
    visibility = next;
    window.document.dispatchEvent(new window.Event('visibilitychange'));
  }
  function advance(ms: number) {
    return act(async () => { jest.advanceTimersByTime(ms); });
  }

  try {
    await act(async () => root.render(<RouterContextProvider router={makeRouter()}>
      <ConnectedMusicPlatformsContext.Provider value={{ connectedPlatformIds: ['youtube', 'spotify'], isCheckingConnectedAccounts: false, ensureLoaded: () => {} }}>
        <Playlist />
      </ConnectedMusicPlatformsContext.Provider>
    </RouterContextProvider>));
    const check = findButton('Check and sync');
    expect(check?.disabled).toBe(false);
    await act(async () => { check?.click(); check?.click(); });
    expect(findButton('Sync queued')?.disabled).toBe(true);
    expect(findButton('Queued')?.disabled).toBe(true);
    expect(refresh).toHaveBeenCalledTimes(1);
    await advance(5_000);
    expect(request).toHaveBeenCalledTimes(3);
    expect(findButton('Sync queued')?.disabled).toBe(true);

    await act(async () => setVisibility('hidden'));
    await advance(10_000);
    expect(request).toHaveBeenCalledTimes(3);
    await act(async () => setVisibility('visible'));
    expect(request).toHaveBeenCalledTimes(4);
    expect(container.textContent?.match(/Checking changes/g)).toHaveLength(1);
    expect([...container.querySelectorAll('[role="status"]')].some((element) => element.textContent === `Checking changes on ${platform}`)).toBe(true);
    expect(findButton('Sync all')?.disabled).toBe(true);
    expect(findButton('Sync now')?.disabled).toBe(true);
    for (const text of ['Matching 5 of 5', '173 unmatched', 'Check unmatched songs', `2 items on ${platform}`,
      'Sync queued', 'Sync failed', 'Retry at', legacyBindingError]) {
      expect(container.textContent).not.toContain(text);
    }

    await advance(9_999);
    expect(request).toHaveBeenCalledTimes(4);
    await advance(1);
    expect(request).toHaveBeenCalledTimes(5);
    expect(findButton('Sync now')?.disabled).toBe(true);
    await advance(5_000);
    expect(container.textContent).toContain('Partially synced');
    expect(container.textContent).toContain(`4 items on ${platform}`);
    expect(findButton('1 unmatched')?.disabled).toBe(false);
    expect(findButton('Sync all')?.disabled).toBe(false);
    expect(container.textContent).not.toContain('Checking changes');
    expect(refresh).toHaveBeenCalledTimes(2);

    await advance(60_000);
    expect(request.mock.calls.map(([, options]) => options?.method)).toEqual(['GET', 'POST', 'GET', 'GET', 'GET', 'GET']);
  } finally {
    await cleanup();
    jest.useRealTimers();
    window.removeEventListener(playlistSyncDataRefreshEventName, refresh);
    request.mockRestore();
    Object.defineProperty(globalThis, 'CustomEvent', customEvent);
  }
});

test('scheduled errors show a retry time and keep saved review accessible without stale counts', () => {
  const nextAttemptAt = new Date(Date.now() + 60 * 60 * 1000).toISOString();
  for (const [service, issueCode, label] of [
    ['youtube', 'track_verification', 'Couldn’t verify playlist tracks'],
    ['spotify', 'future_issue', 'Waiting to retry'],
    ['spotify', 'sync_failed', 'Waiting to retry'],
    ['youtube', undefined, 'Waiting to retry'],
  ] as const) {
    const html = renderRow({ service, issueCode, nextAttemptAt });
    expect(html).toContain(label);
    expect(html).toContain(`Retry at <time dateTime="${nextAttemptAt}"`);
    expect(button(html, 'Retry sync')).toContain('disabled=""');
    expect(button(html, 'Check unmatched songs')).toBeDefined();
    for (const text of [legacyBindingError, 'Sync failed', 'Sync now', '272 of 445', '173 unmatched', 'role="alert"']) {
      expect(html).not.toContain(text);
    }
  }
});

test('verification errors without a retry allow manual sync and only offer review with saved unmatched tracks', () => {
  const html = renderRow({ unresolvedCount: 0 });
  expect(html).toContain('Couldn’t verify playlist tracks');
  expect(html).toContain('Check the songs in the linked playlist, then retry sync.');
  expect(html).not.toContain(legacyBindingError);
  expect(button(html, 'Retry sync')).toBeDefined();
  expect(button(html, 'Retry sync')).not.toContain('disabled=""');
  expect(button(html, 'Check unmatched songs')).toBeUndefined();
});

test('unconfirmed Spotify changes offer a manual retry with guidance', () => {
  const lastError = 'Cantaro paused updates to avoid sending the same change twice. Check the linked playlist, then retry sync to verify it.';
  const html = renderRow({ service: 'spotify', issueCode: 'write_uncertain', lastError, sourceCount: 2, sourceObservedAt });
  expect(html).toContain('Playlist update could not be verified');
  expect(html).toContain(lastError);
  expect(button(html, 'Retry sync')).toContain('aria-busy="false"');
  expect(button(html, 'Retry sync')).not.toContain('disabled=""');
  for (const text of ['Checking changes', 'Sync failed', 'Retry at', '2 items on Spotify', '173 unmatched']) {
    expect(html).not.toContain(text);
  }
});

test('a due retry can be requested while status is still waiting for the scheduler', () => {
  const html = renderRow({ nextAttemptAt: '2026-01-01T00:00:00.000Z' });
  expect(html).toContain('Retry due since');
  expect(button(html, 'Retry sync')).toBeDefined();
  expect(button(html, 'Retry sync')).not.toContain('disabled=""');
});

test('an interrupted sync offers an immediate retry with guidance that respects import-only links', () => {
  const lastError = 'Retry sync to check the latest playlist before sending changes.';
  const html = renderRow({ issueCode: 'sync_interrupted', lastError });
  expect(html).toContain('Sync interrupted');
  expect(html).toContain(lastError);
  expect(html).not.toContain('Retry at');
  expect(button(html, 'Retry sync')).toBeDefined();
  expect(button(html, 'Retry sync')).not.toContain('disabled=""');

  const readOnly = renderRow({ issueCode: 'sync_interrupted', lastError, syncMode: 'import_only' });
  expect(readOnly).toContain('Retry sync to check the latest playlist.');
  expect(readOnly).not.toContain('sending changes');
});

test('paused automatic sync offers a manual sync unless the link needs reconnecting', () => {
  const paused = { lastSyncStatus: 'partial', issueCode: 'automatic_paused' };
  const html = renderRow(paused);
  expect(html).toContain('Automatic sync paused');
  expect(html).toContain('Choose Sync now to finish manually.');
  expect(html).not.toContain('173 unmatched');
  expect(html).not.toContain('Retry at');
  expect(html).not.toContain('role="alert"');
  expect(button(html, 'Sync now')).toBeDefined();
  expect(button(html, 'Sync now')).not.toContain('disabled=""');

  const readOnly = renderRow({ ...paused, syncMode: 'import_only' });
  expect(readOnly).toContain('Choose Sync now to check for changes on YouTube.');
  expect(readOnly).not.toContain('finish manually');

  const disconnected = renderRow({ ...paused, reconnectRequired: true });
  expect(disconnected).toContain('Reconnect required');
  expect(disconnected).not.toContain('Automatic sync paused');
  expect(disconnected).not.toContain('Choose Sync now');
  expect(button(disconnected, 'Reconnect')).toBeDefined();
  expect(button(disconnected, 'Sync now')).toContain('disabled=""');
});

test('successful sync, reconnect, cooldown, ordering and initialization retain their row controls', () => {
  const partial = renderRow({ lastSyncStatus: 'partial' });
  expect(partial).toContain('Partially synced');
  expect(partial).not.toContain('272 of 445 tracks');
  expect(button(partial, '173 unmatched')).toBeDefined();
  expect(button(partial, 'Sync now')).toBeDefined();

  const disconnected = renderRow({ reconnectRequired: true });
  expect(button(disconnected, 'Reconnect')).toBeDefined();
  expect(button(disconnected, 'Retry sync') ?? button(disconnected, 'Sync now')).toContain('disabled=""');

  const cooldown = renderRow({ service: 'spotify', lastSyncStatus: 'quota_limited', nextAttemptAt: new Date(Date.now() + 60_000).toISOString() });
  expect(cooldown).toContain('Spotify quota reached');
  expect(cooldown).toContain('Retry at');
  expect(button(cooldown, 'Sync now')).toContain('disabled=""');

  const order = renderRow({ lastSyncStatus: 'order_conflict', orderComparison: emptyOrderComparison });
  expect(button(order, 'Use Cantaro order')).toBeDefined();
  expect(button(order, 'Use YouTube order')).toBeDefined();
  const initialization = renderRow({ state: 'paused', lastSyncStatus: 'initialization_pending' });
  expect(initialization).toContain('First sync needs review');
  expect(button(initialization, 'Review retry')).toBeDefined();
});

test('persistent recording conflicts identify affected songs without advertising a scheduled retry', () => {
  for (const [service, issueCode, label] of [
    ['spotify', 'recording_conflict', 'Sync paused to protect saved matches'],
    ['youtube', 'duplicate_match', 'Sync paused to keep separate entries'],
  ] as const) {
    const html = renderRow({ service, issueCode, lastError: 'Playlist position 7 was affected.', unresolvedCount: 0 });
    expect(html).toContain(label);
    expect(html).toContain('Playlist position 7 was affected.');
    expect(html).not.toContain('role="alert"');
    const withUnmatched = renderRow({ service, issueCode, lastError: 'Playlist position 7 was affected.' });
    expect(button(withUnmatched, 'Check unmatched songs')).toBeDefined();
    expect(html).not.toContain('Retry at');
    expect(button(html, 'Retry sync')).toBeDefined();
    expect(button(html, 'Check unmatched songs')).toBeUndefined();
  }
});

test('a read with held songs shows the checked time and separate review controls', () => {
  const html = renderRow({ lastSyncStatus: 'partial', heldSongs: [heldSong], sourceCount: 423, sourceObservedAt });
  expect(html).toContain('Possible duplicate');
  expect(html).toContain('Other songs can still be added, moved, or removed.');
  expect(html).toContain('423 items on YouTube');
  expect(html).toContain(`Checked <time dateTime="${sourceObservedAt}"`);
  expect(html).not.toContain(`dateTime="${erroredLink.lastSyncedAt}"`);
  const trigger = button(html, 'Compare 1 match');
  expect(trigger).toContain('aria-expanded="false"');
  expect(trigger).toContain('aria-label="Compare 1 match in YouTube sync"');
  const panelId = trigger?.match(/aria-controls="([^"]+)"/)?.[1];
  expect(panelId).toBeDefined();
  expect(html).toContain(`<div id="${panelId}" hidden=""`);
  expect(button(html, 'Check other unmatched songs')).toBeDefined();
  expect(button(html, 'Sync now')).toBeDefined();
  for (const text of ['Rooftop Session', 'Moves and removals are on hold', 'Partially synced', '272 of 445', '173 unmatched', legacyBindingError, 'Retry sync', 'role="alert"']) {
    expect(html).not.toContain(text);
  }
});

test('the comparison links the YouTube duplicate and both Cantaro entries by ID', () => {
  const html = renderComparison('youtube', [heldSong]);
  expect(html).toContain('aria-labelledby="held-heading"');
  expect(html).toContain('id="held-heading" tabindex="-1"');
  expect(html).toContain('aria-label="Close YouTube recording comparison"');
  expect(html).toContain('YouTube recording decisions');
  expect(button(html, 'Keep separate')).toBeUndefined();
  expect(html).toContain('Possible duplicate · YouTube position 7');
  expect(html).toContain(`href="${heldSong.platformUrl}" target="_blank" rel="noopener noreferrer"`);
  expect(html).toContain('playlist position 7, opens in a new tab');
  expect(html).toMatch(/href="\/music\/songs\/observation(?:%3A|:)saved-song"[^>]*><span[^>]*>Rooftop Session/);
  expect(html).toMatch(/href="\/music\/songs\/track(?:%3A|:)other-song"[^>]*><span[^>]*>Rooftop Studio/);
  expect(html).toContain('Saved song · Cantaro position 1');
  expect(html).toContain('Already in this playlist · Cantaro position 5');
  expect(html).not.toContain('Last playlist read');
});

test('comparison lists the saved song and another possible recording even when only one can be opened', () => {
  const html = renderComparison('spotify', [{
    ...heldSong, reason: 'recording_conflict', otherEntryId: undefined, otherPosition: null,
    platformUrl: 'https://open.spotify.com/track/1s2Hne87WusMUF2fkAqSLF',
  }]);
  expect(html).toContain('Open on Spotify');
  expect(html).toContain('Saved match in Cantaro · Cantaro position 1');
  expect(html).toContain('Catalog match in Cantaro</p>');
  expect(html).toContain('Spotify recording decisions');
  expect(html).toContain('Rooftop Studio');
  expect(html.match(/<a\b/g)).toHaveLength(2);
  expect(html).not.toContain('other-song');
  expect(html).not.toContain('Possible duplicate');
  expect(html).not.toContain('Retry');
});

test('recording actions require a token and saved choices stay distinct from pending matches', () => {
  const saved = { ...heldSong, decision: 'keep' as const, previewToken: 'undo-token' };
  const savedRow = renderRow({ lastSyncStatus: 'partial', heldSongs: [saved] });
  expect(button(savedRow, '1 saved choice')).toBeDefined();
  expect(button(savedRow, '173 unmatched')).toBeDefined();
  const mixed = renderRow({ lastSyncStatus: 'partial', heldSongs: [saved, { ...heldSong, position: 9 }] });
  expect(button(mixed, 'Compare 1 match · 1 saved choice')).toBeDefined();
  expect(button(mixed, 'Check other unmatched songs')).toBeDefined();

  const savedComparison = renderComparison('youtube', [saved]);
  expect(button(savedComparison, 'Undo')).toBeDefined();
  expect(savedComparison).toContain('Kept separate');
  expect(savedComparison).not.toContain('Possible duplicate');
  expect(savedComparison).not.toContain('undo-token');
  const spotify = { ...heldSong, reason: 'recording_conflict' };
  const spotifyComparison = renderComparison('spotify', [{ ...spotify, previewToken: 'spotify-token', versionLabel: 'No version tag', otherVersionLabel: 'Remix' },
    { ...spotify, decision: 'keep', position: 9, previewToken: 'undo-token' }]);
  expect(button(spotifyComparison, 'Keep saved match')).toBeDefined();
  expect(button(spotifyComparison, 'Undo')).toBeDefined();
  expect(spotifyComparison.split('Choose Keep saved match if the saved recording is correct. This leaves Spotify unchanged. Undo reopens the comparison.')).toHaveLength(2);
  expect(spotifyComparison).toContain('Saved match in Cantaro · No version tag · Cantaro position 1');
  expect(spotifyComparison).toContain('Catalog match in Cantaro · Remix · Cantaro position 5');
  expect(button(renderComparison('spotify', [{ ...spotify, previewToken: ' ' }]), 'Keep saved match')).toBeUndefined();
  expect(button(renderComparison('youtube', [{ ...saved, previewToken: null }]), 'Undo')).toBeUndefined();
});

test('only an eligible YouTube recording with a token offers to merge in Cantaro', () => {
  const song = { ...heldSong, canMerge: true, previewToken: 'reviewed-token' };
  const eligible = renderComparison('youtube', [song]);
  expect(button(eligible, 'Merge in Cantaro')).toBeDefined();
  expect(button(eligible, 'Keep separate')).toBeDefined();
  expect(eligible).toContain('Merge these two entries into one in Cantaro. No songs will be removed from linked playlists.');
  expect(eligible).not.toContain('reviewed-token');
  expect(button(renderComparison('youtube', [{ ...song, previewToken: null }]), 'Merge in Cantaro')).toBeUndefined();
  expect(button(renderComparison('spotify', [{ ...song, reason: 'recording_conflict' }]), 'Merge in Cantaro')).toBeUndefined();
  const ineligible = renderComparison('youtube', [{ ...song, canMerge: false }]);
  expect(button(ineligible, 'Keep separate')).toBeDefined();
  expect(button(ineligible, 'Merge in Cantaro')).toBeUndefined();
  expect(ineligible).toContain('You can leave it under review.');
});

test('all saved recording choices keep checked totals and give way to independent sync issues', () => {
  const saved = { ...heldSong, decision: 'keep' as const, previewToken: 'undo-token' };
  const link = { lastSyncStatus: 'partial', issueCode: null, unresolvedCount: 0,
    sourceCount: 423, sourceObservedAt, heldSongs: [saved] };
  const html = renderRow(link);
  expect(button(html, '1 saved choice')).toBeDefined();
  expect(html).toContain('423 items on YouTube');
  expect(html).toContain(`Checked <time dateTime="${sourceObservedAt}"`);
  for (const text of ['Possible duplicate', 'Partially synced', 'Synced', 'Other songs can still be', 'role="alert"']) {
    expect(html).not.toContain(text);
  }

  const unresolved = renderRow({ ...link, unresolvedCount: 2 });
  expect(unresolved).toContain('Partially synced');
  expect(button(unresolved, '2 unmatched')).toBeDefined();
  const limited = renderRow({ ...link, lastSyncStatus: 'rate_limited', nextAttemptAt: new Date(Date.now() + 60_000).toISOString() });
  expect(limited).toContain('Waiting for YouTube');
  expect(button(limited, 'Sync now')).toContain('disabled=""');
  expect(button(limited, '1 saved choice')).toBeDefined();
  const order = renderRow({ ...link, lastSyncStatus: 'order_conflict', orderComparison: emptyOrderComparison });
  expect(order).toContain('Order needs review');
  expect(button(order, 'Use Cantaro order')).toBeDefined();
  expect(order).not.toContain('New songs can still be added');
  const partial = renderRow({ ...link, issueCode: 'repeated_items' });
  expect(partial).toContain('Repeated songs kept in place');
  expect(partial).toContain('Allow duplicate tracks');
});

test('keeping, undoing and refreshing stale recording choices uses the playlist status response', async () => {
  const { root, container, window, cleanup } = createTestRoot();
  const customEvent = Object.getOwnPropertyDescriptor(globalThis, 'CustomEvent')!;
  Object.defineProperty(globalThis, 'CustomEvent', { configurable: true, value: window.CustomEvent });
  let refreshes = 0;
  window.addEventListener(playlistSyncDataRefreshEventName, () => { refreshes++; });
  const pending = { ...heldSong, previewToken: 'reviewed-token' };
  function details(song: PlaylistHeldSong): PlaylistSyncDetails {
    return { playlistId: 'playlist', name: 'Playlist', syncEnabled: false, nextSyncAt: null, allowDuplicateTracks: false,
      links: [{ ...erroredLink, lastSyncStatus: 'partial', issueCode: song.decision === 'keep' ? null : 'duplicate_match',
        lastError: null, unresolvedCount: 0, heldSongs: [song] }] };
  }
  const request = spyOn(globalThis, 'fetch')
    .mockResolvedValueOnce(Response.json(details(pending)))
    .mockResolvedValueOnce(Response.json(details({ ...pending, previewToken: 'undo-token', decision: 'keep' })))
    .mockResolvedValueOnce(Response.json(details(pending)))
    .mockResolvedValueOnce(Response.json({ error: 'Recording changed. Review it again.' }, { status: 409 }))
    .mockResolvedValueOnce(Response.json(details({ ...pending, previewToken: null, otherTitle: 'New candidate', otherEntryId: null })));
  function Playlist() {
    const state = usePlaylistSyncDetails('playlist');
    return <MusicPlaylistOutboundSync state={state} songsByEntryId={songsByEntryId} />;
  }
  async function click(label: string) {
    const control = [...container.querySelectorAll('button')].find((item) => item.textContent?.trim() === label);
    expect(control).toBeDefined();
    await act(async () => control?.click());
  }

  try {
    await act(async () => root.render(<RouterContextProvider router={makeRouter()}>
      <ConnectedMusicPlatformsContext.Provider value={{ connectedPlatformIds: ['youtube'], isCheckingConnectedAccounts: false, ensureLoaded: () => {} }}>
        <Playlist />
      </ConnectedMusicPlatformsContext.Provider>
    </RouterContextProvider>));
    await click('Compare 1 match');
    await click('Keep separate');
    const recordingUrl = '/api/music/playlists/playlist/sync/links/mapping/recording';
    expect(request).toHaveBeenLastCalledWith(recordingUrl, expect.objectContaining({ method: 'POST', body: JSON.stringify({
      entryId: 'original-entry', previewToken: 'reviewed-token', decision: 'keep',
    }) }));
    expect(container.textContent).toContain('1 saved choice');
    expect(container.textContent).not.toContain('Possible duplicate');
    expect(container.textContent).not.toContain('Other songs can still be');
    await click('Undo');
    expect(request).toHaveBeenLastCalledWith(recordingUrl, expect.objectContaining({ method: 'POST', body: JSON.stringify({
      entryId: 'original-entry', previewToken: 'undo-token', decision: 'undo',
    }) }));
    expect(container.textContent).toContain('Compare 1 match');
    await click('Keep separate');
    expect(request).toHaveBeenCalledTimes(5);
    expect(request).toHaveBeenLastCalledWith('/api/music/playlists/playlist/sync', expect.objectContaining({ method: 'GET' }));
    expect(container.querySelector('[role="alert"]')?.textContent).toContain('Recording changed. Review it again.');
    expect(container.textContent).toContain('New candidate');
    expect(container.textContent).toContain('Use Sync now to refresh the comparison.');
    expect(container.textContent).not.toContain('Keep separate');
    expect(refreshes).toBe(2);
  } finally {
    Object.defineProperty(globalThis, 'CustomEvent', customEvent);
    request.mockRestore();
    await cleanup();
  }
});

test('missing entry IDs, stale positions and unsafe provider URLs do not become links', () => {
  const earlier: PlaylistHeldSong = {
    ...heldSong, position: 1, entryId: 'earlier-entry', reason: 'recording_conflict', title: 'Earlier Song', artist: null,
    platformUrl: 'https://www.youtube.com.evil.example/watch?v=example-_12',
    localPosition: null, otherTitle: null, otherArtist: null, otherPosition: null, otherEntryId: 'missing-entry',
  };
  const future: PlaylistHeldSong = {
    ...earlier, position: 9, entryId: 'future-entry', title: 'Another Song', reason: 'binding.future_reason', platformUrl: 'javascript:example()',
    otherTitle: 'Another Recording',
  };
  const wrongService = { ...earlier, position: 4, platformUrl: 'https://open.spotify.com/track/1s2Hne87WusMUF2fkAqSLF' };
  const html = renderComparison('youtube', [future, wrongService, earlier]);
  expect(html.indexOf('Earlier Song')).toBeLessThan(html.indexOf('Another Song'));
  for (const text of ['YouTube position 2', 'YouTube position 10', 'Another Recording']) expect(html).toContain(text);
  expect(html).not.toContain('<a ');
  expect(html).not.toContain(future.reason);
  expect(html).not.toContain(future.entryId);
  expect(html).not.toContain('Cantaro position');
});

test('optional holds preserve review controls and provider waits', () => {
  for (const heldSongs of [undefined, null, []]) {
    const old = renderRow({ lastSyncStatus: 'partial', heldSongs });
    expect(old).toContain('Partially synced');
    expect(old).not.toContain('Compare ');
  }

  const heldSongs = [heldSong, { ...heldSong, position: 9 }];
  const disconnected = renderRow({ service: 'spotify', lastSyncStatus: 'partial', reconnectRequired: true, heldSongs });
  expect(button(disconnected, 'Reconnect')).toBeDefined();
  expect(button(disconnected, 'Sync now')).toContain('disabled=""');
  expect(button(disconnected, 'Compare 2 matches')).toContain('aria-label="Compare 2 matches in Spotify sync"');

  const cooldown = renderRow({ lastSyncStatus: 'rate_limited', nextAttemptAt: new Date(Date.now() + 60_000).toISOString(), heldSongs });
  expect(cooldown).toContain('Retry at');
  expect(button(cooldown, 'Sync now')).toContain('disabled=""');
  expect(button(cooldown, 'Compare 2 matches')).toBeDefined();
});

test('Spotify quota wait shows the local retry time, paused progress and genuine decisions together', () => {
  const nextAttemptAt = new Date(Date.now() + 21_511_000).toISOString();
  const heldSongs = Array.from({ length: 13 }, (_, index) => ({
    ...heldSong, position: index, reason: 'recording_conflict',
  }));
  const html = renderRow({ service: 'spotify', lastSyncStatus: 'quota_limited', nextAttemptAt,
    matchingProcessedCount: 272, matchingTotalCount: 445, heldSongs, orderDecisionPending: true });
  const localTime = new Date(nextAttemptAt).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'long' });
  expect(html).toContain(`Retry at <time dateTime="${nextAttemptAt}">${localTime}</time>`);
  expect(html).toContain('Matching progress · 272 of 445 checked');
  expect(button(html, 'Compare 13 matches')).toBeDefined();
  expect(button(html, 'Check other unmatched songs')).toBeDefined();
  expect(button(html, 'Use Spotify order')).toContain('disabled=""');
  expect(html).not.toContain('173 unmatched');
});

test('partial outcomes show neutral status and only offer applicable guidance', () => {
  for (const [issueCode, detail] of [
    ['unavailable_items', 'New songs can still be added to Spotify.'],
    ['repeated_items', 'Allow duplicate tracks'],
    ['linked_recording_conflict', 'Other songs can still be added, moved, or removed.'],
    ['verification_pending', 'Waiting for song details'],
  ]) {
    const html = renderRow({ service: 'spotify', lastSyncStatus: 'partial', issueCode, lastError: null,
      sourceCount: 416, sourceObservedAt, unresolvedCount: 0 });
    expect(html).toContain('416 items on Spotify');
    expect(html).toContain(detail);
    expect(html).not.toContain('role="alert"');
    expect(html).not.toContain('Sync failed');
    expect(html).not.toContain('Retry sync');
  }
});

test('checked totals use only provider snapshots with observation times', () => {
  const success = renderRow({ lastSyncStatus: 'success', sourceCount: 1, sourceObservedAt });
  expect(success).toContain('1 item on YouTube');
  expect(button(success, '173 unmatched')).toBeDefined();
  const empty = renderRow({ lastSyncStatus: 'success', sourceCount: 0, sourceObservedAt });
  expect(empty).toContain('0 items on YouTube');

  for (const changes of [
    { lastSyncStatus: 'success', sourceObservedAt: undefined },
    { lastSyncStatus: 'success', sourceObservedAt: 'invalid' },
    { lastSyncStatus: 'error', sourceObservedAt },
    { lastSyncStatus: 'partial', state: 'paused', sourceObservedAt },
  ]) {
    const html = renderRow({ sourceCount: 423, ...changes });
    for (const text of ['423 items on YouTube', 'Checked', '272 of 445', erroredLink.lastSyncedAt!]) expect(html).not.toContain(text);
  }
});

test('a complete read waiting for another service never reports an earlier sync as successful', () => {
  for (const service of ['youtube', 'spotify'] as const) {
    const html = renderRow({ service, lastSyncStatus: 'partial', issueCode: 'linked_read_incomplete',
      sourceCount: 423, sourceObservedAt });
    expect(html).toContain(service === 'youtube' ? 'Waiting for Spotify' : 'Waiting for YouTube');
    for (const label of ['Synced', 'Additions only', '173 unmatched', 'Sync failed']) expect(html).not.toContain(label);
  }
});

test('an uncertain linked update does not report an earlier unmatched count', () => {
  const html = renderRow({ lastSyncStatus: 'partial', issueCode: 'linked_write_uncertain', sourceCount: 423, sourceObservedAt });
  expect(html).toContain('Another playlist has an unverified update');
  expect(html).toContain('423 items on YouTube');
  expect(button(html, 'Check unmatched songs')).toBeDefined();
  expect(html).not.toContain('173 unmatched');
});

test('a queued order refresh keeps the decision visible and prevents a second submission', () => {
  const order = { lastSyncStatus: 'order_conflict', orderComparison: emptyOrderComparison };
  const nextAttemptAt = new Date().toISOString();
  const queued = renderRow({ ...order, nextAttemptAt });
  expect(button(queued, 'Queued')).toContain('disabled=""');
  expect(button(queued, 'Use Cantaro order')).toContain('disabled=""');
  expect(button(queued, 'Use YouTube order')).toContain('disabled=""');
  const queuedWithoutToken = renderRow({ lastSyncStatus: 'order_conflict', nextAttemptAt });
  expect(button(queuedWithoutToken, 'Queued')).toContain('disabled=""');
  expect(button(queuedWithoutToken, 'Use Cantaro order')).toContain('disabled=""');
  expect(button(queuedWithoutToken, 'Use YouTube order')).toContain('disabled=""');
  expect(queuedWithoutToken).not.toContain('Choose Sync now');
  const disconnected = renderRow({ ...order, reconnectRequired: true });
  expect(button(disconnected, 'Reconnect')).toBeDefined();
  expect(button(disconnected, 'Use Cantaro order')).toContain('disabled=""');
  expect(button(disconnected, 'Use YouTube order')).toContain('disabled=""');
});

test('an unresolved order remains visible but cannot be chosen until sync restores the conflict status', () => {
  for (const [lastSyncStatus, guidance] of [
    ['error', 'Choose Retry sync to refresh the order comparison.'],
    ['running', 'Wait for sync to finish before choosing an order.'],
  ]) {
    for (const orderComparison of [undefined, emptyOrderComparison]) {
      const html = renderRow({ lastSyncStatus, orderDecisionPending: true, orderComparison });
      expect(button(html, 'Use Cantaro order')).toContain('disabled=""');
      expect(button(html, 'Use YouTube order')).toContain('disabled=""');
      expect(html).toContain(guidance);
    }
    expect(button(renderRow({ lastSyncStatus }), 'Use Cantaro order')).toBeUndefined();
  }
  expect(button(renderRow({ lastSyncStatus: 'success', orderDecisionPending: false }), 'Use YouTube order')).toBeUndefined();
  const missing = renderRow({ state: 'missing', lastSyncStatus: 'error', orderDecisionPending: true });
  expect(missing).toContain('Check and sync to refresh the order comparison.');
  expect(button(missing, 'Use Cantaro order')).toContain('disabled=""');
  expect(button(missing, 'Use YouTube order')).toContain('disabled=""');
});

test('order choices remain available with protected recordings and repeated songs', () => {
  const additions = 'New songs can still be added. Protected recordings stay in place.';
  for (const [changes, guidance] of [
    [{ heldSongs: [heldSong] }, additions],
    [{ issueCode: 'linked_recording_conflict' }, additions],
    [{ issueCode: 'repeated_items' }, 'New songs can still be added. Repeated songs stay in place.'],
    [{ issueCode: 'linked_read_incomplete' }, 'Another playlist still needs to finish syncing.'],
  ] satisfies [Partial<PlaylistSyncLink>, string][]) {
    const html = renderRow({ lastSyncStatus: 'order_conflict', orderComparison: emptyOrderComparison, ...changes });
    expect(html).toContain(guidance);
    expect(button(html, 'Use Cantaro order')).toBeDefined();
    expect(button(html, 'Use YouTube order')).toBeDefined();
  }
});

test('order conflicts disclose the two positions and their songs before either order choice', () => {
  const html = renderRow({ service: 'spotify', lastSyncStatus: 'order_conflict', orderComparison: {
    previewToken: 'order-preview-token',
    differences: [
      { cantaroEntryId: 'original-entry', cantaroPosition: 0, platformEntryId: 'other-entry', platformPosition: 2 },
      { cantaroEntryId: 'other-entry', cantaroPosition: 3, platformEntryId: 'missing-entry', platformPosition: 4 },
    ],
  } }, true);
  const comparison = html.match(/<details class="[^"]*">.*?<\/details>/)?.[0] ?? '';
  expect(comparison).toMatch(/<summary aria-label="Compare song order with Spotify"[^>]*>Compare song order<\/summary>/);
  expect(comparison).toMatch(/<th scope="col"[^>]*>Cantaro<\/th><th scope="col"[^>]*>Spotify<\/th>/);
  const cells = comparison.match(/<td\b[^>]*>.*?<\/td>/g) ?? [];
  expect(cells).toHaveLength(4);
  for (const text of ['Position 1', 'Rooftop Session', 'Noon Chorus']) expect(cells[0]).toContain(text);
  for (const text of ['Position 3', 'Rooftop Studio', 'Noon Band']) expect(cells[1]).toContain(text);
  for (const text of ['Position 5', 'Unknown song']) expect(cells[3]).toContain(text);
  expect(html).not.toContain('order-preview-token');
  expect(html).not.toContain('missing-entry');
  expect(html.indexOf('</details>')).toBeLessThan(html.indexOf('Use Cantaro order'));
  expect(button(html, 'Use Cantaro order')).toContain('disabled=""');
  expect(button(html, 'Use Spotify order')).toContain('disabled=""');
});

test('an order conflict without a token keeps both choices disabled until another sync', () => {
  for (const orderComparison of [undefined, null, { previewToken: '', differences: [] }, { previewToken: ' ', differences: [] }]) {
    const html = renderRow({ lastSyncStatus: 'order_conflict', orderComparison });
    expect(html).not.toContain('Compare song order');
    expect(html).toContain('Choose Sync now to refresh the order comparison.');
    expect(html.match(/Sync now<\/button>/g)).toHaveLength(1);
    expect(button(html, 'Sync now')).not.toContain('disabled=""');
    expect(button(html, 'Use Cantaro order')).toContain('disabled=""');
    expect(button(html, 'Use YouTube order')).toContain('disabled=""');
  }
});

test('a complete comparison with no comparable differences enables both order choices without an empty table', () => {
  const html = renderRow({ lastSyncStatus: 'order_conflict', orderComparison: emptyOrderComparison });
  expect(html).not.toContain('Compare song order');
  expect(html).not.toContain('refresh the order comparison');
  expect(html).toContain('The chosen order may sync to linked platforms that accept changes.');
  for (const label of ['Use Cantaro order', 'Use YouTube order']) {
    expect(button(html, label)).toBeDefined();
    expect(button(html, label)).not.toContain('disabled=""');
  }
});

test('Spotify order choices are disabled while some items cannot be verified', () => {
  for (const [issueCode, guidance] of [
    ['unavailable_items', 'This Spotify playlist contains local files or unavailable items. New songs can still be added to Spotify.'],
    ['verification_pending', 'Cantaro is waiting for Spotify to verify some songs.'],
  ]) {
    const html = renderRow({ service: 'spotify', lastSyncStatus: 'order_conflict', issueCode, heldSongs: [heldSong],
      orderComparison: emptyOrderComparison });
    expect(html).toContain('Order choices on hold');
    expect(html).toMatch(/<p role="status"[^>]*>[^<]+/);
    expect(html).toContain(guidance);
    expect(button(html, 'Use Cantaro order')).toContain('disabled=""');
    expect(button(html, 'Use Spotify order')).toContain('disabled=""');
    expect(button(html, 'Sync now')).toBeDefined();
    expect(button(html, 'Compare 1 match')).toBeDefined();
    expect(html).not.toContain('role="alert"');
    expect(html).not.toContain('Try syncing again');
    expect(html).not.toContain('refresh the order comparison');
  }
});
