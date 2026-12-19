import { createFileRoute } from '@tanstack/react-router';
import { MediaReviewRoutePage } from '../media/MediaReviewRoutePage';

export const Route = createFileRoute('/media/review')({
  component: MediaReviewRoutePage,
});
