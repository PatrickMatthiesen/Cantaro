import {
  MediaEntryDetailPage,
  MediaLibraryPage,
  mediaProviderPanelId,
  mediaApi,
} from '@cantaro/client-shared/media';
import { startTransition, useEffect, useState } from 'react';
import { cantaroApiClient } from '../../platform/api/cantaroApiClient';
import { openCantaroPage } from '../shell/openCantaroPage';
import { EpisodeTrackingControls } from './EpisodeTrackingControls';
import { MediaSetup } from './MediaSetup';
import { useEpisodeTracking } from './useEpisodeTracking';

type MediaRoute = { kind: 'library' } | { kind: 'title'; id: string };

interface MediaPageProps {
  configured: boolean;
  watchCollectionAllowed: boolean;
  isSigningIn: boolean;
  disabledWatchProviders: readonly string[];
  preferredMediaReleaseTrack?: string;
  onSignIn: () => Promise<boolean>;
  onOpenSettings: () => void;
  onNotice: (message: string, tone: 'success' | 'error') => void;
}

const suppressEmbeddedHeading = () => undefined;

export function MediaPage(props: MediaPageProps) {
  const [route, setRoute] = useState<MediaRoute>({ kind: 'library' });
  const [pendingReview, setPendingReview] = useState(0);
  const [aioStreamsInstanceUrl, setAioStreamsInstanceUrl] = useState<string>();
  useEffect(() => {
    if (!props.configured) return;
    const controller = new AbortController();
    void mediaApi.getObservationSummary().then(summary => {
      if (!controller.signal.aborted) setPendingReview(summary.totalUnresolved);
    }).catch(() => undefined);
    void cantaroApiClient.request<{ playbackInstanceUrl?: string | null }>(
      '/api/media/aiostreams-pairing', { signal: controller.signal },
    ).then(pairing => {
      if (!controller.signal.aborted) setAioStreamsInstanceUrl(pairing.playbackInstanceUrl ?? undefined);
    }).catch(() => undefined);
    return () => controller.abort();
  }, [props.configured]);
  const tracking = useEpisodeTracking((message) => props.onNotice(message, 'success'));

  if (!props.configured) {
    return (
      <MediaSetup
        isSigningIn={props.isSigningIn}
        onSignIn={props.onSignIn}
        onOpenSettings={props.onOpenSettings}
      />
    );
  }

  return (
    <section className="cantaro-extension-media flex min-h-full flex-col" aria-label="Media">
      {props.watchCollectionAllowed ? <EpisodeTrackingControls
        paused={tracking.paused}
        pausedUntil={tracking.pausedUntil}
        onPause={tracking.pause}
        onResume={tracking.resume}
      /> : <button type="button" onClick={props.onOpenSettings}
        className="border-b border-border-subtle px-5 py-3 text-left text-sm text-content-muted hover:bg-surface-hover focus-visible:outline-2 focus-visible:outline-focus">
        Watch tracking is off. Manage website collection in settings.
      </button>}
      {pendingReview > 0 ? <button type="button"
        onClick={() => void openCantaroPage('/media/review').catch(() => props.onNotice('Could not open media review.', 'error'))}
        className="border-b border-border-subtle px-5 py-3 text-left text-sm font-semibold hover:bg-surface-hover focus-visible:outline-2 focus-visible:outline-focus">
        Review pending observations ({pendingReview})
      </button> : null}
      <div className="min-h-0 flex-1 pb-3">
        {route.kind === 'library' ? (
          <MediaLibraryPage
            embedded
            density="compact"
            onHeadingChange={suppressEmbeddedHeading}
            onNavigateProviders={(providerId) => {
              const hash = providerId ? `#${mediaProviderPanelId(providerId)}` : '';
              void openCantaroPage(`/media/providers${hash}`)
                .catch(() => props.onNotice('Could not open connections.', 'error'));
            }}
            onNavigateEntry={(id) => startTransition(() => setRoute({ kind: 'title', id }))}
          />
        ) : (
          <MediaEntryDetailPage
            mediaTitleId={route.id}
            embedded
            disabledWatchProviders={props.disabledWatchProviders}
            preferredMediaReleaseTrack={props.preferredMediaReleaseTrack}
            aioStreamsInstanceUrl={aioStreamsInstanceUrl}
            onNavigateBack={() => startTransition(() => setRoute({ kind: 'library' }))}
            onNavigateTitle={(id) => startTransition(() => setRoute({ kind: 'title', id }))}
          />
        )}
      </div>
    </section>
  );
}
