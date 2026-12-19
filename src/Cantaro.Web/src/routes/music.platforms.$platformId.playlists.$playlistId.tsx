import { createFileRoute } from '@tanstack/react-router';
import { MusicPlatformSurface } from '../music/MusicPlatformPage';

export const Route = createFileRoute('/music/platforms/$platformId/playlists/$playlistId')({
  component: RouteComponent,
});

function RouteComponent() {
  const { platformId, playlistId } = Route.useParams();
  return <MusicPlatformSurface platformId={platformId} playlistId={playlistId} />;
}
