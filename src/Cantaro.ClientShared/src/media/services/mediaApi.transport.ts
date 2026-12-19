import { normalizeMediaApiBaseUrl, resolveMediaApiRuntimeConfig } from './mediaApi.runtime';
import { createMediaApiConnectionError, mediaApiErrorFromStatus } from './mediaApi.errors';
import type { MediaApiRuntimeConfig } from './mediaApi.types';

async function withConnectionError<T>(operation: () => Promise<T>): Promise<T> {
    try {
        return await operation();
    } catch (error) {
        if ((error instanceof Error || error instanceof DOMException) && error.name === 'AbortError') throw error;
        throw createMediaApiConnectionError(error);
    }
}

export function buildMediaApiUrl(path: string, { baseUrl }: MediaApiRuntimeConfig): string {
    return `${normalizeMediaApiBaseUrl(baseUrl)}${path}`;
}

function getCredentialsMode({ accessToken, includeCredentials = true }: MediaApiRuntimeConfig): RequestCredentials {
    return accessToken || !includeCredentials ? 'omit' : 'include';
}

function getHeaders(init?: HeadersInit, accessToken?: string): Headers {
    const headers = new Headers(init);
    if (!headers.has('Content-Type')) headers.set('Content-Type', 'application/json');
    if (accessToken && !headers.has('Authorization')) headers.set('Authorization', `Bearer ${accessToken}`);
    return headers;
}

export async function requestMediaApi(path: string, init: RequestInit = {}): Promise<Response> {
    const config = await resolveMediaApiRuntimeConfig();
    const url = buildMediaApiUrl(path, config);
    const send = (accessToken?: string) => withConnectionError(() => fetch(url, {
        ...init,
        credentials: getCredentialsMode({ ...config, accessToken }),
        headers: getHeaders(init.headers, accessToken),
    }));
    const response = await send(config.accessToken);
    const { forceRefresh } = config;
    if (response.status !== 401 || !forceRefresh || init.signal?.aborted) return response;
    const refreshedToken = await withConnectionError(() => forceRefresh.call(config));
    return refreshedToken ? send(refreshedToken) : response;
}

export async function ensureMediaApiOk(response: Response, fallbackMessage: string): Promise<void> {
    if (response.ok) return;
    const responseBody = await response.json().catch(() => undefined);
    const body = responseBody && typeof responseBody === 'object' ? responseBody as Record<string, unknown> : undefined;
    throw mediaApiErrorFromStatus(response.status, fallbackMessage, {
        code: typeof body?.code === 'string' ? body.code : undefined,
        responseBody,
    });
}
