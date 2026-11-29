import { useEffect } from 'react';
import { cantaroApiClient } from '../../platform/api/cantaroApiClient';
import type { ExtensionSettings } from '../../platform/settings/extensionSettings';
import { applyPopupTheme } from './popupTheme';

type ProfilePreferencesResponse = {
  preferences?: {
    theme?: 'system' | 'light' | 'dark';
    blurEmailAddress?: boolean;
    disabledWatchProviders?: string[];
    preferredMediaReleaseTrack?: string;
  };
};

type ExtensionProfilePreferences = {
  blurEmailAddress: boolean;
  disabledWatchProviders: string[];
  preferredMediaReleaseTrack?: string;
  theme: 'system' | 'light' | 'dark';
};

const defaultProfilePreferences = {
  blurEmailAddress: true,
  disabledWatchProviders: [] as string[],
  theme: 'system' as const,
};

async function loadProfilePreferences(baseUrl: string) {
  const profile = await cantaroApiClient.request<ProfilePreferencesResponse>(
    '/api/profile', undefined, baseUrl,
  );
  return { ...defaultProfilePreferences, ...profile.preferences };
}

async function readStoredBlurPreference() {
  const stored: Record<string, unknown> = await browser.storage.local.get('blurEmailAddress').catch(() => ({}));
  return typeof stored.blurEmailAddress === 'boolean' ? stored.blurEmailAddress : true;
}

export function useProfilePreferences({ baseUrl }: ExtensionSettings, sessionEmail: string | null, onPreferences: (preferences: Omit<ExtensionProfilePreferences, 'theme'>) => void) {
  useEffect(() => {
    onPreferences(defaultProfilePreferences);
    if (!sessionEmail) return;
    let active = true;

    void loadProfilePreferences(baseUrl)
      .then((preferences) => {
        if (!active) return;
        onPreferences(preferences);
        applyPopupTheme(preferences.theme);
        void browser.storage.local.set({
          blurEmailAddress: preferences.blurEmailAddress,
          cantaroTheme: preferences.theme,
        }).catch(() => undefined);
      })
      .catch(() => {
        void readStoredBlurPreference().then((blur) => {
          if (active) onPreferences({ blurEmailAddress: blur, disabledWatchProviders: [] });
        });
      });

    return () => { active = false; };
  }, [sessionEmail, onPreferences, baseUrl]);
}
