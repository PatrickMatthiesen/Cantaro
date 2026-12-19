import { Outlet } from '@tanstack/react-router';
import { RequireAuth } from '../components/AppShell';
import { useAuth } from '../contexts/AuthContext';
import { ConnectedMusicPlatformsProvider } from './ConnectedMusicPlatformsContext';
import { MusicLibraryProvider } from './MusicLibraryContext';
import { MusicPlaybackProvider } from './playback/MusicPlaybackContext';
import { MusicBottomPlayer } from './playback/MusicBottomPlayer';

export function MusicLayout() {
  const { user } = useAuth();
  return (
    <RequireAuth>
      <ConnectedMusicPlatformsProvider key={user?.id}>
        <MusicLibraryProvider>
          <MusicPlaybackProvider>
            <div>
              <Outlet />
              <MusicBottomPlayer />
            </div>
          </MusicPlaybackProvider>
        </MusicLibraryProvider>
      </ConnectedMusicPlatformsProvider>
    </RequireAuth>
  );
}
