import { createFileRoute } from '@tanstack/react-router';
import { MusicLibraryPanel } from '../music/MusicLibraryPanel';
import { MusicSongDetailPage } from '../music/MusicSongPages';

export const Route = createFileRoute('/music/songs/$songId')({
  component: SongDetailRoute,
});

function SongDetailRoute() {
  const { songId } = Route.useParams();
  return (
    <MusicLibraryPanel>
      {(library) => <MusicSongDetailPage key={songId} library={library} songId={songId} />}
    </MusicLibraryPanel>
  );
}
