import { useMemo } from 'react';
import { usePlaylistCovers, type MusicLibraryPlaylist, type MusicLibraryResponse, type MusicLibrarySong } from '@cantaro/client-shared/music';
import { MusicCollectionDetailPage, type MusicCollectionSuggestion, type MusicCollectionTrack } from './MusicCollectionDetailPage';
import { MusicEmptyPanel } from './MusicEmptyPanel';
import { MusicPageShell } from './MusicPageShell';
import { songArtist, songArtwork, visiblePlatformIds } from './musicPresentation';
import { MusicPlaylistOutboundSync } from './MusicPlaylistOutboundSync';
import { PlaylistCoverEditor } from './PlaylistCoverEditor';
import { MusicPlaylistRename } from './MusicPlaylistRename';
import { usePlaylistSyncDetails } from './usePlaylistSyncDetails';
import { useLibraryPlayback } from './playback/useLibraryPlayback';

function getPlaylistSongs(library: MusicLibraryResponse, playlistId: string) {
  return library.songs
    .flatMap((song) => song.playlists
      .filter((entry) => entry.playlistId === playlistId)
      .map((entry) => ({ song, position: entry.position, entryId: entry.entryId })))
    .sort((left, right) => left.position - right.position);
}

function mapSongToCollectionTrack(song: MusicLibrarySong, entryId: string): MusicCollectionTrack {
  return {
    id: song.id,
    entryId,
    detailSongId: song.id,
    title: song.title,
    artist: songArtist(song),
    albums: song.albums,
    ...songArtwork(song),
    durationSeconds: song.durationSeconds,
    addedLabel: song.playlists[0]?.playlistName,
    platformIds: visiblePlatformIds(song),
  };
}

function getSuggestions(library: MusicLibraryResponse, currentPlaylistId: string, cover: ReturnType<typeof usePlaylistCovers>): MusicCollectionSuggestion[] {
  return library.playlists
    .filter((playlist) => playlist.id !== currentPlaylistId)
    .slice(0, 5)
    .map((playlist) => ({
      id: playlist.id,
      title: playlist.name,
      detail: `${playlist.entryCount.toLocaleString()} songs`,
      cover: cover(playlist),
      route: { type: 'libraryPlaylist' },
    }));
}

function PlaylistRenameAction({ playlist, sync }: { playlist: MusicLibraryPlaylist; sync: ReturnType<typeof usePlaylistSyncDetails> }) {
  const busy = !sync.details || sync.busy !== null;
  return <MusicPlaylistRename playlistId={playlist.id} currentName={sync.details?.name ?? playlist.name} busy={busy} onAction={sync.perform} />;
}

export function MusicPlaylistDetailPage({
  library,
  playlistId,
}: {
  library: MusicLibraryResponse;
  playlistId: string;
}) {
  const playlist = useMemo(
    () => library.playlists.find((item) => item.id === playlistId),
    [library.playlists, playlistId],
  );
  if (!playlist) {
    return (
      <MusicPageShell library={library}>
        <MusicEmptyPanel title="Playlist not found" detail="Cantaro could not find this playlist in your synced music library." />
      </MusicPageShell>
    );
  }

  return <PlaylistDetail key={playlistId} library={library} playlist={playlist} />;
}

function PlaylistDetail({ library, playlist }: { library: MusicLibraryResponse; playlist: MusicLibraryPlaylist }) {
  const playlistId = playlist.id;
  const sync = usePlaylistSyncDetails(playlistId);
  const { queueProps, trackActions, playCollection } = useLibraryPlayback(library.songs);
  const playlistSongEntries = useMemo(
    () => getPlaylistSongs(library, playlistId),
    [library, playlistId],
  );
  const baseTracks = useMemo(
    () => playlistSongEntries.map(({ song, entryId }) => mapSongToCollectionTrack(song, entryId)),
    [playlistSongEntries],
  );
  const orderedSongs = useMemo(
    () => playlistSongEntries.map(({ song }) => song),
    [playlistSongEntries],
  );
  const cover = usePlaylistCovers(library.songs);
  const suggestions = useMemo(
    () => getSuggestions(library, playlistId, cover),
    [library, playlistId, cover],
  );

  return (
    <MusicPageShell library={library}>
      <MusicCollectionDetailPage
        title={playlist.name}
        description={playlist.description}
        cover={cover(playlist)}
        backTo="/music/playlists"
        backLabel="Back to playlists"
        songsLabel={`${playlist.entryCount.toLocaleString()} songs`}
        tracks={baseTracks}
        {...queueProps}
        {...trackActions}
        onPlayAll={() => playCollection(orderedSongs)}
        emptyTrackLabel="This playlist has no songs yet"
        actionSlot={<>
          <PlaylistRenameAction playlist={playlist} sync={sync} />
          <PlaylistCoverEditor playlist={playlist} />
        </>}
        afterHeroSlot={<MusicPlaylistOutboundSync state={sync} />}
        suggestions={suggestions}
      />
    </MusicPageShell>
  );
}
