import { createFileRoute } from '@tanstack/react-router';
import { MediaLibraryRoutePage } from '../media/MediaLibraryRoutePage';

export const Route = createFileRoute('/media/library/')({
  component: MediaLibraryRoutePage,
});
