import { useEffect } from 'react';
import { ActionButton } from '../../ui';
import { LibraryContentSection } from '../components/media-library/LibraryContentSection';
import { LibraryFiltersPanel } from '../components/media-library/LibraryFiltersPanel';
import { MediaLibraryRefreshErrorNotice } from '../components/media-library/MediaLibraryHeader';
import { useLibrarySearchState } from '../components/media-library/useLibrarySearchState';
import { useMediaLibraryState } from '../components/media-library/useMediaLibraryState';
import type { MediaLibraryFilterDefaults } from '../components/media-library/useMediaLibraryState';
import type { MediaLibraryQueryParams } from '../services/mediaApi';

interface MediaLibraryPageProps {
  onNavigateProviders?: (providerId?: string) => void;
  onNavigateEntry: (id: string) => void;
  onHeadingChange?: (heading: MediaPageHeading) => void;
  density?: MediaLibraryDensity;
  embedded?: boolean;
  searchQuery?: string;
  filterDefaults?: MediaLibraryFilterDefaults;
  onFiltersChange?: (filters: MediaLibraryQueryParams) => void;
  onSearchQueryChange?: (query: string) => void;
}

export interface MediaPageHeading {
  eyebrow: string;
  title: string;
  details?: string[];
  hidden?: boolean;
}

export type MediaLibraryDensity = 'comfortable' | 'compact';

export function MediaLibraryPage({
  onNavigateProviders,
  onNavigateEntry,
  onHeadingChange,
  density = 'comfortable',
  searchQuery,
  filterDefaults,
  onFiltersChange,
  onSearchQueryChange,
}: MediaLibraryPageProps) {
  const library = useMediaLibraryState(filterDefaults, onFiltersChange);
  const search = useLibrarySearchState({
    filters: library.filters,
    updateFilter: library.updateFilter,
    searchQuery,
    onSearchQueryChange,
  });

  useEffect(() => {
    onHeadingChange?.({ eyebrow: '', title: '', hidden: true });
  }, [onHeadingChange]);

  return (
    <div className="space-y-6">
      <MediaLibraryRefreshErrorNotice error={library.refreshError} />
      <LibraryFiltersPanel
        searchQuery={search.searchQuery}
        filters={library.filters}
        refreshAction={{
          canRefresh: library.canRefresh,
          syncingProviderIds: library.syncingProviderIds,
          reconnectProviderId: library.reconnectProviderId,
          onReconnect: onNavigateProviders,
          onRefresh: library.refreshFromRemote,
        }}
        onSearchQueryChange={search.setSearchQuery}
        onUpdateFilter={library.updateFilter}
        onCollectionChange={library.updateCollection}
        onClearAdvancedFilters={library.clearAdvancedFilters}
        onUpdateProviderFilter={library.updateProviderFilter}
        onToggleSortDir={library.toggleSortDir}
      />
      {(library.filters.page ?? 1) > 1 && (
        <ActionButton
          type="button"
          tone="ghost"
          onClick={() => library.setFilters((prev) => ({ ...prev, page: 1 }))}
        >
          Back to start
        </ActionButton>
      )}
      <LibraryContentSection
        error={library.error}
        isLoading={library.isLoading}
        hasCurrentData={library.hasCurrentData}
        items={library.items}
        filters={library.filters}
        hasActiveFilters={library.hasActiveFilters}
        hasNextPage={library.hasNextPage}
        isLoadingMore={library.isLoadingMore}
        loadMoreError={library.loadMoreError}
        loadNextPage={library.loadNextPage}
        onRetry={library.loadLibrary}
        onNavigateEntry={onNavigateEntry}
        onNavigateProviders={onNavigateProviders ? () => onNavigateProviders() : undefined}
        density={density}
      />
    </div>
  );
}
