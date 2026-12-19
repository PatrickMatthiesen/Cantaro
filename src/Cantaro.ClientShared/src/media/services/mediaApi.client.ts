import { z } from 'zod';
import { resolveMediaApiRuntimeConfig } from './mediaApi.runtime';
import { createMediaApiConnectionError, MediaApiError } from './mediaApi.errors';
import { buildMediaApiUrl, ensureMediaApiOk, requestMediaApi } from './mediaApi.transport';
import { readSseFrames } from './mediaLibraryEventStream';
import { mediaProviderCatalog } from './mediaProviders';
import type {
    MediaViewerStateCreateDto,
    MediaImportRequestDto,
    MediaFranchiseGraphDto,
    MediaTitleDetailDto,
    MediaViewerStateDto,
    MediaLibraryImportEventDto,
    MediaInitialSyncApplyRequestDto,
    MediaInitialSyncApplyResultDto,
    MediaInitialSyncPreviewDto,
    MediaInitialSyncProgressDto,
    MediaLibraryPageDto,
    MediaLibraryQueryParams,
    MediaLinkRequestDto,
    MediaContinueWatchingDto,
    MediaEpisodeCatalogDto,
    MediaObservationSummaryDto,
    MediaProgressUpdateDto,
    MediaScoreUpdateDto,
    MediaProviderAccountStatusDto,
    MediaProviderSearchParams,
    MediaProviderSearchResultDto,
    MediaProviderTitleDetailsDto,
    MediaStatusUpdateDto,
} from './mediaApi.types';

const libraryImportTimeoutMs = 120_000;
const importEventMaxFrameLength = 65_536;
const importEventSchema = z.object({
    providerId: z.string(),
    importId: z.string(),
    status: z.string(),
    importedCount: z.number(),
    createdTitles: z.number(),
    createdEntries: z.number(),
    updatedEntries: z.number(),
    libraryChanged: z.boolean(),
    // System.Text.Json can send null for the optional error message.
    errorMessage: z.string().nullish().transform((message) => message ?? undefined),
    occurredAt: z.string(),
});

function parseImportEvent(eventName: string, data: string[]): MediaLibraryImportEventDto | null {
    if (eventName !== '' && eventName !== 'message') return null;
    try {
        const result = importEventSchema.safeParse(JSON.parse(data.join('\n')));
        return result.success ? result.data : null;
    } catch {
        return null;
    }
}

function assertImportSubscriptionActive(signal?: AbortSignal): void {
    if (!signal?.aborted) return;
    if (signal.reason instanceof Error || signal.reason instanceof DOMException) throw signal.reason;
    throw new DOMException('Aborted', 'AbortError');
}

export interface MediaImportEventSubscription {
    close: () => void;
}

export class MediaApiClient {
    async openLibraryEvents(signal: AbortSignal): Promise<Response> {
        return requestMediaApi('/api/media/library/events', {
            signal,
            headers: { Accept: 'text/event-stream' },
            cache: 'no-store',
        });
    }

    async getLibrary(params: MediaLibraryQueryParams = {}, signal?: AbortSignal): Promise<MediaLibraryPageDto> {
        const query = new URLSearchParams();
        for (const [key, value] of Object.entries(params)) {
            if (value !== undefined) {
                query.set(key, String(value));
            }
        }

        const response = await requestMediaApi(`/api/media/library?${query.toString()}`, { signal });
        await ensureMediaApiOk(response, 'Failed to load media library');
        return response.json() as Promise<MediaLibraryPageDto>;
    }

    async getMediaTitle(mediaTitleId: string, signal?: AbortSignal): Promise<MediaTitleDetailDto> {
        const response = await requestMediaApi(`/api/media/titles/${encodeURIComponent(mediaTitleId)}`, { signal });
        await ensureMediaApiOk(response, 'Failed to load media title');
        return response.json() as Promise<MediaTitleDetailDto>;
    }

    async getViewerState(mediaTitleId: string, signal?: AbortSignal): Promise<MediaViewerStateDto | null> {
        const response = await requestMediaApi(`/api/media/titles/${encodeURIComponent(mediaTitleId)}/viewer`, { signal });
        if (response.status === 401) return null;
        await ensureMediaApiOk(response, 'Failed to load your media state');
        return response.json() as Promise<MediaViewerStateDto | null>;
    }

    async getFranchiseGraph(mediaTitleId: string, signal?: AbortSignal): Promise<MediaFranchiseGraphDto> {
        const response = await requestMediaApi(
            `/api/media/titles/${encodeURIComponent(mediaTitleId)}/franchise`,
            { signal },
        );
        await ensureMediaApiOk(response, 'Failed to load franchise connections');
        return response.json() as Promise<MediaFranchiseGraphDto>;
    }

    async getContinueWatching(mediaTitleId: string, signal?: AbortSignal): Promise<MediaContinueWatchingDto> {
        const response = await requestMediaApi(
            `/api/media/titles/${encodeURIComponent(mediaTitleId)}/viewer/continue-watching`,
            { signal },
        );
        await ensureMediaApiOk(response, 'Failed to resolve the next episode');
        return response.json() as Promise<MediaContinueWatchingDto>;
    }

    async getEpisodes(mediaTitleId: string, signal?: AbortSignal): Promise<MediaEpisodeCatalogDto> {
        const response = await requestMediaApi(
            `/api/media/titles/${encodeURIComponent(mediaTitleId)}/episodes`,
            { signal },
        );
        await ensureMediaApiOk(response, 'Failed to load episode links');
        return response.json() as Promise<MediaEpisodeCatalogDto>;
    }

    async linkProvider(mediaTitleId: string, request: MediaLinkRequestDto): Promise<void> {
        const response = await requestMediaApi(`/api/media/titles/${encodeURIComponent(mediaTitleId)}/links`, {
            method: 'POST',
            body: JSON.stringify(request),
        });
        await ensureMediaApiOk(response, 'Failed to link provider');
    }

    async unlinkProvider(mediaTitleId: string, providerId: string): Promise<void> {
        const response = await requestMediaApi(
            `/api/media/titles/${encodeURIComponent(mediaTitleId)}/links/${encodeURIComponent(providerId)}`,
            {
                method: 'DELETE',
            },
        );
        await ensureMediaApiOk(response, 'Failed to unlink provider');
    }

    async getProviderStatus(providerId: string, signal?: AbortSignal): Promise<MediaProviderAccountStatusDto> {
        const response = await requestMediaApi(`/api/media/providers/${encodeURIComponent(providerId)}/status`, { signal });
        await ensureMediaApiOk(response, 'Failed to get media provider status');
        return response.json() as Promise<MediaProviderAccountStatusDto>;
    }

    async getProviderStatuses(): Promise<{
        statuses: MediaProviderAccountStatusDto[];
        failedProviderIds: string[];
    }> {
        const providers = mediaProviderCatalog.filter((provider) => provider.implemented);
        const results = await Promise.allSettled(
            providers.map(async (provider) => this.getProviderStatus(provider.id)),
        );

        return results.reduce<{ statuses: MediaProviderAccountStatusDto[]; failedProviderIds: string[] }>(
            (summary, result, index) => {
                const provider = providers[index];
                if (result.status === 'fulfilled') {
                    summary.statuses.push(result.value);
                } else if (provider) {
                    summary.failedProviderIds.push(provider.id);
                }
                return summary;
            },
            { statuses: [], failedProviderIds: [] },
        );
    }

    async connectProvider(providerId: string, options: { route?: string; trigger?: string } = {}): Promise<void> {
        const query = new URLSearchParams();
        if (options.route) query.set('route', options.route);
        if (options.trigger) query.set('trigger', options.trigger);
        window.location.assign(buildMediaApiUrl(`/api/media/providers/${encodeURIComponent(providerId)}/connect?${query.toString()}`, await resolveMediaApiRuntimeConfig()));
    }

    async disconnectProvider(providerId: string): Promise<void> {
        const response = await requestMediaApi(`/api/media/providers/${encodeURIComponent(providerId)}/disconnect`, {
            method: 'POST',
        });
        await ensureMediaApiOk(response, 'Failed to disconnect media provider');
    }

    async previewInitialSync(providerId: string, signal?: AbortSignal): Promise<MediaInitialSyncPreviewDto> {
        const response = await requestMediaApi(
            `/api/media/providers/${encodeURIComponent(providerId)}/initial-sync/preview`,
            { method: 'POST', signal },
        );
        await ensureMediaApiOk(response, 'Failed to prepare provider sync');
        return response.json() as Promise<MediaInitialSyncPreviewDto>;
    }

    async getInitialSyncProgress(providerId: string, batchId: string): Promise<MediaInitialSyncProgressDto> {
        const response = await requestMediaApi(
            `/api/media/providers/${encodeURIComponent(providerId)}/initial-sync/batches/${encodeURIComponent(batchId)}`,
        );
        await ensureMediaApiOk(response, 'Failed to check provider sync progress');
        return response.json() as Promise<MediaInitialSyncProgressDto>;
    }

    async applyInitialSync(
        providerId: string,
        request: MediaInitialSyncApplyRequestDto,
    ): Promise<MediaInitialSyncApplyResultDto> {
        const response = await requestMediaApi(
            `/api/media/providers/${encodeURIComponent(providerId)}/initial-sync/apply`,
            {
                method: 'POST',
                body: JSON.stringify(request),
            },
        );
        await ensureMediaApiOk(response, 'Failed to sync Cantaro to the provider');
        return response.json() as Promise<MediaInitialSyncApplyResultDto>;
    }

    async importLibrary(providerId: string, signal?: AbortSignal): Promise<MediaImportRequestDto> {
        const response = await requestMediaApi(`/api/media/providers/${encodeURIComponent(providerId)}/import`, {
            method: 'POST',
            signal,
        });
        await ensureMediaApiOk(response, 'Failed to import media library');
        return response.json() as Promise<MediaImportRequestDto>;
    }

    importLibraryAndWait(providerId: string, signal?: AbortSignal): Promise<MediaLibraryImportEventDto> {
        return new Promise((resolve, reject) => {
            if (signal?.aborted) {
                reject(signal.reason);
                return;
            }

            const requestController = new AbortController();
            const providerName = mediaProviderCatalog.find(provider => provider.id === providerId)?.name ?? 'the provider';
            let eventSource: MediaImportEventSubscription | undefined;
            let settled = false;
            const settle = (finish: () => void) => {
                if (settled) return;
                settled = true;
                clearTimeout(timeout);
                signal?.removeEventListener('abort', abort);
                requestController.abort();
                eventSource?.close();
                finish();
            };
            const abort = () => settle(() => reject(signal?.reason));
            const timeout = setTimeout(
                () => settle(() => reject(new Error('Reload is taking longer than expected. Try again.'))),
                libraryImportTimeoutMs,
            );
            signal?.addEventListener('abort', abort, { once: true });

            const reconnect = () => settle(() => reject(new MediaApiError(
                'request', `Reconnect ${providerName} in Settings to refresh its library.`,
                { code: 'platform_reconnect_required', retryable: false },
            )));

            void this.importLibrary(providerId, requestController.signal)
                .then(async ({ importId }) => {
                    if (settled) return;
                    const source = await this.subscribeToImportEvents(providerId, importId, (event) => {
                        if (event.status === 'completed') settle(() => resolve(event));
                        if (event.status === 'failed') {
                            settle(() => reject(new Error(`Could not refresh ${providerName}. Try again.`)));
                        }
                        if (event.status === 'reconnect_required') reconnect();
                    }, () => settle(() => reject(createMediaApiConnectionError())), requestController.signal);

                    if (settled) source.close();
                    else eventSource = source;
                })
                .catch((error: unknown) => {
                    if (error instanceof MediaApiError && error.code === 'platform_reconnect_required') reconnect();
                    else settle(() => reject(error));
                });
        });
    }

    private async openImportEventStream(providerId: string, importId: string | undefined, signal: AbortSignal) {
        const suffix = importId ? `?${new URLSearchParams({ importId })}` : '';
        const response = await requestMediaApi(
            `/api/media/providers/${encodeURIComponent(providerId)}/import/events${suffix}`,
            {
                signal,
                headers: { Accept: 'text/event-stream' },
                cache: 'no-store',
            },
        );
        await ensureMediaApiOk(response, 'Failed to subscribe to media import events');
        signal.throwIfAborted();
        if (!response.body || !response.headers.get('content-type')?.includes('text/event-stream')) {
            await response.body?.cancel().catch(() => undefined);
            throw createMediaApiConnectionError();
        }
        return response.body;
    }

    async subscribeToImportEvents(
        providerId: string,
        importId: string | undefined,
        onEvent: (event: MediaLibraryImportEventDto) => void,
        onError?: () => void,
        signal?: AbortSignal,
    ): Promise<MediaImportEventSubscription> {
        assertImportSubscriptionActive(signal);

        const controller = new AbortController();
        const close = () => {
            signal?.removeEventListener('abort', close);
            controller.abort();
        };
        signal?.addEventListener('abort', close, { once: true });

        let body: ReadableStream<Uint8Array>;
        try {
            body = await this.openImportEventStream(providerId, importId, controller.signal);
        } catch (error) {
            close();
            throw error;
        }

        const disconnected = () => {
            const notify = !controller.signal.aborted;
            close();
            if (notify) onError?.();
        };
        const providerKey = providerId.toLowerCase();
        void readSseFrames(body, (eventName, data) => {
            const event = parseImportEvent(eventName, data);
            if (!event) return;
            if (event.providerId.toLowerCase() !== providerKey) return;
            if (importId && event.importId !== importId) return;
            onEvent(event);
        }, importEventMaxFrameLength, controller.signal).then(disconnected, disconnected);

        return { close };
    }

    async searchProvider(
        providerId: string,
        params: MediaProviderSearchParams,
        signal?: AbortSignal,
    ): Promise<MediaProviderSearchResultDto[]> {
        const query = new URLSearchParams({ query: params.query });
        if (params.limit !== undefined) query.set('limit', String(params.limit));
        for (const kind of params.mediaKinds ?? []) query.append('mediaKinds', kind);

        const response = await requestMediaApi(
            `/api/media/providers/${encodeURIComponent(providerId)}/search?${query.toString()}`,
            { signal },
        );
        await ensureMediaApiOk(response, 'Failed to search media provider');
        return response.json() as Promise<MediaProviderSearchResultDto[]>;
    }

    async getTitleDetails(
        providerId: string,
        providerMediaId: string,
        signal?: AbortSignal,
    ): Promise<MediaProviderTitleDetailsDto> {
        const response = await requestMediaApi(
            `/api/media/providers/${encodeURIComponent(providerId)}/titles/${encodeURIComponent(providerMediaId)}`,
            { signal },
        );
        await ensureMediaApiOk(response, 'Failed to get title details');
        return response.json() as Promise<MediaProviderTitleDetailsDto>;
    }

    async addToLibrary(
        mediaTitleId: string,
        request: MediaViewerStateCreateDto,
    ): Promise<MediaViewerStateDto> {
        const response = await requestMediaApi(
            `/api/media/titles/${encodeURIComponent(mediaTitleId)}/viewer`,
            {
                method: 'POST',
                body: JSON.stringify(request),
            },
        );
        await ensureMediaApiOk(response, 'Failed to add media to library');
        return response.json() as Promise<MediaViewerStateDto>;
    }

    async updateProgress(mediaTitleId: string, request: MediaProgressUpdateDto): Promise<void> {
        const response = await requestMediaApi(`/api/media/titles/${encodeURIComponent(mediaTitleId)}/viewer/progress`, {
            method: 'POST',
            body: JSON.stringify(request),
        });
        await ensureMediaApiOk(response, 'Failed to update media progress');
    }

    async updateStatus(mediaTitleId: string, request: MediaStatusUpdateDto): Promise<void> {
        const response = await requestMediaApi(`/api/media/titles/${encodeURIComponent(mediaTitleId)}/viewer/status`, {
            method: 'POST',
            body: JSON.stringify(request),
        });
        await ensureMediaApiOk(response, 'Failed to update media status');
    }

    async updateScore(mediaTitleId: string, request: MediaScoreUpdateDto): Promise<void> {
        const response = await requestMediaApi(`/api/media/titles/${encodeURIComponent(mediaTitleId)}/viewer/score`, {
            method: 'POST',
            body: JSON.stringify(request),
        });
        await ensureMediaApiOk(response, 'Failed to update media score');
    }

    async getObservationSummary(signal?: AbortSignal): Promise<MediaObservationSummaryDto> {
        const response = await requestMediaApi('/api/media/observations/summary', { signal });
        await ensureMediaApiOk(response, 'Failed to load media observation summary');
        return response.json() as Promise<MediaObservationSummaryDto>;
    }
}
