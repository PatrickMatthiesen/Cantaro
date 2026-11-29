import type { ContentScriptContext } from 'wxt/utils/content-script-context';
import { readContentConsentStatus, watchContentConsentStatus } from '../../../../../platform/consent/runtimeConsentClient';
import { readContentPreferences, watchContentPreferences } from '../../../../../platform/settings/contentPreferences';

function shareContentState<T extends object>(
  ctx: ContentScriptContext,
  read: () => Promise<T>,
  watch: (listener: (value: T | undefined) => void) => () => void,
  fallback: T,
) {
  const listeners = new Set<(value: T) => void>();
  let current: Promise<T> | undefined;
  function load() {
    const attempt: Promise<T> = read().then(
      value => current === attempt ? value : current ?? fallback,
      () => {
        if (current !== attempt) return current ?? fallback;
        current = undefined;
        return fallback;
      },
    );
    return attempt;
  }
  current = load();
  const stop = watch(value => {
    current = value ? Promise.resolve(value) : undefined;
    for (const listener of listeners) listener(value ?? fallback);
  });
  ctx.onInvalidated(() => { stop(); listeners.clear(); });

  return {
    read: () => current ??= load(),
    watch(listener: (value: T) => void) {
      listeners.add(listener);
      return () => { listeners.delete(listener); };
    },
  };
}

export function createCrunchyrollContentState(ctx: ContentScriptContext) {
  const preferences = shareContentState(ctx, readContentPreferences, watchContentPreferences, {
    verboseLogging: false, trackingPaused: true,
  });
  const consent = shareContentState(ctx, readContentConsentStatus, watchContentConsentStatus, {
    authenticated: false, watch: false, catalog: false, musicLyrics: false,
  });
  const pauseListeners = new Set<() => void>();
  let pauseTimer: ReturnType<typeof setTimeout> | undefined;
  const notifyPauseChanged = () => {
    for (const listener of pauseListeners) listener();
  };
  function schedulePauseExpiry(deadline: number) {
    clearTimeout(pauseTimer);
    const delay = deadline - Date.now();
    if (delay > 0 && pauseListeners.size) {
      pauseTimer = setTimeout(() => {
        if (Date.now() < deadline) schedulePauseExpiry(deadline);
        else notifyPauseChanged();
      }, Math.min(delay, 2_147_483_647));
    }
  }
  preferences.watch(({ trackingPausedUntil }) => {
    schedulePauseExpiry(Date.parse(trackingPausedUntil ?? ''));
    notifyPauseChanged();
  });
  ctx.onInvalidated(() => { clearTimeout(pauseTimer); pauseListeners.clear(); });

  return {
    readVerboseLogging: async () => (await preferences.read()).verboseLogging,
    watchVerboseLogging: (listener: (value: boolean) => void) =>
      preferences.watch(state => listener(state.verboseLogging)),
    isTrackingPaused: async () => {
      const { trackingPaused, trackingPausedUntil } = await preferences.read();
      const deadline = Date.parse(trackingPausedUntil ?? '');
      schedulePauseExpiry(deadline);
      return trackingPausedUntil ? deadline > Date.now() : trackingPaused;
    },
    watchTrackingPause(listener: () => void) {
      pauseListeners.add(listener);
      return () => { pauseListeners.delete(listener); };
    },
    collectionConsent(purpose: 'watch' | 'catalog') {
      return {
        read: async () => {
          const state = await consent.read();
          return state.authenticated && state[purpose];
        },
        watch: (listener: (allowed: boolean) => void) =>
          consent.watch(state => listener(state.authenticated && state[purpose])),
      };
    },
  };
}

export type CrunchyrollContentState = ReturnType<typeof createCrunchyrollContentState>;
