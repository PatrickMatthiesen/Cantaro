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
    .mockResolvedValueOnce({ ...song, playlists: [favorites, queue] })
    .mockReturnValueOnce(reopenedDetails.promise);
  const request = vi.spyOn(cantaroApiClient, 'request').mockImplementation(async (path, init) => {
    if (path === '/api/music/library') return library;
    if (path === '/api/music/library/songs/track-id') return details();
    if (path === '/api/music/tracks/track-id/lyrics') return lyrics;
    if (init?.method === 'POST' || init?.method === 'DELETE') return undefined;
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
  expect(request).toHaveBeenCalledWith('/api/music/library/playlists/favorites/songs/track-id?entryId=favorite', { method: 'DELETE' });
  await act(async () => reopenedDetails.resolve({ ...song, playlists: [favorites, queue] }));
  expect(container.querySelector('[aria-label="Remove from Favorites"]')).toBeNull();
  await clickButton('Back to music');
  expect(container.textContent).toContain('1 playlist');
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
