import { useLayoutEffect, useRef, type RefObject } from 'react';
import { LibraryEntryCard } from '../LibraryEntryCard';
import { ActionButton } from '../../../ui';
import type { MediaLibraryDensity } from '../../pages/MediaLibraryPage';
import type { MediaApiError } from '../../services/mediaApi.errors';
import type { MediaLibraryListItemDto, MediaLibraryQueryParams } from '../../services/mediaApi';

interface LibraryContentSectionProps {
    error: MediaApiError | null;
    isLoading: boolean;
    hasCurrentData: boolean;
    items: MediaLibraryListItemDto[];
    filters: MediaLibraryQueryParams;
    hasActiveFilters: boolean;
    hasNextPage: boolean;
    isLoadingMore: boolean;
    loadMoreError: MediaApiError | null;
    loadNextPage: () => Promise<void>;
    onRetry: () => Promise<void>;
    onNavigateEntry: (id: string) => void;
    onNavigateProviders?: () => void;
    density?: MediaLibraryDensity;
}

function libraryGridClassName(density: MediaLibraryDensity) {
    return density === 'compact'
        ? 'grid grid-cols-3 gap-x-2 gap-y-4 sm:grid-cols-4 md:grid-cols-5 lg:grid-cols-6 xl:grid-cols-7 2xl:grid-cols-8'
        : 'grid grid-cols-2 gap-x-3 gap-y-5 sm:grid-cols-3 md:grid-cols-4 lg:grid-cols-5 2xl:grid-cols-6';
}

function LibraryLoadingGrid({ density }: { density: MediaLibraryDensity }) {
    const skeletonCount = density === 'compact' ? 9 : 10;

    return (
        <div className={libraryGridClassName(density)}>
            {Array.from({ length: skeletonCount }).map((_, index) => (
                <div
                    key={index}
                    className="aspect-[0.72] animate-pulse border border-border-subtle bg-surface-subtle"
                />
            ))}
        </div>
    );
}

const libraryErrorMessages: Partial<Record<MediaApiError['kind'], { title: string; detail: string }>> = {
    connection: {
        title: "Can't connect to the Cantaro server",
        detail: 'Check your connection, then try again.',
    },
    authentication: {
        title: 'Your Cantaro session has expired',
        detail: 'Sign in again, then try loading your library.',
    },
    authorization: {
        title: "Cantaro can't access your library",
        detail: 'Check your account permissions, then try again.',
    },
    'service-unavailable': {
        title: 'The Cantaro server is temporarily unavailable',
        detail: 'Try again in a moment.',
    },
    server: {
        title: "The Cantaro server couldn't load your library",
        detail: 'Try again in a moment.',
    },
};

function LibraryErrorState({ error, onRetry }: { error: MediaApiError; onRetry: () => Promise<void> }) {
    const { title, detail } = libraryErrorMessages[error.kind] ?? {
        title: "Cantaro couldn't load your library",
        detail: 'Try again to reload your library.',
    };

    return (
        <section className="border-y border-danger-border bg-danger-surface px-4 py-6">
            <p className="font-semibold text-danger-content">{title}</p>
            <p className="mt-1 text-sm text-danger-content">{detail}</p>
            <div className="mt-3">
                <ActionButton tone="secondary" onClick={() => void onRetry()}>Try again</ActionButton>
            </div>
        </section>
    );
}

function LibraryInlineError({ error, onRetry }: { error: MediaApiError; onRetry: () => Promise<void> }) {
    return (
        <div className="sticky bottom-2 z-10 flex items-center justify-between gap-3 border border-danger-border bg-surface p-3" role="status">
            <p className="text-sm font-medium text-danger-content">{error.message}</p>
            <ActionButton tone="secondary" className="shrink-0" onClick={() => void onRetry()}>Try again</ActionButton>
        </div>
    );
}

function LibraryEmptyState({ hasActiveFilters, onNavigateProviders }: { hasActiveFilters: boolean; onNavigateProviders?: () => void }) {
    return (
        <section className="border-y border-border-subtle py-12 text-center">
            <p className="font-semibold text-content">No library entries found</p>
            <p className="mt-1 text-sm text-content-subtle">
                {hasActiveFilters
                    ? 'Try removing some filters.'
                    : 'Import your library from a provider to get started.'}
            </p>
            {!hasActiveFilters && onNavigateProviders ? (
                <div className="mt-4">
                    <ActionButton tone="personal" onClick={onNavigateProviders}>
                        Go to Providers
                    </ActionButton>
                </div>
            ) : null}
        </section>
    );
}

function libraryScrollRoot(target: HTMLElement) {
    for (let ancestor = target.parentElement; ancestor; ancestor = ancestor.parentElement) {
        if (ancestor === document.scrollingElement) break;
        const { overflowY } = window.getComputedStyle(ancestor);
        if ((overflowY === 'auto' || overflowY === 'scroll') && ancestor.scrollHeight > ancestor.clientHeight) {
            return ancestor;
        }
    }
    return null;
}

type LibraryLoadMoreProps = Pick<LibraryContentSectionProps,
    'items' | 'hasNextPage' | 'isLoading' | 'isLoadingMore' | 'loadMoreError' | 'loadNextPage'
> & { gridRef: RefObject<HTMLDivElement | null> };

function LibraryLoadMore({
    gridRef,
    items,
    hasNextPage,
    isLoading,
    isLoadingMore,
    loadMoreError,
    loadNextPage,
}: LibraryLoadMoreProps) {
    const footerRef = useRef<HTMLDivElement>(null);
    const isBusy = isLoading || isLoadingMore;
    const focusedAt = useRef<number | null>(null);

    // Keep forward keyboard navigation on the newly inserted cards.
    useLayoutEffect(() => {
        const index = focusedAt.current;
        if (index === null || items.length <= index) return;
        focusedAt.current = null;
        const card = gridRef.current?.children[index];
        if (card instanceof HTMLElement) card.focus();
    }, [gridRef, items]);

    // Recheck the footer when cards are appended, even if loading completes in one render.
    useLayoutEffect(() => {
        const footer = footerRef.current;
        if (!footer || isBusy || loadMoreError || typeof IntersectionObserver === 'undefined') return;

        let active = true;
        const observer = new IntersectionObserver((entries) => {
            if (!active || !entries.some((entry) => entry.isIntersecting)) return;
            active = false;
            void loadNextPage();
        }, { root: libraryScrollRoot(footer), rootMargin: '0px 0px 240px 0px' });
        observer.observe(footer);

        return () => {
            active = false;
            observer.disconnect();
        };
    }, [hasNextPage, isBusy, items, loadMoreError, loadNextPage]);

    if (!hasNextPage) return null;

    return (
        <div ref={footerRef} className="space-y-2 border-t border-border-subtle pt-4 text-center [overflow-anchor:none]">
            <p role="status" className={loadMoreError ? 'text-sm font-medium text-danger-content' : 'sr-only'}>
                {loadMoreError?.message ?? (isLoadingMore ? 'Loading more…' : '')}
            </p>
            <ActionButton
                type="button"
                tone="secondary"
                aria-disabled={isBusy}
                onFocus={() => { focusedAt.current = items.length; }}
                onBlur={() => { focusedAt.current = null; }}
                className="aria-disabled:cursor-not-allowed aria-disabled:opacity-45"
                onClick={() => {
                    if (!isBusy) void loadNextPage();
                }}
            >
                {isLoadingMore ? 'Loading more…' : loadMoreError ? 'Try again' : 'Load more'}
            </ActionButton>
        </div>
    );
}

export function LibraryContentSection({
    error,
    isLoading,
    hasCurrentData,
    items,
    filters,
    hasActiveFilters,
    onRetry,
    onNavigateEntry,
    onNavigateProviders,
    density = 'comfortable',
    ...loadMore
}: LibraryContentSectionProps) {
    const gridRef = useRef<HTMLDivElement>(null);
    if (!hasCurrentData) {
        return error ? <LibraryErrorState error={error} onRetry={onRetry} /> : <LibraryLoadingGrid density={density} />;
    }

    return (
        <>
            {items.length > 0 ? (
                <div ref={gridRef} className={libraryGridClassName(density)}>
                    {items.map((entry) => (
                        <LibraryEntryCard
                            key={entry.id}
                            entry={entry}
                            collection={filters.collection}
                            density={density}
                            onNavigateEntry={onNavigateEntry}
                        />
                    ))}
                </div>
            ) : (
                <LibraryEmptyState hasActiveFilters={hasActiveFilters} onNavigateProviders={onNavigateProviders} />
            )}
            {error ? (
                <LibraryInlineError error={error} onRetry={onRetry} />
            ) : (
                <LibraryLoadMore gridRef={gridRef} items={items} isLoading={isLoading} {...loadMore} />
            )}
        </>
    );
}
