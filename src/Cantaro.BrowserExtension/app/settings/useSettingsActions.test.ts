import { act, createElement } from 'react';
import { createRoot } from 'react-dom/client';
import { parseHTML } from 'linkedom';
import { afterEach, expect, it, vi } from 'vitest';
import { useSettingsActions } from './useSettingsActions';

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

it.each([
  ['http://cantaro.test', 'Self-hosted Cantaro instances must use HTTPS.'],
  ['https://cantaro.test', 'Access to https://cantaro.test was not granted.'],
])('shows the exact error when saving %s fails', async (baseUrl, message) => {
  const dom = parseHTML('<html><body><div id="root"></div></body></html>');
  vi.stubGlobal('window', dom.window);
  vi.stubGlobal('document', dom.document);
  vi.stubGlobal('IS_REACT_ACT_ENVIRONMENT', true);
  vi.stubGlobal('browser', { permissions: { contains: async () => false, request: async () => false } });
  vi.spyOn(console, 'error').mockImplementation(() => {});
  const notify = vi.fn();
  const applySettings = vi.fn();
  const savedSettings = { baseUrl: 'https://old.test', verboseLogging: false };
  let save: (() => Promise<boolean>) | undefined;
  function Harness() {
    save = useSettingsActions({
      savedSettings,
      draft: { ...savedSettings, baseUrl },
      notify,
      applySettings,
      setSession: vi.fn(),
      setSessionEmail: vi.fn(),
    }).save;
    return null;
  }
  const root = createRoot(dom.document.getElementById('root') as unknown as HTMLElement);
  try {
    await act(async () => root.render(createElement(Harness)));
    await act(async () => expect(await save?.()).toBe(false));
    expect(notify).toHaveBeenCalledExactlyOnceWith(message, 'error');
    expect(applySettings).not.toHaveBeenCalled();
  } finally {
    await act(async () => root.unmount());
  }
});
