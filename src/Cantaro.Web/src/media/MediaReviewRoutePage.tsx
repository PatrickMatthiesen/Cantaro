import { useMemo } from 'react';
import { MediaObservationReviewPage } from './MediaObservationReviewPage';
import { RequireAuth } from '../components/AppShell';
import { useStaticMediaHeading } from './mediaShellContext';

export function MediaReviewRoutePage() {
  const heading = useMemo(() => ({
    eyebrow: 'Cantaro · Media',
    title: 'Resolve media matches',
  }), []);
  useStaticMediaHeading(heading);

  return (
    <RequireAuth>
      <MediaObservationReviewPage />
    </RequireAuth>
  );
}
