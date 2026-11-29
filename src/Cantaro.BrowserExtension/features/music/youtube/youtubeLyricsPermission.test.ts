import { afterEach, describe, expect, it, vi } from 'vitest';
import { requestYouTubeLyricsPermission, syncYouTubeLyricsScript, watchYouTubeLyricsPermissionRemoval } from './youtubeLyricsPermission';

const origins = ['https://www.youtube.com/*', 'https://music.youtube.com/*'];
const permission = { origins };

function fakeBrowser() {
  let registered = false;
  let granted = false;
  let onRemoved: ((removed: { origins: string[] }) => void) | undefined;
  const api = {
    permissions: {
      request: vi.fn(async () => { granted = true; return true; }),
      contains: vi.fn(async () => granted),
      remove: vi.fn(async () => { granted = false; return true; }),
      onRemoved: { addListener: vi.fn(listener => { onRemoved = listener; }) },
    },
    scripting: {
      getRegisteredContentScripts: vi.fn(async () => registered ? [{ id: 'cantaro-youtube-lyrics' }] : []),
      registerContentScripts: vi.fn(async () => { registered = true; }),
      unregisterContentScripts: vi.fn(async () => { registered = false; }),
      executeScript: vi.fn(async () => []),
    },
    tabs: { query: vi.fn(async () => [{ id: 42 }]) },
  };
  vi.stubGlobal('browser', api);
  return { ...api, revokeExternally: () => { granted = false; onRemoved?.({ origins: [origins[0]!] }); } };
}

describe('YouTube lyrics host access', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('starts requesting the two exact origins immediately and reports denial', async () => {
    const api = fakeBrowser();
    api.permissions.request.mockResolvedValueOnce(false);
    const result = requestYouTubeLyricsPermission();
    expect(api.permissions.request).toHaveBeenCalledExactlyOnceWith(permission);
    await expect(result).rejects.toThrow('Access to YouTube and YouTube Music was not granted.');
    expect(api.scripting.registerContentScripts).not.toHaveBeenCalled();
  });

  it('registers only with host access, injects existing tabs once, and removes access on disable', async () => {
    const api = fakeBrowser();
    await syncYouTubeLyricsScript(true);
    expect(api.scripting.registerContentScripts).not.toHaveBeenCalled();
    await requestYouTubeLyricsPermission();
    await Promise.all([syncYouTubeLyricsScript(true), syncYouTubeLyricsScript(true)]);
    expect(api.scripting.registerContentScripts).toHaveBeenCalledExactlyOnceWith([{
      id: 'cantaro-youtube-lyrics',
      matches: origins,
      js: ['content-scripts/youtube-lyrics.js'],
      runAt: 'document_idle',
      persistAcrossSessions: true,
    }]);
    expect(api.scripting.executeScript).toHaveBeenCalledExactlyOnceWith({
      target: { tabId: 42 }, files: ['/content-scripts/youtube-lyrics.js'],
    });
    await syncYouTubeLyricsScript(false);
    expect(api.scripting.unregisterContentScripts).toHaveBeenCalledExactlyOnceWith({ ids: ['cantaro-youtube-lyrics'] });
    expect(api.permissions.remove).toHaveBeenCalledExactlyOnceWith(permission);
  });

  it('unregisters the script and notifies consumers when the browser revokes access', async () => {
    const api = fakeBrowser();
    await requestYouTubeLyricsPermission();
    await syncYouTubeLyricsScript(true);
    const listener = vi.fn();
    watchYouTubeLyricsPermissionRemoval(listener);
    api.revokeExternally();
    await vi.waitFor(() => expect(listener).toHaveBeenCalledOnce());
    expect(api.scripting.unregisterContentScripts).toHaveBeenCalledOnce();
  });
});
