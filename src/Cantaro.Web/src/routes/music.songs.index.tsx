import { createFileRoute } from '@tanstack/react-router';
import { MusicHomeDashboard } from '../music/MusicHomeDashboard';
import { MusicLibraryPanel } from '../music/MusicLibraryPanel';

export const Route = createFileRoute('/music/songs/')({
  validateSearch: (search): { artistId?: string } => ({
    artistId: typeof search.artistId === 'string' && search.artistId ? search.artistId : undefined,
  }),
  component: MusicSongsRoute,
});

function MusicSongsRoute() {
  const { artistId } = Route.useSearch();
  return (
    <MusicLibraryPanel>
      {(library) => <MusicHomeDashboard library={library} artistId={artistId} />}
    </MusicLibraryPanel>
  );
}
