import { afterEach, expect, it } from 'bun:test';
import { configureMediaApi, mediaApi, mediaObservationReviewApi } from '../src/media/services/mediaApi';

const originalFetch = globalThis.fetch;

afterEach(() => {
  globalThis.fetch = originalFetch;
  configureMediaApi(() => ({ baseUrl: '', includeCredentials: true }));
});

it('resolves runtime config once and retries a 401 with the refreshed bearer token', async () => {
  const sent: Array<{ url: string; token: string | null; credentials?: RequestCredentials }> = [];
  globalThis.fetch = async (input, init) => {
    sent.push({
      url: String(input),
      token: new Headers(init?.headers).get('Authorization'),
      credentials: init?.credentials,
    });
    return sent.length === 1
      ? new Response(null, { status: 401 })
      : Response.json({ totalUnresolved: 2 });
  };
  let resolutions = 0;
  let refreshes = 0;
  configureMediaApi(async () => {
    resolutions++;
    return {
      baseUrl: 'https://cantaro.test/',
      accessToken: 'old',
      forceRefresh: async () => { refreshes++; return 'new'; },
    };
  });

  await expect(mediaApi.getObservationSummary()).resolves.toEqual({ totalUnresolved: 2 });
  expect(resolutions).toBe(1);
  expect(refreshes).toBe(1);
  expect(sent).toEqual([
    { url: 'https://cantaro.test/api/media/observations/summary', token: 'Bearer old', credentials: 'omit' },
    { url: 'https://cantaro.test/api/media/observations/summary', token: 'Bearer new', credentials: 'omit' },
  ]);
});

it('does not retry a 401 for the cookie-authenticated resolver', async () => {
  let requests = 0;
  globalThis.fetch = async (_input, init) => {
    requests++;
    expect(init?.credentials).toBe('include');
    return new Response(null, { status: 401 });
  };
  configureMediaApi(() => ({ includeCredentials: true }));
  await expect(mediaApi.getViewerState('title')).resolves.toBeNull();
  expect(requests).toBe(1);
});

it('sends review mutations through the configured media transport and preserves stale review conflicts', async () => {
  configureMediaApi(() => ({ baseUrl: 'https://cantaro.test/', includeCredentials: true }));
  const choice = { candidateId: 'candidate', expectedUpdatedAt: '2026-12-17T10:00:00Z' };
  const conflict = { error: 'Observation was updated by a newer submission.' };
  globalThis.fetch = async (input, init) => {
    expect(String(input)).toBe('https://cantaro.test/api/media/observations/observation%2Fid/resolve');
    expect(init).toMatchObject({ method: 'POST', credentials: 'include', body: JSON.stringify(choice) });
    expect(new Headers(init?.headers).get('Content-Type')).toBe('application/json');
    return Response.json(conflict, { status: 409 });
  };

  await expect(mediaObservationReviewApi.resolveObservation('observation/id', choice))
    .rejects.toMatchObject({ status: 409, responseBody: conflict });
});

it('reports a failed token refresh as a connection error', async () => {
  const failure = new Error('Network unavailable');
  globalThis.fetch = async () => new Response(null, { status: 401 });
  configureMediaApi(() => ({ forceRefresh: () => { throw failure; } }));

  await expect(mediaApi.getObservationSummary()).rejects.toMatchObject({ kind: 'connection', cause: failure });
});

it('preserves an AbortError from token refresh', async () => {
  const abort = new DOMException('Cancelled', 'AbortError');
  globalThis.fetch = async () => new Response(null, { status: 401 });
  configureMediaApi(() => ({ forceRefresh: async () => { throw abort; } }));

  await expect(mediaApi.getObservationSummary()).rejects.toBe(abort);
});
