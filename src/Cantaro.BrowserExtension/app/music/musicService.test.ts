import { afterEach, describe, expect, it, vi } from 'vitest';
import { SETTINGS_STORAGE_KEY } from '../../platform/settings/settingsRepository';
import { cantaroApiClient } from '../../platform/api/cantaroApiClient';
import { openCantaroPage } from '../shell/openCantaroPage';
import { loadSongLyrics } from './musicService';

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('openCantaroPage', () => {
  it('opens paths against the configured unified base URL', async () => {
    const create = vi.fn().mockResolvedValue(undefined);
    vi.stubGlobal('browser', {
      storage: {
        local: {
          get: vi.fn().mockResolvedValue({
            [SETTINGS_STORAGE_KEY]: {
              baseUrl: 'https://cantaro.example.test/',
            },
          }),
          set: vi.fn().mockResolvedValue(undefined),
        },
      },
      tabs: { create },
    });

    await openCantaroPage('/music/songs/42');

    expect(create).toHaveBeenCalledWith({
      url: 'https://cantaro.example.test/music/songs/42',
    });
  });
});

it('loads library lyrics through the authenticated Cantaro API', async () => {
  const request = vi.spyOn(cantaroApiClient, 'request').mockResolvedValue(undefined);
  const song = { id: 'track:abc/123' };
  const controller = new AbortController();
  await loadSongLyrics(song.id, controller.signal);
  expect(request).toHaveBeenCalledWith('/api/music/tracks/abc%2F123/lyrics', { signal: controller.signal });
});
