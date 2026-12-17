import type { MusicLibrarySong } from '@cantaro/client-shared/music';
import { ApiError } from '../../../platform/api/apiError';
import { createCantaroApiClient } from '../../../platform/api/cantaroApiClient';
import { browserAuthService } from '../../../platform/auth/authService';
import { browserConsentService } from '../../../platform/consent/consentService';
import { browserSettingsRepository } from '../../../platform/settings/settingsRepository';
import { messageFailure, messageSuccess } from '../../../platform/messaging/messageResult';
import { getLocalLyrics } from '../musicLyricsProvider';
import { hasYouTubeLyricsPermission } from './youtubeLyricsPermission';
import { youtubeVideoId, type YouTubeLyricsRequest, type YouTubeLyricsResponse } from './youtubeLyrics';

async function requireMusicConsent(): Promise<string> {
  const settings = await browserSettingsRepository.read();
  const consent = await browserConsentService.getStatus(settings.baseUrl);
  if (!consent.authenticated || !consent.musicLyricsAllowed || !await hasYouTubeLyricsPermission()) {
    throw new Error('Sign in and enable YouTube lyrics in Cantaro settings.');
  }
  return settings.baseUrl;
}

const lyricsApi = createCantaroApiClient(browserSettingsRepository, browserAuthService);
const lookupTtlMs = 600_000;
const maxLookupCacheEntries = 200;
const youtubeOrigins = new Set(['https://www.youtube.com', 'https://music.youtube.com']);

interface LookupCacheEntry {
  expiresAt: number;
  song: Promise<MusicLibrarySong | null>;
}

function lookupPath(videoId: string): string {
  return `/api/music/library/lookup?source=youtube&externalId=${encodeURIComponent(videoId)}`;
}

export function createYouTubeLyricsHandler(
  api: { request(path: string, init: RequestInit | undefined, expectedBaseUrl: string): Promise<MusicLibrarySong> },
  requireConsent: () => Promise<string>,
  fetchLyrics: typeof getLocalLyrics = getLocalLyrics,
  getTab: (id: number) => Promise<{ url?: string }> = id => browser.tabs.get(id),
) {
  let cacheRevision = 0;
  let cacheBaseUrl: string | undefined;
  const lookupCache = new Map<string, LookupCacheEntry>();

  function resetCache(nextBaseUrl?: string) {
    cacheRevision++;
    cacheBaseUrl = nextBaseUrl;
    lookupCache.clear();
  }

  function evictOldestLookupIfFull() {
    if (lookupCache.size < maxLookupCacheEntries) return;
    const oldestKey = lookupCache.keys().next().value;
    if (oldestKey !== undefined) lookupCache.delete(oldestKey);
  }

  function lookupSong(baseUrl: string, videoId: string): LookupCacheEntry {
    const cached = lookupCache.get(videoId);
    if (cached && Date.now() < cached.expiresAt) return cached;

    lookupCache.delete(videoId);
    evictOldestLookupIfFull();
    const song = api.request(lookupPath(videoId), undefined, baseUrl)
      .catch(error => {
        if (error instanceof ApiError && error.status === 404) return null;
        throw error;
      });
    const entry: LookupCacheEntry = { expiresAt: Infinity, song };
    lookupCache.set(videoId, entry);
    void song.then(
      () => {
        if (lookupCache.get(videoId) === entry) entry.expiresAt = Date.now() + lookupTtlMs;
      },
      () => {
        if (lookupCache.get(videoId) === entry) lookupCache.delete(videoId);
      },
    );
    return entry;
  }

  async function handleManualSearch(
    request: YouTubeLyricsRequest,
    baseUrl: string,
    search: NonNullable<YouTubeLyricsRequest['payload']['search']>,
  ) {
    const title = search.title.trim();
    const artist = search.artist.trim();
    const manualSong: MusicLibrarySong = {
      id: 'manual', title, artist, artistCredits: [], albums: [], sourcePlatforms: [],
      sourceIdentities: [], platformLinks: [], playlists: [],
    };
    const revision = cacheRevision;
    const lyrics = await fetchLyrics(manualSong);
    if (await requireConsent() !== baseUrl || cacheRevision !== revision) {
      throw new Error('Cantaro session changed. Try again.');
    }
    return messageSuccess<YouTubeLyricsResponse>({ song: { id: 'manual', title, artist }, lyrics }, request.correlationId);
  }

  async function handleLibraryLookup(request: YouTubeLyricsRequest, baseUrl: string) {
    const entry = lookupSong(baseUrl, request.payload.videoId);
    const loading = entry.expiresAt === Infinity;
    const revision = cacheRevision;
    const song = await entry.song;
    if ((loading && await requireConsent() !== baseUrl) || cacheRevision !== revision) {
      throw new Error('Cantaro session changed. Try again.');
    }
    if (!song) return messageSuccess<YouTubeLyricsResponse>({ song: null, lyrics: null }, request.correlationId);
    const lyrics = await fetchLyrics(song);
    if (await requireConsent() !== baseUrl || cacheRevision !== revision) {
      throw new Error('Cantaro session changed. Try again.');
    }
    return messageSuccess<YouTubeLyricsResponse>({ song: { id: song.id, title: song.title, artist: song.artist }, lyrics }, request.correlationId);
  }

  async function handle(request: YouTubeLyricsRequest, sender: Browser.runtime.MessageSender) {
    if (!await matchesCurrentPage(sender, request.payload.videoId, getTab)) {
      return messageFailure(request.correlationId, 'invalid_request', 'The video does not match the requesting YouTube page.');
    }
    try {
      const baseUrl = await requireConsent();
      if (cacheBaseUrl !== baseUrl) resetCache(baseUrl);
      const search = request.payload.search;
      if (search) return await handleManualSearch(request, baseUrl, search);
      return await handleLibraryLookup(request, baseUrl);
    } catch {
      // Do not return backend diagnostics or account details to a website.
      return messageFailure(request.correlationId, 'delivery_failed', 'Could not load lyrics. Check your Cantaro connection and YouTube lyrics setting, then retry.', true);
    }
  }
  return Object.assign(handle, {
    clearLibraryCache() {
      resetCache(undefined);
    },
  });
}

function isTrustedExtensionSender(sender: Browser.runtime.MessageSender): boolean {
  if (!sender.tab) return true; // Requests from the extension popup.
  const extensionRoot = typeof browser !== 'undefined' ? browser.runtime?.getURL?.('') : undefined;
  return Boolean(extensionRoot && typeof sender.url === 'string' && sender.url.startsWith(extensionRoot));
}

function hasYouTubeOrigin(url: string | undefined): boolean {
  try {
    return youtubeOrigins.has(new URL(url ?? '').origin);
  } catch {
    return false;
  }
}

async function matchesCurrentPage(
  sender: Browser.runtime.MessageSender,
  videoId: string,
  getTab: (id: number) => Promise<{ url?: string }>,
): Promise<boolean> {
  if (isTrustedExtensionSender(sender)) return true;
  if (sender.frameId !== 0 || sender.tab?.id === undefined || !hasYouTubeOrigin(sender.url)) return false;
  try {
    // The sender document URL can predate YouTube's same-document navigation.
    // Read the current URL from the browser, never from the message payload.
    const tab = await getTab(sender.tab.id);
    return youtubeVideoId(tab.url ?? '') === videoId;
  } catch {
    return false; // Closed tabs and unavailable URLs must not authorize a lookup.
  }
}

export const handleYouTubeLyrics = createYouTubeLyricsHandler(lyricsApi, requireMusicConsent);
export const clearYouTubeLibraryCache = handleYouTubeLyrics.clearLibraryCache;
