import { useMemo } from 'react';
import { useRouterState } from '@tanstack/react-router';
import { RequireAuth } from '../components/AppShell';
import { MediaProvidersPage } from '../pages/MediaProvidersPage';
import { useStaticMediaHeading } from './mediaShellContext';

export function MediaProvidersRoutePage() {
  const hash = useRouterState({ select: (state) => state.location.hash });
  const heading = useMemo(() => ({
    eyebrow: 'Cantaro · Media',
    title: 'Media providers',
    hidden: true,
  }), []);
  useStaticMediaHeading(heading);

  return (
    <RequireAuth>
      <MediaProvidersPage hash={hash} />
    </RequireAuth>
  );
}
