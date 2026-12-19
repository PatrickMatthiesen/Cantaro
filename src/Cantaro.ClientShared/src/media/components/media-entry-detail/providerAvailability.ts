import { mediaApi, type MediaProviderAvailabilityLinkDto, type MediaProviderCharacterCreditDto, type MediaProviderLinkSummaryDto, type MediaProviderStremioTargetDto, type MediaProviderTitleDetailsDto } from '../../services/mediaApi';

type ProviderAvailabilityStatus = 'loading' | 'loaded' | 'unavailable' | 'error';

export interface ProviderAvailabilityState {
  status: ProviderAvailabilityStatus;
  links: MediaProviderAvailabilityLinkDto[];
  characters: MediaProviderCharacterCreditDto[];
  stremioTarget?: MediaProviderStremioTargetDto | null;
  stremioTargets?: MediaProviderStremioTargetDto[];
  aioStreamsIdentityConflict?: boolean;
  /** The provider returned cached data rather than a fresh availability check. */
  isStale?: boolean;
  refreshedAt?: string;
  error?: string;
}

export type ProviderAvailabilityMap = Record<string, ProviderAvailabilityState>;

export function providerAvailabilityKey(provider: string, externalId: string): string {
  return `${provider}:${externalId}`;
}

type AvailabilityMetadata = {
  status?: string;
  isStale?: boolean;
  refreshedAt?: string;
  error?: string;
};

function asRecord(value: unknown): Record<string, unknown> | undefined {
  return value !== null && typeof value === 'object'
    ? value as Record<string, unknown>
    : undefined;
}

export function readAvailabilityMetadata(value: unknown): AvailabilityMetadata {
  const record = asRecord(value);
  if (!record) return {};

  return {
    status: readString(record.availabilityStatus)?.toLowerCase(),
    isStale: readBoolean(record.availabilityIsStale),
    refreshedAt: readString(record.availabilityLastVerifiedAt),
    error: readString(record.availabilityError),
  };
}

function readString(value: unknown): string | undefined {
  return typeof value === 'string' ? value : undefined;
}

function readBoolean(value: unknown): boolean | undefined {
  return typeof value === 'boolean' ? value : undefined;
}

export function isAvailabilityUnavailable(value: unknown): boolean {
  const metadata = readAvailabilityMetadata(value);
  return metadata.status === 'unavailable' || metadata.status === 'no_links' || metadata.status === 'none';
}

export function isAvailabilityStale(value: unknown): boolean {
  const metadata = readAvailabilityMetadata(value);
  return metadata.isStale === true || metadata.status === 'stale' || metadata.status === 'cached';
}

const PROVIDER_TITLE_DETAILS_CACHE_MAX_ENTRIES = 100;
const PROVIDER_TITLE_DETAILS_CACHE_TTL_MS = 5 * 60 * 1000;

interface CachedProviderTitleDetails {
  value: MediaProviderTitleDetailsDto;
  expiresAt: number;
}

const providerTitleDetailsCache = new Map<string, CachedProviderTitleDetails>();
const providerTitleDetailsInFlight = new Map<string, Promise<MediaProviderTitleDetailsDto>>();

function readCachedProviderTitleDetails(
  key: string,
  now = Date.now(),
): MediaProviderTitleDetailsDto | undefined {
  const cached = providerTitleDetailsCache.get(key);
  if (!cached) return undefined;
  if (cached.expiresAt <= now) {
    providerTitleDetailsCache.delete(key);
    return undefined;
  }
  // Refresh insertion order for LRU eviction.
  providerTitleDetailsCache.delete(key);
  providerTitleDetailsCache.set(key, cached);
  return cached.value;
}

function writeCachedProviderTitleDetails(
  key: string,
  details: MediaProviderTitleDetailsDto,
): void {
  providerTitleDetailsCache.delete(key);
  providerTitleDetailsCache.set(key, {
    value: details,
    expiresAt: Date.now() + PROVIDER_TITLE_DETAILS_CACHE_TTL_MS,
  });
  while (providerTitleDetailsCache.size > PROVIDER_TITLE_DETAILS_CACHE_MAX_ENTRIES) {
    const oldestKey = providerTitleDetailsCache.keys().next().value;
    if (oldestKey === undefined) break;
    providerTitleDetailsCache.delete(oldestKey);
  }
}

export function clearProviderTitleDetailsCache(): void {
  providerTitleDetailsCache.clear();
  providerTitleDetailsInFlight.clear();
}

interface ProviderTitleDetailsLoadResult {
  details: MediaProviderTitleDetailsDto;
  fromCache: boolean;
}

/**
 * Coalesce duplicate title-detail calls by provider identity. A forced call is
 * deliberately never served from the completed/in-flight cache and replaces
 * the cached value when it succeeds; this is what the Refresh links action
 * uses to request a new provider check.
 */
export function loadProviderTitleDetails(
  link: Pick<MediaProviderLinkSummaryDto, 'provider' | 'externalId'>,
  forceRefresh = false,
): Promise<ProviderTitleDetailsLoadResult> {
  const key = providerAvailabilityKey(link.provider, link.externalId);
  if (!forceRefresh) {
    const cached = readCachedProviderTitleDetails(key);
    if (cached) return Promise.resolve({ details: cached, fromCache: true });
    const inFlight = providerTitleDetailsInFlight.get(key);
    if (inFlight) return inFlight.then((details) => ({ details, fromCache: false }));
  }

  const request = mediaApi.getTitleDetails(link.provider, link.externalId).then((details) => {
    // The detail views use the catalog identity and metadata, not per-user library state.
    const { libraryState: _libraryState, ...catalogDetails } = details;
    if (providerTitleDetailsInFlight.get(key) === request) {
      writeCachedProviderTitleDetails(key, catalogDetails);
    }
    return catalogDetails;
  }).finally(() => {
    if (providerTitleDetailsInFlight.get(key) === request) {
      providerTitleDetailsInFlight.delete(key);
    }
  });
  providerTitleDetailsInFlight.set(key, request);
  return request.then((details) => ({ details, fromCache: false }));
}

export function getProviderTitleDetails(
  link: Pick<MediaProviderLinkSummaryDto, 'provider' | 'externalId'>,
  forceRefresh = false,
): Promise<MediaProviderTitleDetailsDto> {
  return loadProviderTitleDetails(link, forceRefresh).then(({ details }) => details);
}
