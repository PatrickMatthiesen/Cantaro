import { afterEach, describe, expect, it, vi } from 'vitest';
import { createAuthService } from './authService';
import type { ExtensionSession } from './extensionSession';
import type { SessionRepository } from './sessionRepository';

describe('authService', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('deduplicates concurrent verification and invalidates on token, origin and sign-out changes', async () => {
    let session: ExtensionSession | null = {
      ...expiredSession('first', 'refresh'),
      accessTokenExpiresAt: new Date(Date.now() + 60 * 60_000).toISOString(),
    };
    const repository: SessionRepository = {
      read: async () => session,
      save: async value => { session = value; return value; },
      clear: async () => { session = null; },
    };
    const fetchMock = vi.fn(async (url: string) => url.endsWith('/revoke')
      ? new Response(null, { status: 204 })
      : Response.json({ email: 'user@example.test' }));
    vi.stubGlobal('fetch', fetchMock);
    const original = session;
    const service = createAuthService(repository, authBrowser());

    const user = { email: original.email };
    const verify = () => service.getVerifiedUser(original.baseUrl);
    expect(await Promise.all([verify(), verify(), verify()])).toEqual([user, user, user]);
    expect(await verify()).toEqual(user);
    expect(fetchMock).toHaveBeenCalledOnce();

    session = { ...original, accessToken: 'second' };
    expect(await verify()).toEqual(user);
    expect(fetchMock).toHaveBeenCalledTimes(2);

    session = { ...original, baseUrl: 'https://other.example.test', accessToken: 'second' };
    expect(await service.getVerifiedUser(session.baseUrl)).toEqual(user);
    expect(fetchMock).toHaveBeenCalledTimes(3);

    await service.signOut(session.baseUrl);
    session = { ...original, baseUrl: 'https://other.example.test', accessToken: 'second' };
    expect(await service.getVerifiedUser(session.baseUrl)).toEqual(user);
    expect(fetchMock).toHaveBeenCalledTimes(5);
  });

  it('uses a fresh session without starting a refresh grant', async () => {
    const session: ExtensionSession = {
      baseUrl: 'https://api.example.test',
      accessToken: 'fresh-access',
      refreshToken: 'refresh',
      accessTokenExpiresAt: new Date(Date.now() + 10 * 60_000).toISOString(),
      email: 'user@example.test',
    };
    const repository: SessionRepository = {
      read: vi.fn(async () => session),
      save: vi.fn(async value => value),
      clear: vi.fn(),
    };
    const launchWebAuthFlow = vi.fn();
    const service = createAuthService(repository, {
      runtimeId: () => 'extension-id',
      redirectUrl: () => 'https://extension.example.test/callback',
      launchWebAuthFlow,
    });

    expect(await service.getAccessToken('https://api.example.test'))
      .toBe('fresh-access');
    expect(launchWebAuthFlow).not.toHaveBeenCalled();
  });

  it('uses the newer verification when a token rotates during a same-origin request', async () => {
    let session = {
      ...expiredSession('first', 'refresh'),
      accessTokenExpiresAt: new Date(Date.now() + 10 * 60_000).toISOString(),
    };
    const repository: SessionRepository = {
      read: async () => session,
      save: async value => { session = value; return value; },
      clear: vi.fn(),
    };
    const firstResponse = Promise.withResolvers<Response>();
    const secondResponse = Promise.withResolvers<Response>();
    const fetchMock = vi.fn((_url: string, init: RequestInit) =>
      new Headers(init.headers).get('Authorization') === 'Bearer first'
        ? firstResponse.promise : secondResponse.promise,
    );
    vi.stubGlobal('fetch', fetchMock);
    const service = createAuthService(repository, authBrowser());
    const first = service.getVerifiedUser(session.baseUrl);
    await vi.waitFor(() => expect(fetchMock).toHaveBeenCalledOnce());
    session = { ...session, accessToken: 'second', refreshToken: 'rotated-refresh' };
    const second = service.getVerifiedUser(session.baseUrl);
    await vi.waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(2));

    firstResponse.resolve(new Response(null, { status: 401 }));
    secondResponse.resolve(Response.json({ email: session.email }));
    expect(await Promise.all([first, second])).toEqual([{ email: session.email }, { email: session.email }]);
    expect(fetchMock).toHaveBeenCalledTimes(2);
    expect(repository.clear).not.toHaveBeenCalled();
  });

  it('keeps a newer rotated session when an older refresh attempt loses the race', async () => {
    const stale = expiredSession('stale-access', 'stale-refresh');
    const rotated = expiredSession('rotated-access', 'rotated-refresh');
    const repository: SessionRepository = {
      read: vi.fn()
        .mockResolvedValueOnce(stale)
        .mockResolvedValueOnce(rotated),
      save: vi.fn(async value => value),
      clear: vi.fn(),
    };
    vi.stubGlobal('fetch', vi.fn(async () => new Response(
      JSON.stringify({ error: 'invalid_grant' }),
      { status: 400, headers: { 'Content-Type': 'application/json' } },
    )));

    const service = createAuthService(repository, authBrowser());

    expect(await service.getAccessToken('https://api.example.test')).toBe('rotated-access');
    expect(repository.clear).not.toHaveBeenCalled();
  });

  it('preserves the refresh session when the token service is temporarily unreachable', async () => {
    const session = expiredSession('expired-access', 'retryable-refresh');
    const repository: SessionRepository = {
      read: vi.fn(async () => session),
      save: vi.fn(async value => value),
      clear: vi.fn(),
    };
    vi.stubGlobal('fetch', vi.fn(async () => { throw new TypeError('offline'); }));

    const service = createAuthService(repository, authBrowser());

    expect(await service.getAccessToken('https://api.example.test')).toBeNull();
    expect(repository.clear).not.toHaveBeenCalled();
  });

  it('rotates refresh and access tokens after a browser restart', async () => {
    let stored = expiredSession('', 'persistent-refresh');
    const repository: SessionRepository = {
      read: vi.fn(async () => stored),
      save: vi.fn(async value => {
        stored = value;
        return value;
      }),
      clear: vi.fn(),
    };
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({
      access_token: 'rotated-access',
      refresh_token: 'rotated-refresh',
      expires_in: 3600,
      user: { email: 'user@example.test' },
    }), { status: 200, headers: { 'Content-Type': 'application/json' } })));

    const service = createAuthService(repository, authBrowser());

    await expect(service.getAccessToken('https://api.example.test')).resolves.toBe('rotated-access');
    expect(repository.save).toHaveBeenCalledWith(expect.objectContaining({
      accessToken: 'rotated-access',
      refreshToken: 'rotated-refresh',
    }));
  });

  it('clears a refresh session rejected by the token service', async () => {
    const session = expiredSession('', 'revoked-refresh');
    const repository: SessionRepository = {
      read: vi.fn(async () => session),
      save: vi.fn(async value => value),
      clear: vi.fn(),
    };
    vi.stubGlobal('fetch', vi.fn(async () => new Response(
      JSON.stringify({ error: 'invalid_grant' }),
      { status: 400, headers: { 'Content-Type': 'application/json' } },
    )));

    const service = createAuthService(repository, authBrowser());

    await expect(service.getAccessToken('https://api.example.test')).resolves.toBeNull();
    expect(repository.clear).toHaveBeenCalledOnce();
  });

  it('revokes and clears the persistent session on sign-out', async () => {
    const session = expiredSession('access', 'refresh-to-revoke');
    const repository: SessionRepository = {
      read: vi.fn(async () => session),
      save: vi.fn(async value => value),
      clear: vi.fn(),
    };
    const fetchMock = vi.fn(async () => new Response(null, { status: 204 }));
    vi.stubGlobal('fetch', fetchMock);
    const service = createAuthService(repository, authBrowser());

    await service.signOut('https://api.example.test');

    expect(fetchMock).toHaveBeenCalledWith(
      'https://api.example.test/api/auth/extension/revoke',
      expect.objectContaining({ method: 'POST' }),
    );
    expect(repository.clear).toHaveBeenCalledOnce();
  });

  it('does not recreate a session cleared while refresh was in flight', async () => {
    let stored: ExtensionSession | null = expiredSession('expired-access', 'refresh-before-signout');
    let resolveGrant: ((response: Response) => void) | undefined;
    const repository: SessionRepository = {
      read: vi.fn(async () => stored),
      save: vi.fn(async value => {
        stored = value;
        return value;
      }),
      clear: vi.fn(async () => { stored = null; }),
    };
    vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>(resolve => { resolveGrant = resolve; })));
    const service = createAuthService(repository, authBrowser());

    const refreshing = service.getAccessToken('https://api.example.test');
    await vi.waitFor(() => expect(resolveGrant).toBeTypeOf('function'));
    stored = null;
    resolveGrant?.(new Response(JSON.stringify({
      access_token: 'rotated-access',
      refresh_token: 'rotated-refresh',
      expires_in: 3600,
      user: { email: 'user@example.test' },
    }), { status: 200, headers: { 'Content-Type': 'application/json' } }));

    await expect(refreshing).resolves.toBeNull();
    expect(repository.save).not.toHaveBeenCalled();
    expect(stored).toBeNull();
  });
});

function expiredSession(accessToken: string, refreshToken: string): ExtensionSession {
  return {
    baseUrl: 'https://api.example.test',
    accessToken,
    refreshToken,
    accessTokenExpiresAt: new Date(Date.now() - 60_000).toISOString(),
    email: 'user@example.test',
  };
}

function authBrowser() {
  return {
    runtimeId: () => 'extension-id',
    redirectUrl: () => 'https://extension.example.test/callback',
    launchWebAuthFlow: vi.fn(),
  };
}
