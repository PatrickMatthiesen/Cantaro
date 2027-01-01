import { expect, mock, spyOn, test } from 'bun:test';
import { act, createElement, useEffect } from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { authApi, AuthApiError } from '@cantaro/client-shared/auth';
import type { User } from '@cantaro/client-shared/auth';
import * as media from '@cantaro/client-shared/media';
import { platformManager } from '@cantaro/client-shared/music';
import { createTestRoot } from '../../Cantaro.ClientShared/tests/testDom';
import { RequireAuth } from '../src/components/AppShell';
import { useAuth } from '../src/contexts/AuthContext';
import { AuthProvider } from '../src/contexts/AuthProvider';
import { routeTree } from '../src/routeTree.gen';

function AuthStatus() {
  return useAuth().status;
}

test('useAuth reports a missing provider', () => {
  expect(() => renderToStaticMarkup(createElement(AuthStatus)))
    .toThrow('useAuth must be used within an AuthProvider');
});

test('a fresh provider module shares the context with an existing consumer', async () => {
  const providerModule = '../src/contexts/AuthProvider.tsx?refresh';
  const { AuthProvider: RefreshedProvider } = await import(providerModule) as typeof import('../src/contexts/AuthProvider');
  expect(RefreshedProvider).not.toBe(AuthProvider);
  expect(renderToStaticMarkup(createElement(RefreshedProvider, {
    invalidateRoutes: async () => {},
    children: createElement(AuthStatus),
  }))).toBe('checking');
});

const profile: User = {
  id: 1,
  email: 'listener@example.com',
  displayName: 'Listener',
  createdAt: '2026-01-01T00:00:00Z',
  preferences: {
    theme: 'system',
    preferredMediaReleaseTrack: '',
    notifyOnSyncSuccess: false,
    notifyOnSyncFailure: false,
    notifyOnMediaReview: false,
    keepPlaylistOrder: true,
    keepPlaylistMetadata: true,
    hideUnavailableTracks: false,
    scheduledSync: false,
    blurEmailAddress: false,
  },
};

function createAuthRoot(location?: URL) {
  return createTestRoot({
    localStorage: { getItem: () => null, setItem: mock() },
    matchMedia: () => ({ matches: false, addEventListener: mock(), removeEventListener: mock() }),
    location,
  });
}

test.each([
  { name: 'network failure', load: async () => { throw new TypeError('Failed to fetch'); } },
  { name: '503 response', load: async () => Response.json({ message: 'Unauthorized' }, { status: 503 }) },
  { name: '403 response', load: async () => new Response(null, { status: 403 }) },
  { name: 'malformed profile response', load: async () => Response.json(null) },
])('blocks protected content after a $name until the profile check succeeds', async ({ load }) => {
  const { root, container, cleanup } = createAuthRoot();
  const retryResponse = Promise.withResolvers<Response>();
  const request = spyOn(globalThis, 'fetch')
    .mockImplementationOnce(Object.assign(load, { preconnect: fetch.preconnect }))
    .mockReturnValueOnce(retryResponse.promise);
  const invalidateRoutes = mock(async () => {});

  try {
    await act(async () => root.render(createElement(AuthProvider, {
      invalidateRoutes,
      children: createElement(RequireAuth, { children: 'Protected playlist' }),
    })));
    expect(container.querySelector('[role="alert"]')?.textContent).toBe('Could not verify your session.');
    expect(container.textContent).not.toContain('Protected playlist');
    expect(request.mock.calls.map(([url]) => url)).toEqual(['/api/profile']);

    const retry = container.querySelector('button')!;
    expect(retry.textContent).toBe('Try again');
    await act(async () => retry.click());
    expect(container.textContent).toContain('Loading…');
    expect(container.textContent).not.toContain('Protected playlist');

    await act(async () => retryResponse.resolve(Response.json(profile)));
    expect(container.textContent).toBe('Protected playlist');
    expect(request.mock.calls.map(([url]) => url)).toEqual(['/api/profile', '/api/profile']);
    expect(request.mock.calls[1]?.[1]?.credentials).toBe('include');
    expect(invalidateRoutes).not.toHaveBeenCalled();
  } finally {
    await cleanup();
    request.mockRestore();
  }
});

test('a profile 401 opens the sign-in options', async () => {
  const route = '/music/playlists/example?view=all#tracks';
  const { root, container, cleanup } = createAuthRoot(new URL(route, 'https://cantaro.example'));
  const request = spyOn(globalThis, 'fetch')
    .mockResolvedValueOnce(Response.json(null, { status: 401 }))
    .mockResolvedValueOnce(Response.json({ localLoginEnabled: false, googleEnabled: true }));

  try {
    await act(async () => root.render(createElement(AuthProvider, {
      invalidateRoutes: async () => {},
      children: createElement(RequireAuth, { children: 'Protected playlist' }),
    })));
    expect(container.querySelector('a')?.getAttribute('href'))
      .toBe(`/api/auth/google/login?returnUrl=${encodeURIComponent(route)}`);
    expect(container.textContent).not.toContain('Protected playlist');
    expect(request.mock.calls.map(([url]) => url)).toEqual(['/api/profile', '/api/auth/methods']);
  } finally {
    await cleanup();
    request.mockRestore();
  }
});

test('the media index waits for verification and respects a newer pending navigation', async () => {
  const { root, container, cleanup } = createAuthRoot(new URL('https://cantaro.example/media#watch'));
  const history = createMemoryHistory({ initialEntries: ['/media#watch'] });
  const router = createRouter({ routeTree, history });
  const settings = router.routesById['/settings'];
  const originalLoader = settings.options.loader;
  const loading = Promise.withResolvers<void>();
  settings.options.loader = () => loading.promise;
  const originalComponent = settings.options.component;
  settings.update({ component: () => null });
  let navigation: Promise<void> | undefined;
  const statuses = Promise.withResolvers<Awaited<ReturnType<typeof media.mediaApi.getProviderStatuses>>>();
  const checkProviders = spyOn(media.mediaApi, 'getProviderStatuses').mockReturnValue(statuses.promise);
  const request = spyOn(globalThis, 'fetch')
    .mockResolvedValueOnce(new Response(null, { status: 503 }))
    .mockResolvedValueOnce(Response.json(profile));

  try {
    await act(async () => {
      await router.load();
      root.render(createElement(AuthProvider, {
        invalidateRoutes: router.invalidate,
        children: createElement(RouterProvider, { router }),
      }));
    });
    expect(container.querySelector('[role="alert"]')?.textContent).toBe('Could not verify your session.');
    expect(history.location.href).toBe('/media#watch');
    expect(checkProviders).not.toHaveBeenCalled();
    expect(container.querySelector('nav')).toBeNull();

    await act(async () => container.querySelector('button')!.click());
    expect(checkProviders).toHaveBeenCalledTimes(1);
    expect(container.querySelector('nav')).not.toBeNull();
    expect(request.mock.calls.map(([url]) => url)).toEqual(['/api/profile', '/api/profile']);

    await act(async () => { navigation = router.navigate({ to: '/settings', resetScroll: false }); });
    expect(history.location.href).toBe('/settings');
    expect(router.state.isLoading).toBe(true);
    await act(async () => statuses.resolve({ statuses: [], failedProviderIds: [] }));
    expect(history.location.href).toBe('/settings');
  } finally {
    await act(async () => {
      loading.resolve();
      await navigation;
    });
    await cleanup();
    settings.options.loader = originalLoader;
    settings.update({ component: originalComponent });
    statuses.resolve({ statuses: [], failedProviderIds: [] });
    checkProviders.mockRestore();
    request.mockRestore();
  }
});

test('login and successful logout clear account caches and invalidate routes', async () => {
  const { root, cleanup } = createAuthRoot();
  const invalidateRoutes = mock(async () => {});
  const observeAuth = mock<(auth: ReturnType<typeof useAuth>) => void>();
  const getAuth = () => observeAuth.mock.lastCall![0];
  const loadProfile = spyOn(authApi, 'getCurrentUser')
    .mockRejectedValueOnce(new AuthApiError('No session', 401))
    .mockResolvedValueOnce(profile);
  const login = spyOn(authApi, 'login').mockResolvedValue(undefined);
  const logout = spyOn(authApi, 'logout')
    .mockRejectedValueOnce(new Error('Sign-out request failed'))
    .mockResolvedValueOnce(undefined);
  const clearMusicCache = spyOn(platformManager, 'clearAllCaches').mockImplementation(() => {});
  const clearMediaCache = spyOn(media, 'clearProviderTitleDetailsCache').mockImplementation(() => {});

  function ObserveAuth() {
    const auth = useAuth();
    useEffect(() => observeAuth(auth), [auth]);
    return null;
  }

  try {
    await act(async () => root.render(createElement(AuthProvider, {
      invalidateRoutes,
      children: createElement(ObserveAuth),
    })));
    expect(getAuth()).toMatchObject({ status: 'signedOut', user: null });
    expect(invalidateRoutes).not.toHaveBeenCalled();

    await act(async () => getAuth().login({ email: profile.email, password: 'test-password' }));
    expect(getAuth()).toMatchObject({ status: 'signedIn', user: profile });
    expect(clearMusicCache).toHaveBeenCalledTimes(1);
    expect(clearMediaCache).toHaveBeenCalledTimes(1);
    expect(invalidateRoutes).toHaveBeenCalledTimes(1);

    await act(async () => getAuth().logout());
    expect(getAuth()).toMatchObject({
      status: 'signedIn',
      user: profile,
      logoutError: 'Could not sign out. Please try again.',
    });
    expect(clearMusicCache).toHaveBeenCalledTimes(1);
    expect(clearMediaCache).toHaveBeenCalledTimes(1);
    expect(invalidateRoutes).toHaveBeenCalledTimes(1);

    await act(async () => getAuth().logout());
    expect(getAuth()).toMatchObject({ status: 'signedOut', user: null, logoutError: null });
    expect(clearMusicCache).toHaveBeenCalledTimes(2);
    expect(clearMediaCache).toHaveBeenCalledTimes(2);
    expect(invalidateRoutes).toHaveBeenCalledTimes(2);
  } finally {
    await cleanup();
    for (const stub of [loadProfile, login, logout, clearMusicCache, clearMediaCache]) {
      stub.mockRestore();
    }
  }
});
