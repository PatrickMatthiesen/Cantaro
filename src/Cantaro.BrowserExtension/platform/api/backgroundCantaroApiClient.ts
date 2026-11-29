import { browserAuthService } from '../auth/authService';
import { browserConsentService, type ConsentService } from '../consent/consentService';
import { browserSettingsRepository, type SettingsRepository } from '../settings/settingsRepository';
import { ApiError } from './apiError';
import { createCantaroApiClient, type AccessTokenProvider } from './cantaroApiClient';

export class MediaConsentError extends ApiError {}

const catalogFields = [
  'nextEpisodeProviderId', 'nextEpisodeUrl', 'nextEpisodeTitle',
  'nextEpisodeNumber', 'nextEpisodeReleaseTrack',
];

export function createBackgroundMediaApiClient(
  settings: SettingsRepository,
  auth: AccessTokenProvider,
  consent: Pick<ConsentService, 'getStatus'>,
) {
  return createCantaroApiClient(settings, auth, async (path, baseUrl, init) => {
    const status = await consent.getStatus(baseUrl);
    const isCatalog = path === '/api/media/catalog-observations';
    if (!status.authenticated) throw new ApiError('Sign in and enable Cantaro collection before submitting website observations.', 401, false);
    if (!(isCatalog ? status.catalogCollectionAllowed : status.watchTrackingAllowed)) {
      throw new MediaConsentError('Enable the corresponding Cantaro collection option before submitting website observations.', 403, false);
    }
    if (path === '/api/media/observations' && !status.catalogCollectionAllowed && typeof init.body === 'string') {
      const body = JSON.parse(init.body) as Record<string, unknown>;
      for (const field of catalogFields) delete body[field];
      return { ...init, body: JSON.stringify(body) };
    }
  });
}

export const backgroundCantaroApiClient = createBackgroundMediaApiClient(
  browserSettingsRepository,
  browserAuthService,
  browserConsentService,
);
