import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { authApi, AuthApiError } from '@cantaro/client-shared/auth';
import type { User, RegisterRequest, LoginRequest, ThemePreference } from '@cantaro/client-shared/auth';
import { platformManager } from '@cantaro/client-shared/music';
import { clearProviderTitleDetailsCache } from '@cantaro/client-shared/media';
import { AuthContext } from './AuthContext';
import type { AuthContextType, SessionState } from './AuthContext';

interface AuthProviderProps {
  children: ReactNode;
  invalidateRoutes: () => Promise<void>;
}

function clearAccountCaches() {
  platformManager.clearAllCaches();
  clearProviderTitleDetailsCache();
}

export const AuthProvider = ({ children, invalidateRoutes }: AuthProviderProps) => {
  const [session, setSession] = useState<SessionState>({ status: 'checking', user: null });
  const [logoutError, setLogoutError] = useState<string | null>(null);
  const profileRequest = useRef(0);

  const verifySession = useCallback(async () => {
    const request = ++profileRequest.current;
    let result: SessionState;
    try {
      result = { status: 'signedIn', user: await authApi.getCurrentUser() };
    } catch (error) {
      const status = error instanceof AuthApiError && error.status === 401 ? 'signedOut' : 'unavailable';
      result = { status, user: null };
    }
    if (request === profileRequest.current) setSession(result);
  }, []);

  useEffect(() => {
    void verifySession();
    return () => { profileRequest.current += 1; };
  }, [verifySession]);

  const retrySession = useCallback(() => {
    setSession({ status: 'checking', user: null });
    return verifySession();
  }, [verifySession]);

  const login = useCallback(async (request: LoginRequest) => {
    await authApi.login(request);
    const currentRequest = ++profileRequest.current;
    clearAccountCaches();
    const currentUser = await authApi.getCurrentUser();
    if (currentRequest !== profileRequest.current) return;
    setSession({ status: 'signedIn', user: currentUser });
    await invalidateRoutes();
  }, [invalidateRoutes]);

  const register = useCallback(async (request: RegisterRequest) => {
    await authApi.register(request);
  }, []);

  const logout = useCallback(async () => {
    setLogoutError(null);
    try {
      await authApi.logout();
    } catch {
      setLogoutError('Could not sign out. Please try again.');
      return;
    }
    profileRequest.current += 1;
    clearAccountCaches();
    setSession({ status: 'signedOut', user: null });
    await invalidateRoutes();
  }, [invalidateRoutes]);

  const setProfile = useCallback((profile: User) => {
    setSession((current) => current.user?.id === profile.id ? { status: 'signedIn', user: profile } : current);
  }, []);

  const themePreference = session.user?.preferences.theme;
  useEffect(() => {
    const theme = themePreference ?? (localStorage.getItem('cantaro-theme') as ThemePreference | null) ?? 'system';
    localStorage.setItem('cantaro-theme', theme);
    const media = window.matchMedia('(prefers-color-scheme: dark)');
    const applyTheme = () => {
      const resolved = theme === 'system' ? (media.matches ? 'dark' : 'light') : theme;
      document.documentElement.dataset.theme = resolved;
      document.documentElement.style.colorScheme = resolved;
    };
    applyTheme();
    media.addEventListener('change', applyTheme);
    return () => media.removeEventListener('change', applyTheme);
  }, [themePreference]);

  const value = useMemo<AuthContextType>(() => ({
    ...session,
    retrySession,
    login,
    register,
    logout,
    logoutError,
    setProfile,
  }), [session, retrySession, login, register, logout, logoutError, setProfile]);

  return <AuthContext.Provider value={value}>{children}</AuthContext.Provider>;
};
