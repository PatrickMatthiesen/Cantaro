import { parseHTML } from 'linkedom';
import { act, createElement } from 'react';
import { createRoot } from 'react-dom/client';
import { expect, it, vi } from 'vitest';
import { cantaroApiClient } from '../../platform/api/cantaroApiClient';
import type { ExtensionSettings } from '../../platform/settings/extensionSettings';
import { useProfilePreferences } from './useProfilePreferences';

it('reloads profile preferences on an origin change and keeps them when logging changes', async () => {
  const dom = parseHTML('<html><body><div id="root"></div></body></html>');
  vi.stubGlobal('document', dom.document);
  vi.stubGlobal('window', dom.window);
  vi.stubGlobal('IS_REACT_ACT_ENVIRONMENT', true);
  vi.stubGlobal('browser', { storage: { local: { set: vi.fn().mockResolvedValue(undefined) } } });
  const root = createRoot(dom.document.getElementById('root') as unknown as HTMLElement);
  const request = vi.spyOn(cantaroApiClient, 'request').mockResolvedValue({ preferences: { theme: 'dark' } });
  const onPreferences = vi.fn();
  const baseUrl = 'https://cantaro.example.test';
  const otherBaseUrl = 'https://other.example.test';

  function Profile({ settings }: { settings: ExtensionSettings }) {
    useProfilePreferences(settings, 'user@example.test', onPreferences);
    return null;
  }

  try {
    await act(async () => root.render(createElement(Profile, { settings: { baseUrl, verboseLogging: false } })));
    await act(async () => root.render(createElement(Profile, { settings: { baseUrl, verboseLogging: true } })));
    expect(request).toHaveBeenCalledExactlyOnceWith('/api/profile', undefined, baseUrl);

    await act(async () => root.render(createElement(Profile, { settings: { baseUrl: otherBaseUrl, verboseLogging: true } })));
    expect(request).toHaveBeenCalledTimes(2);
    expect(request).toHaveBeenLastCalledWith('/api/profile', undefined, otherBaseUrl);
  } finally {
    await act(async () => root.unmount());
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  }
});
