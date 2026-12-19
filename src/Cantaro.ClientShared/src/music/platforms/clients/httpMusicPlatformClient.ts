import type {
    PlatformAccountStatus,
    PlatformConnectCallbacks,
    PlatformConnectSource,
    PlatformId,
    PlatformManagement,
    PlatformPlaylist,
    PlatformSong,
} from '../types';
import { createPlatformApiError, isPlatformReconnectRequiredError } from './platformApiError';

type PlatformPlaylistDto = Omit<PlatformPlaylist, 'songs'>;
type PlatformSongDto = PlatformSong;

interface HttpMusicPlatformClientConfig {
    readonly platformId: PlatformId;
    readonly defaultRoute: string;
    readonly messages: {
        readonly statusError: string;
        readonly connectError: string;
        readonly playlistsError: string;
        readonly songsError: string;
    };
}

function sanitizeRedirectRoute(route: string, fallbackRoute: string): string {
    if (!route || !route.startsWith('/')) {
        return fallbackRoute;
    }

    if (route.startsWith('//') || route.includes('://') || route.includes('\\')) {
        return fallbackRoute;
    }

    return route;
}

export class HttpMusicPlatformClient implements PlatformManagement {
    public readonly platformId: PlatformId;

    private readonly config: HttpMusicPlatformClientConfig;
    private playlistCache: PlatformPlaylist[] | null = null;
    private readonly playlistSongsCache = new Map<string, PlatformSong[]>();
    private readonly songRequests = new Map<string, symbol>();
    private cacheGeneration = 0;
    private accountGeneration = 0;

    public constructor(config: HttpMusicPlatformClientConfig) {
        this.config = config;
        this.platformId = config.platformId;
    }

    private async request<T>(path: string, fallbackMessage: string, init?: RequestInit): Promise<T> {
        const account = this.accountGeneration;
        const response = await fetch(path, {
            credentials: 'include',
            ...init,
            headers: {
                'Content-Type': 'application/json',
                ...init?.headers,
            },
        });

        if (!response.ok) {
            const error = await createPlatformApiError(this.platformId, response, fallbackMessage);
            this.clearInvalidAccountCache(error, account, init?.signal);
            throw error;
        }

        if (response.status === 204) {
            return undefined as T;
        }

        return response.json() as Promise<T>;
    }

    private clearInvalidAccountCache(
        error: Awaited<ReturnType<typeof createPlatformApiError>>,
        account: number,
        signal?: AbortSignal | null,
    ): void {
        if (account !== this.accountGeneration || signal?.aborted) return;
        if (error.status === 401 || isPlatformReconnectRequiredError(error)) this.clearCache();
    }

    public status(signal?: AbortSignal): Promise<PlatformAccountStatus> {
        return this.request<PlatformAccountStatus>(
            `/api/platforms/${this.platformId}/status`,
            this.config.messages.statusError,
            { method: 'GET', signal },
        );
    }

    public async connect(source: PlatformConnectSource, callbacks?: PlatformConnectCallbacks): Promise<void> {
        callbacks?.onStart?.();

        try {
            const query = new URLSearchParams({
                route: sanitizeRedirectRoute(source.route, this.config.defaultRoute),
                trigger: source.trigger,
            });
            window.location.assign(`/api/platforms/${this.platformId}/connect?${query.toString()}`);
        } catch (error) {
            const connectError = error instanceof Error ? error : new Error(this.config.messages.connectError);
            callbacks?.onError?.(connectError);
            throw connectError;
        }
    }

    public async playlists(signal?: AbortSignal): Promise<PlatformPlaylist[]> {
        signal?.throwIfAborted();
        if (this.playlistCache !== null) {
            return this.playlistCache;
        }

        return this.refreshPlaylists(signal);
    }

    public async refreshPlaylists(signal?: AbortSignal): Promise<PlatformPlaylist[]> {
        const generation = ++this.cacheGeneration;
        const account = this.accountGeneration;
        this.playlistCache = null;
        this.playlistSongsCache.clear();

        const playlistDtos = await this.request<PlatformPlaylistDto[]>(
            `/api/platforms/${this.platformId}/playlists`,
            this.config.messages.playlistsError,
            { method: 'GET', signal },
        );

        signal?.throwIfAborted();
        this.assertCurrentAccount(account);
        const playlists = playlistDtos.map((playlist) => ({
            ...playlist,
            songs: async (forceRefresh = false, songSignal?: AbortSignal) => {
                this.assertCurrentAccount(account);
                return this.songs(playlist.id, forceRefresh, songSignal);
            },
        }));

        if (!signal?.aborted && generation === this.cacheGeneration) {
            this.playlistCache = playlists;
        }

        return playlists;
    }

    public async songs(playlistId: string, forceRefresh = false, signal?: AbortSignal): Promise<PlatformSong[]> {
        signal?.throwIfAborted();
        const cachedSongs = this.playlistSongsCache.get(playlistId);
        if (!forceRefresh && cachedSongs) {
            return cachedSongs;
        }

        const generation = this.cacheGeneration;
        const account = this.accountGeneration;
        const encodedPlaylistId = encodeURIComponent(playlistId);
        const request = Symbol();
        this.songRequests.set(playlistId, request);
        try {
            const songDtos = await this.request<PlatformSongDto[]>(
                `/api/platforms/${this.platformId}/playlists/${encodedPlaylistId}/songs`,
                this.config.messages.songsError,
                { method: 'GET', signal },
            );

            signal?.throwIfAborted();
            this.assertCurrentAccount(account);
            if (generation === this.cacheGeneration && this.songRequests.get(playlistId) === request) {
                this.playlistSongsCache.set(playlistId, songDtos);
            }
            return songDtos;
        } finally {
            if (this.songRequests.get(playlistId) === request) this.songRequests.delete(playlistId);
        }
    }

    public clearCache(): void {
        this.accountGeneration += 1;
        this.cacheGeneration += 1;
        this.playlistCache = null;
        this.playlistSongsCache.clear();
        this.songRequests.clear();
    }

    private assertCurrentAccount(generation: number): void {
        if (generation !== this.accountGeneration) {
            throw new DOMException('The music account changed. Reload the playlists.', 'AbortError');
        }
    }
}
