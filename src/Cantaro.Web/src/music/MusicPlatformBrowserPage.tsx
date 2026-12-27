import { useEffect, useMemo, useState } from 'react';
import { useNavigate } from '@tanstack/react-router';
import {
  MusicPlatformIcon,
  type PlatformPlaylist,
  type PlatformSong,
  type PlaylistSyncService,
} from '@cantaro/client-shared/music';
import { MusicCollectionDetailPage, type MusicCollectionSuggestion, type MusicCollectionTrack } from './MusicCollectionDetailPage';
import { MusicPageShell } from './MusicPageShell';
import { MusicPlatformHeader, MusicPlatformPlaylistGrid } from './MusicPlatformBrowser';
import { MusicPlatformDisconnectReview } from './MusicPlatformDisconnectReview';
import { platformName } from './musicPresentation';
import { usePlatformCovers } from './usePlatformCovers';
import { useMusicPlatformBrowser } from './useMusicPlatformBrowser';

type PlatformUnitConfig = {
  readonly itemUnit: string;
  readonly emptyTrackLabel: string;
  readonly preserveArtworkAspectRatio: boolean;
  readonly suggestionLimit: number;
};

const platformConfigById: Record<PlaylistSyncService, PlatformUnitConfig> = {
  youtube: {
    itemUnit: 'songs',
    emptyTrackLabel: 'This playlist has no items yet',
    preserveArtworkAspectRatio: false,
    suggestionLimit: 5,
  },
  spotify: {
    itemUnit: 'tracks',
    emptyTrackLabel: 'This Spotify playlist has no available tracks',
    preserveArtworkAspectRatio: true,
    suggestionLimit: 4,
  },
};

function mapPlatformSongToTrack(platformId: PlaylistSyncService, song: PlatformSong): MusicCollectionTrack {
  const track = {
    id: song.id,
    entryId: `${song.id}:${song.index}`,
    title: song.title,
    durationSeconds: song.durationSeconds,
    artworkUrl: song.thumbnailUrl,
    addedLabel: song.publishedAt,
    platformIds: [platformId],
  };
  if (platformId === 'youtube') {
    return { ...track, artist: song.artistName ?? 'YouTube' };
  }
  const { albumName, albumUrl } = song;
  const albums = albumName ? [albumName] : [];
  return {
    ...track,
    artist: song.artistName,
    albums,
    albumLinks: albumUrl ? albums.map((name) => ({ name, url: albumUrl })) : [],
    artworkExternalUrl: albumUrl ?? song.externalUrl,
    preserveArtworkAspectRatio: true,
    externalUrl: song.externalUrl,
  };
}

function getPlatformSuggestions(
  platformId: PlaylistSyncService,
  playlists: PlatformPlaylist[],
  selectedPlaylistId: string,
  cover: ReturnType<typeof usePlatformCovers>,
): MusicCollectionSuggestion[] {
  const config = platformConfigById[platformId];
  return playlists
    .filter((playlist) => playlist.id !== selectedPlaylistId)
    .slice(0, config.suggestionLimit)
    .map((playlist) => ({
      id: playlist.id,
      title: playlist.title,
      detail: `${playlist.itemCount.toLocaleString()} ${config.itemUnit}`,
      cover: cover(playlist),
      route: { type: 'platformPlaylist', platformId },
    }));
}

function SpotifyActionSlot({ externalUrl }: { externalUrl?: string }) {
  if (externalUrl) {
    return (
      <a
        href={externalUrl}
        target="_blank"
        rel="noopener noreferrer"
        className="inline-flex h-11 items-center gap-2 border border-border-strong bg-surface px-4 text-sm font-black text-content transition hover:bg-surface-hover hover:text-personal-accent-strong focus-visible:outline-2 focus-visible:outline-focus"
      >
        <MusicPlatformIcon platformId="spotify" className="h-8 w-8 text-[#1ed760]" />
        Open on Spotify
      </a>
    );
  }

  return (
    <a
      href="https://open.spotify.com/"
      target="_blank"
      rel="noopener noreferrer"
      className="inline-flex items-center gap-2 border border-border-strong bg-surface px-4 py-2 text-sm font-black text-content transition-colors hover:bg-surface-hover focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-focus"
      aria-label="Open Spotify"
    >
      <MusicPlatformIcon platformId="spotify" className="h-8 w-8 text-[#1ed760]" />
      Spotify
    </a>
  );
}

function formatPlatformPlaylistCount(itemCount: number, itemUnit: string, displayedCount: number): string {
  const total = `${itemCount.toLocaleString()} ${itemUnit}`;
  return displayedCount > 0 && displayedCount < itemCount
    ? `${displayedCount.toLocaleString()} of ${total} shown`
    : total;
}

function PlatformPlaylistDetail({
  platformId,
  playlist,
  songs,
  playlists,
  selectedPlaylist,
  isLoadingSongs,
}: {
  platformId: PlaylistSyncService;
  playlist: PlatformPlaylist;
  songs: PlatformSong[];
  playlists: PlatformPlaylist[];
  selectedPlaylist: PlatformPlaylist | null;
  isLoadingSongs: boolean;
}) {
  const name = platformName(platformId);
  const config = platformConfigById[platformId];
  const hasSelection = selectedPlaylist === playlist;
  const isLoadingTracks = !hasSelection || isLoadingSongs;
  const tracks = useMemo(() => hasSelection ? songs.map((song) => mapPlatformSongToTrack(platformId, song)) : [], [hasSelection, platformId, songs]);
  const cover = usePlatformCovers(platformId);
  const suggestions = useMemo(
    () => getPlatformSuggestions(platformId, playlists, playlist.id, cover),
    [platformId, playlist.id, playlists, cover],
  );

  return (
    <MusicCollectionDetailPage
      title={playlist.title}
      description={playlist.description?.trim() === 'null' ? undefined : playlist.description}
      cover={cover(playlist, tracks)}
      artworkExternalUrl={playlist.externalUrl}
      preserveArtworkAspectRatio={config.preserveArtworkAspectRatio}
      backTo="/music/platforms/$platformId"
      backParams={{ platformId }}
      backLabel={`Back to ${name} playlists`}
      ownerLabel={playlist.ownerName ?? name}
      songsLabel={formatPlatformPlaylistCount(playlist.itemCount, config.itemUnit, isLoadingTracks ? 0 : tracks.length)}
      tracks={tracks}
      isLoadingTracks={isLoadingTracks}
      emptyTrackLabel={config.emptyTrackLabel}
      suggestions={suggestions}
      actionSlot={platformId === 'spotify' ? <SpotifyActionSlot externalUrl={playlist.externalUrl} /> : undefined}
    />
  );
}

function PlatformPlaylistMissingState({
  platformId,
  playlistId,
  onBack,
  onRefresh,
}: {
  platformId: PlaylistSyncService;
  playlistId: string;
  onBack: () => void;
  onRefresh: () => void;
}) {
  const name = platformName(platformId);
  return (
    <section className="border-y border-danger-border bg-danger-surface p-6 text-danger-content">
      <p className="text-xs font-black tracking-[0.2em] uppercase">Playlist not found</p>
      <h2 className="mt-2 text-2xl font-black">This {name} playlist is not available</h2>
      <p className="mt-2 text-sm font-semibold">
        Cantaro could not find playlist <span className="font-black">{playlistId}</span> in the connected account.
      </p>
      <div className="mt-5 flex flex-wrap gap-2">
        <button type="button" className="min-h-11 bg-danger-action px-5 text-sm font-black text-danger-action-content transition hover:bg-danger-action-hover" onClick={onBack}>
          All playlists
        </button>
        <button type="button" className="min-h-11 border border-danger-border bg-surface px-5 text-sm font-black text-danger-content transition hover:bg-surface-hover" onClick={onRefresh}>
          Refresh playlists
        </button>
      </div>
    </section>
  );
}

function useSyncPlatformPlaylistRoute({
  isConnected,
  isLoading,
  routePlaylist,
  selectedPlaylist,
  selectPlaylist,
  clearSelection,
}: {
  isConnected: boolean;
  isLoading: boolean;
  routePlaylist: PlatformPlaylist | null;
  selectedPlaylist: PlatformPlaylist | null;
  selectPlaylist: (playlist: PlatformPlaylist) => Promise<void>;
  clearSelection: () => void;
}) {
  useEffect(() => {
    if (!isConnected || isLoading || routePlaylist === selectedPlaylist) return;
    if (routePlaylist) {
      void selectPlaylist(routePlaylist);
    } else {
      clearSelection();
    }
  }, [clearSelection, isConnected, isLoading, routePlaylist, selectPlaylist, selectedPlaylist]);
}

function PlatformBrowserBody({
  platformId,
  browser,
  canBrowse,
  playlistId,
  routePlaylist,
  onBackToPlaylists,
  onRefresh,
  onSelectPlaylist,
}: {
  platformId: PlaylistSyncService;
  browser: ReturnType<typeof useMusicPlatformBrowser>;
  canBrowse: boolean;
  playlistId: string | null;
  routePlaylist: PlatformPlaylist | null;
  onBackToPlaylists: () => void;
  onRefresh: () => void;
  onSelectPlaylist: (playlist: PlatformPlaylist) => void;
}) {
  if (browser.isLoading) {
    return (
      <section className="border-y border-border-subtle py-6 text-sm font-semibold text-content-muted">
        Loading {platformName(platformId)} playlists…
      </section>
    );
  }

  if (!canBrowse) {
    return null;
  }

  if (routePlaylist) {
    return (
      <PlatformPlaylistDetail
        key={routePlaylist.id}
        platformId={platformId}
        playlist={routePlaylist}
        songs={browser.songs}
        playlists={browser.playlists}
        selectedPlaylist={browser.selectedPlaylist}
        isLoadingSongs={browser.isLoadingSongs}
      />
    );
  }

  if (playlistId) {
    return (
      <PlatformPlaylistMissingState
        platformId={platformId}
        playlistId={playlistId}
        onBack={onBackToPlaylists}
        onRefresh={onRefresh}
      />
    );
  }

  return <MusicPlatformPlaylistGrid platformId={platformId} playlists={browser.playlists} onSelect={onSelectPlaylist} />;
}

function PlatformConnectionControls({ platformId, browser, isConnected, showHeader }: {
  platformId: PlaylistSyncService;
  browser: ReturnType<typeof useMusicPlatformBrowser>;
  isConnected: boolean;
  showHeader: boolean;
}) {
  const navigate = useNavigate();
  const [disconnectOpen, setDisconnectOpen] = useState(false);
  const visibleError = browser.needsReconnect ? null : browser.error;

  return (
    <>
      {showHeader && (
        <MusicPlatformHeader
          platformId={platformId}
          isLoading={browser.isLoading}
          accountName={browser.status?.displayName}
          isConnected={isConnected}
          needsReconnect={browser.needsReconnect}
          onConnect={() => void browser.connect()}
          onRefresh={() => void browser.refresh()}
          onDisconnect={() => setDisconnectOpen(true)}
        />
      )}
      <MusicPlatformDisconnectReview
        service={platformId}
        open={disconnectOpen}
        onClose={() => setDisconnectOpen(false)}
        onDisconnected={() => {
          setDisconnectOpen(false);
          void navigate({ to: '/music/platforms' });
        }}
      />
      {visibleError && (
        <section role="alert" className="border-y border-danger-border bg-danger-surface p-4 text-sm font-semibold text-danger-content">
          {visibleError}
        </section>
      )}
    </>
  );
}

export function MusicPlatformBrowserPage({
  platformId,
  playlistId = null,
}: {
  platformId: PlaylistSyncService;
  playlistId?: string | null;
}) {
  const navigate = useNavigate();
  const browser = useMusicPlatformBrowser(platformId);
  const isConnected = Boolean(browser.status?.isConnected);
  const routePlaylist = browser.playlists.find((playlist) => playlist.id === playlistId) ?? null;
  const canBrowse = isConnected && !browser.needsReconnect && !browser.error;

  useSyncPlatformPlaylistRoute({
    isConnected,
    isLoading: browser.isLoading,
    routePlaylist,
    selectedPlaylist: browser.selectedPlaylist,
    selectPlaylist: browser.selectPlaylist,
    clearSelection: browser.clearSelection,
  });

  const handleSelectPlaylist = (playlist: PlatformPlaylist) => {
    void navigate({
      to: '/music/platforms/$platformId/playlists/$playlistId',
      params: { platformId, playlistId: playlist.id },
    });
  };

  const handleBackToPlaylists = () => {
    void navigate({ to: '/music/platforms/$platformId', params: { platformId } });
  };

  return (
    <MusicPageShell>
      <div className="space-y-6">
        <PlatformConnectionControls
          platformId={platformId}
          browser={browser}
          isConnected={isConnected}
          showHeader={!playlistId || !canBrowse}
        />

        <PlatformBrowserBody
          platformId={platformId}
          browser={browser}
          canBrowse={canBrowse}
          playlistId={playlistId}
          routePlaylist={routePlaylist}
          onBackToPlaylists={handleBackToPlaylists}
          onRefresh={() => void browser.refresh()}
          onSelectPlaylist={handleSelectPlaylist}
        />
      </div>
    </MusicPageShell>
  );
}
