import { expect, test } from 'bun:test';
import { createElement } from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { MusicTrackTable } from '../src/music/MusicCollectionDetailPage';
import { formatDuration, formatTrackDuration, getCollectionDurationLabel } from '../src/music/musicPresentation';

test('known track lengths and zero playback position keep their time format', () => {
  expect(formatTrackDuration(185)).toBe('3:05');
  expect(formatDuration(0)).toBe('0:00');
});

test('unavailable track lengths suppress the collection total', () => {
  for (const durationSeconds of [undefined, null, 0, -1, NaN, Infinity]) {
    expect(formatTrackDuration(durationSeconds)).toBeUndefined();
    expect(getCollectionDurationLabel([{ durationSeconds: 185 }, { durationSeconds }])).toBeUndefined();
  }
});

test('the track table shows a dash and accessible text for an unknown duration', () => {
  const markup = renderToStaticMarkup(createElement(MusicTrackTable, {
    tracks: [
      { id: 'known', title: 'Known length', durationSeconds: 185 },
      { id: 'unknown', title: 'Unknown length' },
    ],
    emptyTrackLabel: 'No tracks',
  }));

  expect(markup).toContain('>3:05</span>');
  expect(markup).toContain('<span aria-hidden="true">—</span>');
  expect(markup).toContain('<span class="sr-only">Unknown duration</span>');
  expect(markup).not.toContain('0:00');
});

test('empty collections have no duration', () => {
  expect(getCollectionDurationLabel([])).toBeUndefined();
});

test('complete collections round the sum to minutes before splitting hours and minutes', () => {
  expect(getCollectionDurationLabel([{ durationSeconds: 185 }, { durationSeconds: 245 }])).toBe('7m');
  expect(getCollectionDurationLabel([{ durationSeconds: 3599 }])).toBe('1h 0m');
  expect(getCollectionDurationLabel([{ durationSeconds: 3659 }])).toBe('1h 1m');
  expect(getCollectionDurationLabel([{ durationSeconds: 7199 }])).toBe('2h 0m');
});
