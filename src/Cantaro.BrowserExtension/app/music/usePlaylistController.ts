import type { MusicLibraryResponse, MusicLibrarySong } from '@cantaro/client-shared/music';
import { useState } from 'react';
import { addSongToPlaylist, loadCanonicalSong, removeSongFromPlaylist } from './musicService';
import type { UpdateLibrarySong } from './useMusicLibraryState';

type Playlist = MusicLibraryResponse['playlists'][number];
export type PlaylistMembership = MusicLibrarySong['playlists'][number];

export function usePlaylistController(
  song: MusicLibrarySong,
  playlists: MusicLibraryResponse['playlists'],
  updateSong: UpdateLibrarySong,
) {
  const memberships = song.playlists;
  const [busy, setBusy] = useState<string | null>(null);
  const [showPicker, setShowPicker] = useState(false);
  const [confirmingRemoval, setConfirmingRemoval] = useState<string | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const trackId = song.id.startsWith('track:') ? song.id.slice(6) : null;
  const availablePlaylists = playlists.filter((playlist) => playlist.allowDuplicateTracks
    || !memberships.some((membership) => membership.playlistId === playlist.id));

  const addToPlaylist = async (playlist: Playlist) => {
    if (!trackId) return;
    setBusy(playlist.id);
    setMessage(null);
    try {
      await addSongToPlaylist(trackId, playlist.id);
      const refreshedSong = await loadCanonicalSong(trackId).catch(() => null);
      if (refreshedSong) updateSong(song.id, () => refreshedSong);
      setMessage(refreshedSong ? `Added to ${playlist.name}.` : `Added to ${playlist.name}. Reopen this song to refresh its playlists.`);
      setShowPicker(false);
    } catch (error) {
      setMessage(error instanceof Error ? error.message : 'Could not add song.');
    } finally {
      setBusy(null);
    }
  };

  const removeFromPlaylist = async (membership: PlaylistMembership) => {
    if (!trackId) return;
    setBusy(membership.entryId);
    setMessage(null);
    try {
      await removeSongFromPlaylist(trackId, membership.playlistId, membership.entryId);
      updateSong(song.id, current => ({
        ...current,
        playlists: current.playlists.filter(item => item.entryId !== membership.entryId),
      }));
      setMessage(`Removed from ${membership.playlistName}.`);
      setConfirmingRemoval(null);
    } catch (error) {
      setMessage(error instanceof Error ? error.message : 'Could not remove song.');
    } finally {
      setBusy(null);
    }
  };

  return {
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
