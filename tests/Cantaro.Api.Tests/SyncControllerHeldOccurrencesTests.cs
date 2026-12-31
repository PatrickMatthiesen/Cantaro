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

public sealed class SyncControllerHeldOccurrencesTests
{
    [Fact]
    public async Task StatusReportsCurrentHeldOccurrencesEvenWhenARecordingChoiceWasKept()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var owner = TestUserFactory.Create(901, "held-occurrences@example.test");
        var now = DateTimeOffset.UtcNow;
        var account = new ConnectedServiceAccount
        {
            Id = 9101, UserId = owner.Id, Service = "spotify", ExternalAccountId = "owner",
            CreatedAt = now.UtcDateTime, UpdatedAt = now.UtcDateTime, TokenVersion = 2
        };
        var playlist = new Playlist { Id = Guid.NewGuid(), UserId = owner.Id, Name = "Held", CreatedAt = now, UpdatedAt = now };
        var otherPlaylist = new Playlist { Id = Guid.NewGuid(), UserId = owner.Id, Name = "Other", CreatedAt = now, UpdatedAt = now };
        var entry = new PlaylistEntry { Id = Guid.NewGuid(), OwnerUserId = owner.Id, PlaylistId = playlist.Id, AddedAt = now };
        var otherEntry = new PlaylistEntry { Id = Guid.NewGuid(), OwnerUserId = owner.Id, PlaylistId = otherPlaylist.Id, AddedAt = now };
        var mapping = new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), UserId = owner.Id, PlaylistId = playlist.Id, ConnectedServiceAccountId = account.Id,
            Service = account.Service, ExternalAccountId = account.ExternalAccountId, ServicePlaylistId = "remote",
            SyncMode = "bidirectional", State = "active", LastSyncStatus = "success", LastSyncedAt = now, BaselineJson = "{}"
        };
        var snapshot = new PlaylistSourceSnapshot
        {
            MappingId = mapping.Id, Generation = Guid.NewGuid(), UserId = owner.Id, PlaylistId = playlist.Id,
            ConnectedServiceAccountId = account.Id, Service = account.Service, ExternalAccountId = account.ExternalAccountId,
            ServicePlaylistId = mapping.ServicePlaylistId, CompletedAt = now, OccurrenceCount = 1,
            TokenVersion = account.TokenVersion, IsClassified = true
        };
        var occurrence = new PlaylistSourceOccurrence
        {
            MappingId = mapping.Id, EntryId = entry.Id, IsAvailable = true, IssueCode = PlaylistSyncIssue.RecordingConflict
        };
        var decision = new PlaylistRecordingDecision
        {
            MappingId = mapping.Id, EntryId = entry.Id, EvidenceFingerprint = "evidence", Version = Guid.NewGuid(), Keep = true
        };
        db.AddRange(owner, account, playlist, otherPlaylist, entry, otherEntry, mapping, snapshot, occurrence, decision);
        await db.SaveChangesAsync();

        using var store = new UserStore<User, IdentityRole<int>, ApplicationDbContext, int>(db);
        using var users = new UserManager<User>(store, Options.Create(new IdentityOptions()), new PasswordHasher<User>(),
            [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!, NullLogger<UserManager<User>>.Instance);
        var controller = new SyncController(db, users, new PlatformRegistry([]), new MusicSyncThrottleService(), NullLogger<SyncController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, owner.Id.ToString())], "test"))
                }
            }
        };

        Assert.True(await HasHeldOccurrencesAsync());
        decision.Keep = false;
        await db.SaveChangesAsync();
        Assert.True(await HasHeldOccurrencesAsync());

        occurrence.EntryId = otherEntry.Id;
        await db.SaveChangesAsync();
        Assert.False(await HasHeldOccurrencesAsync());

        occurrence.EntryId = entry.Id;
        snapshot.TokenVersion--;
        await db.SaveChangesAsync();
        Assert.False(await HasHeldOccurrencesAsync());

        async Task<bool> HasHeldOccurrencesAsync()
        {
            var result = Assert.IsType<OkObjectResult>((await controller.GetSyncStatus(null, default)).Result);
            var status = Assert.Single(Assert.IsType<SyncStatusResponse>(result.Value).Playlists);
            Assert.Equal("success", status.LastSyncStatus);
            return status.HasHeldOccurrences;
        }
    }
}
