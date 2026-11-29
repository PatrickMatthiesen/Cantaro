import type { ContentScriptContext } from 'wxt/utils/content-script-context';
import { afterEach, expect, it, vi } from 'vitest';
import { createCrunchyrollContentState } from './contentState';

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

function mockRuntime(sendMessage: (request: { type: string }) => Promise<unknown>) {
  vi.stubGlobal('browser', {
    runtime: { sendMessage, onMessage: { addListener: vi.fn(), removeListener: vi.fn() } },
  });
  return { onInvalidated: vi.fn() } as unknown as ContentScriptContext;
}

it('shares the initial IPC reads and updates between the Crunchyroll controllers', async () => {
  const listeners = new Set<(message: unknown) => void>();
  let trackingPaused = false;
  const sendMessage = vi.fn(async ({ type }: { type: string }) => ({
    ok: true,
    value: type === 'consent.status'
      ? {
        consentVersion: 1, needsReview: false, authenticated: true,
        watchTrackingAllowed: true, catalogCollectionAllowed: false, musicLyricsAllowed: false,
      }
      : { verboseLogging: true, trackingPaused },
  }));
  vi.stubGlobal('browser', {
    runtime: { sendMessage, onMessage: {
      addListener: (listener: (message: unknown) => void) => listeners.add(listener),
      removeListener: (listener: (message: unknown) => void) => listeners.delete(listener),
    } },
  });
  const onInvalidated = vi.fn<(listener: () => void) => void>();
  const context = { onInvalidated } as unknown as ContentScriptContext;
  const state = createCrunchyrollContentState(context);
  const watch = state.collectionConsent('watch');
  const catalog = state.collectionConsent('catalog');
  const pauseChanged = vi.fn();
  state.watchTrackingPause(pauseChanged);
  state.watchVerboseLogging(vi.fn());

  expect(await Promise.all([
    watch.read(), catalog.read(), catalog.read(),
    state.isTrackingPaused(), state.readVerboseLogging(), state.readVerboseLogging(),
  ])).toEqual([true, false, false, false, true, true]);
  expect(sendMessage.mock.calls.map(([request]) => request.type).sort())
    .toEqual(['consent.status', 'content.preferences']);
  expect(listeners.size).toBe(2);

  trackingPaused = true;
  for (const listener of listeners) listener({ type: 'content.preferences.changed' });
  await vi.waitFor(() => expect(pauseChanged).toHaveBeenCalledOnce());
  expect(await state.isTrackingPaused()).toBe(true);
  expect(sendMessage).toHaveBeenCalledTimes(3);

  for (const [invalidate] of onInvalidated.mock.calls) invalidate();
  expect(listeners.size).toBe(0);
});

it('resumes tracking at the pause deadline without another preference message', async () => {
  vi.useFakeTimers();
  const deadline = Date.now() + 60_000;
  const sendMessage = vi.fn(async () => ({
    ok: true,
    value: { verboseLogging: false, trackingPaused: true, trackingPausedUntil: new Date(deadline).toISOString() },
  }));
  const state = createCrunchyrollContentState(mockRuntime(sendMessage));
  const pauseChanged = vi.fn();
  state.watchTrackingPause(pauseChanged);

  expect(await state.isTrackingPaused()).toBe(true);
  await vi.advanceTimersByTimeAsync(59_999);
  expect(pauseChanged).not.toHaveBeenCalled();
  await vi.advanceTimersByTimeAsync(1);
  expect(pauseChanged).toHaveBeenCalledOnce();
  expect(await state.isTrackingPaused()).toBe(false);
  expect(sendMessage).toHaveBeenCalledTimes(2);
});

it('retries a failed preferences read on the next pause check', async () => {
  const initial = Promise.withResolvers<unknown>();
  const preferences = vi.fn(async (): Promise<unknown> => ({
    ok: true, value: { verboseLogging: false, trackingPaused: false },
  })).mockReturnValueOnce(initial.promise);
  const state = createCrunchyrollContentState(mockRuntime(async ({ type }) =>
    type === 'content.preferences' ? preferences() : { ok: false },
  ));

  const firstCheck = state.isTrackingPaused();
  initial.reject(new Error('Background worker not ready'));
  expect(await firstCheck).toBe(true);
  expect(await state.isTrackingPaused()).toBe(false);
  expect(preferences).toHaveBeenCalledTimes(2);
});
