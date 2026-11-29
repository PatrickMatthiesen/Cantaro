import type { ContentScriptContext } from 'wxt/utils/content-script-context';
import type { CrunchyrollContentState } from '../contentState';
import type { MediaBackgroundRequest } from '../../../../contracts/mediaMessages';
import type {
  ResolveWatchObservationRequest,
  WatchProgressObservation,
  WatchSubmissionResult,
} from '../../../../contracts/watchObservation';
import type { MessageResult } from '../../../../../../platform/messaging/messageResult';
import { createCrunchyrollWatchController } from './watchController';
import { showWatchResolutionOverlay } from './watchResolutionOverlay';

export function startCrunchyrollWatchContent(ctx: ContentScriptContext, state: CrunchyrollContentState): void {
  const watchConsent = state.collectionConsent('watch');
  const catalogConsent = state.collectionConsent('catalog');
  createCrunchyrollWatchController(ctx, {
    isTrackingPaused: state.isTrackingPaused,
    watchTrackingPause: state.watchTrackingPause,
    submitWatch,
    resolveWatch,
    showResolution: showWatchResolutionOverlay,
    readVerboseLogging: state.readVerboseLogging,
    watchVerboseLogging: state.watchVerboseLogging,
    readCollectionConsent: watchConsent.read,
    watchCollectionConsent: watchConsent.watch,
    readCatalogCollectionConsent: catalogConsent.read,
    watchCatalogCollectionConsent: catalogConsent.watch,
  });
}

function submitWatch(
  observation: WatchProgressObservation,
  correlationId: string,
): Promise<MessageResult<WatchSubmissionResult>> {
  return browser.runtime.sendMessage({
    type: 'media.watch.submit',
    payload: observation,
    correlationId,
  } satisfies MediaBackgroundRequest) as Promise<MessageResult<WatchSubmissionResult>>;
}

function resolveWatch(
  request: ResolveWatchObservationRequest,
  correlationId: string,
): Promise<MessageResult<{ resolved: true }>> {
  return browser.runtime.sendMessage({
    type: 'media.watch.resolve',
    payload: request,
    correlationId,
  } satisfies MediaBackgroundRequest) as Promise<MessageResult<{ resolved: true }>>;
}
