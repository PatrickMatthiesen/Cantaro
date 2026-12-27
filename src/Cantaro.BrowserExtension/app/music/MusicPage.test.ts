import type { MusicLibraryResponse, MusicLibrarySong } from '@cantaro/client-shared/music';
import { parseHTML } from 'linkedom';
import { act, createElement } from 'react';
import { createRoot, type Root } from 'react-dom/client';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { cantaroApiClient } from '../../platform/api/cantaroApiClient';
import { MusicPage } from './MusicPage';

const song: MusicLibrarySong = {
  id: 'track:track-id', title: 'Test song', artistCredits: [], albums: [],
  sourcePlatforms: [], sourceIdentities: [], platformLinks: [], playlists: [],
};
const favorites = { entryId: 'favorite', playlistId: 'favorites', playlistName: 'Favorites', position: 0 };
const queue = { entryId: 'queued', playlistId: 'queue', playlistName: 'Queue', position: 0 };
const library: MusicLibraryResponse = {
  summary: { songCount: 1, playlistCount: 2 },
  songs: [song],
  playlists: [favorites, queue].map(entry => ({
    id: entry.playlistId, name: entry.playlistName, entryCount: 0, allowDuplicateTracks: false, services: [],
  })),
};
const lyrics = { state: 'available', matchStatus: 'exact', provider: 'LRCLIB', attribution: 'LRCLIB', plainLyrics: 'The first verse' };

let root: Root;
let container: HTMLElement;

beforeEach(() => {
  const dom = parseHTML('<html><body><div id="root"></div></body></html>');
  vi.stubGlobal('window', dom.window);
  vi.stubGlobal('document', dom.document);
  vi.stubGlobal('IS_REACT_ACT_ENVIRONMENT', true);
  container = dom.document.getElementById('root') as unknown as HTMLElement;
  root = createRoot(container);
});

afterEach(async () => {
  await act(async () => root.unmount());
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

async function renderMusic() {
  await act(async () => root.render(createElement(MusicPage, {
    configured: true, isSigningIn: false, musicLyricsAllowed: false, onSignIn: async () => false,
  })));
}

async function clickButton(label: string) {
  const button = Array.from(container.querySelectorAll('button')).find(candidate =>
    candidate.getAttribute('aria-label') === label || candidate.textContent?.trim().includes(label));
  expect(button).toBeDefined();
  await act(async () => button?.dispatchEvent(new window.Event('click', { bubbles: true })));
}

it('uses hydrated playlists and keeps add and remove visible in the library and on reopen', async () => {
  const initialDetails = Promise.withResolvers<MusicLibrarySong>();
  const reopenedDetails = Promise.withResolvers<MusicLibrarySong>();
  const details = vi.fn()
    .mockReturnValueOnce(initialDetails.promise)
    .mockReturnValueOnce(reopenedDetails.promise);
  let snapshot = library;
  const request = vi.spyOn(cantaroApiClient, 'request').mockImplementation(async (path, init) => {
    if (path === '/api/music/library') return snapshot;
    if (path === '/api/music/library/songs/track-id') return details();
    if (path === '/api/music/tracks/track-id/lyrics') return lyrics;
    if (init?.method === 'POST' || init?.method === 'DELETE') {
      const memberships = init.method === 'POST' ? [favorites, queue] : [queue];
      snapshot = {
        ...library,
        songs: [{ ...song, playlists: memberships }],
        playlists: library.playlists.map(playlist => ({
          ...playlist,
          entryCount: memberships.filter(membership => membership.playlistId === playlist.id).length,
        })),
      };
      return undefined;
    }
    throw new Error(`Unexpected request: ${path}`);
  });

  await renderMusic();
  await clickButton('Test song');
  expect(container.textContent).toContain('Not currently in a playlist.');
  await act(async () => initialDetails.resolve({ ...song, playlists: [favorites] }));
  expect(container.querySelector('[aria-label="Remove from Favorites"]')).not.toBeNull();

  await clickButton('Add to another playlist');
  expect(Array.from(container.querySelectorAll('button')).some(button => button.textContent === 'Favorites')).toBe(false);
  await clickButton('Queue');
  expect(container.querySelector('[aria-label="Remove from Queue"]')).not.toBeNull();
  expect(request).toHaveBeenCalledWith('/api/music/library/playlists/queue/songs/track-id', { method: 'POST' });
  await clickButton('Back to music');
  expect(container.textContent).toContain('2 playlists');

  await clickButton('Test song');
  expect(container.querySelector('[aria-label="Remove from Queue"]')).not.toBeNull();
  await clickButton('Remove from Favorites');
  await clickButton('Confirm');
  expect(request).toHaveBeenCalledWith('/api/music/library/playlists/favorites/entries/favorite', { method: 'DELETE' });
  await act(async () => reopenedDetails.resolve({
    ...song,
    playlists: [favorites, queue],
    relatedRecordings: [{ id: 'track:live', title: 'Test song (Live)', artist: 'Artist', versionLabels: ['Live'], relationshipLabels: ['Live version'], inLibrary: false }],
  }));
  expect(container.querySelector('[aria-label="Remove from Favorites"]')).toBeNull();
  expect(container.textContent).toContain('Test song (Live)');
  await clickButton('Back to music');
  expect(container.textContent).toContain('1 playlist');
});

it('keeps the song detail view stable when removing its last playlist entry evicts it from the library', async () => {
  const details = Promise.withResolvers<MusicLibrarySong>();
  let evicted = false;
  vi.spyOn(cantaroApiClient, 'request').mockImplementation(async (path, init) => {
    if (path === '/api/music/library') {
      return {
        ...library,
        summary: { ...library.summary, songCount: evicted ? 0 : 1 },
        songs: evicted ? [] : [{ ...song, playlists: [favorites] }],
      };
    }
    if (path === '/api/music/library/songs/track-id') return details.promise;
    if (path === '/api/music/tracks/track-id/lyrics') return lyrics;
    if (path === '/api/music/library/playlists/favorites/entries/favorite' && init?.method === 'DELETE') {
      evicted = true;
      return undefined;
    }
    throw new Error(`Unexpected request: ${path}`);
  });

  await renderMusic();
  await clickButton('Test song');
  await clickButton('Remove from Favorites');
  await clickButton('Confirm');

  expect(container.textContent).toContain('Not currently in a playlist.');
  expect(container.textContent).toContain('Removed from Favorites.');

  await act(async () => details.resolve({
    ...song,
    playlists: [favorites],
    relatedRecordings: [{ id: 'track:acoustic', title: 'Test song (Acoustic)', artist: 'Artist', versionLabels: ['Acoustic'], relationshipLabels: ['Acoustic version'], inLibrary: false }],
  }));
  expect(container.textContent).toContain('Not currently in a playlist.');
  expect(container.textContent).toContain('Test song (Acoustic)');

  await clickButton('Back to music');
  expect(container.textContent).not.toContain('Not currently in a playlist.');
});

it('removes one observation occurrence and reloads positions for all songs in the playlist', async () => {
  const duplicate = { ...favorites, entryId: 'duplicate', position: 1 };
  const following = { ...favorites, entryId: 'following', position: 2 };
  const observation = { ...song, id: 'observation:private', playlists: [favorites, duplicate] };
  const nextSong = { ...song, id: 'track:next', title: 'Next song', playlists: [following] };
  const nextDetails = Promise.withResolvers<MusicLibrarySong>();
  let removed = false;
  const request = vi.spyOn(cantaroApiClient, 'request').mockImplementation(async (path, init) => {
    if (path === '/api/music/library') {
      return {
        ...library,
        summary: { ...library.summary, songCount: 2 },
        songs: removed ? [
          { ...observation, playlists: [{ ...duplicate, position: 0 }] },
          { ...nextSong, playlists: [{ ...following, position: 1 }] },
        ] : [observation, nextSong],
        playlists: [{ ...library.playlists[0], allowDuplicateTracks: true, entryCount: removed ? 2 : 3 }, library.playlists[1]],
      };
    }
    if (path === '/api/music/library/playlists/favorites/entries/favorite' && init?.method === 'DELETE') {
      removed = true;
      return undefined;
    }
    if (path === '/api/music/library/songs/next') return nextDetails.promise;
    if (path.startsWith('/api/music/tracks/')) return lyrics;
    throw new Error(`Unexpected request: ${path}`);
  });

  await renderMusic();
  expect(container.textContent).not.toContain('2 playlists');
  await clickButton('Test song');
  expect(container.querySelector('[aria-label="Add to another playlist"]')).toBeNull();
  expect(container.querySelectorAll('[aria-label="Remove from Favorites"]')).toHaveLength(2);
  await clickButton('Remove from Favorites');
  await clickButton('Confirm');

  expect(request).toHaveBeenCalledWith('/api/music/library/playlists/favorites/entries/favorite', { method: 'DELETE' });
  expect(container.querySelectorAll('[aria-label="Remove from Favorites"]')).toHaveLength(1);
  expect(container.textContent).toContain('Favorites #1');
  await clickButton('Back to music');
  await clickButton('Next song');
  expect(container.textContent).toContain('Favorites #2');
  await act(async () => nextDetails.resolve({ ...nextSong, playlists: [{ ...following, position: 1 }] }));
});

it('displays lyrics for an observation-backed library song', async () => {
  const observationId = 'c97255fb-387b-4c2d-a63b-e3251bb494c9';
  const lyricsPath = `/api/music/tracks/observation%3A${observationId}/lyrics`;
  const request = vi.spyOn(cantaroApiClient, 'request').mockImplementation(async path => {
    if (path === '/api/music/library') {
      return { ...library, songs: [{ ...song, id: `observation:${observationId}` }] };
    }
    if (path === lyricsPath) return lyrics;
    throw new Error(`Unexpected request: ${path}`);
  });

  await renderMusic();
  await clickButton('Test song');
  expect(request).toHaveBeenCalledWith(lyricsPath, { signal: expect.any(AbortSignal) });
  expect(container.textContent).toContain('The first verse');
  expect(container.querySelector('[aria-label="Add to another playlist"]')).toBeNull();
});

it('uses authenticated custom artwork after a provider failure and releases the blob on fallback', async () => {
  const provider = 'https://example.test/provider';
  const thumbnail = 'https://example.test/album';
  const current = { ...song, playlists: [favorites], thumbnailUrl: thumbnail };
  const create = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:private');
  const revoke = vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {});
  const request = vi.spyOn(cantaroApiClient, 'request').mockImplementation(async path => {
    if (path === '/api/music/library') return {
      ...library, songs: [current], playlists: [{
        ...library.playlists[0], customArtworkVersion: 'version',
        services: [{ service: 'spotify', servicePlaylistId: 'remote', artworkUrl: provider }],
      }, library.playlists[1]],
    };
    if (path === '/api/music/library/songs/track-id') return current;
    if (path === '/api/music/tracks/track-id/lyrics') return lyrics;
    if (path === '/api/music/library/playlists/favorites/artwork/version') return new Blob(['image']);
    throw new Error('Unexpected request');
  });
  await renderMusic();
  await clickButton('Test song');
  const findImage = (src: string) => container.querySelector('img[src="' + src + '"]');
  expect(create).not.toHaveBeenCalled();
  expect(findImage(provider)).not.toBeNull();
  await act(async () => findImage(provider)?.dispatchEvent(new window.Event('error')));
  expect(request).toHaveBeenCalledWith('/api/music/library/playlists/favorites/artwork/version',
    expect.objectContaining({ headers: { Accept: 'image/*' } }));
  expect(findImage('blob:private')).not.toBeNull();
  await act(async () => findImage('blob:private')?.dispatchEvent(new window.Event('error')));
  expect(revoke).toHaveBeenCalledWith('blob:private');
  expect(findImage(thumbnail)).not.toBeNull();
  await clickButton('Add to another playlist');
  expect(container.querySelector('button img[src^="data:image/svg+xml"]')).not.toBeNull();
});
