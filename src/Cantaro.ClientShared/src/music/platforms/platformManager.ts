import { youtubePlatformClient } from './clients/youtubePlatformClient';
import { spotifyPlatformClient } from './clients/spotifyPlatformClient';
import type {
    PlatformAccountStatus,
    PlatformConnectCallbacks,
    PlatformConnectSource,
    PlatformId,
    PlatformManagement,
    PlatformPlaylist,
    PlatformSong,
} from './types';

class PlatformManager {
    private readonly clients: Map<PlatformId, PlatformManagement>;

    constructor() {
        this.clients = new Map<PlatformId, PlatformManagement>([
            ['youtube', youtubePlatformClient],
            ['spotify', spotifyPlatformClient],
        ]);
    }

    public getClient(platformId: PlatformId): PlatformManagement {
        const client = this.clients.get(platformId);
        if (!client) {
            throw new Error(`Platform ${platformId} is not implemented`);
        }

        return client;
    }

    public async status(platformId: PlatformId, signal?: AbortSignal): Promise<PlatformAccountStatus> {
        return this.getClient(platformId).status(signal);
    }

    public async connect(
        platformId: PlatformId,
        source: PlatformConnectSource,
        callbacks?: PlatformConnectCallbacks,
    ): Promise<void> {
        return this.getClient(platformId).connect(source, callbacks);
    }

    public async playlists(platformId: PlatformId, signal?: AbortSignal): Promise<PlatformPlaylist[]> {
        return this.getClient(platformId).playlists(signal);
    }

    public async refreshPlaylists(platformId: PlatformId, signal?: AbortSignal): Promise<PlatformPlaylist[]> {
        return this.getClient(platformId).refreshPlaylists(signal);
    }

    public async songs(
        platformId: PlatformId,
        playlistId: string,
        forceRefresh = false,
        signal?: AbortSignal,
    ): Promise<PlatformSong[]> {
        return this.getClient(platformId).songs(playlistId, forceRefresh, signal);
    }

    public clearPlatformCache(platformId: PlatformId): void {
        this.getClient(platformId).clearCache();
    }

    public clearAllCaches(): void {
        for (const client of this.clients.values()) {
            client.clearCache();
        }
    }
}

export const platformManager = new PlatformManager();
