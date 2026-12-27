import { expect, test } from 'bun:test';
import { renderToStaticMarkup } from 'react-dom/server';
import { createMemoryHistory, createRootRoute, createRouter, Navigate, RouterContextProvider } from '@tanstack/react-router';
import { musicLibraryApi, type MusicLibraryArtist, type MusicLibrarySong } from '@cantaro/client-shared/music';
import { ArtistResult } from '../src/music/MusicArtistPage';
import { ArtistNames } from '../src/music/ArtistNames';
import { MusicPlaybackProvider } from '../src/music/playback/MusicPlaybackContext';
import { artistOptions, songsByArtist } from '../src/music/artistFilter';
import { SongCreditsSection } from '../src/music/SongCreditsSection';

const song: MusicLibrarySong = {
  id: 'track:duet', title: 'Duet', albums: [], sourceIdentities: [], sourcePlatforms: [], platformLinks: [],
  playlists: [{ playlistId: 'one', playlistName: 'Saved', entryId: 'entry', position: 0 }],
  artistCredits: [
    { artistId: 'guest', position: 1, name: 'Guest', creditedName: 'The Guest', role: 'featured' },
    { artistId: 'lead', position: 0, name: 'Lead', creditedName: 'Lead', role: 'primary', joinPhrase: ' feat. ' },
    { position: 2, name: 'Unresolved', creditedName: 'Unresolved', role: 'producer' },
  ],
};
const artist: MusicLibraryArtist = { id: 'guest', name: 'Guest', providers: [], songs: [song] };

function renderArtist(value: MusicLibraryArtist) {
  const router = createRouter({ routeTree: createRootRoute(), history: createMemoryHistory({ initialEntries: ['/'] }) });
  return renderToStaticMarkup(
    <RouterContextProvider router={router}>
      <MusicPlaybackProvider>
        <ArtistResult artistId={value.id} artist={value} />
        <SongCreditsSection song={song} />
      </MusicPlaybackProvider>
    </RouterContextProvider>,
  );
}

test('artist detail, song rows and credits preserve order, spelling and separate destinations', () => {
  const html = renderArtist(artist);
  expect(html).toContain('href="/music/songs?artistId=guest"');
  expect(html).toContain('href="/music/songs/track%3Aduet"');
  expect(html.match(/href="\/music\/artists\/guest"/g)).toHaveLength(3);
  expect(html.match(/href="\/music\/artists\/lead"/g)).toHaveLength(3);
  expect(html).toContain('>Lead</a> feat. <a');
  expect(html).toContain('>The Guest</a>, Unresolved');
  expect(html).toContain('Featured artist');
  expect(html).not.toContain('artists/undefined');
  expect(html).not.toContain('<img');
  expect(html).not.toContain('target="_blank"');
});

test('artist header shows artwork and branded profile links without displaying raw IDs', () => {
  const providers = [
    { provider: 'spotify', externalId: 'abc', profileUrl: 'https://open.spotify.com/artist/abc' },
    { provider: 'musicbrainz', externalId: 'mbid', profileUrl: 'https://musicbrainz.org/artist/mbid' },
    { provider: 'youtube', externalId: 'channel', profileUrl: 'https://www.youtube.com/channel/channel' },
    { provider: 'tidal', externalId: 'unlinked', profileUrl: null },
  ];
  const html = renderArtist({ ...artist, artworkUrl: 'https://images.example/artist', providers });
  expect(html).toContain('src="https://images.example/artist"');
  const header = html.split('</header>')[0];
  const profiles = header.match(/<a [^>]*target="_blank"[^>]*>.*?<\/a>/g) ?? [];
  expect(profiles).toHaveLength(3);
  for (const [index, name] of ['Spotify', 'MusicBrainz', 'YouTube'].entries()) {
    expect(profiles[index]).toContain(`href="${providers[index].profileUrl}"`);
    expect(profiles[index]).toContain(`</svg>${name}<svg`);
    expect(profiles[index]).toContain('rel="noreferrer"');
  }
  const text = header.replace(/<[^>]+>/g, ' ');
  expect(text).not.toMatch(/\b(ID|guest|abc|mbid|channel|unlinked|Tidal)\b/);
});

test('unlinked matching keys do not replace the original artist line', () => {
  const credits = ['jay mason', 'rival', 'sabai'].map((name, position) => ({
    name, creditedName: name, position, role: 'primary' as const,
  }));
  const original = 'Rival x Sabai, Jay Mason';
  expect(renderToStaticMarkup(<ArtistNames credits={credits} fallback={original} />)).toBe(original);
});

test('artist route replaces a merged ID with its canonical destination', () => {
  const result = ArtistResult({ artistId: 'old', artist });
  expect(result.type).toBe(Navigate);
  expect(result.props).toMatchObject({ to: '/music/artists/$artistId', params: { artistId: 'guest' }, replace: true });
});

test('a saved filter follows a merge while unknown IDs stay filtered', () => {
  const result = ArtistResult({ artistId: 'old', artist, filteredTracks: [song] });
  expect(result.type).toBe(Navigate);
  expect(result.props).toMatchObject({ to: '/music/songs', search: { artistId: 'guest' }, replace: true });
  expect(renderToStaticMarkup(<ArtistResult artistId="unknown" artist={null} filteredTracks={[]} />)).toContain('No songs');
});

test('artist route handles an unknown identity without treating server errors as a missing artist', async () => {
  const original = globalThis.fetch;
  try {
    globalThis.fetch = (async (input, init) => {
      expect(input).toBe('/api/music/library/artists/missing');
      expect(init?.credentials).toBe('include');
      return new Response(null, { status: 404 });
    }) as typeof fetch;
    const value = await musicLibraryApi.getArtist('missing');
    expect(renderToStaticMarkup(<ArtistResult artistId="missing" artist={value} />)).toContain('Artist not found');
    globalThis.fetch = Object.assign(async () => new Response(null, { status: 500 }), { preconnect: original.preconnect });
    await expect(musicLibraryApi.getArtist('missing')).rejects.toThrow('Failed to load artist details');
  } finally {
    globalThis.fetch = original;
  }
});

test('filter uses all artist IDs, distinguishes namesakes and never guesses from display text', () => {
  const namesake = { ...song, id: 'track:other', title: 'Solo', artistCredits: [{ ...song.artistCredits[0], artistId: 'someone' }] };
  const songs = [song, namesake, { ...song, artist: 'Guest', artistCredits: [] }];
  expect(songsByArtist(songs, 'guest')).toEqual([song]);
  expect(songsByArtist(songs, 'lead')).toEqual([song]);
  expect(songsByArtist(songs, 'unknown')).toEqual([]);
  expect(songsByArtist(songs)).toEqual(songs);
  expect(artistOptions(songs).map((option) => option.label)).toEqual(['Guest · Duet', 'Guest · Solo', 'Lead']);
});
