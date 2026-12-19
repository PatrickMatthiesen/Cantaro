import { expect, jest, mock, spyOn, test } from 'bun:test';
import { act, createElement } from 'react';
import { useProviderPanelState } from '../src/media/components/media-providers/useProviderPanelState';
import { mediaApi } from '../src/media/services/mediaApi';
import { createTestRoot } from './testDom';
import { configureMediaApi } from '../src/media/services/mediaApi.runtime';
import { MediaApiClient, type MediaImportEventSubscription } from '../src/media/services/mediaApi.client';
import { MediaApiError } from '../src/media/services/mediaApi.errors';
import type { MediaLibraryImportEventDto } from '../src/media/services/mediaApi.types';

function importEvent(status: string): MediaLibraryImportEventDto {
  return {
    providerId: 'myanimelist', importId: 'import-id', status, importedCount: 0,
    createdTitles: 0, createdEntries: 0, updatedEntries: 0,
    libraryChanged: false, occurredAt: '2026-11-18T18:00:00Z',
  };
}

function createImport() {
  const client = new MediaApiClient();
  const close = mock();
  const source = { close };
  const subscription = Promise.withResolvers<{
    event: (event: MediaLibraryImportEventDto) => void;
    disconnect: () => void;
  }>();
  client.importLibrary = async () => ({
    providerId: 'myanimelist', importId: 'import-id', status: 'queued',
  });
  client.subscribeToImportEvents = async (_providerId, _importId, event, onError) => {
    subscription.resolve({ event, disconnect: () => onError?.() });
    return source;
  };
  return { client, close, subscribed: subscription.promise };
}

test('a paused import stops waiting and points the user to reconnect', async () => {
  const { client, close, subscribed } = createImport();
  const work = client.importLibraryAndWait('myanimelist');
  const { event } = await subscribed;
  event(importEvent('queued'));
  event(importEvent('reconnect_required'));

  await expect(work).rejects.toThrow('Reconnect MyAnimeList in Settings');
  expect(close).toHaveBeenCalledTimes(1);
});

test('an already expired connection does not open a refresh stream', async () => {
  const { client } = createImport();
  const subscribe = spyOn(client, 'subscribeToImportEvents');
  client.importLibrary = async () => {
    throw new MediaApiError('request', 'Failed to import media library', { code: 'platform_reconnect_required' });
  };

  await expect(client.importLibraryAndWait('myanimelist')).rejects.toThrow('Reconnect MyAnimeList in Settings');
  expect(subscribe).not.toHaveBeenCalled();
});

test('a completed import returns its result and closes the stream', async () => {
  const { client, close, subscribed } = createImport();
  const work = client.importLibraryAndWait('myanimelist');
  const { event } = await subscribed;
  const completed = importEvent('completed');
  event(completed);

  await expect(work).resolves.toBe(completed);
  expect(close).toHaveBeenCalledTimes(1);
});

test('a disconnected import stream stops waiting', async () => {
  const { client, close, subscribed } = createImport();
  const work = client.importLibraryAndWait('myanimelist');
  const { disconnect } = await subscribed;
  disconnect();

  await expect(work).rejects.toThrow("Can't connect to the Cantaro server");
  expect(close).toHaveBeenCalledTimes(1);
});

test('cancelling a refresh closes a late subscription', async () => {
  const { client } = createImport();
  const started = Promise.withResolvers<void>();
  const opened = Promise.withResolvers<MediaImportEventSubscription>();
  const close = mock();
  client.subscribeToImportEvents = () => {
    started.resolve();
    return opened.promise;
  };
  const refresh = new AbortController();
  const work = client.importLibraryAndWait('myanimelist', refresh.signal);
  await started.promise;
  refresh.abort();

  await expect(work).rejects.toMatchObject({ name: 'AbortError' });
  opened.resolve({ close });
  await opened.promise;
  expect(close).toHaveBeenCalledTimes(1);
});

test('an import that never publishes completion stops waiting after the timeout', async () => {
  const { client, close, subscribed } = createImport();
  jest.useFakeTimers();
  try {
    const work = client.importLibraryAndWait('myanimelist');
    await subscribed;
    jest.runOnlyPendingTimers();
    await expect(work).rejects.toThrow('Reload is taking longer than expected');
    expect(close).toHaveBeenCalledTimes(1);
  } finally {
    jest.useRealTimers();
  }
});

test('import events use bearer headers, reject other imports, and cancel the fetch body', async () => {
  const client = new MediaApiClient();
  const encode = new TextEncoder();
  const bodyCancelled = mock();
  const completed = Promise.withResolvers<MediaLibraryImportEventDto>();
  const onDisconnect = mock();
  const frame = (value: unknown) => `data: ${JSON.stringify(value)}\r\n\r\n`;
  const stream = new ReadableStream<Uint8Array>({
    start(controller) {
      controller.enqueue(encode.encode(frame(null) + frame({ ...importEvent('completed'), importId: 'other' })));
      const valid = frame(importEvent('completed'));
      controller.enqueue(encode.encode(valid.slice(0, -3)));
      controller.enqueue(encode.encode(valid.slice(-3)));
    },
    cancel: bodyCancelled,
  });
  const request = spyOn(globalThis, 'fetch').mockResolvedValue(
    new Response(stream, { headers: { 'Content-Type': 'text/event-stream; charset=utf-8' } }),
  );
  configureMediaApi(() => ({
    baseUrl: 'https://cantaro.test',
    accessToken: 'test-token',
    includeCredentials: true,
  }));
  const controller = new AbortController();
  const events: MediaLibraryImportEventDto[] = [];
  try {
    await client.subscribeToImportEvents('myanimelist', 'import-id', (event) => {
      events.push(event);
      completed.resolve(event);
    }, onDisconnect, controller.signal);
    await completed.promise;

    expect(request).toHaveBeenCalledTimes(1);
    const [url, init] = request.mock.calls[0]!;
    expect(url).toBe('https://cantaro.test/api/media/providers/myanimelist/import/events?importId=import-id');
    expect(new Headers(init?.headers).get('Authorization')).toBe('Bearer test-token');
    expect(init?.credentials).toBe('omit');
    expect(events).toHaveLength(1);
    expect(events[0]?.importId).toBe('import-id');

    controller.abort();
    expect(init?.signal?.aborted).toBe(true);
    expect(bodyCancelled).toHaveBeenCalledTimes(1);
    expect(onDisconnect).not.toHaveBeenCalled();
  } finally {
    controller.abort();
    request.mockRestore();
    configureMediaApi(() => ({ includeCredentials: true }));
  }
});

test('the connected provider panel pauses its background stream while its own import is running', async () => {
  const { root, container, window, cleanup } = createTestRoot({ location: { search: '' } });
  const status = spyOn(mediaApi, 'getProviderStatus').mockResolvedValue({
    providerId: 'myanimelist', isConnected: true, connectionState: 'connected', needsReconnect: false,
  });
  const subscribe = spyOn(mediaApi, 'subscribeToImportEvents').mockResolvedValue({ close: mock() });
  const completed = Promise.withResolvers<MediaLibraryImportEventDto>();
  const runImport = spyOn(mediaApi, 'importLibraryAndWait').mockImplementation(() => {
    expect(subscribe.mock.calls[0]?.[4]?.aborted).toBe(true);
    return completed.promise;
  });

  function Panel() {
    const { handleImport, isImporting, lastImport } = useProviderPanelState('myanimelist');
    return createElement('button', { type: 'button', onClick: () => void handleImport() },
      isImporting ? 'Refreshing' : `Imported ${lastImport?.importedCount ?? 0}`);
  }
  try {
    await act(async () => root.render(createElement(Panel)));
    expect(subscribe).toHaveBeenCalledTimes(1);
    await act(async () => container.querySelector('button')!.dispatchEvent(new window.Event('click', { bubbles: true })));
    expect(container.textContent).toBe('Refreshing');
    expect(runImport).toHaveBeenCalledTimes(1);
    expect(subscribe).toHaveBeenCalledTimes(1);

    await act(async () => completed.resolve({ ...importEvent('completed'), importedCount: 3 }));
    expect(container.textContent).toBe('Imported 3');
    expect(subscribe).toHaveBeenCalledTimes(2);
    expect(subscribe.mock.calls[1]?.[4]?.aborted).toBe(false);
  } finally {
    await cleanup();
    for (const stub of [status, subscribe, runImport]) stub.mockRestore();
  }
});

test('a disconnected provider panel does not open an import event stream', async () => {
  const { root, cleanup } = createTestRoot({ location: { search: '' } });
  const status = spyOn(mediaApi, 'getProviderStatus').mockResolvedValue({
    providerId: 'myanimelist', isConnected: false, connectionState: 'disconnected', needsReconnect: false,
  });
  const subscribe = spyOn(mediaApi, 'subscribeToImportEvents').mockResolvedValue({ close: mock() });

  function Panel() {
    useProviderPanelState('myanimelist');
    return null;
  }
  try {
    await act(async () => root.render(createElement(Panel)));
    expect(status).toHaveBeenCalledTimes(1);
    expect(subscribe).not.toHaveBeenCalled();
  } finally {
    await cleanup();
    status.mockRestore();
    subscribe.mockRestore();
  }
});
