const origins = ['https://www.youtube.com/*', 'https://music.youtube.com/*'];
const permission = { origins };
const scriptId = 'cantaro-youtube-lyrics';
const scriptFile = 'content-scripts/youtube-lyrics.js';

export async function requestYouTubeLyricsPermission(): Promise<void> {
  // Firefox requires this API call to start directly in the click handler.
  if (!await browser.permissions.request(permission)) {
    throw new Error('Access to YouTube and YouTube Music was not granted.');
  }
}

export function hasYouTubeLyricsPermission(): Promise<boolean> {
  return browser.permissions.contains(permission);
}

export function removeYouTubeLyricsPermission(): Promise<boolean> {
  return browser.permissions.remove(permission);
}

let pending = Promise.resolve();

export function syncYouTubeLyricsScript(enabled: boolean, { removePermission = true } = {}): Promise<boolean> {
  const next = pending.then(async () => {
    if (!browser.scripting) return false;
    const filter = { ids: [scriptId] };
    const [registered] = await browser.scripting.getRegisteredContentScripts(filter);
    if (!enabled || !await hasYouTubeLyricsPermission()) {
      try {
        if (registered) await browser.scripting.unregisterContentScripts(filter);
      } finally {
        if (!enabled && removePermission) await removeYouTubeLyricsPermission();
      }
      return Boolean(registered);
    }
    if (registered) return false;

    await browser.scripting.registerContentScripts([{
      id: scriptId,
      matches: origins,
      js: [scriptFile],
      runAt: 'document_idle',
      persistAcrossSessions: true,
    }]);

    // Registration starts with the next document. Also enable existing tabs.
    const tabs = await browser.tabs.query({ url: origins }).catch(() => []);
    await Promise.all(tabs.map(async ({ id }) => {
      if (id === undefined) return;
      await browser.scripting.executeScript({
        target: { tabId: id },
        files: [`/${scriptFile}`],
      }).catch(() => undefined);
    }));
    return true;
  });
  pending = next.then(() => undefined, () => undefined);
  return next;
}

export function watchYouTubeLyricsPermissionRemoval(listener: () => void): void {
  browser.permissions.onRemoved.addListener(removed => {
    if (!removed.origins?.some(origin => origins.includes(origin))) return;
    void hasYouTubeLyricsPermission().then(async granted => {
      if (granted) return;
      // Internal revocation unregisters before removing origins.
      if (await syncYouTubeLyricsScript(false)) listener();
    }).catch(() => undefined);
  });
}

export function watchYouTubeLyricsPermissionGrant(listener: () => void): void {
  browser.permissions?.onAdded?.addListener(added => {
    if (!added.origins?.some(origin => origins.includes(origin))) return;
    void hasYouTubeLyricsPermission().then(granted => {
      if (granted) listener();
    }).catch(() => undefined);
  });
}
