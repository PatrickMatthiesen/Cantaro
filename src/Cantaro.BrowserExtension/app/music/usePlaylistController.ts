import { usePlaylistCovers, type MusicLibraryResponse, type MusicLibrarySong } from '@cantaro/client-shared/music';
import { useState } from 'react';
import { addSongToPlaylist, removePlaylistEntry } from './musicService';

type Playlist = MusicLibraryResponse['playlists'][number];
export type PlaylistMembership = MusicLibrarySong['playlists'][number];

export function usePlaylistController(
  song: MusicLibrarySong,
  playlists: MusicLibraryResponse['playlists'],
  refreshLibrary: () => Promise<void>,
  librarySongs: MusicLibrarySong[],
) {
  const cover = usePlaylistCovers(librarySongs);
  const memberships = song.playlists;
  const [busy, setBusy] = useState<string | null>(null);
  const [showPicker, setShowPicker] = useState(false);
  const [confirmingRemoval, setConfirmingRemoval] = useState<string | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const trackId = song.id.startsWith('track:') ? song.id.slice(6) : null;
  const availablePlaylists = playlists.filter((playlist) => playlist.allowDuplicateTracks
    || !memberships.some((membership) => membership.playlistId === playlist.id));

  const refreshAfterEdit = async (success: string) => {
    const refreshed = await refreshLibrary().then(() => true, () => false);
    setMessage(refreshed ? success : `${success} Could not refresh the library.`);
  };

  const addToPlaylist = async (playlist: Playlist) => {
    if (!trackId) return;
    setBusy(playlist.id);
    setMessage(null);
    try {
      await addSongToPlaylist(trackId, playlist.id);
      await refreshAfterEdit(`Added to ${playlist.name}.`);
      setShowPicker(false);
    } catch (error) {
      setMessage(error instanceof Error ? error.message : 'Could not add song.');
    } finally {
      setBusy(null);
    }
  };

  const removeFromPlaylist = async (membership: PlaylistMembership) => {
    setBusy(membership.entryId);
    setMessage(null);
    try {
      await removePlaylistEntry(membership.playlistId, membership.entryId);
      await refreshAfterEdit(`Removed from ${membership.playlistName}.`);
      setConfirmingRemoval(null);
    } catch (error) {
      setMessage(error instanceof Error ? error.message : 'Could not remove song.');
    } finally {
      setBusy(null);
    }
  };

  return {
    cover,
    playlists,
    memberships,
    busy,
    showPicker,
    setShowPicker,
    confirmingRemoval,
    setConfirmingRemoval,
    message,
    trackId,
    availablePlaylists,
    addToPlaylist,
    removeFromPlaylist,
  };
}

export type PlaylistController = ReturnType<typeof usePlaylistController>;
