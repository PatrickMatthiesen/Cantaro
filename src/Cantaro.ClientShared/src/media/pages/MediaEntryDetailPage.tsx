import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react';
import { providerAvailabilityKey } from '../components/media-entry-detail/providerAvailability';
import { mediaApi } from '../services/mediaApi';
import { mediaKindLabel } from '../services/mediaFormatting';
import { subscribeToMediaProgressUpdates } from '../services/mediaProgressEvents';
import { useProviderAvailability } from './media-entry-detail/useProviderAvailability';
import { MediaEntryDetailPageView } from './media-entry-detail/MediaEntryDetailView';
import {
  useContinueWatching,
  useEntryDetailState,
  useEpisodeCatalog,
  useFranchiseGraph,
  useProviderUnlinkAction,
  useScoreSaveAction,
  useStatusSaveAction,
  useTimedSnackbar,
} from './media-entry-detail/useMediaEntryDetailState';
import { useManualRemoteRefresh, useRemoteEntryRefresh } from './media-entry-detail/useMediaEntryProviderRefresh';
import type { DetailTabId } from './media-entry-detail/mediaEntryDetailTypes';

interface MediaEntryDetailPageProps {
  mediaTitleId: string;
  preferredMediaReleaseTrack?: string;
  disabledWatchProviders?: readonly string[];
  aioStreamsInstanceUrl?: string;
  franchiseMediaTitleId?: string;
  onNavigateBack: () => void;
  onNavigateTitle?: (mediaTitleId: string) => void;
  activeTab?: DetailTabId;
  onTabChange?: (tab: DetailTabId) => void;
  embedded?: boolean;
  onHeadingChange?: (heading: { eyebrow: string; title: string; details?: string[]; hidden?: boolean }) => void;
}

// Page-level composition intentionally coordinates the independent detail resources and actions.
// fallow-ignore-next-line complexity
export function MediaEntryDetailPage({
  mediaTitleId,
  preferredMediaReleaseTrack,
  disabledWatchProviders,
  aioStreamsInstanceUrl,
  franchiseMediaTitleId,
  onNavigateBack,
  onNavigateTitle,
  activeTab,
  onTabChange,
  onHeadingChange,
}: MediaEntryDetailPageProps) {
  const [localActiveTab, setLocalActiveTab] = useState<DetailTabId>('overview');
  const resolvedActiveTab = activeTab ?? localActiveTab;
  const handleTabChange = onTabChange ?? setLocalActiveTab;
  const {
    entry,
    setEntry,
    isLoading,
    error,
    loadEntry,
    reloadEntry,
    refreshViewerState,
    refreshTitleMetadata,
    progressEpisodes,
    setProgressEpisodes,
    progressChapters,
    setProgressChapters,
    progressVolumes,
    setProgressVolumes,
    selectedStatus,
    setSelectedStatus,
  } = useEntryDetailState(mediaTitleId);
  const {
    availabilityByProviderLink,
    isRefreshingSeasonCatalog,
    seasonCatalogHydrationRevision,
    reload: reloadProviderAvailability,
  } = useProviderAvailability(entry, refreshTitleMetadata);
  const simklLinks = entry?.providerLinks.filter((link) => link.provider.toLowerCase() === 'simkl') ?? [];
  const isHydratingCatalog = simklLinks.some((link) => {
    if (link.lastVerifiedAt) return false;
    const status = availabilityByProviderLink[providerAvailabilityKey(link.provider, link.externalId)]?.status;
    return status === undefined || status === 'loading';
  });
  const { state: episodeCatalog, reload: reloadEpisodes } = useEpisodeCatalog(entry, !isHydratingCatalog);
  const needsFranchiseGraph = resolvedActiveTab === 'overview' || resolvedActiveTab === 'franchise';
  const { state: loadedFranchiseGraph, reload: reloadFranchise } = useFranchiseGraph(
    entry,
    franchiseMediaTitleId,
    needsFranchiseGraph,
  );
  const franchiseGraph = useMemo(() => (
    loadedFranchiseGraph.status === 'loaded'
      ? {
        ...loadedFranchiseGraph,
        value: {
          ...loadedFranchiseGraph.value,
          currentMediaTitleId: mediaTitleId,
          nodes: loadedFranchiseGraph.value.nodes.map((node) => ({
            ...node,
            isCurrent: node.mediaTitleId === mediaTitleId,
          })),
        },
      }
      : loadedFranchiseGraph
  ), [loadedFranchiseGraph, mediaTitleId]);
  const continueWatching = useContinueWatching(entry, episodeCatalog);
  const { snackbar, showSnackbar } = useTimedSnackbar();
  useRemoteEntryRefresh(entry, reloadEntry, showSnackbar);
  const {
    isRefreshingRemote: isRefreshingProgress,
    handleRefreshFromProvider,
  } = useManualRemoteRefresh(entry, reloadEntry, showSnackbar);
  const { isSavingStatus, handleSaveStatus } = useStatusSaveAction(
    mediaTitleId,
    entry,
    selectedStatus,
    progressEpisodes,
    progressChapters,
    progressVolumes,
    setEntry,
    showSnackbar,
  );
  const { isSavingScore, handleScoreChange } = useScoreSaveAction(
    mediaTitleId,
    entry,
    setEntry,
    reloadEntry,
    showSnackbar,
  );
  const { unlinkingId, handleUnlink } = useProviderUnlinkAction(mediaTitleId, setEntry, showSnackbar);
  const [showLinkDialog, setShowLinkDialog] = useState(false);
  const [isAddingToLibrary, setIsAddingToLibrary] = useState(false);

  const reloadEpisodesRef = useRef(reloadEpisodes);
  useLayoutEffect(() => {
    reloadEpisodesRef.current = reloadEpisodes;
  }, [reloadEpisodes]);

  useEffect(() => subscribeToMediaProgressUpdates((notification) => {
    if (notification.mediaTitleId && notification.mediaTitleId.toLowerCase() !== mediaTitleId.toLowerCase()) {
      return;
    }
    void refreshViewerState().then((refreshed) => {
      if (refreshed) reloadEpisodesRef.current();
    }).catch(() => undefined);
  }), [mediaTitleId, refreshViewerState]);

  const handledHydrationRevision = useRef(seasonCatalogHydrationRevision);
  useEffect(() => {
    if (handledHydrationRevision.current === seasonCatalogHydrationRevision) return;
    handledHydrationRevision.current = seasonCatalogHydrationRevision;
    reloadEpisodes();
  }, [reloadEpisodes, seasonCatalogHydrationRevision]);

  const handleAddToLibrary = async () => {
    if (!entry) return;
    setIsAddingToLibrary(true);
    try {
      await mediaApi.addToLibrary(mediaTitleId, { status: selectedStatus || 'planned' });
      await reloadEntry();
      showSnackbar({ message: 'Added to your library', variant: 'success' });
    } catch (addError) {
      showSnackbar({
        message: addError instanceof Error ? addError.message : 'Failed to add title',
        variant: 'error',
      });
    } finally {
      setIsAddingToLibrary(false);
    }
  };

  useEffect(() => {
    if (!entry || !onHeadingChange) {
      return;
    }

    onHeadingChange({
      eyebrow: 'Cantaro · Media',
      title: entry.title.canonicalTitle,
      details: [mediaKindLabel(entry.title.mediaKind), entry.isConnected ? 'Synced' : 'Not synced'],
      hidden: true,
    });
  }, [entry, onHeadingChange]);

  return (
    <MediaEntryDetailPageView
      mediaTitleId={mediaTitleId}
      preferredMediaReleaseTrack={preferredMediaReleaseTrack}
      disabledWatchProviders={disabledWatchProviders}
      aioStreamsInstanceUrl={aioStreamsInstanceUrl}
      onNavigateBack={onNavigateBack}
      onNavigateTitle={onNavigateTitle}
      entry={entry}
      isLoading={isLoading}
      error={error}
      onLoadEntry={loadEntry}
      availabilityByProviderLink={availabilityByProviderLink}
      snackbar={snackbar}
      isRefreshingProgress={isRefreshingProgress}
      isSavingStatus={isSavingStatus}
      isSavingScore={isSavingScore}
      isAddingToLibrary={isAddingToLibrary}
      showLinkDialog={showLinkDialog}
      unlinkingId={unlinkingId}
      progressEpisodes={progressEpisodes}
      progressChapters={progressChapters}
      progressVolumes={progressVolumes}
      selectedStatus={selectedStatus}
      continueWatching={continueWatching}
      episodeCatalog={isRefreshingSeasonCatalog && episodeCatalog.status === 'loaded'
        ? { ...episodeCatalog, refreshStatus: 'refreshing' }
        : episodeCatalog}
      franchiseGraph={franchiseGraph}
      activeTab={resolvedActiveTab}
      onTabChange={handleTabChange}
      onSetShowLinkDialog={setShowLinkDialog}
      onSetProgressEpisodes={setProgressEpisodes}
      onSetProgressChapters={setProgressChapters}
      onSetProgressVolumes={setProgressVolumes}
      onSetSelectedStatus={setSelectedStatus}
      onRefreshProgress={() => void handleRefreshFromProvider()}
      onSaveStatus={() => void handleSaveStatus()}
      onScoreChange={(score) => void handleScoreChange(score)}
      onAddToLibrary={() => void handleAddToLibrary()}
      onUnlink={(providerId) => void handleUnlink(providerId)}
      onReloadEpisodes={() => {
        if (simklLinks.length === 0) reloadEpisodes();
        reloadProviderAvailability();
      }}
      onReloadFranchise={reloadFranchise}
    />
  );
}
