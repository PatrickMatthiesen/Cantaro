import type { ContentScriptContext } from 'wxt/utils/content-script-context';
import type { MediaWatchTabContext } from '../../../../contracts/mediaTabContext';
import type {
  ResolveWatchObservationRequest,
  WatchProgressObservation,
  WatchSubmissionResult,
} from '../../../../contracts/watchObservation';
import type { MessageResult } from '../../../../../../platform/messaging/messageResult';
import { createCorrelationId } from '../../../../../../platform/messaging/messageResult';
import {
  startMediaControllerRuntime,
  logContentVerbose,
  watchContentNavigation,
} from '../../../runtime/contentControllerRuntime';
import {
  createContentCollectionGate,
  createContentCollectionStateHandler,
  updateContentSnapshot,
  type ContentCollectionConsentDependencies,
  type ContentCollectionGate,
} from '../../../runtime/contentCollectionGate';
import {
  extractCrunchyrollWatchMetadata,
  extractEpisodeId,
  readSelectedPlayerTracks,
  trackVideoProgress,
  type CrunchyrollWatchMetadata,
  type VideoProgressTracker,
  type VideoProgressTrackerStatus,
} from './watchAdapter';
import {
  isFreshNavigationMetadata,
  watchMetadataFingerprint,
} from './navigationMetadata';
import { decideThresholdSubmission } from './thresholdSubmission';
import type { WatchResolutionOverlayHandle } from './watchResolutionOverlay';
import { extensionLogMessage } from '../../../../../../platform/diagnostics/extensionIdentity';
import { sanitizeDiagnosticDetails } from '../../../../../../platform/diagnostics/logger';
import { stripUrlQueryAndFragment } from '../../../../contracts/observationUrl';

const RESTART_DELAY_MS = 500;

interface WatchControllerDependencies extends ContentCollectionConsentDependencies {
  readCatalogCollectionConsent(): Promise<boolean>;
  watchCatalogCollectionConsent(listener: (allowed: boolean) => void): () => void;
  isTrackingPaused(): Promise<boolean>;
  watchTrackingPause(listener: () => void): () => void;
  submitWatch(
    observation: WatchProgressObservation,
    correlationId: string,
  ): Promise<MessageResult<WatchSubmissionResult>>;
  resolveWatch(
    request: ResolveWatchObservationRequest,
    correlationId: string,
  ): Promise<MessageResult<{ resolved: true }>>;
  showResolution(
    resolution: NonNullable<WatchSubmissionResult['resolution']>,
    resolve: (request: ResolveWatchObservationRequest) => Promise<void>,
  ): WatchResolutionOverlayHandle;
  readVerboseLogging(): Promise<boolean>;
  watchVerboseLogging(listener: (enabled: boolean) => void): () => void;
}

interface WatchController {
  getSnapshot(): MediaWatchTabContext;
  requestRestart(): void;
  dispose(): void;
}

interface TrackingAttempt {
  metadata: CrunchyrollWatchMetadata;
  watchId: string;
}

export function createCrunchyrollWatchController(
  ctx: ContentScriptContext,
  dependencies: WatchControllerDependencies,
): WatchController {
  let tracker: VideoProgressTracker | null = null;
  let overlay: WatchResolutionOverlayHandle | null = null;
  let currentWatchId: string | undefined;
  let currentMetadataFingerprint: string | undefined;
  let currentMetadata: CrunchyrollWatchMetadata | undefined;
  let previousNavigationFingerprint: string | undefined;
  let restartTimer: number | null = null;
  let restartRunning = false;
  let restartRequested = false;
  let verboseLogging = false;
  let lastPlayerSelectionLogKey: string | undefined;
  const submittedWatchIds = new Set<string>();
  let notifyContextChanged: () => void = () => undefined;
  let collectionAllowed = false;
  let collectionGate: ContentCollectionGate;
  let catalogAllowed = false;
  let catalogGate: ContentCollectionGate;
  let snapshot = createInitialSnapshot(collectionAllowed);

  const updateSnapshot = (changes: Partial<MediaWatchTabContext>) => {
    snapshot = updateContentSnapshot(snapshot, changes, collectionAllowed);
    notifyContextChanged();
  };

  const verboseLog = (message: string, details?: unknown) => {
    logContentVerbose(verboseLogging, message, details);
  };

  const requestRestart = () => {
    if (ctx.isInvalid || !collectionAllowed || !isCurrentWatchRoute()) return;
    if (restartRunning) {
      restartRequested = true;
      return;
    }
    if (restartTimer !== null) clearTimeout(restartTimer);
    restartTimer = ctx.setTimeout(() => {
      restartTimer = null;
      void restartTracking();
    }, RESTART_DELAY_MS);
  };

  const restartTracking = async () => {
    if (ctx.isInvalid) return;
    if (restartRunning) {
      restartRequested = true;
      return;
    }

    restartRunning = true;
    restartRequested = false;
    try {
      await updateTracker();
    } catch (error) {
      handleTrackingFailure(error);
    } finally {
      restartRunning = false;
      if (restartRequested) requestRestart();
    }
  };

  const markTrackingPaused = () => {
    tracker = disposeTracker(tracker);
    updateSnapshot({
      status: 'paused',
      message: 'Episode tracking is temporarily paused.',
    });
  };

  const updateTracker = async () => {
    if (!collectionAllowed) return;
    const generation = collectionGate.getState().generation;
    const paused = await dependencies.isTrackingPaused();
    if (!collectionAllowed || generation !== collectionGate.getState().generation || !isCurrentWatchRoute()) return;
    if (paused) {
      markTrackingPaused();
      return;
    }

    const attempt = prepareTrackingAttempt(
      currentWatchId,
      tracker,
      submittedWatchIds,
      previousNavigationFingerprint,
      catalogAllowed,
    );
    if (attempt) armTracker(attempt);
  };

  const armTracker = (attempt: TrackingAttempt) => {
    tracker = disposeTracker(tracker);
    overlay?.close();
    overlay = null;
    currentWatchId = attempt.watchId;
    currentMetadata = attempt.metadata;
    currentMetadataFingerprint = watchMetadataFingerprint(attempt.metadata);
    previousNavigationFingerprint = undefined;
    updateSnapshot({
      status: 'ready',
      providerEpisodeId: attempt.watchId,
      seriesTitle: attempt.metadata.seriesTitle,
      episodeTitle: attempt.metadata.episodeTitle,
      episodeNumber: attempt.metadata.episodeNumber,
      watchProgressPercent: undefined,
      message: undefined,
    });
    verboseLog('Cantaro: Crunchyroll watch tracker armed', {
      watchId: attempt.watchId,
      seriesTitle: attempt.metadata.seriesTitle,
      episodeTitle: attempt.metadata.episodeTitle,
    });
    tracker = trackVideoProgress(
      document,
      attempt.metadata,
      observation => handleThresholdReached(attempt.watchId, observation),
      { onStatus: updateProgress, includeCatalogEvidence: catalogAllowed },
    );
  };

  const handleThresholdReached = (
    watchId: string,
    observation: WatchProgressObservation,
  ) => {
    if (!collectionAllowed) return;
    void submitThresholdObservation(watchId, observation);
  };

  const submitThresholdObservation = async (
    watchId: string,
    observation: WatchProgressObservation,
  ) => {
    if (!collectionAllowed) return;
    const generation = collectionGate.getState().generation;
    const catalogGeneration = catalogGate.getState().generation;
    const decision = await decideThresholdSubmission(
      dependencies.isTrackingPaused,
      () => isCurrentWatchPage(ctx, watchId, currentWatchId, location.pathname),
    );
    if (!collectionAllowed) return;
    if (decision === 'paused') {
      markTrackingPaused();
      return;
    }
    if (decision === 'stale' || submittedWatchIds.has(watchId)) return;
    if (!collectionAllowed || generation !== collectionGate.getState().generation
      || catalogGeneration !== catalogGate.getState().generation) return;
    submittedWatchIds.add(watchId);
    if (!catalogAllowed) {
      observation.nextEpisodeProviderId = undefined;
      observation.nextEpisodeUrl = undefined;
      observation.nextEpisodeTitle = undefined;
      observation.nextEpisodeNumber = undefined;
      observation.nextEpisodeReleaseTrack = undefined;
    }
    await submitWatchProgress(watchId, observation, generation, catalogGeneration);
  };

  const handleTrackingFailure = (error: unknown) => {
    if (!collectionAllowed) return;
    updateSnapshot({
      status: 'error',
      message: error instanceof Error ? error.message : 'Unexpected watch tracking failure.',
    });
    console.error(extensionLogMessage('Crunchyroll watch tracker failed'), {
      pageUrl: stripUrlQueryAndFragment(location.href),
      error: sanitizeDiagnosticDetails(error),
    });
  };

  const updateProgress = (status: VideoProgressTrackerStatus) => {
    if (status.type === 'progress' || status.type === 'threshold-reached') {
      updateSnapshot({ watchProgressPercent: status.watchProgressPercent });
      if (status.type === 'threshold-reached') {
        updateSnapshot({ status: 'submitting' });
      }
      logWatchProgressStatus(status, currentWatchId, verboseLog);
      return;
    }
    if (status.type === 'progress-unavailable') {
      logWatchProgressStatus(status, currentWatchId, verboseLog);
    }
  };

  const submitWatchProgress = async (
    watchId: string,
    observation: WatchProgressObservation,
    generation: number,
    catalogGeneration: number,
  ) => {
    if (!collectionAllowed || generation !== collectionGate.getState().generation
      || catalogGeneration !== catalogGate.getState().generation) return;
    const correlationId = createCorrelationId();
    verboseLog('Cantaro: submitting Crunchyroll watch progress', {
      correlationId,
      providerEpisodeId: observation.providerEpisodeId,
      providerSeriesId: observation.providerSeriesId,
      providerSeasonId: observation.providerSeasonId,
      episodeNumber: observation.episodeNumber,
      releaseTrack: observation.releaseTrack,
      watchProgressPercent: observation.watchProgressPercent,
      durationSeconds: observation.durationSeconds,
      positionSeconds: observation.positionSeconds,
    });
    try {
      const result = await dependencies.submitWatch(observation, correlationId);
      if (!collectionAllowed || generation !== collectionGate.getState().generation
        || catalogGeneration !== catalogGate.getState().generation
        || !isCurrentDelivery(ctx, watchId, currentWatchId)) return;
      if (!result.ok) {
        if (result.error.code === 'paused') {
          submittedWatchIds.delete(watchId);
          markTrackingPaused();
          return;
        }
        handleDeliveryFailure(watchId, correlationId, result.error);
        return;
      }
      applyWatchDelivery(result.value, correlationId);
    } catch (error) {
      handleDeliveryFailure(watchId, correlationId, error);
    }
  };

  const applyWatchDelivery = (
    result: WatchSubmissionResult,
    correlationId: string,
  ) => {
    verboseLog('Cantaro: Crunchyroll watch-progress delivery result', {
      correlationId,
      result,
    });
    updateSnapshot({
      status: result.status === 'queued' ? 'queued' : 'submitted',
      message: watchDeliveryMessage(result),
    });
    const resolution = result.resolution;
    if (result.status !== 'pending_resolution' || !resolution) return;

    overlay?.close();
    overlay = dependencies.showResolution(
      resolution,
      request => resolveWatchProgress({ ...request, expectedUpdatedAt: resolution.updatedAt }),
    );
  };

  const handleDeliveryFailure = (
    watchId: string,
    correlationId: string,
    error: unknown,
  ) => {
    if (!collectionAllowed) return;
    submittedWatchIds.delete(watchId);
    updateSnapshot({
      status: 'error',
      message: deliveryErrorMessage(error),
    });
    console.warn(extensionLogMessage('Crunchyroll watch-progress delivery failed'), {
      correlationId,
      error: sanitizeDiagnosticDetails(error),
    });
    requestRestart();
  };

  const resolveWatchProgress = async (request: ResolveWatchObservationRequest) => {
    if (!collectionAllowed) return;
    const correlationId = createCorrelationId();
    const result = await dependencies.resolveWatch(request, correlationId);
    if (!collectionAllowed) return;
    if (!result.ok) throw new Error(result.error.message);
    updateSnapshot({ status: 'submitted', message: undefined });
  };

  const observePlayerSelection = (selection: ReturnType<typeof readSelectedPlayerTracks>) => {
    if (!collectionAllowed) return;
    if (!selection.audioLabel) return;
    const logKey = `${selection.audioLabel}|${selection.subtitleLabel ?? ''}|${selection.releaseTrack ?? ''}`;
    if (logKey === lastPlayerSelectionLogKey) return;
    lastPlayerSelectionLogKey = logKey;
    const metadata = currentMetadata;
    if (!selection.releaseTrack) {
      verboseLog('Cantaro: Crunchyroll release track selection not recognized', {
        watchId: currentWatchId,
        audioLabel: selection.audioLabel,
        subtitleLabel: selection.subtitleLabel,
      });
      return;
    }
    const changed = metadata?.releaseTrack !== selection.releaseTrack;
    if (metadata) {
      metadata.releaseTrack = selection.releaseTrack;
    }
    verboseLog('Cantaro: selected Crunchyroll release track observed', {
      watchId: currentWatchId,
      releaseTrack: selection.releaseTrack,
      audioLabel: selection.audioLabel,
      subtitleLabel: selection.subtitleLabel,
      changed,
    });
  };

  const observer = new MutationObserver((mutations) => {
    if (!collectionAllowed || !isCurrentWatchRoute()) return;
    if (mutations.some(hasPlayerMenuChange)) {
      observePlayerSelection(readSelectedPlayerTracks(document));
    }
    const videoDetached = tracker?.video.isConnected === false;
    if (videoDetached) tracker = disposeTracker(tracker);
    if (videoDetached) {
      requestRestart();
      return;
    }
    const watchId = currentPageWatchId(location);
    if (isAlreadyTracking(watchId, currentWatchId, tracker) || submittedWatchIds.has(watchId)) return;
    if (mutations.some(hasRelevantPageChange)) requestRestart();
  });
  let observing = false;
  const disconnectObserver = () => {
    if (!observing) return;
    observer.disconnect();
    observing = false;
  };
  const syncObserver = () => {
    if (!collectionAllowed || ctx.isInvalid || !isCurrentWatchRoute()) {
      disconnectObserver();
      return;
    }
    if (observing) return;
    observer.observe(document.documentElement, {
      childList: true,
      subtree: true,
      attributeFilter: ['aria-checked'],
    });
    observing = true;
  };
  const handlePlayerTrackSelection = (event: Event) => {
    if (!collectionAllowed || !isCurrentWatchRoute()) return;
    const target = event.target instanceof Element
      ? event.target.closest('[role="menuitemradio"]')
      : null;
    if (!target) return;
    const menuLabel = target.closest('[role="menu"]')?.getAttribute('aria-label');
    if (menuLabel !== 'Audio Track Selection'
      && menuLabel !== 'Subtitle and closed caption selection') return;
    const selection = readSelectedPlayerTracks(document, target);
    lastPlayerSelectionLogKey = undefined;
    observePlayerSelection(selection);
  };
  ctx.addEventListener(document, 'click', handlePlayerTrackSelection, true);
  notifyContextChanged = startMediaControllerRuntime(ctx, dependencies, () => snapshot, (enabled) => {
    verboseLogging = enabled;
  }, () => {
    if (!collectionAllowed) return;
    syncObserver();
    if (!isCurrentWatchRoute()) return;
    verboseLog('Cantaro: Crunchyroll watch controller started', {
      pageUrl: stripUrlQueryAndFragment(location.href),
    });
    requestRestart();
  }, () => collectionAllowed && isCurrentWatchRoute(), () => collectionAllowed);

  const stopWatchingPause = dependencies.watchTrackingPause(() => {
    tracker = disposeTracker(tracker);
    requestRestart();
  });

  const resetActiveWatchState = () => {
    if (restartTimer !== null) {
      clearTimeout(restartTimer);
      restartTimer = null;
    }
    restartRequested = false;
    tracker = disposeTracker(tracker);
    overlay?.close();
    overlay = null;
    currentWatchId = undefined;
    currentMetadata = undefined;
    currentMetadataFingerprint = undefined;
    previousNavigationFingerprint = undefined;
    lastPlayerSelectionLogKey = undefined;
    updateSnapshot({
      status: 'starting',
      providerEpisodeId: undefined,
      seriesTitle: undefined,
      episodeTitle: undefined,
      episodeNumber: undefined,
      watchProgressPercent: undefined,
      message: undefined,
    });
  };

  const clearCollectionState = () => {
    submittedWatchIds.clear();
    resetActiveWatchState();
  };

  const handleCollectionState = createContentCollectionStateHandler(
    () => collectionAllowed,
    allowed => { collectionAllowed = allowed; },
    () => {
      disconnectObserver();
      clearCollectionState();
    },
    syncObserver,
    requestRestart,
  );
  collectionGate = createContentCollectionGate(dependencies, handleCollectionState);
  catalogGate = createContentCollectionGate({
    readCollectionConsent: dependencies.readCatalogCollectionConsent,
    watchCollectionConsent: dependencies.watchCatalogCollectionConsent,
  }, state => {
    const changed = catalogAllowed !== state.allowed;
    catalogAllowed = state.allowed;
    if (!catalogAllowed && currentMetadata) {
      currentMetadata.nextEpisodeProviderId = undefined;
      currentMetadata.nextEpisodeUrl = undefined;
      currentMetadata.nextEpisodeTitle = undefined;
      currentMetadata.nextEpisodeNumber = undefined;
      currentMetadata.nextEpisodeReleaseTrack = undefined;
    }
    if (state.ready && changed && collectionAllowed) {
      tracker = disposeTracker(tracker);
      requestRestart();
    }
  });
  ctx.onInvalidated(() => collectionGate.dispose());
  ctx.onInvalidated(() => catalogGate.dispose());

  const handleLocationChange = () => {
    syncObserver();
    if (!collectionAllowed) return;
    if (!isCurrentWatchRoute()) {
      resetActiveWatchState();
      return;
    }
    const nextWatchId = extractEpisodeId(location.pathname) ?? stripUrlQueryAndFragment(location.href);
    if (nextWatchId === currentWatchId) {
      requestRestart();
      return;
    }
    tracker = disposeTracker(tracker);
    overlay?.close();
    overlay = null;
    previousNavigationFingerprint = currentMetadataFingerprint;
    currentMetadataFingerprint = undefined;
    currentMetadata = undefined;
    lastPlayerSelectionLogKey = undefined;
    currentWatchId = undefined;
    updateSnapshot({
      status: 'starting',
      providerEpisodeId: nextWatchId,
      seriesTitle: undefined,
      episodeTitle: undefined,
      episodeNumber: undefined,
      watchProgressPercent: undefined,
      message: 'Waiting for the new Crunchyroll episode to render.',
    });
    requestRestart();
  };

  watchContentNavigation(ctx, handleLocationChange);
  ctx.onInvalidated(() => {
    disconnectObserver();
    stopWatchingPause();
    tracker = disposeTracker(tracker);
    overlay?.close();
    if (restartTimer !== null) clearTimeout(restartTimer);
    clearCollectionState();
  });

  return {
    getSnapshot: () => snapshot,
    requestRestart,
    dispose: () => ctx.abort(),
  };
}

export function logWatchProgressStatus(
  status: VideoProgressTrackerStatus,
  watchId: string | undefined,
  verboseLog: (message: string, details?: unknown) => void,
): void {
  const details = { watchId, ...status };
  if (status.type === 'threshold-reached') {
    console.info(extensionLogMessage('Crunchyroll watch threshold reached'), details);
    return;
  }
  if (status.type === 'progress') {
    verboseLog('Cantaro: Crunchyroll watch progress', details);
    return;
  }
  verboseLog('Cantaro: Crunchyroll video progress unavailable', details);
}

function createInitialSnapshot(collectionAllowed: boolean): MediaWatchTabContext {
  return {
    feature: 'media',
    provider: 'crunchyroll',
    pageKind: 'watch',
    pageUrl: collectionAllowed ? stripUrlQueryAndFragment(location.href) : '',
    status: 'starting',
  };
}

function prepareTrackingAttempt(
  currentWatchId: string | undefined,
  tracker: VideoProgressTracker | null,
  submittedWatchIds: Set<string>,
  previousNavigationFingerprint: string | undefined,
  includeCatalogEvidence: boolean,
): TrackingAttempt | null {
  const watchId = currentPageWatchId(location);
  if (!canPrepareTracking(watchId, currentWatchId, tracker, submittedWatchIds)) return null;
  const metadata = extractCrunchyrollWatchMetadata(document, location, { includeCatalogEvidence });
  return metadata && isFreshNavigationMetadata(previousNavigationFingerprint, metadata)
    ? { metadata, watchId }
    : null;
}

function currentPageWatchId(locationLike: Location): string {
  return extractEpisodeId(locationLike.pathname) ?? stripUrlQueryAndFragment(locationLike.href);
}

function canPrepareTracking(
  watchId: string,
  currentWatchId: string | undefined,
  tracker: VideoProgressTracker | null,
  submittedWatchIds: Set<string>,
): boolean {
  if (isAlreadyTracking(watchId, currentWatchId, tracker)) return false;
  if (submittedWatchIds.has(watchId)) return false;
  return hasVideo(document);
}

function isAlreadyTracking(
  watchId: string,
  currentWatchId: string | undefined,
  tracker: VideoProgressTracker | null,
): boolean {
  return watchId === currentWatchId && tracker?.video.isConnected === true;
}

function hasVideo(doc: Document): boolean {
  return doc.querySelector('video') !== null;
}

function isCurrentDelivery(
  ctx: ContentScriptContext,
  watchId: string,
  currentWatchId: string | undefined,
): boolean {
  if (ctx.isInvalid) return false;
  return watchId === currentWatchId;
}

function isCurrentWatchPage(
  ctx: ContentScriptContext,
  watchId: string,
  currentWatchId: string | undefined,
  pathname: string,
): boolean {
  if (!isCurrentDelivery(ctx, watchId, currentWatchId)) return false;
  return extractEpisodeId(pathname) === watchId;
}

function watchDeliveryMessage(result: WatchSubmissionResult): string | undefined {
  if (result.status === 'queued') return 'Watch progress is queued for delivery.';
  if (result.status === 'pending_resolution') return 'Watch progress needs a media match.';
  return undefined;
}

function deliveryErrorMessage(error: unknown): string {
  if (error instanceof Error) return error.message;
  if (error && typeof error === 'object' && 'message' in error) {
    const message = (error as { message?: unknown }).message;
    if (typeof message === 'string') return message;
  }
  return 'Watch progress could not be delivered.';
}

function disposeTracker(tracker: VideoProgressTracker | null): null {
  tracker?.dispose();
  return null;
}

function isCurrentWatchRoute(): boolean {
  return extractEpisodeId(location.pathname) !== undefined;
}

const PLAYER_MENU_SELECTOR = '[role="menu"], [role="menuitemradio"]';

const WATCH_METADATA_SELECTOR = [
  'video',
  'h1',
  'a[href*="/series/"]',
  '[data-t="series-title"]',
  '[data-t="show-title"]',
  '[data-t="episode-title"]',
  '[data-t="title"]',
  '[data-testid="series-title"]',
  '[data-testid="episode-title"]',
].join(', ');

function elementMatchesOrContains(element: Element, selector: string): boolean {
  return element.matches(selector)
    || (element.childElementCount > 0 && Boolean(element.querySelector(selector)));
}

function hasPlayerMenuChange(mutation: Pick<MutationRecord, 'target' | 'addedNodes'>): boolean {
  if (mutation.target instanceof Element && mutation.target.closest(PLAYER_MENU_SELECTOR)) {
    return true;
  }
  return Array.from(mutation.addedNodes).some(
    node => node instanceof Element && elementMatchesOrContains(node, PLAYER_MENU_SELECTOR),
  );
}

export function hasRelevantPageChange(mutation: Pick<MutationRecord, 'addedNodes'>): boolean {
  return Array.from(mutation.addedNodes).some(
    node => node instanceof Element && elementMatchesOrContains(node, WATCH_METADATA_SELECTOR),
  );
}
