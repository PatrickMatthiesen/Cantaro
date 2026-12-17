import { afterEach, describe, expect, mock, spyOn, test } from 'bun:test';
import { searchCantaro } from '../src/search/searchApi';

afterEach(() => mock.restore());

function successfulSearchResponse(): Response {
  return Response.json({
    query: 'teardrop',
    groups: {
      songs: { status: 'ok', items: [], hasMore: false },
      artists: { status: 'unavailable', items: [], hasMore: false },
      playlists: { status: 'ok', items: [], hasMore: false },
      media: { status: 'ok', items: [], hasMore: false },
    },
  });
}

describe('search API parameters', () => {
  test('preview searches omit provider discovery', async () => {
    const request = spyOn(globalThis, 'fetch').mockResolvedValue(successfulSearchResponse());

    await searchCantaro('teardrop', { limitPerGroup: 3 });

    const requestedUrl = String(request.mock.lastCall?.[0]);
    expect(requestedUrl).toContain('limitPerGroup=3');
    expect(requestedUrl).not.toContain('includeDiscovery');
  });

  test('expanded searches explicitly request provider discovery', async () => {
    const request = spyOn(globalThis, 'fetch').mockResolvedValue(successfulSearchResponse());

    await searchCantaro('teardrop', { includeDiscovery: true, limitPerGroup: 20 });

    const requestedUrl = String(request.mock.lastCall?.[0]);
    expect(requestedUrl).toContain('limitPerGroup=20');
    expect(requestedUrl).toContain('includeDiscovery=true');
  });
});
