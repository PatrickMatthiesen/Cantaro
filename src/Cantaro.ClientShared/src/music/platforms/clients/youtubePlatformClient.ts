import { HttpMusicPlatformClient } from './httpMusicPlatformClient';
import { isPlatformReconnectRequiredError, type PlatformReconnectRequiredError } from './platformApiError';

export function isYouTubeReconnectRequiredError(error: unknown): error is PlatformReconnectRequiredError {
    return isPlatformReconnectRequiredError(error) && error.platformId === 'youtube';
}

export const youtubePlatformClient = new HttpMusicPlatformClient({
    platformId: 'youtube',
    defaultRoute: '/',
    messages: {
        statusError: 'Failed to get YouTube connection status',
        connectError: 'Failed to start YouTube connect flow',
        playlistsError: 'Failed to fetch playlists',
        songsError: 'Failed to fetch playlist songs',
    },
});
