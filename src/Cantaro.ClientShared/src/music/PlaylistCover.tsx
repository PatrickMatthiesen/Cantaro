import { useCallback, useEffect, useState } from 'react';
import { MusicUiIcon } from './platforms/icons';
import { isYouTubeThumbnailPlaceholder } from './songArtwork';
import { selectCover, type PlaylistCoverSources } from './playlistCovers';

type LoadCustom = (path: string, signal: AbortSignal) => Promise<Blob>;

function CustomImage({ path, load, onError, className }: {
  path: string; load: LoadCustom; onError: () => void; className: string;
}) {
  const [src, setSrc] = useState<string>();
  useEffect(() => {
    const controller = new AbortController();
    let url: string | undefined;
    void load(path, controller.signal).then(blob => {
      if (controller.signal.aborted) return;
      url = URL.createObjectURL(blob);
      setSrc(url);
    }).catch(() => {
      if (!controller.signal.aborted) onError();
    });
    return () => {
      controller.abort();
      if (url) URL.revokeObjectURL(url);
    };
  }, [path, load, onError]);
  return src ? <img src={src} alt="" className={className} onError={onError} /> : null;
}

export function PlaylistCover({ cover, className, contain, loadCustom }: {
  cover: PlaylistCoverSources; className: string; contain?: boolean; loadCustom?: LoadCustom;
}) {
  const [failed, setFailed] = useState<Set<string>>(() => new Set());
  const custom = cover.custom;
  const rejectCustom = useCallback(() => {
    if (custom) setFailed(previous => new Set(previous).add(custom));
  }, [custom]);
  const urls = selectCover(cover, failed);
  const columns = urls.length > 1 ? 'grid-cols-2' : 'grid-cols-1';
  const rows = urls.length > 2 ? 'grid-rows-2' : 'grid-rows-1';

  return (
    <span aria-hidden className={`grid shrink-0 overflow-hidden bg-surface-subtle ${columns} ${rows} ${className}`}>
      {urls.length === 0 && <MusicUiIcon name="music" className="m-auto size-1/2 text-content-subtle" />}
      {urls.map((url, index) => {
        const reject = () => setFailed(previous => new Set(previous).add(url));
        const imageClass = `size-full min-h-0 min-w-0 ${contain ? 'object-contain' : 'object-cover'} ${urls.length === 3 && !index ? 'row-span-2' : ''}`;
        if (url === cover.custom && loadCustom) {
          return <CustomImage key={url} path={url} load={loadCustom} className={imageClass} onError={rejectCustom} />;
        }
        return (
          <img
            key={url}
            src={url}
            alt=""
            loading="lazy"
            referrerPolicy="no-referrer"
            className={imageClass}
            onError={reject}
            onLoad={({ currentTarget }) => {
              if (isYouTubeThumbnailPlaceholder(url, currentTarget.naturalWidth, currentTarget.naturalHeight)) reject();
            }}
          />
        );
      })}
    </span>
  );
}
