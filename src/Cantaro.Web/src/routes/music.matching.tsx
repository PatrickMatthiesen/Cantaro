import { createFileRoute } from '@tanstack/react-router';
import { MusicPageShell } from '../music/MusicPageShell';
import { MatchingReviewPage } from '../pages/MatchingReviewPage';

export const Route = createFileRoute('/music/matching')({
  component: MusicMatchingRoute,
});

function MusicMatchingRoute() {
  return (
    <MusicPageShell>
      <MatchingReviewPage />
    </MusicPageShell>
  );
}
