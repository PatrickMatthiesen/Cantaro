import { describe, expect, test } from 'bun:test';
import { canQueuePlaylistLinkSync, isPlaylistProviderCooldown, playlistLinkIssueGuidance, playlistLinkMatchResult, playlistLinkResultLabel, playlistLinkSyncActivity, playlistLinkSyncButton } from '../src/music/playlistLinkResultLabel';

describe('playlist link result label', () => {
  const active = (lastSyncStatus: string | null, service: 'youtube' | 'spotify' = 'youtube') => ({ service, state: 'active', lastSyncStatus, nextAttemptAt: null });

  test('shows the latest sync result for active links', () => {
    expect(playlistLinkResultLabel(active('success'))).toBe('Synced');
    expect(playlistLinkResultLabel(active('pending'))).toBe('Sync queued');
    expect(playlistLinkResultLabel(active('error'))).toBe('Sync failed');
    expect(playlistLinkResultLabel(active('rate_limited'))).toBe('Waiting for YouTube');
    expect(playlistLinkResultLabel(active('quota_limited', 'spotify'))).toBe('Spotify quota reached');
    expect(isPlaylistProviderCooldown('quota_limited')).toBe(true);
  });

  test('distinguishes queued work from active syncing and provider waits', () => {
    expect(playlistLinkSyncActivity(active('pending'))).toBe('queued');
    expect(playlistLinkSyncActivity(active('running'))).toBe('syncing');
    expect(playlistLinkResultLabel(active('running'))).toBe('Syncing');
    for (const status of ['rate_limited', 'quota_limited', 'success', 'error', null]) {
      expect(playlistLinkSyncActivity(active(status))).toBe('idle');
    }
    expect(playlistLinkSyncActivity({ ...active('running'), reconnectRequired: true })).toBe('idle');
    expect(playlistLinkSyncActivity({ ...active('running'), state: 'paused' })).toBe('idle');
  });

  test('only YouTube waits for playlist creation to become visible', () => {
    const issueCode = 'awaiting_playlist';
    expect(playlistLinkResultLabel({ ...active('pending'), issueCode })).toBe('Waiting for YouTube');
    expect(playlistLinkResultLabel({ ...active('pending', 'spotify'), issueCode })).toBe('Sync queued');
  });

  test('uses the first sync fallback only when the active link has no result', () => {
    expect(playlistLinkResultLabel(active(null))).toBe('Pending first sync');
    expect(playlistLinkResultLabel({ ...active('success'), state: 'creating' })).toBe('Creating playlist');
    expect(playlistLinkResultLabel({ ...active('rate_limited'), state: 'creation_failed' })).toBe('Waiting for YouTube');
    expect(playlistLinkResultLabel({ ...active('quota_limited', 'spotify'), state: 'creation_failed' })).toBe('Spotify quota reached');
  });

  test('keeps the sync button animated after queuing completes, but stops during cooldown', () => {
    expect(playlistLinkSyncButton(active('success'), true)).toEqual({ label: 'Queuing...', spinning: true });
    expect(playlistLinkSyncButton(active('pending'), false)).toEqual({ label: 'Queued', spinning: false });
    expect(playlistLinkSyncButton(active('running'), false)).toEqual({ label: 'Syncing', spinning: true });
    for (const status of ['rate_limited', 'quota_limited', 'success', 'error']) {
      expect(playlistLinkSyncButton(active(status), false)).toEqual({ label: status === 'error' ? 'Retry sync' : 'Sync now', spinning: false });
    }
  });

  test('allows row and match review queueing once the retry is due', () => {
    const nextAttemptAt = '2026-12-28T18:00:00Z';
    const due = Date.parse(nextAttemptAt);
    for (const status of ['error', 'rate_limited', 'quota_limited']) {
      const link = { ...active(status), nextAttemptAt };
      expect(canQueuePlaylistLinkSync(link, due - 1)).toBe(false);
      expect(canQueuePlaylistLinkSync(link, due)).toBe(true);
    }
    expect(canQueuePlaylistLinkSync(active('pending'), due)).toBe(false);
    expect(canQueuePlaylistLinkSync({ ...active('error'), reconnectRequired: true }, due)).toBe(false);
  });

  test('uses recognized issue guidance when there is no scheduled retry', () => {
    const link = { ...active('error'), lastError: 'Set the YouTube playlist order to Manual, then retry synchronization.' };
    expect(playlistLinkIssueGuidance({ ...link, issueCode: 'sync_failed' })).toBe(link.lastError);
    expect(playlistLinkResultLabel({ ...link, issueCode: 'playlist_changed' })).toBe('Playlist changed during sync');
    const uncertain = { ...link, issueCode: 'write_uncertain', lastError: null };
    expect(playlistLinkIssueGuidance(uncertain)).toBe('Check the playlist on the platform before retrying.');
    expect(playlistLinkIssueGuidance({ ...uncertain, lastError: 'Check the linked playlist, then retry sync to verify it.' })).toContain('retry sync');
    expect(playlistLinkIssueGuidance({ ...link, issueCode: 'future_issue' })).toBeNull();
  });

  test('labels order choices as on hold only for blocked Spotify order conflicts', () => {
    for (const issueCode of ['unavailable_items', 'verification_pending']) {
      expect(playlistLinkResultLabel({ ...active('order_conflict', 'spotify'), issueCode })).toBe('Order choices on hold');
      expect(playlistLinkResultLabel({ ...active('order_conflict'), issueCode })).toBe('Order needs review');
    }
    for (const issueCode of ['recording_conflict', 'linked_recording_conflict', 'repeated_items']) {
      expect(playlistLinkResultLabel({ ...active('order_conflict', 'spotify'), issueCode })).toBe('Order needs review');
    }
  });

  test('keeps saved match review available without counting deferred or stale matches', () => {
    const partial = { ...active('partial', 'spotify'), unresolvedCount: 7 };
    expect(playlistLinkMatchResult(partial)).toBe('count');
    for (const issueCode of ['linked_write_uncertain', 'verification_pending']) {
      expect(playlistLinkMatchResult({ ...partial, issueCode })).toBe('review');
    }
    expect(playlistLinkMatchResult({ ...partial, state: 'paused' })).toBeNull();
    expect(playlistLinkMatchResult({ ...partial, reconnectRequired: true })).toBeNull();
  });
});
