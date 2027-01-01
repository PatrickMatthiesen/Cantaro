import { useMemo } from 'react';
import { MediaObservationReviewPage } from './MediaObservationReviewPage';
import { useStaticMediaHeading } from './mediaShellContext';

export function MediaReviewRoutePage() {
  const heading = useMemo(() => ({
    eyebrow: 'Cantaro · Media',
    title: 'Resolve media matches',
  }), []);
  useStaticMediaHeading(heading);

  return <MediaObservationReviewPage />;
}
