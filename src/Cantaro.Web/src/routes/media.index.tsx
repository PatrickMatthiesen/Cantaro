import { useEffect } from 'react';
import { createFileRoute, useRouter } from '@tanstack/react-router';
import { connectedMediaProviderIds, mediaApi } from '@cantaro/client-shared/media';

export const Route = createFileRoute('/media/')({
  component: MediaIndexRedirect,
});

function MediaIndexRedirect() {
  const navigate = Route.useNavigate();
  const router = useRouter();
  useEffect(() => {
    let active = true;
    const openMediaHome = async () => {
      const hasConnectedProvider = await mediaApi.getProviderStatuses()
        .then(({ statuses }) => connectedMediaProviderIds(statuses).length > 0)
        .catch(() => false);
      if (active && router.latestLocation.pathname.replace(/\/$/, '') === '/media') {
        void navigate({
          to: hasConnectedProvider ? '/media/library' : '/media/providers',
          replace: true,
        });
      }
    };
    void openMediaHome();
    return () => { active = false; };
  }, [navigate, router]);

  return null;
}
