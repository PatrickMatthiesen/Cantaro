import { ensureMediaApiOk, requestMediaApi } from './mediaApi.transport';
import type { MediaObservationDto, ResolveMediaObservationDto } from './mediaApi.types';

export const mediaObservationReviewApi = {
    async getObservations(
        options: { includeResolved?: boolean; limit?: number } = {},
        signal?: AbortSignal,
    ): Promise<MediaObservationDto[]> {
        const query = new URLSearchParams();
        if (options.includeResolved !== undefined) query.set('includeResolved', String(options.includeResolved));
        if (options.limit !== undefined) query.set('limit', String(options.limit));

        const suffix = query.size > 0 ? `?${query.toString()}` : '';
        const response = await requestMediaApi(`/api/media/observations${suffix}`, { signal });
        await ensureMediaApiOk(response, 'Failed to load media observations');
        return response.json() as Promise<MediaObservationDto[]>;
    },

    async resolveObservation(
        observationId: string,
        request: ResolveMediaObservationDto,
    ): Promise<MediaObservationDto> {
        const response = await requestMediaApi(
            `/api/media/observations/${encodeURIComponent(observationId)}/resolve`,
            {
                method: 'POST',
                body: JSON.stringify(request),
            },
        );
        await ensureMediaApiOk(response, 'Failed to resolve media observation');
        return response.json() as Promise<MediaObservationDto>;
    },

    async rejectObservation(observationId: string, expectedUpdatedAt: string): Promise<MediaObservationDto> {
        const response = await requestMediaApi(
            `/api/media/observations/${encodeURIComponent(observationId)}/reject`,
            { method: 'POST', body: JSON.stringify({ expectedUpdatedAt }) },
        );
        await ensureMediaApiOk(response, 'Failed to reject media observation');
        return response.json() as Promise<MediaObservationDto>;
    },

    async retryObservation(observationId: string, expectedUpdatedAt: string): Promise<MediaObservationDto> {
        const response = await requestMediaApi(
            `/api/media/observations/${encodeURIComponent(observationId)}/retry`,
            { method: 'POST', body: JSON.stringify({ expectedUpdatedAt }) },
        );
        await ensureMediaApiOk(response, 'Failed to retry media observation matching');
        return response.json() as Promise<MediaObservationDto>;
    },
};
