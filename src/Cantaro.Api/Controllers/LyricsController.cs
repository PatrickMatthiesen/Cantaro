using Cantaro.Api.Models;
using Cantaro.Api.Services.Lyrics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace Cantaro.Api.Controllers;

[ApiController]
[Route("api/music/tracks")]
[Authorize]
public sealed class LyricsController(LyricsService lyricsService, UserManager<User> userManager) : ControllerBase
{
    [HttpGet("{songId}/lyrics")]
    public async Task<ActionResult<LyricsResult>> GetLyrics(string songId, CancellationToken cancellationToken)
    {
        if (!int.TryParse(userManager.GetUserId(User), out var userId))
        {
            return Unauthorized();
        }

        var result = await lyricsService.GetLyricsAsync(userId, songId, cancellationToken);
        return result is null ? NotFound() : Ok(result);
    }
}
