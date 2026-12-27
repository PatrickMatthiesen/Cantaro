import type {
  CatalogSubmissionResult,
  SeriesCatalogObservation,
} from '../../features/media/contracts/catalogObservation';
import type {
  ResolveWatchObservationRequest,
  WatchProgressObservation,
  WatchResolution,
  WatchSubmissionResult,
} from '../../features/media/contracts/watchObservation';
import { runtimeAccessTokenProvider } from '../auth/runtimeAuthClient';
import { browserSettingsRepository, type SettingsRepository } from '../settings/settingsRepository';
import { ApiError, apiErrorMessage } from './apiError';
import { stripUrlQueryAndFragment } from '../../features/media/contracts/observationUrl';

interface CatalogApiResponse {
  status: Exclude<CatalogSubmissionResult['status'], 'queued'>;
  observationId?: string;
  matchedMediaTitleId?: string;
  recordedEpisodeCount: number;
  error?: string;
}

interface WatchApiResponse {
  observationId?: string | null;
  matchStatus: string;
  wasDeduplicated: boolean;
  matchedMediaTitleId?: string;
  matchedTitle?: string;
  resolvedProgress?: number;
  progressUpdated: boolean;
  requiresResolution: boolean;
  suggestedEpisodeOffset: number;
  observation?: {
    observedTitle: string;
    updatedAt?: string;
    candidates: WatchResolution['candidates'];
  };
  providerChoices: WatchResolution['providerChoices'];
  providerChoicesUnavailableReason?: string;
}

export interface CantaroApiClient {
  request<T>(path: string, init?: RequestInit, expectedBaseUrl?: string): Promise<T>;
  submitCatalog(observation: SeriesCatalogObservation): Promise<CatalogSubmissionResult>;
  submitWatch(observation: WatchProgressObservation): Promise<WatchSubmissionResult>;
  resolveWatch(request: ResolveWatchObservationRequest): Promise<void>;
}

export interface AccessTokenProvider {
  getAccessToken(baseUrl: string, forceRefresh?: boolean): Promise<string | null>;
}

type ApiRequestGuard = (path: string, baseUrl: string, init: RequestInit) => Promise<RequestInit | void>;

async function responsePayload(response: Response): Promise<unknown> {
  if (response.status === 204) return null;
  return response.json().catch(() => null);
}

function watchRequest(observation: WatchProgressObservation): Record<string, unknown> {
  return {
    siteIdentifier: observation.provider,
    observedUrl: stripUrlQueryAndFragment(observation.observedUrl),
    siteMediaId: observation.providerEpisodeId,
    observedTitle: observation.episodeTitle,
    seriesTitle: observation.seriesTitle,
    episodeTitle: observation.episodeTitle,
    episodeNumber: observation.episodeNumber,
    seasonTitle: observation.seasonTitle,
    seasonNumber: observation.seasonNumber,
    providerSeriesId: observation.providerSeriesId,
    providerSeasonId: observation.providerSeasonId,
    providerSequenceNumber: observation.providerSequenceNumber,
    releaseTrack: observation.releaseTrack,
    nextEpisodeProviderId: observation.nextEpisodeProviderId,
    nextEpisodeUrl: observation.nextEpisodeUrl
      ? stripUrlQueryAndFragment(observation.nextEpisodeUrl)
      : undefined,
    nextEpisodeTitle: observation.nextEpisodeTitle,
    nextEpisodeNumber: observation.nextEpisodeNumber,
    nextEpisodeReleaseTrack: observation.nextEpisodeReleaseTrack,
    progressHint: observation.episodeNumber?.toString(),
    watchProgressPercent: observation.watchProgressPercent,
    durationSeconds: observation.durationSeconds,
    positionSeconds: observation.positionSeconds,
    observedAt: observation.observedAt,
    extensionVersion: observation.extensionVersion,
  };
}

function catalogRequest(observation: SeriesCatalogObservation): SeriesCatalogObservation {
  return {
    ...observation,
    seriesUrl: stripUrlQueryAndFragment(observation.seriesUrl),
    episodes: observation.episodes.map(episode => ({
      ...episode,
      providerUrl: stripUrlQueryAndFragment(episode.providerUrl),
    })),
  };
}

function toWatchResolution(response: WatchApiResponse): WatchSubmissionResult['resolution'] {
  if (!response.requiresResolution || !response.observationId) return undefined;

  const { observedTitle, updatedAt, candidates } = response.observation ?? {};
  return {
    observationId: response.observationId,
    updatedAt,
    observedTitle: observedTitle ?? response.matchedTitle ?? '',
    matchStatus: response.matchStatus,
    suggestedEpisodeOffset: response.suggestedEpisodeOffset,
    candidates: candidates ?? [],
    providerChoices: response.providerChoices ?? [],
    providerChoicesUnavailableReason: response.providerChoicesUnavailableReason,
  };
}

function toWatchResult(response: WatchApiResponse): WatchSubmissionResult {
  return {
    status: response.wasDeduplicated
      ? 'deduplicated'
      : response.requiresResolution ? 'pending_resolution' : 'accepted',
    observationId: response.observationId ?? undefined,
    matchedMediaTitleId: response.matchedMediaTitleId,
    matchedTitle: response.matchedTitle,
    resolvedProgress: response.resolvedProgress,
    progressUpdated: response.progressUpdated,
    resolution: toWatchResolution(response),
  };
}

export function createCantaroApiClient(
  settingsRepository: SettingsRepository,
  authService: AccessTokenProvider,
  requestGuard?: ApiRequestGuard,
): CantaroApiClient {
  async function request<T>(path: string, init: RequestInit = {}, expectedBaseUrl?: string): Promise<T> {
    const settings = await settingsRepository.read();
    if (expectedBaseUrl !== undefined && settings.baseUrl !== expectedBaseUrl) {
      throw new ApiError('Cantaro server changed. Try again.', 409, true);
    }
    let token = await authService.getAccessToken(settings.baseUrl);
    if (!token) throw new ApiError('Sign in to Cantaro first.', 401, false);

    const send = async (accessToken: string) => {
      const allowedInit = await requestGuard?.(path, settings.baseUrl, init) ?? init;
      try {
        return await fetch(`${settings.baseUrl}${path}`, {
          ...allowedInit,
          headers: {
            Accept: 'application/json',
            ...allowedInit.headers,
            Authorization: `Bearer ${accessToken}`,
          },
        });
      } catch {
        throw new ApiError('Cantaro API could not be reached.', null, true);
      }
    };

    let response = await send(token);
    if (response.status === 401) {
      token = await authService.getAccessToken(settings.baseUrl, true);
      if (token) response = await send(token);
    }
    if (response.ok && new Headers(init.headers).get('Accept') === 'image/*') {
      return await response.blob() as T;
    }
    const payload = await responsePayload(response);
    if (!response.ok) {
      throw new ApiError(
        apiErrorMessage(payload, `Cantaro API request failed (${response.status}).`),
        response.status,
        response.status >= 500 || response.status === 408 || response.status === 429,
      );
    }
    return payload as T;
  }

  return {
    request,

    async submitCatalog(observation) {
      const response = await request<CatalogApiResponse>('/api/media/catalog-observations', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(catalogRequest(observation)),
      });
      return {
        status: response.status,
        observationId: response.observationId,
        matchedMediaTitleId: response.matchedMediaTitleId,
        acceptedEpisodeCount: response.recordedEpisodeCount,
        reason: response.error,
      };
    },

    async submitWatch(observation) {
      const response = await request<WatchApiResponse>('/api/media/observations', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(watchRequest(observation)),
      });
      return toWatchResult(response);
    },

    async resolveWatch(resolveRequest) {
      const { observationId, ...body } = resolveRequest;
      await request(`/api/media/observations/${encodeURIComponent(observationId)}/resolve`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(body),
      });
    },
  };
}

export const cantaroApiClient = createCantaroApiClient(
  browserSettingsRepository,
  runtimeAccessTokenProvider,
);
