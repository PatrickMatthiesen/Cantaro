import { createFileRoute } from '@tanstack/react-router';
import { MusicLayout } from '../music/MusicLayout';

export const Route = createFileRoute('/music')({
  component: MusicLayout,
});
