import { createFileRoute } from '@tanstack/react-router';
import { MusicArtistPage } from '../music/MusicArtistPage';

export const Route = createFileRoute('/music/artists/$artistId')({
  component: ArtistRoute,
});

function ArtistRoute() {
  const { artistId } = Route.useParams();
  return <MusicArtistPage artistId={artistId} />;
}
