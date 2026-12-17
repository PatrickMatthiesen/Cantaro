import { useCallback, useMemo } from 'react';
import { useNavigate } from '@tanstack/react-router';
import { MediaCatalogDetailPage } from './MediaCatalogDetailPage';
import { RequireAuth } from '../components/AppShell';
import { useStaticMediaHeading } from './mediaShellContext';

export function MediaCatalogRoutePage({ providerId, providerMediaId }: { providerId: string; providerMediaId: string }) {
  const navigate = useNavigate();
  const heading = useMemo(() => ({
    eyebrow: 'Cantaro · Media',
    title: 'Catalog result',
  }), []);
  useStaticMediaHeading(heading);
  const openLibrary = useCallback(() => void navigate({ to: '/media/library' }), [navigate]);
  const openTitle = useCallback((mediaTitleId: string) => void navigate({
    to: '/media/$mediaTitleId',
    params: { mediaTitleId },
    replace: true,
  }), [navigate]);

  return (
    <RequireAuth>
      <MediaCatalogDetailPage
        key={JSON.stringify([providerId, providerMediaId])}
        providerId={providerId}
        providerMediaId={providerMediaId}
        onNavigateBack={openLibrary}
        onNavigateTitle={openTitle}
      />
    </RequireAuth>
  );
}
