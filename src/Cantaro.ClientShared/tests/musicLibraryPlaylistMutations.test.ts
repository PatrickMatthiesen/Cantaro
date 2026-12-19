import { afterEach, expect, test } from 'bun:test';
import { musicLibraryApi } from '../src/music/services/musicLibraryApi';

const originalFetch = globalThis.fetch;
afterEach(() => { globalThis.fetch = originalFetch; });

test('removes a playlist occurrence without requiring a canonical track ID', async () => {
  const requests: { url: string; method?: string }[] = [];
  globalThis.fetch = (async (input, init) => {
    requests.push({ url: String(input), method: init?.method });
    return new Response(null, { status: 204 });
  }) as typeof fetch;

  await musicLibraryApi.removePlaylistEntry('playlist', 'entry-two');

  expect(requests).toEqual([{ url: '/api/music/library/playlists/playlist/entries/entry-two', method: 'DELETE' }]);
});

test('adds a canonical song without a YouTube version query parameter', async () => {
  let request: { url: string; method?: string } | undefined;
  globalThis.fetch = (async (input, init) => {
    request = { url: String(input), method: init?.method };
    return new Response(null, { status: 204 });
  }) as typeof fetch;

  await musicLibraryApi.addSongToPlaylist('track:canonical', 'playlist');

  expect(request).toEqual({ url: '/api/music/library/playlists/playlist/songs/canonical', method: 'POST' });
});
