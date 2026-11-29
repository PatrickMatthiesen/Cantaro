import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  getRuntimeConsentStatus,
  readContentConsentStatus,
  revokeRuntimeConsent,
  saveRuntimeConsent,
  subscribeRuntimeConsent,
  watchContentConsentStatus,
} from './runtimeConsentClient';

describe('runtimeConsentClient', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('uses redacted runtime messages for reads, writes and revocation', async () => {
    const listener = vi.fn();
    const removeListener = vi.fn();
    const addListener = vi.fn((next: (message: unknown) => void) => { listener.mockImplementation(next); });
    const sendMessage = vi.fn(async (message: { correlationId: string }) => ({
      ok: true,
      correlationId: message.correlationId,
      value: {
        consentVersion: 1, needsReview: false, authenticated: true,
        watchTrackingAllowed: true, catalogCollectionAllowed: false, musicLyricsAllowed: false,
      },
    }));
    vi.stubGlobal('browser', { runtime: { sendMessage, onMessage: { addListener, removeListener } } });

    await expect(getRuntimeConsentStatus('https://api.example.test')).resolves.toMatchObject({ authenticated: true });
    await expect(saveRuntimeConsent('https://api.example.test', { watchTracking: true, catalogCollection: false, musicLyrics: false }))
      .resolves.toMatchObject({ watchTrackingAllowed: true });
    await revokeRuntimeConsent('https://api.example.test');
    expect(sendMessage).toHaveBeenCalledWith(expect.objectContaining({ type: 'consent.revoke' }));

    const stop = subscribeRuntimeConsent(listener);
    listener({ type: 'consent.changed', payload: { authenticated: false, watchTrackingAllowed: false, catalogCollectionAllowed: false, musicLyricsAllowed: false, consentVersion: 1, needsReview: true } });
    expect(listener).toHaveBeenCalled();
    stop();
    expect(removeListener).toHaveBeenCalled();
  });

  it('maps the runtime state to the purpose-specific content contract', async () => {
    const sendMessage = vi.fn(async () => ({ ok: true, correlationId: 'id', value: {
      consentVersion: 1, needsReview: false, authenticated: true,
      watchTrackingAllowed: true, catalogCollectionAllowed: false, musicLyricsAllowed: false,
    } }));
    vi.stubGlobal('browser', { runtime: { sendMessage, onMessage: { addListener: vi.fn(), removeListener: vi.fn() } } });
    await expect(readContentConsentStatus('https://api.example.test'))
      .resolves.toEqual({ authenticated: true, watch: true, catalog: false, musicLyrics: false });
    const stop = watchContentConsentStatus(vi.fn());
    stop();
  });

  it('rechecks before re-enabling collection after an allow notification', async () => {
    let runtimeListener: ((message: unknown) => void) | undefined;
    const sendMessage = vi.fn(async (message: { type: string }) => ({
      ok: true, correlationId: 'id', value: message.type === 'consent.status'
        ? {
          consentVersion: 1, needsReview: true, authenticated: false,
          watchTrackingAllowed: false, catalogCollectionAllowed: false, musicLyricsAllowed: false,
        }
        : {
          consentVersion: 1, needsReview: false, authenticated: true,
          watchTrackingAllowed: true, catalogCollectionAllowed: false, musicLyricsAllowed: false,
        },
    }));
    const onMessage = {
      addListener: vi.fn((listener: (message: unknown) => void) => { runtimeListener = listener; }),
      removeListener: vi.fn(),
    };
    vi.stubGlobal('browser', { runtime: { sendMessage, onMessage } });
    const received: boolean[] = [];
    const stop = subscribeRuntimeConsent(status => received.push(status.watchTrackingAllowed));
    runtimeListener?.({ type: 'consent.changed', payload: {
      consentVersion: 1, needsReview: false, authenticated: true,
      watchTrackingAllowed: true, catalogCollectionAllowed: false, musicLyricsAllowed: false,
    } });
    await vi.waitFor(() => expect(received).toEqual([false, false]));
    stop();
  });
});

it('asks for host access before sending an enabled YouTube consent message', async () => {
  const grant = Promise.withResolvers<boolean>();
  const contains = vi.fn(async () => false);
  const request = vi.fn(() => grant.promise);
  const sendMessage = vi.fn(async () => ({ ok: true, value: { musicLyricsAllowed: true } }));
  vi.stubGlobal('browser', { permissions: { contains, request }, runtime: { sendMessage } });
  try {
    const save = saveRuntimeConsent('https://api.example.test', {
      watchTracking: false, catalogCollection: false, musicLyrics: true,
    });
    expect(request).toHaveBeenCalledOnce();
    expect(contains).toHaveBeenCalledBefore(request);
    expect(sendMessage).not.toHaveBeenCalled();
    grant.resolve(true);
    await expect(save).resolves.toMatchObject({ musicLyricsAllowed: true });
    expect(sendMessage).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({
      type: 'consent.save', payload: expect.objectContaining({ musicLyrics: true }),
    }));
  } finally {
    vi.unstubAllGlobals();
  }
});

describe('YouTube host access rollback', () => {
  afterEach(() => vi.unstubAllGlobals());

  it.each([
    { alreadyGranted: false, transportFailure: false },
    { alreadyGranted: false, transportFailure: true },
    { alreadyGranted: true, transportFailure: false },
  ])('preserves the previous grant after a failed save ($alreadyGranted, $transportFailure)', async ({ alreadyGranted, transportFailure }) => {
    let granted = alreadyGranted;
    const contains = vi.fn(async () => granted);
    const request = vi.fn(async () => { granted = true; return true; });
    const remove = vi.fn(async () => { granted = false; return true; });
    const sendMessage = vi.fn(async () => {
      expect(granted).toBe(true);
      if (transportFailure) throw new Error('Save failed');
      return { ok: false, error: { message: 'Save failed' } };
    });
    vi.stubGlobal('browser', { permissions: { contains, request, remove }, runtime: { sendMessage } });

    await expect(saveRuntimeConsent('https://api.example.test', {
      watchTracking: false, catalogCollection: false, musicLyrics: true,
    })).rejects.toThrow('Save failed');
    expect(sendMessage).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ type: 'consent.save' }));
    if (alreadyGranted) expect(remove).not.toHaveBeenCalled();
    else expect(remove).toHaveBeenCalledExactlyOnceWith({
      origins: ['https://www.youtube.com/*', 'https://music.youtube.com/*'],
    });
    expect(granted).toBe(alreadyGranted);
  });
});
