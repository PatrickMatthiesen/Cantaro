import { useCallback, useEffect, useState } from 'react';
import { DetailErrorState, DetailLoadingState, getProviderTitleDetails } from '@cantaro/client-shared/media';

interface MediaCatalogDetailPageProps {
  providerId: string;
  providerMediaId: string;
  onNavigateBack: () => void;
  onNavigateTitle: (mediaTitleId: string) => void;
}

/**
 * Provider catalog URLs are discovery aliases. Loading one ensures the global
 * Cantaro title exists, then replaces it with the canonical media-title route.
 */
export function MediaCatalogDetailPage({
  providerId,
  providerMediaId,
  onNavigateBack,
  onNavigateTitle,
}: MediaCatalogDetailPageProps) {
  const [error, setError] = useState<string | null>(null);
  const [revision, setRevision] = useState(0);

  const retry = useCallback(async () => {
    setError(null);
    setRevision((current) => current + 1);
  }, []);

  useEffect(() => {
    let cancelled = false;
    void getProviderTitleDetails(
      { provider: providerId, externalId: providerMediaId },
      revision > 0,
    )
      .then((details) => {
        if (!cancelled) onNavigateTitle(details.mediaTitleId);
      })
      .catch((loadError) => {
        if (!cancelled) {
          setError(loadError instanceof Error ? loadError.message : 'Failed to resolve media title');
        }
      });

    return () => {
      cancelled = true;
    };
  }, [onNavigateTitle, providerId, providerMediaId, revision]);

  return error
    ? <DetailErrorState error={error} onNavigateBack={onNavigateBack} onRetry={retry} />
    : <DetailLoadingState />;
}
