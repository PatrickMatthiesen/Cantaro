import { lyricsSearchHints } from './searchHints';
import { getRuntimeConsentStatus, subscribeRuntimeConsent } from '../../../platform/consent/runtimeConsentClient';
import type { YouTubeLyricsDrawer } from './drawer';
import { mountYouTubeLyricsDrawer } from './drawer';
import { requestYouTubeLyrics, youtubeVideoId } from './youtubeLyrics';

interface ContentContext {
  onInvalidated(callback: () => void): void;
}

const NAVIGATION_EVENTS = ['yt-navigate-finish', 'popstate'] as const;
const SIDE_PANEL_SELECTOR = 'ytmusic-player-page #side-panel';

export function startYouTubeLyrics(ctx: ContentContext): void {
  let disposed = false;
  let consentRevision = 0;
  let enabled = false;
  let activeVideoId: string | null = null;
  let drawer: YouTubeLyricsDrawer | null = null;
  let listeningToNavigation = false;
  let sidePanelObserver: MutationObserver | null = null;
  let titleObserver: MutationObserver | null = null;

  const stopSidePanelObserver = () => {
    sidePanelObserver?.disconnect();
    sidePanelObserver = null;
  };

  const watchForSidePanel = () => {
    if (sidePanelObserver || disposed || !enabled || typeof MutationObserver === 'undefined') return;
    const root = document.querySelector('ytmusic-app') ?? document.body ?? document.documentElement;
    if (!root) return;
    sidePanelObserver = new MutationObserver(() => {
      if (document.querySelector(SIDE_PANEL_SELECTOR)) syncLocation();
    });
    sidePanelObserver.observe(root, { childList: true, subtree: true });
  };

  const startPageListeners = () => {
    if (listeningToNavigation) return;
    listeningToNavigation = true;
    for (const event of NAVIGATION_EVENTS) {
      window.addEventListener(event, handleLocationChange, true);
    }
    window.navigation?.addEventListener('currententrychange', handleLocationChange);
    // Autoplay can change the watch URL without a navigation event.
    document.addEventListener('loadedmetadata', handleLocationChange, true);
    const title = document.querySelector('title');
    if (title && typeof MutationObserver !== 'undefined') {
      titleObserver = new MutationObserver(handleLocationChange);
      titleObserver.observe(title, { childList: true, characterData: true, subtree: true });
    }
  };

  const stopPageListeners = () => {
    stopSidePanelObserver();
    if (!listeningToNavigation) return;
    listeningToNavigation = false;
    for (const event of NAVIGATION_EVENTS) {
      window.removeEventListener(event, handleLocationChange, true);
    }
    window.navigation?.removeEventListener('currententrychange', handleLocationChange);
    document.removeEventListener('loadedmetadata', handleLocationChange, true);
    titleObserver?.disconnect();
    titleObserver = null;
  };

  const removeDrawer = () => {
    drawer?.dispose();
    drawer = null;
    activeVideoId = null;
  };

  const syncLocation = () => {
    if (disposed || !enabled) return;
    // Read page URL only after the authenticated lyrics-consent gate opens.
    const url = window.location.href;
    const nextVideoId = youtubeVideoId(url);
    if (!nextVideoId) {
      stopSidePanelObserver();
      removeDrawer();
      return;
    }
    const isMusic = new URL(url).hostname === 'music.youtube.com';
    const container = isMusic ? document.querySelector(SIDE_PANEL_SELECTOR) : document.body;
    if (isMusic && !container) {
      watchForSidePanel();
    } else {
      stopSidePanelObserver();
    }
    if (!drawer) {
      if (!container) return;
      activeVideoId = nextVideoId;
      drawer = mountYouTubeLyricsDrawer({
        document,
        container,
        floating: !isMusic,
        getCurrentVideoId: () => activeVideoId,
        requestLyrics: requestYouTubeLyrics,
        // YouTube Music's page title may describe an ad.
        getSearchHints: isMusic ? undefined : () => lyricsSearchHints(document.title),
      });
      return;
    }
    drawer.placeIn(container);
    activeVideoId = nextVideoId;
    drawer.refreshForCurrentVideo();
  };

  function handleLocationChange() {
    syncLocation();
  }

  const setConsent = (isAllowed: boolean) => {
    if (disposed || enabled === isAllowed) return;
    enabled = isAllowed;
    if (enabled) {
      startPageListeners();
      syncLocation();
    } else {
      removeDrawer();
      stopPageListeners();
    }
  };

  const unsubscribe = subscribeRuntimeConsent(status => {
    ++consentRevision;
    setConsent(status.authenticated && status.musicLyricsAllowed);
  });
  ctx.onInvalidated(() => {
    disposed = true;
    unsubscribe();
    removeDrawer();
    stopPageListeners();
  });

  const initialRevision = consentRevision;
  void getRuntimeConsentStatus().then(status => {
    if (disposed || consentRevision !== initialRevision) return;
    setConsent(status.authenticated && status.musicLyricsAllowed);
  }).catch(() => {
    if (consentRevision === initialRevision) setConsent(false);
  });
}
