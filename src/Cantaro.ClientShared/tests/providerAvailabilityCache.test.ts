import { expect, spyOn, test } from 'bun:test';
import { clearProviderTitleDetailsCache, loadProviderTitleDetails } from '../src/media/components/media-entry-detail/providerAvailability';
import { mediaApi, type MediaProviderTitleDetailsDto } from '../src/media/services/mediaApi';

const link = { provider: 'simkl', externalId: '123' };

function details(mediaTitleId: string): MediaProviderTitleDetailsDto {
  return {
    ...link, mediaTitleId, providerId: link.provider, providerMediaId: link.externalId,
    title: 'Title', mediaKind: 'series', primaryProgressDimension: 'episode',
    releaseStatusDimension: 'unknown', availabilityLinks: [], characters: [], stremioTarget: null,
  };
}

test('overlapping reads share a request and an older result cannot overwrite a forced refresh', async () => {
  clearProviderTitleDetailsCache();
  const stale = Promise.withResolvers<MediaProviderTitleDetailsDto>();
  const request = spyOn(mediaApi, 'getTitleDetails')
    .mockReturnValueOnce(stale.promise)
    .mockResolvedValueOnce(details('fresh'));
  try {
    const first = loadProviderTitleDetails(link);
    const second = loadProviderTitleDetails(link);
    expect(request).toHaveBeenCalledTimes(1);

    await loadProviderTitleDetails(link, true);
    stale.resolve(details('stale'));
    await Promise.all([first, second]);

    const cached = await loadProviderTitleDetails(link);
    expect(cached.fromCache).toBe(true);
    expect(cached.details.mediaTitleId).toBe('fresh');
    expect(request).toHaveBeenCalledTimes(2);
  } finally {
    clearProviderTitleDetailsCache();
    request.mockRestore();
  }
});

test('expired or cleared entries require a new request', async () => {
  clearProviderTitleDetailsCache();
  const clock = spyOn(Date, 'now').mockReturnValue(0);
  const request = spyOn(mediaApi, 'getTitleDetails').mockResolvedValue(details('title'));
  try {
    await loadProviderTitleDetails(link);
    expect((await loadProviderTitleDetails(link)).fromCache).toBe(true);
    clock.mockReturnValue(5 * 60 * 1000);
    expect((await loadProviderTitleDetails(link)).fromCache).toBe(false);
    clearProviderTitleDetailsCache();
    expect((await loadProviderTitleDetails(link)).fromCache).toBe(false);
    expect(request).toHaveBeenCalledTimes(3);
  } finally {
    clearProviderTitleDetailsCache();
    clock.mockRestore();
    request.mockRestore();
  }
});
