import { useEffect, useState } from 'react';
import { maxPlaylistSyncTimerDelay } from './playlistSyncProgress';

export function usePlaylistRetryClock(retryAt: number | null) {
  const [now, setNow] = useState(Date.now);
  useEffect(() => {
    let timer: number | undefined;
    function tick() {
      const current = Date.now();
      setNow(current);
      if (retryAt !== null && retryAt > current) timer = window.setTimeout(tick, Math.min(retryAt - current, maxPlaylistSyncTimerDelay));
    }
    tick();
    return () => window.clearTimeout(timer);
  }, [retryAt]);
  return now;
}
