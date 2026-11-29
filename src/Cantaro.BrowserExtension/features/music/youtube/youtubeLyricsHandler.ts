import type { MusicLibraryResponse, MusicLibrarySong } from '@cantaro/client-shared/music';
import { createCantaroApiClient, type CantaroApiClient } from '../../../platform/api/cantaroApiClient';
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
const libraryTtlMs = 600_000;

function indexLibrary({ songs }: MusicLibraryResponse): Map<string, MusicLibrarySong | null> {
  const index = new Map<string, MusicLibrarySong | null>();
  for (const song of songs) {
    if (!song.id.startsWith('track:')) continue;
    const ids = new Set(song.sourceIdentities
      .filter(identity => identity.source === 'youtube').map(identity => identity.externalId));
    for (const id of ids) index.set(id, index.has(id) ? null : song);
  }
  return index;
}

export function createYouTubeLyricsHandler(
  api: Pick<CantaroApiClient, 'request'>,
  requireConsent: () => Promise<string>,
  fetchLyrics: typeof getLocalLyrics = getLocalLyrics,
  getTab: (id: number) => Promise<{ url?: string }> = id => browser.tabs.get(id),
) {
  let cacheRevision = 0;
  let library: {
    baseUrl: string;
    expiresAt: number;
    index: Promise<ReturnType<typeof indexLibrary>>;
  } | undefined;

  function getLibrary(baseUrl: string) {
    if (library?.baseUrl === baseUrl && Date.now() < library.expiresAt) return library;
    if (library?.baseUrl !== baseUrl) cacheRevision++;
    const entry = {
      baseUrl,
      expiresAt: Infinity,
      index: api.request<MusicLibraryResponse>('/api/music/library', undefined, baseUrl).then(indexLibrary),
    };
    library = entry;
    void entry.index.then(
      () => { entry.expiresAt = Date.now() + libraryTtlMs; },
      () => { if (library === entry) library = undefined; },
    );
    return entry;
  }

  async function handle(request: YouTubeLyricsRequest, sender: Browser.runtime.MessageSender) {
    if (!await matchesCurrentPage(sender, request.payload.videoId, getTab)) {
      return messageFailure(request.correlationId, 'invalid_request', 'The video does not match the requesting YouTube page.');
    }
    try {
      const baseUrl = await requireConsent();
      const search = request.payload.search;
      if (search) {
        const title = search.title.trim();
        const artist = search.artist.trim();
        const manualSong: MusicLibrarySong = {
          id: 'manual', title, artist, artistCredits: [], albums: [], sourcePlatforms: [],
          sourceIdentities: [], platformLinks: [], playlists: [],
        };
        const lyrics = await fetchLyrics(manualSong);
        if (await requireConsent() !== baseUrl) throw new Error('Cantaro server changed. Try again.');
        return messageSuccess<YouTubeLyricsResponse>({ song: { id: 'manual', title, artist }, lyrics }, request.correlationId);
      }
      const entry = getLibrary(baseUrl);
      const loading = entry.expiresAt === Infinity;
      const revision = cacheRevision;
      const index = await entry.index;
      if ((loading && await requireConsent() !== baseUrl) || cacheRevision !== revision) {
        throw new Error('Cantaro session changed. Try again.');
      }
      const song = index.get(request.payload.videoId);
      if (!song) return messageSuccess<YouTubeLyricsResponse>({ song: null, lyrics: null }, request.correlationId);
      const lyrics = await fetchLyrics(song);
      if (await requireConsent() !== baseUrl || cacheRevision !== revision) throw new Error('Cantaro session changed. Try again.');
      return messageSuccess<YouTubeLyricsResponse>({ song: { id: song.id, title: song.title, artist: song.artist }, lyrics }, request.correlationId);
    } catch {
      // Do not return backend diagnostics or account details to a website.
      return messageFailure(request.correlationId, 'delivery_failed', 'Could not load lyrics. Check your Cantaro connection and YouTube lyrics setting, then retry.', true);
    }
  }
  return Object.assign(handle, {
    clearLibraryCache() {
      cacheRevision++;
      library = undefined;
    },
  });
}

async function matchesCurrentPage(
  sender: Browser.runtime.MessageSender,
  videoId: string,
  getTab: (id: number) => Promise<{ url?: string }>,
): Promise<boolean> {
  if (!sender.tab) return true; // Requests from the extension popup.
  const extensionRoot = typeof browser !== 'undefined' ? browser.runtime?.getURL?.('') : undefined;
  if (extensionRoot && typeof sender.url === 'string' && sender.url.startsWith(extensionRoot)) return true;
  if (sender.frameId !== 0 || sender.tab.id === undefined) return false;
  try {
    const origin = new URL(sender.url ?? '').origin;
    if (origin !== 'https://www.youtube.com' && origin !== 'https://music.youtube.com') return false;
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
