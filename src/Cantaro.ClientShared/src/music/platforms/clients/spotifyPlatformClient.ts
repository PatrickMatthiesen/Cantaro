import { HttpMusicPlatformClient } from './httpMusicPlatformClient';

export const spotifyPlatformClient = new HttpMusicPlatformClient({
    platformId: 'spotify',
    defaultRoute: '/music/platforms/spotify',
    messages: {
        statusError: 'Could not check the Spotify connection.',
        connectError: 'Could not start Spotify authorization.',
        playlistsError: 'Could not load Spotify playlists.',
        songsError: 'Could not load the tracks in this Spotify playlist.',
    },
});
