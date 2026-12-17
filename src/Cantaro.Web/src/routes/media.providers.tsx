import { createFileRoute } from '@tanstack/react-router';
import { MediaProvidersRoutePage } from '../media/MediaProvidersRoutePage';

export const Route = createFileRoute('/media/providers')({
  component: MediaProvidersRoutePage,
});
