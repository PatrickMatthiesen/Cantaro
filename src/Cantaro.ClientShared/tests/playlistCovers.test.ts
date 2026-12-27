import { expect, spyOn, test } from 'bun:test';
import { indexPlatformCovers, indexPlaylistCovers, selectCover } from '../src/music/playlistCovers';
import { musicLibraryApi, type MusicLibraryPlaylist, type MusicLibrarySong } from '../src/music/services/musicLibraryApi';

const playlist: MusicLibraryPlaylist = {
  id: 'my-playlist', name: 'Road songs', entryCount: 6, allowDuplicateTracks: true,
  services: [
    { service: 'spotify', servicePlaylistId: 'one', artworkUrl: 'https://example.test/spotify' },
    { service: 'youtube', servicePlaylistId: 'two', artworkUrl: 'https://example.test/youtube' },
  ],
  customArtworkVersion: 'version',
};

function song(position: number, image: string, playlistId = playlist.id): MusicLibrarySong {
  return {
    id: String(position), title: image, artistCredits: [], albums: [], sourceIdentities: [],
    sourcePlatforms: [], platformLinks: [], thumbnailUrl: 'https://example.test/' + image,
    playlists: [{ entryId: String(position), playlistId, playlistName: 'Songs', position }],
  };
}

test('tries providers and the private cover before four distinct songs in entry order', () => {
  const songs = [song(8, 'e'), song(0, 'foreign', 'other'), song(3, 'b'), song(4, 'c'), song(1, 'a'), song(2, 'a'), song(5, 'd')];
  const cover = indexPlaylistCovers(songs)(playlist);
  const failed = new Set<string>();
  for (const candidate of ['https://example.test/spotify', 'https://example.test/youtube',
    '/api/music/library/playlists/my-playlist/artwork/version']) {
    expect(selectCover(cover, failed)).toEqual([candidate]);
    failed.add(candidate);
  }
  expect(selectCover(cover, failed)).toEqual(['a', 'b', 'c', 'd'].map(name => 'https://example.test/' + name));
  failed.add('https://example.test/b');
  expect(selectCover(cover, failed)).toEqual(['a', 'c', 'd', 'e'].map(name => 'https://example.test/' + name));
  expect(selectCover(indexPlaylistCovers(songs.reverse())(playlist), failed)).toEqual(selectCover(cover, failed));
});

test('one song uses its alternate thumbnail before falling back to an identity-only image and the bundled icon', () => {
  const track = song(0, 'album');
  track.sourceIdentities = [{ source: 'youtube', externalId: '0123456789a' }];
  const local = { ...playlist, customArtworkVersion: null, services: [] };
  const cover = indexPlaylistCovers([track])(local);
  const youtube = 'https://i.ytimg.com/vi/0123456789a/mqdefault.jpg';
  expect(selectCover(cover, new Set())).toEqual([youtube]);
  const failed = new Set([youtube]);
  expect(selectCover(cover, failed)).toEqual([track.thumbnailUrl!]);
  failed.add(track.thumbnailUrl!);
  const [generated] = selectCover(cover, failed);
  expect(generated).toStartWith('data:image/svg+xml,');
  expect(generated).not.toContain(playlist.id);
  const empty = indexPlaylistCovers([]);
  expect(selectCover(empty({ ...local, name: 'Changed' }), new Set())).toEqual([generated]);
  expect(selectCover(empty({ ...local, id: 'different' }), new Set())).not.toEqual([generated]);
  failed.add(generated);
  expect(selectCover(cover, failed)).toEqual([]);
});

test('custom artwork edits only target the authenticated local cover endpoint', async () => {
  const request = spyOn(globalThis, 'fetch').mockResolvedValue(new Response(null, { status: 204 }));
  try {
    const file = new File(['image'], 'cover.png', { type: 'image/png' });
    await musicLibraryApi.updatePlaylistArtwork(playlist.id, file);
    await musicLibraryApi.updatePlaylistArtwork(playlist.id, null);
    expect(request).toHaveBeenCalledTimes(2);
    const path = '/api/music/library/playlists/my-playlist/artwork';
    const [url, upload] = request.mock.calls[0];
    expect(url).toBe(path);
    expect(upload).toMatchObject({ method: 'PUT', credentials: 'include' });
    expect((upload?.body as FormData).get('image')).toBeInstanceOf(File);
    expect(request.mock.calls[1]).toEqual([path, { method: 'DELETE', credentials: 'include', body: undefined }]);
  } finally {
    request.mockRestore();
  }
});

test('linked platform directory, detail and library share fallback sources only for the current account', () => {
  const remote = { id: 'one', thumbnailUrl: 'https://example.test/expired', artworkAccountKey: 'current' };
  const linked = { ...playlist, services: [{ ...playlist.services[0], artworkAccountKey: 'current' }] };
  const cover = indexPlaylistCovers([song(0, 'a'), song(1, 'b')]);
  const platform = indexPlatformCovers('spotify', [linked], cover);
  const local = cover(linked);
  const directory = platform(remote);
  const detail = platform(remote, [{ artworkUrl: 'https://example.test/remote' }]);
  const failed = new Set([remote.thumbnailUrl, ...local.providers]);
  for (const sources of [directory, detail]) {
    expect(sources.id).toBe(local.id);
    expect(selectCover(sources, failed)).toEqual([local.custom!]);
    expect(selectCover(sources, new Set([...failed, local.custom!]))).toEqual(local.songs.flat());
  }
  const exhausted = new Set([...failed, local.custom!, ...local.songs.flat()]);
  expect(selectCover(detail, exhausted)).toEqual(['https://example.test/remote']);
  exhausted.add('https://example.test/remote');
  expect(selectCover(detail, exhausted)).toEqual(selectCover(directory, exhausted));
  for (const sources of [
    indexPlatformCovers('youtube', [linked], cover)(remote),
    indexPlatformCovers('spotify', [playlist], cover)(remote),
    platform({ ...remote, artworkAccountKey: 'other' }),
    platform({ ...remote, artworkAccountKey: undefined }),
  ]) {
    expect(sources.custom).toBeUndefined();
    expect(sources.providers).toEqual([remote.thumbnailUrl]);
    expect(sources.songs).toEqual([]);
    expect(sources.id).not.toBe(local.id);
  }
});
