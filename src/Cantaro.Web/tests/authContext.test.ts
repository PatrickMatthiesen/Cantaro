import { expect, mock, spyOn, test } from 'bun:test';
import { act, createElement, useEffect } from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { authApi } from '@cantaro/client-shared/auth';
import type { User } from '@cantaro/client-shared/auth';
import * as media from '@cantaro/client-shared/media';
import { platformManager } from '@cantaro/client-shared/music';
import { createTestRoot } from '../../Cantaro.ClientShared/tests/testDom';
import { useAuth } from '../src/contexts/AuthContext';
import { AuthProvider } from '../src/contexts/AuthProvider';

function AuthStatus() {
  const { isLoading } = useAuth();
  return isLoading ? 'Loading' : 'Ready';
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
  }))).toBe('Loading');
});

test('login and successful logout clear account caches and invalidate routes', async () => {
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
  const { root, cleanup } = createTestRoot({
    localStorage: { getItem: () => null, setItem: mock() },
    matchMedia: () => ({ matches: false, addEventListener: mock(), removeEventListener: mock() }),
  });
  const invalidateRoutes = mock(async () => {});
  const observeAuth = mock<(auth: ReturnType<typeof useAuth>) => void>();
  const getAuth = () => observeAuth.mock.lastCall![0];
  const loadProfile = spyOn(authApi, 'getCurrentUser')
    .mockRejectedValueOnce(new Error('No session'))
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
    expect(getAuth()).toMatchObject({ isLoading: false, isAuthenticated: false, user: null });
    expect(invalidateRoutes).not.toHaveBeenCalled();

    await act(async () => getAuth().login({ email: profile.email, password: 'test-password' }));
    expect(getAuth()).toMatchObject({ isAuthenticated: true, user: profile });
    expect(clearMusicCache).toHaveBeenCalledTimes(1);
    expect(clearMediaCache).toHaveBeenCalledTimes(1);
    expect(invalidateRoutes).toHaveBeenCalledTimes(1);

    await act(async () => getAuth().logout());
    expect(getAuth()).toMatchObject({
      isAuthenticated: true,
      user: profile,
      logoutError: 'Could not sign out. Please try again.',
    });
    expect(clearMusicCache).toHaveBeenCalledTimes(1);
    expect(clearMediaCache).toHaveBeenCalledTimes(1);
    expect(invalidateRoutes).toHaveBeenCalledTimes(1);

    await act(async () => getAuth().logout());
    expect(getAuth()).toMatchObject({ isAuthenticated: false, user: null, logoutError: null });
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
