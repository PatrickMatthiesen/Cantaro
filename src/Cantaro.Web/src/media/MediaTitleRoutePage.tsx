import { useEffect, useMemo, useState } from 'react';
import { useNavigate } from '@tanstack/react-router';
import { MediaEntryDetailPage, type DetailTabId } from '@cantaro/client-shared/media';
import { useAuth } from '../contexts/AuthContext';
import { getAioStreamsPairingStatus } from './aioStreamsPairing';
import { useMediaShell, useStaticMediaHeading } from './mediaShellContext';

export function MediaTitleRoutePage({
  mediaTitleId,
  tab = 'overview',
  franchiseMediaTitleId,
}: {
  mediaTitleId: string;
  tab?: DetailTabId;
  franchiseMediaTitleId?: string;
}) {
  const navigate = useNavigate();
  const { user } = useAuth();
  const userId = user?.id;
  const [aioStreamsPlayback, setAioStreamsPlayback] = useState<{ userId: typeof userId; url?: string }>();
  useEffect(() => {
    if (!userId) return;
    const controller = new AbortController();
    void getAioStreamsPairingStatus(controller.signal)
      .then((settings) => {
        if (!controller.signal.aborted) setAioStreamsPlayback({ userId, url: settings.playbackInstanceUrl ?? undefined });
      })
      .catch(() => {});
    return () => controller.abort();
  }, [userId]);
  const { setHeading } = useMediaShell();
  const heading = useMemo(() => ({
    eyebrow: 'Cantaro · Media',
    title: 'Media title',
    hidden: true,
  }), []);
  useStaticMediaHeading(heading);

  return (
    <MediaEntryDetailPage
      mediaTitleId={mediaTitleId}
      preferredMediaReleaseTrack={user?.preferences.preferredMediaReleaseTrack}
      disabledWatchProviders={user?.preferences.disabledWatchProviders}
      aioStreamsInstanceUrl={aioStreamsPlayback?.userId === userId ? aioStreamsPlayback?.url : undefined}
      franchiseMediaTitleId={franchiseMediaTitleId}
      activeTab={tab}
      onTabChange={(nextTab) => void navigate({
        to: '/media/$mediaTitleId',
        params: { mediaTitleId },
        resetScroll: false,
        search: {
          ...(nextTab === 'overview' ? {} : { tab: nextTab }),
          ...(franchiseMediaTitleId ? { franchise: franchiseMediaTitleId } : {}),
        },
      })}
      onHeadingChange={setHeading}
      onNavigateBack={() => void navigate({ to: '/media/library' })}
      onNavigateTitle={(relatedMediaTitleId) => void navigate({
        to: '/media/$mediaTitleId',
        params: { mediaTitleId: relatedMediaTitleId },
        search: tab === 'franchise'
          ? { franchise: franchiseMediaTitleId ?? mediaTitleId }
          : {},
      })}
    />
  );
}
