import { createFileRoute } from '@tanstack/react-router';
import { MusicHomeDashboard } from '../music/MusicHomeDashboard';
import { MusicLibraryPanel } from '../music/MusicLibraryPanel';

export const Route = createFileRoute('/music/songs/')({
  component: MusicSongsRoute,
});

function MusicSongsRoute() {
  return (
    <MusicLibraryPanel>
      {(library) => <MusicHomeDashboard library={library} />}
    </MusicLibraryPanel>
  );
}
