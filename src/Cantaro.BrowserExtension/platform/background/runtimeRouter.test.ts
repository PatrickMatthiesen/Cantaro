import { afterEach, describe, expect, it, vi } from 'vitest';
import type { MediaRequestHandler } from '../../features/media/background/mediaRequestHandler';
import { CURRENT_CONSENT_VERSION, type StoredConsent } from '../consent/consentRepository';
import { browserConsentService, createConsentService } from '../consent/consentService';
import { browserSettingsRepository } from '../settings/settingsRepository';
import { recordPendingConsentSave } from '../consent/pendingConsentSave';
import { completePendingConsentSave, consentDenyStatus, createRuntimeRouter, type RuntimeRouterDependencies } from './runtimeRouter';

const mediaHandler: MediaRequestHandler = {
  handle: vi.fn(),
};
const baseUrl = 'https://api.example.test';
const lyricsSave = {
  type: 'consent.save', correlationId: 'lyrics',
  payload: { baseUrl, watchTracking: false, catalogCollection: false, musicLyrics: true },
};
const statusRequest = { type: 'consent.status', correlationId: 'status', payload: {} };

function lyricsBrowser(granted: boolean) {
  let registered = false;
  const browserApi = {
    runtime: {
      onMessage: { addListener: vi.fn() },
      onInstalled: { addListener: vi.fn<(listener: () => void) => void>() },
      sendMessage: vi.fn(async () => undefined),
    },
    permissions: {
      contains: vi.fn(async () => granted),
      remove: vi.fn(async () => { granted = false; return true; }),
      onRemoved: { addListener: vi.fn() },
    },
    scripting: {
      getRegisteredContentScripts: vi.fn(async () => registered ? [{ id: 'cantaro-youtube-lyrics' }] : []),
      registerContentScripts: vi.fn(async () => { registered = true; }),
      unregisterContentScripts: vi.fn(async () => { registered = false; }),
    },
    tabs: { query: vi.fn(async () => []), sendMessage: vi.fn() },
    storage: { local: { remove: vi.fn(async () => undefined) }, onChanged: { addListener: vi.fn() } },
  };
  vi.stubGlobal('browser', browserApi);
  return browserApi;
}

function lyricsConsent(saveGate?: Promise<void>) {
  let record: StoredConsent | null = null;
  const repository = {
    read: vi.fn(async () => record),
    save: vi.fn(async (stored: StoredConsent) => {
      await saveGate;
      record = stored;
      return stored;
    }),
    clear: vi.fn(async () => { record = null; }),
  };
  const dependencies = testDependencies();
  dependencies.consentService = createConsentService(repository, dependencies.authService);
  return { repository, dependencies, route: createRuntimeRouter(mediaHandler, dependencies) };
}

describe('runtimeRouter', () => {
  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it('ignores messages owned by another extension feature', async () => {
    expect(await createRuntimeRouter(mediaHandler)({ type: 'unknown' }, {}))
      .toBeUndefined();
  });

  it('returns only redacted consent state to content scripts', async () => {
    const dependencies = testDependencies();
    dependencies.consentService.getStatus = vi.fn(async () => ({
      consentVersion: 1, needsReview: false, authenticated: true,
      watchTrackingAllowed: true, catalogCollectionAllowed: false, musicLyricsAllowed: false,
    }));
    const response = await createRuntimeRouter(mediaHandler, dependencies)(
      { type: 'consent.status', correlationId: 'status', payload: {} },
      { tab: { id: 17 } } as Browser.runtime.MessageSender,
    ) as { value: Record<string, unknown> };
    expect(response.value).toEqual(expect.objectContaining({ authenticated: true, watchTrackingAllowed: true }));
    expect(response.value).not.toHaveProperty('email');
  });

  it('rejects consent changes originating from website content scripts', async () => {
    const dependencies = testDependencies();
    const response = await createRuntimeRouter(mediaHandler, dependencies)(
      { type: 'consent.save', correlationId: 'save', payload: {
        baseUrl: 'https://api.example.test', watchTracking: true, catalogCollection: false, musicLyrics: false,
      } },
      { tab: { id: 17 } } as Browser.runtime.MessageSender,
    ) as { ok: boolean; error: { code: string } };
    expect(response).toEqual(expect.objectContaining({ ok: false, error: expect.objectContaining({ code: 'invalid_request' }) }));
    expect(dependencies.consentService.save).not.toHaveBeenCalled();
  });

  it('broadcasts saved consent to extension pages and open content tabs', async () => {
    const runtimeSendMessage = vi.fn(async () => undefined);
    const tabSendMessage = vi.fn(async () => undefined);
    vi.stubGlobal('browser', {
      runtime: { sendMessage: runtimeSendMessage },
      tabs: { query: vi.fn(async () => [{ id: 4 }, { id: 5 }]), sendMessage: tabSendMessage },
    });
    const dependencies = testDependencies();
    dependencies.consentService.save = vi.fn(async () => ({
      consentVersion: 1, needsReview: false, authenticated: true,
      watchTrackingAllowed: true, catalogCollectionAllowed: false, musicLyricsAllowed: false,
    }));
    await createRuntimeRouter(mediaHandler, dependencies)(
      { type: 'consent.save', correlationId: 'save', payload: {
        baseUrl: 'https://api.example.test', watchTracking: true, catalogCollection: false, musicLyrics: false,
      } },
      {},
    );
    expect(runtimeSendMessage).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ type: 'consent.changed' }));
    await vi.waitFor(() => expect(tabSendMessage).toHaveBeenCalledTimes(2));
    expect(dependencies.consentService.getStatus).not.toHaveBeenCalled();
  });

  it('saves lyrics consent and broadcasts it after script registration', async () => {
    const api = lyricsBrowser(true);
    const { route, repository } = lyricsConsent();
    await expect(route(lyricsSave, {})).resolves.toMatchObject({
      ok: true, value: { authenticated: true, musicLyricsAllowed: true },
    });
    await expect(repository.read()).resolves.toMatchObject({ musicLyrics: true });
    expect(api.scripting.registerContentScripts).toHaveBeenCalledOnce();
    expect(api.runtime.sendMessage).toHaveBeenCalledExactlyOnceWith({
      type: 'consent.changed', payload: expect.objectContaining({ authenticated: true, musicLyricsAllowed: true }),
    });
  });

  it('rejects enabling lyrics without YouTube host access', async () => {
    const api = lyricsBrowser(false);
    const { route, repository } = lyricsConsent();
    await expect(route(lyricsSave, {})).resolves.toMatchObject({
      ok: false, error: { message: 'Allow access to YouTube and YouTube Music to enable lyrics.' },
    });
    expect(repository.save).not.toHaveBeenCalled();
    expect(api.scripting.registerContentScripts).not.toHaveBeenCalled();
  });

  it('keeps YouTube host access when narrowing consent while offline', async () => {
    const api = lyricsBrowser(true);
    const { route, repository, dependencies } = lyricsConsent();
    await route({ ...lyricsSave, payload: { ...lyricsSave.payload, watchTracking: true } }, {});
    vi.mocked(dependencies.authService.getVerifiedUser).mockRejectedValueOnce(new Error('Offline'));

    await expect(route(lyricsSave, {})).resolves.toMatchObject({
      ok: true, value: { authenticated: false, watchTrackingAllowed: false, musicLyricsAllowed: false },
    });
    await expect(repository.read()).resolves.toMatchObject({ watchTracking: false, musicLyrics: true });
    expect(api.permissions.remove).not.toHaveBeenCalled();
    await expect(route(statusRequest, {})).resolves.toMatchObject({
      ok: true, value: { authenticated: true, musicLyricsAllowed: true },
    });
  });

  it('rolls back persisted consent when registering the lyrics script fails', async () => {
    const api = lyricsBrowser(true);
    api.scripting.registerContentScripts.mockRejectedValueOnce(new Error('Registration failed'));
    const { route, repository } = lyricsConsent();
    await expect(route(lyricsSave, {})).resolves.toMatchObject({
      ok: false, error: { message: 'Registration failed' },
    });
    expect(repository.save).toHaveBeenCalledOnce();
    await expect(repository.read()).resolves.toBeNull();
    await expect(route(statusRequest, {})).resolves.toMatchObject({
      ok: true, value: { musicLyricsAllowed: false, needsReview: true },
    });
    expect(api.runtime.sendMessage).toHaveBeenCalledExactlyOnceWith({
      type: 'consent.changed', payload: consentDenyStatus(false),
    });
  });

  it('clamps lyrics consent status when YouTube host access is missing', async () => {
    const api = lyricsBrowser(false);
    const dependencies = testDependencies();
    dependencies.consentService.getStatus = vi.fn(async () => ({
      ...consentDenyStatus(true), needsReview: false, musicLyricsAllowed: true,
    }));
    const route = createRuntimeRouter(mediaHandler, dependencies);
    await expect(route(statusRequest, {})).resolves.toMatchObject({
      ok: true, value: { authenticated: true, musicLyricsAllowed: false },
    });
    expect(api.scripting.registerContentScripts).not.toHaveBeenCalled();
  });

  it('recovers lyrics registration after an offline extension update', async () => {
    const api = lyricsBrowser(true);
    const getStatus = vi.spyOn(browserConsentService, 'getStatus')
      .mockResolvedValueOnce(consentDenyStatus(false))
      .mockResolvedValue({
        ...consentDenyStatus(true), consentVersion: CURRENT_CONSENT_VERSION, needsReview: false, musicLyricsAllowed: true,
      });
    vi.spyOn(browserSettingsRepository, 'read').mockResolvedValue({ baseUrl, verboseLogging: false });
    vi.stubGlobal('defineBackground', (main: () => void) => { main(); });
    await import('../../entrypoints/background');
    const installed = api.runtime.onInstalled.addListener.mock.calls[0]![0];
    installed();
    await vi.waitFor(() => expect(getStatus).toHaveBeenCalledOnce());
    expect(api.scripting.registerContentScripts).not.toHaveBeenCalled();

    const route = createRuntimeRouter(mediaHandler);
    await expect(route(statusRequest, {})).resolves.toMatchObject({ ok: true, value: { musicLyricsAllowed: true } });
    await expect(route(statusRequest, {})).resolves.toMatchObject({ ok: true, value: { musicLyricsAllowed: true } });
    expect(api.scripting.registerContentScripts).toHaveBeenCalledOnce();
  });

  it('broadcasts deny before persisting disabled choices or removing YouTube access', async () => {
    const api = lyricsBrowser(true);
    const write = Promise.withResolvers<void>();
    const { route, repository } = lyricsConsent(write.promise);
    const choices = { watchTracking: false, catalogCollection: false, musicLyrics: false };
    const saving = route({ ...lyricsSave, payload: { baseUrl, ...choices } }, {});
    await vi.waitFor(() => expect(repository.save).toHaveBeenCalledOnce());
    expect(api.runtime.sendMessage).toHaveBeenCalledExactlyOnceWith({
      type: 'consent.changed', payload: consentDenyStatus(false),
    });
    expect(api.runtime.sendMessage.mock.invocationCallOrder[0]!)
      .toBeLessThan(repository.save.mock.invocationCallOrder[0]!);
    expect(api.permissions.remove).not.toHaveBeenCalled();

    write.resolve();
    await expect(saving).resolves.toMatchObject({ ok: true, value: { needsReview: false, musicLyricsAllowed: false } });
    expect(api.permissions.remove).toHaveBeenCalledOnce();
    await vi.waitFor(() => {
      expect(api.runtime.sendMessage).toHaveBeenCalledTimes(2);
      expect(api.runtime.sendMessage).toHaveBeenNthCalledWith(2, {
        type: 'consent.changed',
        payload: expect.objectContaining({ authenticated: true, needsReview: false, musicLyricsAllowed: false }),
      });
    });
  });

  it('broadcasts revocation before waiting for remote sign-out', async () => {
    const events: string[] = [];
    const runtimeSendMessage = vi.fn(() => { events.push('broadcast'); return Promise.resolve(); });
    let releaseSignOut: (() => void) | undefined;
    vi.stubGlobal('browser', {
      runtime: { sendMessage: runtimeSendMessage },
      tabs: { query: vi.fn(async () => []), sendMessage: vi.fn() },
    });
    const dependencies = testDependencies();
    dependencies.consentService.revoke = vi.fn(async () => { events.push('revoke'); });
    dependencies.authService.signOut = vi.fn(() => new Promise<void>(resolve => { releaseSignOut = () => { events.push('signout'); resolve(); }; }));
    const signOut = createRuntimeRouter(mediaHandler, dependencies)(
      { type: 'auth.session.signOut', correlationId: 'signout', payload: { baseUrl: 'https://api.example.test' } },
      {},
    );
    await vi.waitFor(() => expect(events).toEqual(['broadcast', 'revoke']));
    releaseSignOut?.();
    await signOut;
    expect(events).toEqual(['broadcast', 'revoke', 'signout']);
  });

  it('broadcasts deny even when revocation persistence fails', async () => {
    const runtimeSendMessage = vi.fn(async () => undefined);
    vi.stubGlobal('browser', {
      runtime: { sendMessage: runtimeSendMessage },
      tabs: { query: vi.fn(async () => []), sendMessage: vi.fn() },
    });
    const dependencies = testDependencies();
    dependencies.consentService.revoke = vi.fn(async () => { throw new Error('storage unavailable'); });
    const response = await createRuntimeRouter(mediaHandler, dependencies)(
      { type: 'consent.revoke', correlationId: 'revoke', payload: { baseUrl: 'https://api.example.test' } },
      {},
    ) as { ok: boolean };
    expect(response.ok).toBe(false);
    expect(runtimeSendMessage).toHaveBeenCalledWith(expect.objectContaining({
      type: 'consent.changed', payload: expect.objectContaining({ watchTrackingAllowed: false }),
    }));
  });

  it('stops content collection before waiting for revocation storage', async () => {
    const sendMessage = vi.fn(async () => undefined);
    vi.stubGlobal('browser', { runtime: { sendMessage }, tabs: { query: vi.fn(async () => []), sendMessage: vi.fn() } });
    const dependencies = testDependencies();
    let release: () => void = () => {};
    dependencies.consentService.revoke = vi.fn(() => new Promise<void>(resolve => { release = resolve; }));
    const result = createRuntimeRouter(mediaHandler, dependencies)(
      { type: 'consent.revoke', correlationId: 'revoke', payload: { baseUrl: 'https://api.example.test' } }, {},
    );
    await vi.waitFor(() => expect(sendMessage).toHaveBeenCalledWith(expect.objectContaining({
      payload: expect.objectContaining({ watchTrackingAllowed: false, catalogCollectionAllowed: false, musicLyricsAllowed: false }),
    })));
    release();
    await result;
  });

  it('allows trusted extension pages opened in a browser tab to change consent and read auth', async () => {
    vi.stubGlobal('browser', {
      runtime: {
        getURL: vi.fn((path: string) => `chrome-extension://ext-id/${path}`),
        sendMessage: vi.fn(async () => undefined),
      },
      tabs: { query: vi.fn(async () => []), sendMessage: vi.fn() },
    });
    const dependencies = testDependencies();
    const route = createRuntimeRouter(mediaHandler, dependencies);
    const tabPopupSender = { tab: { id: 12 }, url: 'chrome-extension://ext-id/popup.html' } as Browser.runtime.MessageSender;

    await expect(route(
      { type: 'auth.token.get', correlationId: 'tab-auth', payload: { baseUrl, forceRefresh: false } },
      tabPopupSender,
    )).resolves.toMatchObject({ ok: true, value: { accessToken: 'token' } });

    await expect(route(
      { type: 'consent.save', correlationId: 'tab-consent', payload: { baseUrl, watchTracking: true, catalogCollection: false, musicLyrics: false } },
      tabPopupSender,
    )).resolves.toMatchObject({ ok: true });
  });

  it('completes a pending YouTube consent save when permission is granted after the toolbar popup closes', async () => {
    const api = lyricsBrowser(false);
    const { repository, dependencies } = lyricsConsent();
    await recordPendingConsentSave(baseUrl, { watchTracking: false, catalogCollection: false, musicLyrics: true });

    // Simulate Chrome granting YouTube host access after closing the popup.
    api.permissions.contains.mockResolvedValue(true);
    await expect(completePendingConsentSave(dependencies)).resolves.toBe(true);
    expect(repository.save).toHaveBeenCalledOnce();
    expect(api.scripting.registerContentScripts).toHaveBeenCalledOnce();
    expect(api.runtime.sendMessage).toHaveBeenCalledWith({
      type: 'consent.changed',
      payload: expect.objectContaining({ authenticated: true, musicLyricsAllowed: true }),
    });
  });

  it('deduplicates concurrent permission-grant completion and popup consent.save', async () => {
    const api = lyricsBrowser(true);
    const write = Promise.withResolvers<void>();
    const { route, repository, dependencies } = lyricsConsent(write.promise);
    await recordPendingConsentSave(baseUrl, { watchTracking: false, catalogCollection: false, musicLyrics: true });

    const pendingCompletion = completePendingConsentSave(dependencies);
    const popupSave = route(lyricsSave, {});
    write.resolve();

    await expect(pendingCompletion).resolves.toBe(true);
    await expect(popupSave).resolves.toMatchObject({ ok: true, value: { musicLyricsAllowed: true } });
    expect(repository.save).toHaveBeenCalledOnce();
    expect(api.permissions.remove).not.toHaveBeenCalled();
  });
});

function testDependencies(): RuntimeRouterDependencies {
  return {
    settingsRepository: { read: vi.fn(async () => ({ baseUrl: 'https://api.example.test', verboseLogging: false })), save: vi.fn() },
    authService: { getAccessToken: vi.fn(async () => 'token'), getVerifiedUser: vi.fn(async () => ({ email: 'user@example.test' })), signOut: vi.fn(async () => {}) },
    consentService: { getStatus: vi.fn(async () => ({ consentVersion: 1, needsReview: true, authenticated: true, watchTrackingAllowed: false, catalogCollectionAllowed: false, musicLyricsAllowed: false })), save: vi.fn(async () => ({ consentVersion: 1, needsReview: false, authenticated: true, watchTrackingAllowed: true, catalogCollectionAllowed: true, musicLyricsAllowed: false })), revoke: vi.fn(async () => {}) },
  };
}
