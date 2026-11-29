import { useEffect, useRef, useState } from 'react';
import { requestYouTubeLyrics, youtubeVideoId } from '../../features/music/youtube/youtubeLyrics';
import type { LyricsResult } from '@cantaro/client-shared/music';

export type CurrentYouTubeState =
  | { kind: 'disabled' }
  | { kind: 'checking' }
  | { kind: 'unsupported' }
  | { kind: 'loading'; videoId: string }
  | { kind: 'unmatched'; videoId: string }
  | { kind: 'song'; videoId: string; song: { id: string; title: string; artist?: string };
      lyrics: LyricsResult | null }
  | { kind: 'error'; message: string };

const initialState: CurrentYouTubeState = { kind: 'checking' };

function lookupFailure(error: unknown): CurrentYouTubeState {
  return { kind: 'error', message: error instanceof Error
    ? error.message : 'Cantaro could not load the current song.' };
}

async function loadVideo(videoId: string): Promise<CurrentYouTubeState> {
  try {
    const result = await requestYouTubeLyrics(videoId);
    return result.song
      ? { kind: 'song', videoId, song: result.song, lyrics: result.lyrics }
      : { kind: 'unmatched', videoId };
  } catch (error) {
    return lookupFailure(error);
  }
}

export function useYouTubeLyrics(musicLyricsAllowed: boolean): CurrentYouTubeState {
  const [state, setState] = useState<CurrentYouTubeState>(initialState);
  const requestRevision = useRef(0);

  useEffect(() => {
    if (!musicLyricsAllowed) return;

    let active = true;
    let activeTabId: number | undefined;
    const isCurrent = (revision: number) => active && revision === requestRevision.current;

    const refresh = async () => {
      const revision = ++requestRevision.current;
      setState({ kind: 'checking' });
      try {
        const [tab] = await browser.tabs.query({ active: true, currentWindow: true });
        if (!isCurrent(revision)) return;
        activeTabId = tab?.id;
        const videoId = tab?.url ? youtubeVideoId(tab.url) : null;
        if (!videoId) {
          setState({ kind: 'unsupported' });
          return;
        }
        setState({ kind: 'loading', videoId });
        const result = await loadVideo(videoId);
        if (isCurrent(revision)) setState(result);
      } catch (error) {
        if (isCurrent(revision)) setState(lookupFailure(error));
      }
    };

    const handleActivated = () => {
      activeTabId = undefined;
      void refresh();
    };
    const handleUpdated = (tabId: number, change: { status?: string; url?: string }) => {
      if (activeTabId !== tabId || (change.status !== 'complete' && !change.url)) return;
      void refresh();
    };

    browser.tabs.onActivated.addListener(handleActivated);
    browser.tabs.onUpdated.addListener(handleUpdated);
    void refresh();

    return () => {
      active = false;
      requestRevision.current++;
      browser.tabs.onActivated.removeListener(handleActivated);
      browser.tabs.onUpdated.removeListener(handleUpdated);
    };
  }, [musicLyricsAllowed]);

  return musicLyricsAllowed ? state : { kind: 'disabled' };
}
