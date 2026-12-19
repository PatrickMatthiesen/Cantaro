import { useMemo } from 'react';
import { useNavigate, useRouterState } from '@tanstack/react-router';
import {
  MediaLibraryPage,
  mediaProviderPanelId,
  type MediaLibraryQueryParams,
} from '@cantaro/client-shared/media';
import { useMediaShell } from './mediaShellContext';
import { getMediaFilterDefaults, mediaLibraryFilterSearch } from './mediaLibraryRouteFilters';

export function MediaLibraryRoutePage() {
  const navigate = useNavigate();
  const location = useRouterState({ select: (state) => state.location });
  const { setHeading } = useMediaShell();
  const search = location.search as Record<string, unknown>;
  const filterDefaults = useMemo(() => getMediaFilterDefaults(search), [search]);
  const updateFilters = (filters: MediaLibraryQueryParams) => {
    void navigate({
      to: '/media/library',
      search: {
        ...search,
        ...mediaLibraryFilterSearch(filters),
        searchMode: undefined,
      },
      replace: true,
      resetScroll: false,
    });
  };

  return (
    <MediaLibraryPage
      filterDefaults={filterDefaults}
      onFiltersChange={updateFilters}
      onHeadingChange={setHeading}
      onNavigateProviders={(providerId) => void navigate({
        to: '/media/providers',
        hash: providerId ? mediaProviderPanelId(providerId) : undefined,
      })}
      onNavigateEntry={(id) => void navigate({ to: '/media/$mediaTitleId', params: { mediaTitleId: id } })}
    />
  );
}
