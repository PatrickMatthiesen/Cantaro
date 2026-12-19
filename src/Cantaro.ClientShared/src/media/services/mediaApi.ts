export * from './mediaApi.types';
export * from './mediaApi.errors';
export { configureMediaApi } from './mediaApi.runtime';
export type { MediaApiConfigResolver } from './mediaApi.runtime';

import { MediaApiClient } from './mediaApi.client';
export type { MediaImportEventSubscription } from './mediaApi.client';

export const mediaApi = new MediaApiClient();

export { mediaObservationReviewApi } from './mediaObservationReviewApi';
