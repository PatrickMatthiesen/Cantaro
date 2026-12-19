using System.Security.Claims;
using Cantaro.Api.Controllers;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class MusicSyncThrottleAndStatusTests
{
    [Fact]
    public void MusicSyncThrottleService_DoesNotAllocateBucketsOnReadAndEvictsExpiredBuckets()
    {
        var throttle = new MusicSyncThrottleService();
        var start = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

        var initial = throttle.GetStatus(101, "youtube", start);
        Assert.Equal(0, initial.Usage);
        Assert.Equal(MusicSyncThrottleService.SongSyncLimitPerWindow, initial.Remaining);
        Assert.True(initial.CanSyncNow);
        Assert.Equal(0, throttle.ActiveBucketCount);

        throttle.AddUsage(101, "youtube", 150, start);
        throttle.AddUsage(202, "spotify", 200, start);
        Assert.Equal(2, throttle.ActiveBucketCount);

        var active = throttle.GetStatus(101, "youtube", start.AddMinutes(5));
        Assert.Equal(150, active.Usage);
        Assert.Equal(MusicSyncThrottleService.SongSyncLimitPerWindow - 150, active.Remaining);
        Assert.Equal(2, throttle.ActiveBucketCount);

        var expired = throttle.GetStatus(101, "youtube", start.AddMinutes(MusicSyncThrottleService.SyncWindowMinutes + 1));
        Assert.Equal(0, expired.Usage);
        Assert.Equal(1, throttle.ActiveBucketCount);

        // A later write for another user sweeps remaining stale buckets.
        throttle.AddUsage(303, "youtube", 50, start.AddMinutes(MusicSyncThrottleService.SyncWindowMinutes + 2));
        Assert.Equal(1, throttle.ActiveBucketCount);
        Assert.Equal(50, throttle.GetStatus(303, "youtube", start.AddMinutes(MusicSyncThrottleService.SyncWindowMinutes + 2)).Usage);
    }

    [Fact]
    public async Task SyncController_GetSyncStatus_UsesClaimsNoTrackingAndLowercaseGuid()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(901, "sync-owner@example.test");
        var other = TestUserFactory.Create(902, "sync-other@example.test");
        var ownerYouTube = new ConnectedServiceAccount
        {
            Id = 9101,
            UserId = owner.Id,
            Service = "youtube",
            ExternalAccountId = "yt-owner",
            CreatedAt = now.UtcDateTime,
            UpdatedAt = now.UtcDateTime
        };
        var ownerSpotify = new ConnectedServiceAccount
        {
            Id = 9102,
            UserId = owner.Id,
            Service = "spotify",
            ExternalAccountId = "sp-owner",
            CreatedAt = now.UtcDateTime,
            UpdatedAt = now.UtcDateTime
        };
        var otherYouTube = new ConnectedServiceAccount
        {
            Id = 9103,
            UserId = other.Id,
            Service = "youtube",
            ExternalAccountId = "yt-other",
            CreatedAt = now.UtcDateTime,
            UpdatedAt = now.UtcDateTime
        };
        var playlist = new Playlist { Id = Guid.NewGuid(), UserId = owner.Id, Name = "Main", CreatedAt = now, UpdatedAt = now };
        var secondPlaylist = new Playlist { Id = Guid.NewGuid(), UserId = owner.Id, Name = "Secondary", CreatedAt = now, UpdatedAt = now };
        var otherPlaylist = new Playlist { Id = Guid.NewGuid(), UserId = other.Id, Name = "Other", CreatedAt = now, UpdatedAt = now };
        db.AddRange(owner, other, ownerYouTube, ownerSpotify, otherYouTube, playlist, secondPlaylist, otherPlaylist);
        await db.SaveChangesAsync();

        db.ServicePlaylistMappings.AddRange(
            new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(),
                UserId = owner.Id,
                ConnectedServiceAccountId = ownerYouTube.Id,
                ExternalAccountId = ownerYouTube.ExternalAccountId,
                PlaylistId = playlist.Id,
                Service = "youtube",
                ServicePlaylistId = "PL-active",
                State = "active",
                SyncMode = "two_way",
                LastSyncedAt = now.AddMinutes(-5),
                LastSyncStatus = "success",
                BaselineJson = "{\"large\":\"payload\"}"
            },
            new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(),
                UserId = owner.Id,
                ConnectedServiceAccountId = ownerSpotify.Id,
                ExternalAccountId = ownerSpotify.ExternalAccountId,
                PlaylistId = playlist.Id,
                Service = "spotify",
                ServicePlaylistId = "pending:123",
                State = "pending",
                SyncMode = "two_way"
            },
            new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(),
                UserId = owner.Id,
                ConnectedServiceAccountId = ownerSpotify.Id,
                ExternalAccountId = ownerSpotify.ExternalAccountId,
                PlaylistId = secondPlaylist.Id,
                Service = "spotify",
                ServicePlaylistId = "sp-unlinked",
                State = "unlinked",
                SyncMode = "two_way"
            },
            new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(),
                UserId = other.Id,
                ConnectedServiceAccountId = otherYouTube.Id,
                ExternalAccountId = otherYouTube.ExternalAccountId,
                PlaylistId = otherPlaylist.Id,
                Service = "youtube",
                ServicePlaylistId = "PL-other",
                State = "active",
                SyncMode = "two_way",
                LastSyncedAt = now
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        using var store = new UserStore<User, IdentityRole<int>, ApplicationDbContext, int>(db);
        using var userManager = new UserManager<User>(
            store,
            Options.Create(new IdentityOptions()),
            new PasswordHasher<User>(),
            [],
            [],
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            null!,
            NullLogger<UserManager<User>>.Instance);

        var controller = new SyncController(
            db,
            userManager,
            new PlatformRegistry([]),
            new MusicSyncThrottleService(),
            NullLogger<SyncController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var unauthenticated = await controller.GetSyncStatus(null, CancellationToken.None);
        Assert.IsType<UnauthorizedResult>(unauthenticated.Result);

        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, owner.Id.ToString())], "test"));
        var ok = Assert.IsType<OkObjectResult>((await controller.GetSyncStatus(null, CancellationToken.None)).Result);
        var payload = Assert.IsType<SyncStatusResponse>(ok.Value);

        var item = Assert.Single(payload.Playlists);
        Assert.Equal(playlist.Id.ToString(), item.PlaylistId);
        Assert.Equal("Main", item.Name);
        Assert.Equal("PL-active", item.ServicePlaylistId);
        Assert.Empty(db.ChangeTracker.Entries());
    }
}
