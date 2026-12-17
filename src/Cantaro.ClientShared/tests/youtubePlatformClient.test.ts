import { afterEach, expect, test } from 'bun:test';
import { youtubePlatformClient, isYouTubeReconnectRequiredError } from '../src/music/platforms/clients/youtubePlatformClient';
import { createPlatformApiError, isPlatformReconnectRequiredError } from '../src/music/platforms/clients/platformApiError';

const originalFetch = globalThis.fetch;

afterEach(() => {
  globalThis.fetch = originalFetch;
  youtubePlatformClient.clearCache();
});

function reconnectResponse(code: string) {
  return new Response(JSON.stringify({ code, error: 'Reconnect YouTube to continue.' }), {
    status: 409,
    headers: { 'Content-Type': 'application/json' },
  });
}

test.each(['platform_reconnect_required', 'youtube_reconnect_required'])(
  'playlist request recognizes %s', async (code) => {
    globalThis.fetch = (async () => reconnectResponse(code)) as typeof fetch;

    try {
      await youtubePlatformClient.refreshPlaylists();
      throw new Error('Expected reconnect error');
    } catch (error) {
      expect(isYouTubeReconnectRequiredError(error)).toBe(true);
      expect(isPlatformReconnectRequiredError(error)).toBe(true);
      expect((error as Error).message).toBe('Reconnect YouTube to continue.');
    }
  },
);

test('playlist songs recognize the generic reconnect code', async () => {
  globalThis.fetch = (async () => reconnectResponse('platform_reconnect_required')) as typeof fetch;

  try {
    await youtubePlatformClient.songs('playlist-1');
    throw new Error('Expected reconnect error');
  } catch (error) {
    expect(isYouTubeReconnectRequiredError(error)).toBe(true);
  }
});

test('a reconnect code for another platform stays an ordinary API error', async () => {
  const error = await createPlatformApiError('youtube', reconnectResponse('spotify_reconnect_required'), 'Fallback');

  expect(isYouTubeReconnectRequiredError(error)).toBe(false);
  expect(error.code).toBe('spotify_reconnect_required');
});

test('clearing the cache rejects an old account response and reloads the same playlist ID', async () => {
  const playlist = { id: 'shared-id', title: 'Playlist', itemCount: 1 };
  let resolveOldSongs!: (response: Response) => void;
  const oldSongsResponse = new Promise<Response>((resolve) => { resolveOldSongs = resolve; });
  let songRequests = 0;
  globalThis.fetch = (async (input: string) => {
    if (!input.endsWith('/songs')) return Response.json([playlist]);
    songRequests += 1;
    return songRequests === 1 ? oldSongsResponse : Response.json([{ id: 'new-account-song' }]);
  }) as typeof fetch;

  const [oldPlaylist] = await youtubePlatformClient.playlists();
  const oldSongs = oldPlaylist.songs();
  youtubePlatformClient.clearCache();
  const [newPlaylist] = await youtubePlatformClient.playlists();
  await expect(newPlaylist.songs()).resolves.toEqual([{ id: 'new-account-song' }]);

  resolveOldSongs(Response.json([{ id: 'old-account-song' }]));
  await expect(oldSongs).rejects.toHaveProperty('name', 'AbortError');
  await expect(oldPlaylist.songs()).rejects.toHaveProperty('name', 'AbortError');
  await expect(newPlaylist.songs()).resolves.toEqual([{ id: 'new-account-song' }]);
  expect(songRequests).toBe(2);
});

test('a late song response does not overwrite a newer refresh of the same playlist', async () => {
  let resolveFirst!: (response: Response) => void;
  const firstResponse = new Promise<Response>((resolve) => { resolveFirst = resolve; });
  let requests = 0;
  globalThis.fetch = (async () => {
    requests += 1;
    return requests === 1 ? firstResponse : Response.json([{ id: 'new-song' }]);
  }) as typeof fetch;

  const firstLoad = youtubePlatformClient.songs('playlist-id');
  await expect(youtubePlatformClient.songs('playlist-id', true)).resolves.toEqual([{ id: 'new-song' }]);
  resolveFirst(Response.json([{ id: 'old-song' }]));
  await firstLoad;
  await expect(youtubePlatformClient.songs('playlist-id')).resolves.toEqual([{ id: 'new-song' }]);
  expect(requests).toBe(2);
});
