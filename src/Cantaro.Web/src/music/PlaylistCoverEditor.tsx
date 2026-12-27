import { musicLibraryApi, type MusicLibraryPlaylist } from '@cantaro/client-shared/music';
import { useRef, useState } from 'react';
import { useMusicLibraryContext } from './MusicLibraryStateContext';

export function PlaylistCoverEditor({ playlist }: { playlist: MusicLibraryPlaylist }) {
  const { reload } = useMusicLibraryContext();
  const input = useRef<HTMLInputElement>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();
  const label = playlist.services.some(service => service.artworkUrl) ? 'fallback cover' : 'custom cover';

  async function update(image: File | null) {
    setError(undefined);
    if (image && image.size > 1024 * 1024) {
      setError('Choose an image up to 1 MiB.');
      return;
    }
    setBusy(true);
    try {
      await musicLibraryApi.updatePlaylistArtwork(playlist.id, image);
      await reload();
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Could not update the playlist cover.');
    } finally {
      setBusy(false);
    }
  }

  return <>
    <input
      hidden
      ref={input}
      type="file"
      accept="image/png,image/jpeg,image/webp"
      onChange={event => {
        const image = event.target.files?.[0];
        event.target.value = '';
        if (image) void update(image);
      }}
    />
    <button type="button" className="min-h-11 px-2 text-sm font-bold text-personal-accent-strong hover:underline" disabled={busy} onClick={() => input.current?.click()}>
      {playlist.customArtworkVersion ? 'Replace' : 'Choose'} {label}
    </button>
    {playlist.customArtworkVersion && (
      <button type="button" className="min-h-11 px-2 text-sm font-bold text-danger-content hover:underline" disabled={busy} onClick={() => void update(null)}>
        Remove {label}
      </button>
    )}
    {error && <span role="alert" className="text-sm text-danger-content">{error}</span>}
  </>;
}
