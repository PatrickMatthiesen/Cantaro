import { afterEach, describe, expect, test } from 'bun:test';
import { displayLyricsText, musicLibraryApi, type LyricsResult } from '@cantaro/client-shared/music';
import { stubFetch } from './stubFetch';

const originalFetch = globalThis.fetch;

afterEach(() => {
  globalThis.fetch = originalFetch;
});

const availableLyrics: LyricsResult = {
  state: 'available',
  matchStatus: 'exact',
  provider: 'lrclib',
  syncedLyrics: '[00:01.20]First line\n[00:04.00][00:05.00]Second line',
  plainLyrics: '\r\n  First line\r\nSecond line\r\n\r\nThird line\r\nFourth line\r\n\r\n',
  confidence: 0.98,
  attribution: 'Lyrics provided by LRCLIB',
};

describe('song details lyrics', () => {
  test('loads lyrics for canonical track identifiers using the signed-in web session', async () => {
    let requestedUrl = '';
    let requestedInit: RequestInit | undefined;
    stubFetch((input, init) => {
      requestedUrl = String(input);
      requestedInit = init;
      return Promise.resolve(Response.json(availableLyrics));
    });

    await expect(musicLibraryApi.getLyrics('track:abc-123')).resolves.toEqual(availableLyrics);

    expect(requestedUrl).toBe('/api/music/tracks/abc-123/lyrics');
    expect(requestedInit?.credentials).toBe('include');
  });

  test('reports a missing canonical song without hiding it as a provider failure', async () => {
    stubFetch(async () => new Response(null, { status: 404 }));

    await expect(musicLibraryApi.getLyrics('missing-song')).rejects.toThrow('This song is not available in Cantaro.');
  });

  test('prefers plain lyrics so the song page preserves authored stanza breaks', () => {
    expect(displayLyricsText(availableLyrics)).toEqual({
      synchronized: false,
      text: 'First line\nSecond line\n\nThird line\nFourth line',
    });
  });

  test('falls back to timed lyrics without consuming structural blank lines', () => {
    expect(displayLyricsText({
      ...availableLyrics,
      plainLyrics: undefined,
      syncedLyrics: '[00:01.20]First line\n[00:04.00]\n[00:05.00]Second line',
    })).toEqual({
      synchronized: true,
      text: 'First line\n\nSecond line',
    });
  });

  test('removes time markers from synchronized lyrics', () => {
    expect(displayLyricsText({
      ...availableLyrics,
      plainLyrics: undefined,
      syncedLyrics: '[00:10.00] First\n[00:12] Second',
    })).toEqual({
      synchronized: true,
      text: 'First\nSecond',
    });
  });

  test.each(['\n', '\r\n'])('preserves blank lines and timestamp-only lines with newline %j', (newline) => {
    const syncedLyrics = ['[00:01] First', '[00:02.000]', '', '[00:03][00:04.50] Second', ''].join(newline);
    expect(displayLyricsText({
      ...availableLyrics,
      plainLyrics: '  ',
      syncedLyrics,
    })).toEqual({
      synchronized: true,
      text: ['First', '', '', 'Second', ''].join(newline),
    });
  });

  test('handles empty provider results', () => {
    expect(displayLyricsText({ ...availableLyrics, syncedLyrics: ' ', plainLyrics: undefined })).toBeNull();
  });
});
