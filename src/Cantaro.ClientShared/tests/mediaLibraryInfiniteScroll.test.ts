import { expect, spyOn, test } from 'bun:test';
import { act, createElement, useState } from 'react';
import { MediaLibraryPage } from '../src/media/pages/MediaLibraryPage';
import { mediaApi, type MediaLibraryPageDto, type MediaLibraryQueryParams } from '../src/media/services/mediaApi';
import { createTestRoot } from './testDom';

function libraryPage(page: number, totalPages: number, title: string): MediaLibraryPageDto {
  return {
    page, totalPages, pageSize: 24, totalCount: (totalPages - 1) * 24 + 1,
    availableProviderListNames: [],
    items: [{
      id: title, mediaTitleId: title, canonicalTitle: title, mediaKind: 'anime',
      status: 'current', score: null, primaryProgressDimension: 'episode',
      provider: 'anilist', providerMediaId: title, providerListNames: [],
      isConnected: true, updatedAt: '2026-10-15T12:00:00Z',
    }],
  };
}

function setupLibrary(loadPage: typeof mediaApi.getLibrary, supportsIntersection = true) {
  const observed = new Set<TestIntersectionObserver>();
  class TestIntersectionObserver {
    target?: Element;
    callback: (entries: Pick<IntersectionObserverEntry, 'isIntersecting' | 'target'>[]) => void;

    constructor(callback: TestIntersectionObserver['callback']) {
      this.callback = callback;
    }

    observe(target: Element) {
      this.target = target;
      observed.add(this);
    }

    disconnect() {
      observed.delete(this);
    }

    intersect(isIntersecting: boolean) {
      this.callback([{ target: this.target!, isIntersecting }]);
    }
  }

  const { root, container, window, cleanup } = createTestRoot({
    IntersectionObserver: supportsIntersection ? TestIntersectionObserver : undefined,
    getComputedStyle: () => ({ overflowY: 'visible' }),
  });
  const getLibrary = spyOn(mediaApi, 'getLibrary').mockImplementation(loadPage);
  const statuses = spyOn(mediaApi, 'getProviderStatuses').mockResolvedValue({ statuses: [], failedProviderIds: [] });
  let publishChange: () => void;
  const stream = new ReadableStream<Uint8Array>({
    start(controller) {
      publishChange = () => controller.enqueue(new TextEncoder().encode('event: library-changed\ndata: {}\n\n'));
    },
  });
  const events = spyOn(mediaApi, 'openLibraryEvents').mockResolvedValue(
    new Response(stream, { headers: { 'Content-Type': 'text/event-stream' } }),
  );

  function RoutedLibrary({ initialPage }: { initialPage: number }) {
    const [filters, setFilters] = useState<MediaLibraryQueryParams>({ collection: 'film-tv', page: initialPage });
    return createElement(MediaLibraryPage, {
      filterDefaults: filters, onFiltersChange: setFilters, onNavigateEntry: () => {},
    });
  }

  const button = (label: string) => [...container.querySelectorAll('button')].find(item => item.textContent?.trim() === label);
  return {
    render: (initialPage = 1) => act(async () => root.render(createElement(RoutedLibrary, { initialPage }))),
    publishChange: () => act(async () => publishChange()),
    requestedPages: () => getLibrary.mock.calls.map(([params]) => params?.page),
    getLibrary,
    cards: () => [...container.querySelectorAll('button[aria-label^="Open "]')].map(card => card.getAttribute('aria-label')),
    button,
    click: (label: string) => act(async () => {
      const control = button(label);
      expect(control).toBeDefined();
      control!.dispatchEvent(new window.Event('click', { bubbles: true }));
    }),
    observed,
    intersect: (...entries: boolean[]) => act(async () => {
      expect(observed.size).toBe(1);
      const [observer] = observed;
      for (const isIntersecting of entries) observer!.intersect(isIntersecting);
    }),
    async cleanup() {
      await cleanup();
      for (const stub of [getLibrary, statuses, events]) stub.mockRestore();
    },
  };
}

test('loads one page initially, appends once on intersection, and stops on the last page', async () => {
  const next = Promise.withResolvers<MediaLibraryPageDto>();
  const library = setupLibrary(async (params) => params?.page === 1 ? libraryPage(1, 2, 'First') : next.promise);
  try {
    await library.render();
    expect(library.requestedPages()).toEqual([1]);
    expect(library.getLibrary.mock.calls[0]?.[0]?.pageSize).toBe(24);
    expect(library.cards()).toEqual(['Open First']);

    await library.intersect(false);
    expect(library.requestedPages()).toEqual([1]);
    await library.intersect(true, true);
    expect(library.requestedPages()).toEqual([1, 2]);
    expect(library.cards()).toEqual(['Open First']);

    await act(async () => next.resolve(libraryPage(2, 2, 'Second')));
    expect(library.cards()).toEqual(['Open First', 'Open Second']);
    expect(library.observed.size).toBe(0);
    expect(library.button('Load more')).toBeUndefined();
    expect(library.requestedPages()).toEqual([1, 2]);
  } finally {
    await library.cleanup();
  }
});

test('keeps cards after a load-more failure and retries the same page using the fallback controls', async () => {
  const next = Promise.withResolvers<MediaLibraryPageDto>();
  const library = setupLibrary(async (params) => params?.page === 1 ? libraryPage(1, 2, 'First') : next.promise, false);
  try {
    await library.render();
    await library.click('Load more');
    await act(async () => next.reject(new Error('Page request failed')));
    expect(library.cards()).toEqual(['Open First']);
    expect(library.requestedPages()).toEqual([1, 2]);

    library.getLibrary.mockResolvedValueOnce(libraryPage(2, 2, 'Second'));
    await library.click('Try again');
    expect(library.requestedPages()).toEqual([1, 2, 2]);
    expect(library.cards()).toEqual(['Open First', 'Open Second']);
    expect(library.button('Try again')).toBeUndefined();
  } finally {
    await library.cleanup();
  }
});

test('starts a new filter on page one and ignores a late page for the previous filter', async () => {
  const next = Promise.withResolvers<MediaLibraryPageDto>();
  const filtered = Promise.withResolvers<MediaLibraryPageDto>();
  const library = setupLibrary(async (params) => {
    if (params?.collection === 'manga') return filtered.promise;
    return params?.page === 2 ? libraryPage(2, 3, 'Original') : next.promise;
  });
  try {
    await library.render(2);
    expect(library.requestedPages()).toEqual([2]);
    expect(library.cards()).toEqual(['Open Original']);
    await library.intersect(true);
    expect(library.requestedPages()).toEqual([2, 3]);

    await library.click('Manga');
    expect(library.requestedPages()).toEqual([2, 3, 1]);
    expect(library.cards()).toEqual([]);

    await act(async () => filtered.resolve(libraryPage(1, 1, 'Filtered')));
    expect(library.cards()).toEqual(['Open Filtered']);
    await act(async () => next.resolve(libraryPage(3, 3, 'Stale')));
    expect(library.cards()).toEqual(['Open Filtered']);
    expect(library.requestedPages()).toEqual([2, 3, 1]);
  } finally {
    await library.cleanup();
  }
});

test('revalidates an in-flight first page on live updates and refreshes loaded pages together', async () => {
  const first = Promise.withResolvers<MediaLibraryPageDto>();
  const library = setupLibrary(() => first.promise);
  try {
    await library.render();
    library.getLibrary.mockResolvedValueOnce(libraryPage(1, 3, 'First'));
    await library.publishChange();
    expect(library.requestedPages()).toEqual([1]);
    await act(async () => first.resolve(libraryPage(1, 3, 'Stale')));
    expect(library.requestedPages()).toEqual([1, 1]);
    expect(library.cards()).toEqual(['Open First']);

    library.getLibrary.mockResolvedValueOnce(libraryPage(2, 3, 'Second'));
    await library.intersect(true);
    const refreshed = Promise.withResolvers<MediaLibraryPageDto>();
    library.getLibrary.mockResolvedValueOnce(libraryPage(1, 3, 'New')).mockReturnValueOnce(refreshed.promise);
    await library.publishChange();
    expect(library.requestedPages()).toEqual([1, 1, 2, 1, 2]);
    expect(library.cards()).toEqual(['Open First', 'Open Second']);
    await act(async () => refreshed.resolve(libraryPage(2, 3, 'First')));
    expect(library.cards()).toEqual(['Open New', 'Open First']);
  } finally {
    await library.cleanup();
  }
});
