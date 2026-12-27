using System.Security.Claims;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/music/library/playlists/{playlistId:guid}/artwork")]
public sealed class PlaylistArtworkController(ApplicationDbContext db) : ControllerBase
{
    private int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? throw new UnauthorizedAccessException());

    [HttpGet("{version:guid}")]
    public async Task<IActionResult> Get(Guid playlistId, Guid version, CancellationToken ct)
    {
        var userId = UserId;
        var bytes = await db.PlaylistArtworks
            .Where(item => item.PlaylistId == playlistId && item.UserId == userId && item.Version == version)
            .Select(item => item.Content).SingleOrDefaultAsync(ct);
        if (bytes is null || UploadedImage.ContentType(bytes) is not { } type) return NotFound();

        Response.Headers.CacheControl = "private, no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(bytes, type);
    }

    [HttpPut]
    [RequestSizeLimit(UploadedImage.MaxBytes + 16_384)]
    public async Task<IActionResult> Upload(Guid playlistId, [FromForm] IFormFile image, CancellationToken ct)
    {
        var userId = UserId;
        if (!await db.Playlists.AnyAsync(p => p.Id == playlistId && p.UserId == userId, ct)) return NotFound();
        if (image.Length is <= 0 or > UploadedImage.MaxBytes)
            return BadRequest(new { error = "Choose an image up to 1 MiB." });

        using var buffer = new MemoryStream((int)image.Length);
        await image.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();
        if (UploadedImage.ContentType(bytes) is not { } type
            || !string.Equals(type, image.ContentType, StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { error = "Choose a PNG, JPEG or WebP image." });

        var artwork = await db.PlaylistArtworks.SingleOrDefaultAsync(
            item => item.PlaylistId == playlistId && item.UserId == userId, ct);
        if (artwork is null)
        {
            artwork = new PlaylistArtwork { PlaylistId = playlistId, UserId = userId, Content = bytes };
            db.PlaylistArtworks.Add(artwork);
        }
        artwork.Content = bytes;
        artwork.Version = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpDelete]
    public async Task<IActionResult> Remove(Guid playlistId, CancellationToken ct)
    {
        var userId = UserId;
        var removed = await db.PlaylistArtworks.Where(item => item.PlaylistId == playlistId && item.UserId == userId)
            .ExecuteDeleteAsync(ct);
        return removed == 0 ? NotFound() : NoContent();
    }
}
