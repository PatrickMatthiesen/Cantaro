import { expect, spyOn, test } from 'bun:test';
import { playlistSyncApi, type PlaylistSyncDetails } from '../../Cantaro.ClientShared/src/music/services/playlistSyncApi';

test('rechecks the selected link without a request body and returns the verified status', async () => {
  const details: PlaylistSyncDetails = {
    playlistId: 'owner/playlist', name: 'Playlist', syncEnabled: false, nextSyncAt: null, allowDuplicateTracks: false,
    links: [{
      mappingId: 'link#1', service: 'spotify', servicePlaylistId: 'existing', externalAccountId: 'account', syncMode: 'bidirectional',
      state: 'active', lastSyncStatus: 'pending', lastSyncedAt: null, nextAttemptAt: '2026-12-29T18:00:00Z', lastError: null,
      matchingProcessedCount: 0, matchingTotalCount: 0, unresolvedCount: 0, totalCount: 0, resolvedCount: 0,
      pendingName: null, canDeleteRemote: false,
    }],
  };
  const request = spyOn(globalThis, 'fetch').mockResolvedValueOnce(Response.json(details));
  try {
    await expect(playlistSyncApi.recheckLink('owner/playlist', 'link#1')).resolves.toEqual(details);
    expect(request).toHaveBeenCalledTimes(1);
    expect(request).toHaveBeenCalledWith('/api/music/playlists/owner%2Fplaylist/sync/links/link%231/recheck', expect.objectContaining({
      method: 'POST', credentials: 'include', body: undefined, headers: undefined,
    }));
  } finally {
    request.mockRestore();
  }
});

test('a lost response asks the owner to refresh without sending a second request', async () => {
  const request = spyOn(globalThis, 'fetch').mockRejectedValue(new TypeError('Failed to fetch'));
  try {
    await expect(playlistSyncApi.run('playlist', null)).rejects.toThrow('Refresh sync status before trying again.');
    expect(request).toHaveBeenCalledTimes(1);
    await expect(playlistSyncApi.get('playlist')).rejects.toThrow('Check your connection and try again.');
  } finally {
    request.mockRestore();
  }
});

test('playlist errors keep the reviewed action and hide raw gateway responses', async () => {
  const request = spyOn(globalThis, 'fetch')
    .mockResolvedValueOnce(Response.json({ code: 'order_preview_changed', error: 'Review the new order.' }, { status: 409 }))
    .mockResolvedValueOnce(new Response('<html>Gateway error</html>', { status: 502 }))
    .mockResolvedValueOnce(new Response('Not authenticated', { status: 401 }))
    .mockResolvedValueOnce(new Response('truncated{'));
  try {
    await expect(playlistSyncApi.resolveOrder('playlist', 'link', 'platform', 'preview')).rejects.toThrow('Review the new order.');
    await expect(playlistSyncApi.run('playlist', 'youtube')).rejects.toThrow('Refresh sync status');
    await expect(playlistSyncApi.get('playlist')).rejects.toThrow('Sign in to Cantaro again');
    await expect(playlistSyncApi.get('playlist')).rejects.toThrow('Couldn’t load playlist details.');
  } finally {
    request.mockRestore();
  }
});
