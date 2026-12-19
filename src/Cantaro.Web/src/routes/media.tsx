import { createFileRoute } from '@tanstack/react-router';
import { MediaLayout } from '../media/MediaLayout';

export const Route = createFileRoute('/media')({
  component: MediaLayout,
});
