import { isMediaBackgroundRequest } from '../../features/media/contracts/mediaMessages';
import { mediaRequestHandler, type MediaRequestHandler } from '../../features/media/background/mediaRequestHandler';
import { browserAuthService, type AuthService } from '../auth/authService';
import { browserConsentService, type ConsentService, type ConsentStatus } from '../consent/consentService';
import { CURRENT_CONSENT_VERSION } from '../consent/consentRepository';
import { createExtensionLogger } from '../diagnostics/logger';
import { isAuthBackgroundRequest, type AuthBackgroundRequest } from '../messaging/authMessages';
import { isConsentBackgroundRequest, type ConsentBackgroundRequest } from '../messaging/consentMessages';
import { createCorrelationId, messageFailure, messageSuccess } from '../messaging/messageResult';
import { normalizeBaseUrl } from '../settings/extensionSettings';
import { browserSettingsRepository, type SettingsRepository } from '../settings/settingsRepository';
import { handleContentPreferencesRequest, isContentPreferencesRequest } from '../settings/contentPreferences';
import { isYouTubeLyricsRequest } from '../../features/music/youtube/youtubeLyrics';
import {
  hasYouTubeLyricsPermission,
  removeYouTubeLyricsPermission,
  syncYouTubeLyricsScript,
} from '../../features/music/youtube/youtubeLyricsPermission';
import { clearYouTubeLibraryCache, handleYouTubeLyrics } from '../../features/music/youtube/youtubeLyricsHandler';
import { clearPendingConsentSave, takePendingConsentSave } from '../consent/pendingConsentSave';

const logger = createExtensionLogger({ scope: 'background' });

let inFlightConsentSave: { key: string; promise: Promise<ConsentStatus> } | null = null;

function consentSaveKey(baseUrl: string, choices: { watchTracking: boolean; catalogCollection: boolean; musicLyrics: boolean }): string {
  return JSON.stringify([baseUrl, choices.watchTracking, choices.catalogCollection, choices.musicLyrics]);
}

function isTrustedExtensionPageSender(sender: Browser.runtime.MessageSender): boolean {
  if (!sender.tab) return true;
  const extensionRoot = typeof browser !== 'undefined' ? browser.runtime?.getURL?.('') : undefined;
  return Boolean(extensionRoot && typeof sender.url === 'string' && sender.url.startsWith(extensionRoot));
}

export interface RuntimeRouterDependencies {
  authService: Pick<AuthService, 'getAccessToken' | 'getVerifiedUser' | 'signOut'>;
  consentService: Pick<ConsentService, 'getStatus' | 'save' | 'revoke'>;
  settingsRepository: SettingsRepository;
}

const browserRouterDependencies: RuntimeRouterDependencies = {
  authService: browserAuthService,
  consentService: browserConsentService,
  settingsRepository: browserSettingsRepository,
};

export function consentDenyStatus(authenticated: boolean) {
  return {
    consentVersion: CURRENT_CONSENT_VERSION,
    needsReview: true,
    authenticated,
    watchTrackingAllowed: false,
    catalogCollectionAllowed: false,
    musicLyricsAllowed: false,
  };
}

export function broadcastConsentChanged(status: object): void {
  const message = { type: 'consent.changed', payload: status };
  // Runtime messages reach extension pages such as the popup. Content scripts
  // are addressed through their tabs because runtime broadcast excludes them.
  void browser.runtime.sendMessage(message).catch(() => undefined);
  if (!browser.tabs?.query || !browser.tabs.sendMessage) return;
  void browser.tabs.query({}).then(tabs => Promise.all(
    tabs.flatMap(tab => tab.id === undefined ? [] : [
      browser.tabs.sendMessage(tab.id, message).catch(() => undefined),
    ]),
  )).catch(() => undefined);
}

function refreshConsentStatus(
  baseUrl: string,
  dependencies: RuntimeRouterDependencies,
): void {
  void dependencies.consentService.getStatus(baseUrl)
    .then(next => {
      if (next.authenticated || !next.needsReview) broadcastConsentChanged(next);
    })
    .catch(() => undefined);
}

async function revokeConsentAndSignOut(
  baseUrl: string,
  dependencies: RuntimeRouterDependencies,
): Promise<void> {
  await clearPendingConsentSave();
  clearYouTubeLibraryCache();
  broadcastConsentChanged(consentDenyStatus(false));
  let revokeError: unknown;
  try {
    await Promise.all([dependencies.consentService.revoke(), syncYouTubeLyricsScript(false)]);
  } catch (error) {
    revokeError = error;
    logger.warn('Could not persist consent revocation during sign-out', {
      reason: error instanceof Error ? error.message : 'unknown',
    });
  }
  let signOutError: unknown;
  try {
    await dependencies.authService.signOut(baseUrl);
  } catch (error) {
    signOutError = error;
  }
  if (signOutError) throw signOutError;
  if (revokeError) throw revokeError;
}

async function handleConsentStatus(
  baseUrl: string,
  correlationId: string,
  dependencies: RuntimeRouterDependencies,
) {
  const status = await dependencies.consentService.getStatus(baseUrl);
  if (status.authenticated && status.musicLyricsAllowed) {
    try {
      if (await hasYouTubeLyricsPermission()) {
        await syncYouTubeLyricsScript(true);
        if (await hasYouTubeLyricsPermission()) return messageSuccess(status, correlationId);
      }
    } catch (error) {
      logger.error('YouTube lyrics script registration failed', error);
    }
    return messageSuccess({ ...status, musicLyricsAllowed: false }, correlationId);
  }
  return messageSuccess(status, correlationId);
}

async function handleConsentRevoke(
  baseUrl: string,
  correlationId: string,
  dependencies: RuntimeRouterDependencies,
) {
  await clearPendingConsentSave();
  const status = consentDenyStatus(false);
  clearYouTubeLibraryCache();
  broadcastConsentChanged(status);
  let revokeError: unknown;
  try {
    await Promise.all([dependencies.consentService.revoke(), syncYouTubeLyricsScript(false)]);
  } catch (error) {
    revokeError = error;
  }
  if (revokeError) throw revokeError;
  refreshConsentStatus(baseUrl, dependencies);
  return messageSuccess(status, correlationId);
}

async function runConsentSave(
  baseUrl: string,
  choices: Extract<ConsentBackgroundRequest, { type: 'consent.save' }>['payload'],
  dependencies: RuntimeRouterDependencies,
): Promise<ConsentStatus> {
  const key = consentSaveKey(baseUrl, choices);
  if (inFlightConsentSave?.key === key) {
    return inFlightConsentSave.promise;
  }
  const promise = (async () => {
    await clearPendingConsentSave();
    if (choices.musicLyrics && !await hasYouTubeLyricsPermission()) {
      throw new Error('Allow access to YouTube and YouTube Music to enable lyrics.');
    }
    const disabled = !choices.watchTracking && !choices.catalogCollection && !choices.musicLyrics;
    if (disabled) broadcastConsentChanged(consentDenyStatus(false));
    const synchronize = async (status: ConsentStatus) => {
      if (!status.musicLyricsAllowed) clearYouTubeLibraryCache();
      try {
        await syncYouTubeLyricsScript(status.musicLyricsAllowed, { removePermission: !choices.musicLyrics });
        if (status.musicLyricsAllowed && !await hasYouTubeLyricsPermission()) {
          throw new Error('Allow access to YouTube and YouTube Music to enable lyrics.');
        }
      } catch (error) {
        if (status.musicLyricsAllowed) {
          clearYouTubeLibraryCache();
          await syncYouTubeLyricsScript(false, { removePermission: false }).catch(() => undefined);
        }
        throw error;
      }
    };
    let status;
    try {
      status = await dependencies.consentService.save(baseUrl, choices, synchronize);
    } catch (error) {
      // Notify tabs that may still be applying the previous choices.
      if (!disabled) broadcastConsentChanged(consentDenyStatus(false));
      throw error;
    }
    if (disabled) refreshConsentStatus(baseUrl, dependencies);
    else broadcastConsentChanged(status);
    return status;
  })();
  const entry = { key, promise };
  inFlightConsentSave = entry;
  try {
    return await promise;
  } finally {
    if (inFlightConsentSave === entry) inFlightConsentSave = null;
  }
}

async function handleConsentSave(
  baseUrl: string,
  correlationId: string,
  choices: Extract<ConsentBackgroundRequest, { type: 'consent.save' }>['payload'],
  dependencies: RuntimeRouterDependencies,
) {
  const status = await runConsentSave(baseUrl, choices, dependencies);
  return messageSuccess(status, correlationId);
}

async function handleAuthRequest(
  request: AuthBackgroundRequest,
  sender: Browser.runtime.MessageSender,
  dependencies: RuntimeRouterDependencies,
) {
  try {
    // Access tokens are only ever returned to extension pages. Content scripts
    // can ask for the redacted session/consent status instead.
    if (!isTrustedExtensionPageSender(sender)) {
      return messageFailure(request.correlationId, 'invalid_request', 'Authentication controls are unavailable to website content scripts.');
    }
    const settings = await dependencies.settingsRepository.read();
    if (normalizeBaseUrl(request.payload.baseUrl) !== settings.baseUrl) {
      return messageFailure(
        request.correlationId,
        'invalid_request',
        'The requested API origin does not match the configured Cantaro origin.',
      );
    }
    if (request.type === 'auth.session.signOut') {
      await revokeConsentAndSignOut(settings.baseUrl, dependencies);
      return messageSuccess({ signedOut: true }, request.correlationId);
    }
    const value = request.type === 'auth.token.get'
      ? {
        accessToken: await dependencies.authService.getAccessToken(
          settings.baseUrl,
          request.payload.forceRefresh,
        )
      }
      : { user: await dependencies.authService.getVerifiedUser(settings.baseUrl) };
    return messageSuccess(value, request.correlationId);
  } catch (error) {
    logger.error('Authentication request failed', error);
    return messageFailure(
      request.correlationId,
      'unexpected',
      error instanceof Error ? error.message : 'Authentication request failed.',
      true,
    );
  }
}

async function handleConsentRequest(
  request: ConsentBackgroundRequest,
  sender: Browser.runtime.MessageSender,
  dependencies: RuntimeRouterDependencies,
) {
  try {
    const settings = await dependencies.settingsRepository.read();
    if (request.payload.baseUrl !== undefined
      && normalizeBaseUrl(request.payload.baseUrl) !== settings.baseUrl) {
      return messageFailure(request.correlationId, 'invalid_request', 'The requested API origin does not match the configured Cantaro origin.');
    }
    // Content scripts may read the effective, redacted status, but only the
    // trusted extension UI may change consent.
    if (!isTrustedExtensionPageSender(sender) && request.type !== 'consent.status') {
      return messageFailure(request.correlationId, 'invalid_request', 'Only extension pages may change collection consent.');
    }
    if (request.type === 'consent.status') {
      return await handleConsentStatus(settings.baseUrl, request.correlationId, dependencies);
    }
    if (request.type === 'consent.revoke') {
      return await handleConsentRevoke(settings.baseUrl, request.correlationId, dependencies);
    }
    return await handleConsentSave(settings.baseUrl, request.correlationId, request.payload, dependencies);
  } catch (error) {
    logger.error('Consent request failed', error);
    return messageFailure(request.correlationId, 'unexpected', error instanceof Error ? error.message : 'Consent request failed.', true);
  }
}

export function createRuntimeRouter(
  mediaHandler: MediaRequestHandler,
  dependencies: RuntimeRouterDependencies = browserRouterDependencies,
) {
  return async (message: unknown, sender: Browser.runtime.MessageSender): Promise<unknown> => {
    const tabId = sender.tab?.id;
    if (isContentPreferencesRequest(message)) return handleContentPreferencesRequest(message);
    if (isAuthBackgroundRequest(message)) return handleAuthRequest(message, sender, dependencies);
    if (isConsentBackgroundRequest(message)) return handleConsentRequest(message, sender, dependencies);
    if (isYouTubeLyricsRequest(message)) return handleYouTubeLyrics(message, sender);
    if (isMediaBackgroundRequest(message)) return mediaHandler.handle(message, tabId);
    return undefined;
  };
}

export async function completePendingConsentSave(
  dependencies: RuntimeRouterDependencies = browserRouterDependencies,
): Promise<boolean> {
  const pending = await takePendingConsentSave();
  if (!pending) return false;
  const settings = await dependencies.settingsRepository.read();
  if (normalizeBaseUrl(pending.baseUrl) !== settings.baseUrl) return false;
  try {
    await handleConsentSave(settings.baseUrl, createCorrelationId(), {
      baseUrl: settings.baseUrl,
      watchTracking: pending.watchTracking,
      catalogCollection: pending.catalogCollection,
      musicLyrics: pending.musicLyrics,
    }, dependencies);
    return true;
  } catch (error) {
    logger.error('Could not complete pending consent save after permission grant', error);
    await removeYouTubeLyricsPermission().catch(() => undefined);
    return false;
  }
}

export const runtimeRouter = createRuntimeRouter(mediaRequestHandler);
