import { useCallback, useEffect, useRef, useState } from 'react';
import {
  isAvailabilityStale,
  isAvailabilityUnavailable,
  loadProviderTitleDetails,
  providerAvailabilityKey,
  readAvailabilityMetadata,
  type ProviderAvailabilityMap,
} from '../../components/media-entry-detail/providerAvailability';
import type { MediaEntryDetailModel, MediaProviderLinkSummaryDto, MediaProviderTitleDetailsDto } from '../../services/mediaApi';

function buildAvailabilityMap(
  providerLinks: readonly MediaProviderLinkSummaryDto[],
  current: ProviderAvailabilityMap,
): ProviderAvailabilityMap {
  const next: ProviderAvailabilityMap = {};
  for (const link of providerLinks) {
    const key = providerAvailabilityKey(link.provider, link.externalId);
    next[key] = current[key] ?? { status: 'loading', links: [], characters: [] };
  }

  return next;
}

async function loadAvailabilityState(link: MediaProviderLinkSummaryDto, forceRefresh: boolean) {
  const key = providerAvailabilityKey(link.provider, link.externalId);
  try {
    const { details, fromCache } = await loadProviderTitleDetails(link, forceRefresh);
    return { key, state: buildLoadedAvailabilityState(details), hydrated: details.availabilityStatus !== 'cached', fromCache };
  } catch (error) {
    return { key, state: buildFailedAvailabilityState(link, error), hydrated: false, fromCache: false };
  }
}

function getProviderLinksSignature(links: readonly MediaProviderLinkSummaryDto[]) {
  return JSON.stringify(links
    .map(({ provider, externalId }) => [provider.toLowerCase(), externalId])
    .sort(([providerA, idA], [providerB, idB]) =>
      String(providerA).localeCompare(String(providerB)) || String(idA).localeCompare(String(idB))));
}

function buildLoadedAvailabilityState(details: MediaProviderTitleDetailsDto) {
  const metadata = readAvailabilityMetadata(details);
  const links = details.availabilityLinks ?? [];
  const confirmedNoLinks = metadata.status === 'fresh' && links.length === 0;
  return {
    status: (isAvailabilityUnavailable(details) || confirmedNoLinks)
      ? 'unavailable' as const
      : 'loaded' as const,
    links,
    characters: details.characters ?? [],
    stremioTarget: details.stremioTarget,
    stremioTargets: details.stremioTargets,
    aioStreamsIdentityConflict: details.aioStreamsIdentityConflict,
    isStale: isAvailabilityStale(details),
    refreshedAt: metadata.refreshedAt,
  };
}

function buildFailedAvailabilityState(link: MediaProviderLinkSummaryDto, error: unknown) {
  const links = link.availabilityLinks ?? [];
  return {
    status: 'error' as const,
    links,
    characters: [],
    isStale: links.length > 0,
    refreshedAt: link.availabilityLastVerifiedAt,
    error: error instanceof Error ? error.message : 'Failed to load availability',
  };
}

const noProviderLinks: readonly MediaProviderLinkSummaryDto[] = [];

export function useProviderAvailability(
  entry: MediaEntryDetailModel | null,
  refreshTitleMetadata?: () => Promise<void>,
) {
  const [availabilityByProviderLink, setAvailabilityByProviderLink] = useState<ProviderAvailabilityMap>({});
  const [refreshRevision, setRefreshRevision] = useState(0);
  const [seasonCatalogHydrationRevision, setSeasonCatalogHydrationRevision] = useState(0);
  const [isRefreshingSeasonCatalog, setIsRefreshingSeasonCatalog] = useState(false);
  const forceRefreshRef = useRef(false);
  const refreshTitleMetadataRef = useRef(refreshTitleMetadata);
  const providerLinks = entry?.providerLinks ?? noProviderLinks;
  const providerLinksRef = useRef(providerLinks);
  const titleId = entry?.mediaTitleId;
  const providerLinksSignature = getProviderLinksSignature(providerLinks);

  useEffect(() => {
    providerLinksRef.current = providerLinks;
  }, [providerLinks]);

  useEffect(() => {
    refreshTitleMetadataRef.current = refreshTitleMetadata;
  }, [refreshTitleMetadata]);

  const reload = useCallback(() => {
    forceRefreshRef.current = true;
    if (providerLinksRef.current.some((link) => link.provider.toLowerCase() === 'simkl')) {
      setIsRefreshingSeasonCatalog(true);
    }
    setRefreshRevision((revision) => revision + 1);
  }, []);

  useEffect(() => {
    const providerLinks = providerLinksRef.current;
    if (!titleId || providerLinks.length === 0) {
      setIsRefreshingSeasonCatalog(false);
      setAvailabilityByProviderLink({});
      return;
    }

    let isCancelled = false;
    const forceRefresh = forceRefreshRef.current;
    forceRefreshRef.current = false;
    setAvailabilityByProviderLink((current) => buildAvailabilityMap(providerLinks, current));

    const loadAvailability = async () => {
      const results = await Promise.all(providerLinks.map(async (link) => {
        const result = await loadAvailabilityState(link, forceRefresh);
        if (isCancelled) return false;

        setAvailabilityByProviderLink((current) => ({
          ...current,
          [result.key]: result.state,
        }));
        return result.hydrated && !result.fromCache;
      }));
      if (isCancelled) return;
      if (forceRefresh && providerLinks.some((link) => link.provider.toLowerCase() === 'simkl')) {
        setSeasonCatalogHydrationRevision((revision) => revision + 1);
      }
      setIsRefreshingSeasonCatalog(false);
      if (results.some(Boolean)) void refreshTitleMetadataRef.current?.().catch(() => undefined);
    };

    void loadAvailability();

    return () => {
      isCancelled = true;
    };
  }, [providerLinksSignature, refreshRevision, titleId]);

  return { availabilityByProviderLink, isRefreshingSeasonCatalog, seasonCatalogHydrationRevision, reload };
}
