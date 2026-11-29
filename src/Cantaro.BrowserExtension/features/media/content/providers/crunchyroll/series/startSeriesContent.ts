import type { ContentScriptContext } from 'wxt/utils/content-script-context';
import type { CrunchyrollContentState } from '../contentState';
import type {
  CatalogSubmissionResult,
  SeriesCatalogObservation,
} from '../../../../contracts/catalogObservation';
import type { MediaBackgroundRequest } from '../../../../contracts/mediaMessages';
import type { MessageResult } from '../../../../../../platform/messaging/messageResult';
import { createCrunchyrollSeriesController } from './seriesController';

export function startCrunchyrollSeriesContent(ctx: ContentScriptContext, state: CrunchyrollContentState): void {
  const catalogConsent = state.collectionConsent('catalog');
  createCrunchyrollSeriesController(ctx, {
    submitCatalog,
    readVerboseLogging: state.readVerboseLogging,
    watchVerboseLogging: state.watchVerboseLogging,
    readCollectionConsent: catalogConsent.read,
    watchCollectionConsent: catalogConsent.watch,
  });
}

async function submitCatalog(
  observation: SeriesCatalogObservation,
  correlationId: string,
): Promise<MessageResult<CatalogSubmissionResult>> {
  return browser.runtime.sendMessage({
    type: 'media.catalog.submit',
    payload: observation,
    correlationId,
  } satisfies MediaBackgroundRequest) as Promise<MessageResult<CatalogSubmissionResult>>;
}
