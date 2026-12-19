import { expect, test } from 'bun:test';
import { sliceTrackPage, TRACK_TABLE_PAGE_SIZE } from '../src/music/trackTablePagination';

test('track pages preserve playlist order and duplicate entries', () => {
  const tracks = Array.from({ length: TRACK_TABLE_PAGE_SIZE + 2 }, (_, index) => ({
    id: 'same-recording',
    entryId: `entry-${index}`,
  }));
  const first = sliceTrackPage(tracks, 1);
  const second = sliceTrackPage(tracks, 2);

  expect(first.items).toHaveLength(TRACK_TABLE_PAGE_SIZE);
  expect(second.startIndex).toBe(TRACK_TABLE_PAGE_SIZE);
  expect([...first.items, ...second.items]).toEqual(tracks);
});

test('the requested page is clamped after a library refresh removes rows', () => {
  expect(sliceTrackPage(['remaining'], 3)).toEqual({
    page: 1,
    totalPages: 1,
    startIndex: 0,
    endIndex: 1,
    items: ['remaining'],
  });
});
