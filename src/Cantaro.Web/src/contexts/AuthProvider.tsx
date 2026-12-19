import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { ReactNode } from 'react';
import { authApi } from '@cantaro/client-shared/auth';
import type { User, RegisterRequest, LoginRequest, ThemePreference } from '@cantaro/client-shared/auth';
import { platformManager } from '@cantaro/client-shared/music';
import { clearProviderTitleDetailsCache } from '@cantaro/client-shared/media';
import { AuthContext } from './AuthContext';
import type { AuthContextType } from './AuthContext';

interface AuthProviderProps {
  children: ReactNode;
  invalidateRoutes: () => Promise<void>;
}

function clearAccountCaches() {
  platformManager.clearAllCaches();
  clearProviderTitleDetailsCache();
}

export const AuthProvider = ({ children, invalidateRoutes }: AuthProviderProps) => {
  const [user, setUser] = useState<User | null>(null);
  const [isLoading, setIsLoading] = useState(true);
  const [logoutError, setLogoutError] = useState<string | null>(null);
  const profileRequest = useRef(0);

  useEffect(() => {
    const request = ++profileRequest.current;
    const loadUser = async () => {
      try {
        const currentUser = await authApi.getCurrentUser();
        if (request === profileRequest.current) setUser(currentUser);
      } catch {
        // User is not authenticated or session expired
        console.log('No active session');
      }
      if (request === profileRequest.current) setIsLoading(false);
    };

    loadUser();
    return () => { profileRequest.current += 1; };
  }, []);

  const login = useCallback(async (request: LoginRequest) => {
    await authApi.login(request);
    const currentRequest = ++profileRequest.current;
    clearAccountCaches();
    const currentUser = await authApi.getCurrentUser();
    if (currentRequest !== profileRequest.current) return;
    setUser(currentUser);
    setIsLoading(false);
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
    setUser(null);
    setIsLoading(false);
    await invalidateRoutes();
  }, [invalidateRoutes]);

  const setProfile = useCallback((profile: User) => {
    setUser((current) => current?.id === profile.id ? profile : current);
  }, []);

  useEffect(() => {
    const theme = user?.preferences.theme ?? (localStorage.getItem('cantaro-theme') as ThemePreference | null) ?? 'system';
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
  }, [user?.preferences.theme]);

  const value = useMemo<AuthContextType>(() => ({
    user,
    isAuthenticated: !!user,
    isLoading,
    login,
    register,
    logout,
    logoutError,
    setProfile,
  }), [user, isLoading, login, register, logout, logoutError, setProfile]);

  return <AuthContext.Provider value={value}>{children}</AuthContext.Provider>;
};
