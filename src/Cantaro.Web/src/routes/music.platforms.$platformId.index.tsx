import { createFileRoute } from '@tanstack/react-router';
import { MusicPlatformSurface } from '../music/MusicPlatformPage';

export const Route = createFileRoute('/music/platforms/$platformId/')({
  component: RouteComponent,
});

function RouteComponent() {
  const { platformId } = Route.useParams();
  return <MusicPlatformSurface platformId={platformId} />;
}
