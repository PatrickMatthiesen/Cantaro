import { createFileRoute } from '@tanstack/react-router';
import { MusicLibraryPanel } from '../music/MusicLibraryPanel';
import { MusicPlaylistDetailPage } from '../music/MusicPlaylistDetailPage';

export const Route = createFileRoute('/music/playlists/$playlistId')({
  component: RouteComponent,
});

function RouteComponent() {
  const { playlistId } = Route.useParams();
  return (
    <MusicLibraryPanel>
      {(library) => <MusicPlaylistDetailPage key={playlistId} library={library} playlistId={playlistId} />}
    </MusicLibraryPanel>
  );
}
