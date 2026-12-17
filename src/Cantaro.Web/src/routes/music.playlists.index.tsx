import { createFileRoute } from '@tanstack/react-router';
import { MusicLibraryPanel } from '../music/MusicLibraryPanel';
import { MusicPlaylistsDirectory } from '../music/MusicPlaylistsDirectory';

export const Route = createFileRoute('/music/playlists/')({
  component: MusicPlaylistsRoute,
});

function MusicPlaylistsRoute() {
  return (
    <MusicLibraryPanel>
      {(library) => <MusicPlaylistsDirectory library={library} />}
    </MusicLibraryPanel>
  );
}
