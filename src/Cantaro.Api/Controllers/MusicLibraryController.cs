using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace Cantaro.Api.Controllers;

[ApiController]
[Route("api/music/library")]
[Authorize]
public class MusicLibraryController(
    MusicLibraryQueryService musicLibraryQueryService,
    UserManager<User> userManager) : ControllerBase
{
    private readonly MusicLibraryQueryService _musicLibraryQueryService = musicLibraryQueryService;
    private readonly UserManager<User> _userManager = userManager;

    [HttpGet]
    public async Task<ActionResult<MusicLibraryResponse>> GetLibrary(CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();
        return Ok(await _musicLibraryQueryService.GetLibraryAsync(userId, cancellationToken));
    }

    [HttpGet("lookup")]
    public async Task<ActionResult<MusicLibrarySongDto>> LookupSong(
        [FromQuery] string? source,
        [FromQuery] string? externalId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(externalId))
        {
            return BadRequest(new { error = "Both source and externalId query parameters are required." });
        }

        var song = await _musicLibraryQueryService.LookupSongAsync(
            GetCurrentUserId(),
            source,
            externalId,
            cancellationToken);
        return song is null ? NotFound() : Ok(song);
    }

    [HttpGet("artists/{artistId:guid}")]
    public async Task<ActionResult<MusicLibraryArtistDto>> GetArtist(Guid artistId, CancellationToken cancellationToken)
    {
        var artist = await _musicLibraryQueryService.GetArtistAsync(artistId, GetCurrentUserId(), cancellationToken);
        return artist is null ? NotFound() : Ok(artist);
    }

    [HttpGet("songs")]
    public async Task<ActionResult<List<MusicLibrarySongDto>>> GetSongsByArtist(
        [FromQuery] Guid artistId, CancellationToken cancellationToken)
    {
        var artist = await _musicLibraryQueryService.GetArtistAsync(artistId, GetCurrentUserId(), cancellationToken);
        return artist is null ? NotFound() : Ok(artist.Songs.Where(song => song.Playlists.Count > 0).ToList());
    }

    [HttpGet("songs/{trackId:guid}")]
    public async Task<ActionResult<MusicLibrarySongDto>> GetSong(Guid trackId, CancellationToken cancellationToken)
    {
        var song = await _musicLibraryQueryService.GetCanonicalSongAsync(trackId, GetCurrentUserId(), cancellationToken);
        return song is null ? NotFound() : Ok(song);
    }

    [HttpPost("playlists/{playlistId:guid}/songs/{trackId:guid}")]
    public async Task<ActionResult> AddSong(Guid playlistId, Guid trackId, CancellationToken cancellationToken)
        => await EditPlaylistAsync(userId => _musicLibraryQueryService.AddCanonicalSongToPlaylistAsync(
            trackId, playlistId, userId, cancellationToken));

    [HttpDelete("playlists/{playlistId:guid}/songs/{trackId:guid}")]
    public async Task<ActionResult> RemoveSong(Guid playlistId, Guid trackId,
        CancellationToken cancellationToken, [FromQuery] Guid? entryId = null)
        => await EditPlaylistAsync(userId => _musicLibraryQueryService.RemoveCanonicalSongFromPlaylistAsync(
            trackId, playlistId, userId, cancellationToken, entryId));

    [HttpDelete("playlists/{playlistId:guid}/entries/{entryId:guid}")]
    public async Task<ActionResult> RemoveEntry(Guid playlistId, Guid entryId, CancellationToken cancellationToken)
        => await EditPlaylistAsync(userId => _musicLibraryQueryService.RemoveEntryFromPlaylistAsync(
            entryId, playlistId, userId, cancellationToken));

    private async Task<ActionResult> EditPlaylistAsync(Func<int, Task<bool>> edit)
    {
        try
        {
            return await edit(GetCurrentUserId()) ? NoContent() : NotFound();
        }
        catch (PlatformApiException exception) when (exception.Code == "sync_in_progress")
        {
            return Conflict(new { exception.Code, exception.Message });
        }
    }

    private int GetCurrentUserId()
    {
        var value = _userManager.GetUserId(User);
        if (!int.TryParse(value, out var userId))
        {
            throw new UnauthorizedAccessException("User not authenticated");
        }

        return userId;
    }
}
