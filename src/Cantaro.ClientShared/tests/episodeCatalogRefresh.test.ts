import { expect, spyOn, test } from 'bun:test';
import { parseHTML } from 'linkedom';
import { act, createElement } from 'react';
import { createRoot } from 'react-dom/client';
import { MediaEntryDetailPage } from '../src/media/pages/MediaEntryDetailPage';
import { MediaEntryDetailPageView } from '../src/media/pages/media-entry-detail/MediaEntryDetailView';
import type { ContinueWatchingState, EpisodeCatalogState, MediaEntryDetailPageViewProps } from '../src/media/pages/media-entry-detail/mediaEntryDetailTypes';
import { useContinueWatching, useEpisodeCatalog } from '../src/media/pages/media-entry-detail/useMediaEntryDetailState';
import { mediaApi, type MediaEntryDetailModel, type MediaEpisodeCatalogDto } from '../src/media/services/mediaApi';

function createEntry(id: string): MediaEntryDetailModel {
  return {
    id: '', mediaTitleId: id, viewerStateStatus: 'loaded', isInLibrary: true,
    provider: '', providerMediaId: '', status: 'planned', score: null,
    providerListNames: [], isConnected: false, providerLinks: [],
    updatedAt: '2026-10-15T12:00:00Z',
    title: {
      id, canonicalTitle: id, synonyms: [], mediaKind: 'series', episodeCount: 151,
      primaryProgressDimension: 'episode', releaseStatusDimension: 'airing',
      updatedAt: '2026-10-15T12:00:00Z', providerLinks: [],
    },
  };
}

function createCatalog(prefix: string): MediaEpisodeCatalogDto {
  return {
    seriesDestinations: [], specials: [],
    episodes: Array.from({ length: 151 }, (_, index) => ({
      episodeNumber: index + 1,
      seasonNumber: index === 0 ? 1 : 2,
      seasonEpisodeNumber: Math.max(1, index),
      destinations: [{ serviceId: 'crunchyroll', url: `https://www.crunchyroll.com/watch/${prefix}${index + 1}` }],
    })),
  };
}

function deferredCatalog() {
  const { promise, resolve, reject } = Promise.withResolvers<MediaEpisodeCatalogDto>();
  return { promise, resolve, reject };
}

const noop = () => {};
const viewProps = {
  embedded: false, isLoading: false, error: null, snackbar: null,
  availabilityByProviderLink: {}, isRefreshingProgress: false, isSavingStatus: false,
  isSavingScore: false, isAddingToLibrary: false, showLinkDialog: false, unlinkingId: null,
  progressEpisodes: undefined, progressChapters: undefined, progressVolumes: undefined,
  selectedStatus: 'planned', continueWatching: { status: 'loading' }, franchiseGraph: { status: 'loading' },
  activeTab: 'episodes', onTabChange: noop, onNavigateBack: noop, onLoadEntry: async () => {},
  onSetShowLinkDialog: noop, onSetProgressEpisodes: noop, onSetProgressChapters: noop,
  onSetProgressVolumes: noop, onSetSelectedStatus: noop, onRefreshProgress: noop,
  onSaveStatus: noop, onScoreChange: noop, onAddToLibrary: noop, onUnlink: noop, onReloadFranchise: noop,
} satisfies Omit<MediaEntryDetailPageViewProps, 'entry' | 'mediaTitleId' | 'episodeCatalog' | 'onReloadEpisodes'>;

function createTestRoot() {
  const { document, window } = parseHTML('<html><body><div id="root"></div></body></html>');
  const globals = { window, document, IS_REACT_ACT_ENVIRONMENT: true };
  const originals = Object.fromEntries(Object.keys(globals).map(key => [key, Object.getOwnPropertyDescriptor(globalThis, key)]));
  for (const [key, value] of Object.entries(globals)) {
    Object.defineProperty(globalThis, key, { configurable: true, writable: true, value });
  }
  const container = document.getElementById('root')!;
  const root = createRoot(container as unknown as HTMLElement);
  const cleanup = async () => {
    await act(async () => root.unmount());
    for (const [key, descriptor] of Object.entries(originals)) {
      if (descriptor) Object.defineProperty(globalThis, key, descriptor);
      else Reflect.deleteProperty(globalThis, key);
    }
  };
  return { root, container, window, cleanup };
}

test('episode link refresh retains the selected season and row window through overlapping requests, failure and retry', async () => {
  const { root, container, window, cleanup } = createTestRoot();
  const requests: Array<ReturnType<typeof deferredCatalog>> = [];
  const getEpisodes = spyOn(mediaApi, 'getEpisodes').mockImplementation(() => {
    const request = deferredCatalog();
    requests.push(request);
    return request.promise;
  });
  const getContinueWatching = spyOn(mediaApi, 'getContinueWatching')
    .mockRejectedValueOnce(new Error('next episode failed'))
    .mockResolvedValue({ outcome: 'completed' });
  let reload = noop;
  const states: EpisodeCatalogState[] = [];
  const continueStates: ContinueWatchingState[] = [];
  function Harness({ entry }: { entry: MediaEntryDetailModel }) {
    const { state, reload: reloadEpisodes } = useEpisodeCatalog(entry);
    const continueWatching = useContinueWatching(entry, state);
    reload = reloadEpisodes;
    states.push(state);
    continueStates.push(continueWatching);
    return createElement(MediaEntryDetailPageView, {
      ...viewProps, entry, mediaTitleId: entry.mediaTitleId,
      episodeCatalog: state, onReloadEpisodes: reloadEpisodes, continueWatching,
    });
  }
  const panel = () => container.querySelector('#media-detail-panel-episodes')!;
  const links = () => [...panel().querySelectorAll('ol a')];
  const button = (label: string) => [...panel().querySelectorAll('button')].find(item => item.textContent === label)!;
  const season = () => panel().querySelector('select[aria-label="Season"]')!;
  const click = (label: string) => act(async () => {
    button(label).dispatchEvent(new window.Event('click', { bubbles: true }));
  });
  try {
    await act(async () => root.render(createElement(Harness, { entry: createEntry('first') })));
    expect(links()).toHaveLength(0);
    await act(async () => requests[0]!.resolve(createCatalog('OLD')));
    await act(async () => {
      season().querySelector('option[value="season:2"]')!.selected = true;
      season().dispatchEvent(new window.Event('change', { bubbles: true }));
    });
    await click('Show later episodes');
    expect(links()).toHaveLength(100);
    const firstLink = links()[0]!;
    expect(firstLink.getAttribute('href')).toEndWith('OLD52');
    expect(continueStates.at(-1)?.status).toBe('error');
    expect(getContinueWatching).toHaveBeenCalledTimes(1);

    await click('Check for updates');
    expect(links()[0] === firstLink).toBe(true);
    expect(getContinueWatching).toHaveBeenCalledTimes(1);
    await act(async () => requests[1]!.resolve(createCatalog('OLD')));
    expect(links()[0] === firstLink).toBe(true);
    expect(getContinueWatching).toHaveBeenCalledTimes(2);
    expect(continueStates.at(-1)).toEqual({ status: 'loaded', value: { outcome: 'completed' } });

    await click('Check for updates');
    expect(links()[0] === firstLink).toBe(true);
    expect(button('Check for updates').disabled).toBe(true);
    expect(button('Check for updates').getAttribute('aria-busy')).toBe('true');
    expect(season().value).toBe('season:2');
    await act(async () => reload());
    await act(async () => requests[2]!.resolve(createCatalog('STALE')));
    expect(links()[0] === firstLink).toBe(true);
    expect(firstLink.getAttribute('href')).toEndWith('OLD52');
    expect(button('Check for updates').disabled).toBe(true);
    await act(async () => requests[3]!.reject(new Error('refresh failed')));
    expect(links()[0] === firstLink).toBe(true);
    expect(getContinueWatching).toHaveBeenCalledTimes(2);
    expect(panel().querySelector('[role="alert"]')?.textContent).toContain('Episode links');
    await click('Try again');
    expect(links()[0] === firstLink).toBe(true);
    await act(async () => requests[4]!.resolve(createCatalog('NEW')));
    expect(links()[0] === firstLink).toBe(true);
    expect(firstLink.getAttribute('href')).toEndWith('NEW52');
    expect(season().value).toBe('season:2');
    expect(panel().querySelector('[role="alert"]')).toBeNull();
    expect(button('Check for updates').disabled).toBe(false);

    await act(async () => reload());
    const beforeSwitch = states.length;
    await act(async () => root.render(createElement(Harness, { entry: createEntry('second') })));
    expect(states.slice(beforeSwitch).every(state => state.status === 'loading')).toBe(true);
    expect(links()).toHaveLength(0);
    await act(async () => requests[5]!.resolve(createCatalog('STALE')));
    expect(links()).toHaveLength(0);
    await act(async () => requests[6]!.reject(new Error('initial load failed')));
    expect(states.at(-1)).toEqual({ status: 'error' });
    expect(links()).toHaveLength(0);
    expect(panel().querySelector('[role="alert"]')?.textContent).toContain('Episode links could not be loaded');
    await click('Try again');
    await act(async () => requests[7]!.resolve(createCatalog('SECOND')));
    expect(links()[0]!.getAttribute('href')).toEndWith('SECOND1');
  } finally {
    await cleanup();
    getEpisodes.mockRestore();
    getContinueWatching.mockRestore();
  }
});

test('the detail page loads the canonical title catalog after an initial title failure and on navigation', async () => {
  const { root, container, window, cleanup } = createTestRoot();
  const titleId = 'abcdef01-2345-6789-abcd-ef0123456789';
  const routeId = titleId.toUpperCase();
  const nextTitleId = '01234567-abcd-ef01-2345-6789abcdef01';
  const nextCatalog = deferredCatalog();
  const getEpisodes = spyOn(mediaApi, 'getEpisodes')
    .mockResolvedValueOnce(createCatalog('ROUTE'))
    .mockImplementation(() => nextCatalog.promise);
  const mocks = [
    spyOn(mediaApi, 'getMediaTitle')
      .mockRejectedValueOnce(new Error('Title unavailable'))
      .mockImplementation(async (id) => createEntry(id.toLowerCase()).title),
    spyOn(mediaApi, 'getViewerState').mockResolvedValue(null),
    getEpisodes,
    spyOn(mediaApi, 'getFranchiseGraph').mockRejectedValue(new Error('Not available')),
    spyOn(mediaApi, 'openLibraryEvents').mockResolvedValue(new Response(null, { status: 401 })),
  ];
  try {
    await act(async () => root.render(createElement(MediaEntryDetailPage, {
      mediaTitleId: routeId, activeTab: 'episodes', onNavigateBack: noop,
    })));
    expect(getEpisodes).not.toHaveBeenCalled();
    const retry = [...container.querySelectorAll('button')].find(item => item.textContent === 'Try again')!;
    await act(async () => retry.dispatchEvent(new window.Event('click', { bubbles: true })));
    const firstLink = () => container.querySelector('#media-detail-panel-episodes ol a');
    expect(getEpisodes).toHaveBeenCalledWith(titleId);
    expect(firstLink()?.getAttribute('href')).toEndWith('ROUTE1');
    await act(async () => root.render(createElement(MediaEntryDetailPage, {
      mediaTitleId: nextTitleId, activeTab: 'episodes', onNavigateBack: noop,
    })));
    expect(getEpisodes).toHaveBeenCalledWith(nextTitleId);
    expect(firstLink()).toBeNull();
    await act(async () => nextCatalog.resolve(createCatalog('NEXT')));
    expect(firstLink()?.getAttribute('href')).toEndWith('NEXT1');
  } finally {
    await cleanup();
    for (const mock of mocks) mock.mockRestore();
  }
});
