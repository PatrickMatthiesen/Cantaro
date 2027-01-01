import { useEffect } from 'react';
import { createFileRoute } from '@tanstack/react-router';
import { connectedMediaProviderIds, mediaApi } from '@cantaro/client-shared/media';

export const Route = createFileRoute('/media/')({
  component: MediaIndexRedirect,
});

function MediaIndexRedirect() {
  const navigate = Route.useNavigate();
  useEffect(() => {
    let active = true;
    const openMediaHome = async () => {
      const hasConnectedProvider = await mediaApi.getProviderStatuses()
        .then(({ statuses }) => connectedMediaProviderIds(statuses).length > 0)
        .catch(() => false);
      if (active) {
        void navigate({
          to: hasConnectedProvider ? '/media/library' : '/media/providers',
          replace: true,
        });
      }
    };
    void openMediaHome();
    return () => { active = false; };
  }, [navigate]);

  return null;
}
