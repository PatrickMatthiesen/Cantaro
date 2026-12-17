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
        var userId = await GetCurrentUserIdAsync();
        return Ok(await _musicLibraryQueryService.GetLibraryAsync(userId, cancellationToken));
    }

    [HttpGet("songs/{trackId:guid}")]
    public async Task<ActionResult<MusicLibrarySongDto>> GetSong(Guid trackId, CancellationToken cancellationToken)
    {
        var song = await _musicLibraryQueryService.GetCanonicalSongAsync(trackId, await GetCurrentUserIdAsync(), cancellationToken);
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
            return await edit(await GetCurrentUserIdAsync()) ? NoContent() : NotFound();
        }
        catch (PlatformApiException exception) when (exception.Code == "sync_in_progress")
        {
            return Conflict(new { exception.Code, exception.Message });
        }
    }

    private async Task<int> GetCurrentUserIdAsync()
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null)
        {
            throw new UnauthorizedAccessException("User not authenticated");
        }

        return user.Id;
    }
}
