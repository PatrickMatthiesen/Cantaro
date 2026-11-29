import type { LyricsResult } from './musicLibraryApi';

function hasText(value: string | undefined): value is string {
  return Boolean(value?.trim());
}

export function displayLyricsText(result: LyricsResult): { text: string; synchronized: boolean } | null {
  const synchronized = !hasText(result.plainLyrics) && hasText(result.syncedLyrics);
  const text = synchronized ? result.syncedLyrics : result.plainLyrics;
  if (!hasText(text)) return null;
  return {
    synchronized,
    text: synchronized
      ? text.replace(/^[ \t]*(?:\[\d{1,3}:\d{2}(?:[.:]\d{1,3})?\][ \t]*)+/gm, '')
      : text.replace(/\r\n/g, '\n').trim(),
  };
}
