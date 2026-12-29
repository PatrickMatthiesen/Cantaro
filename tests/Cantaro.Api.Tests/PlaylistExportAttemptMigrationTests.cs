using Cantaro.Api.Models;
using Cantaro.Api.Data;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class PlaylistExportAttemptMigrationTests
{
    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullMigrationChainRetainsOnlyRecoverableScopedReceipts(bool populated)
    {
        await using var schema = await PostgresTestSchema.CreateAsync(createTables: false, reusable: false);
        var db = schema.Db;
        var name = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString()).SearchPath!;
        Assert.Matches("^cantaro_sync_test_[a-f0-9]+$", name);
        var migrator = db.GetService<IMigrator>();
        const string previous = "20260929205853_CacheSpotifyCatalogSearches";
        if (populated)
        {
            await migrator.MigrateAsync(previous);
            db.Users.Add(TestUserFactory.Create(9001, "export-migration@example.com"));
            var track = new Track { Id = Guid.NewGuid() };
            const string historicalTitle = "Canonical A";
            // Seed the historical table without the current model's newer columns.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Tracks" ("Id", "SearchTitle", "CreatedAt", "UpdatedAt", "VersionFlags")
                VALUES ({track.Id}, {historicalTitle}, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP, 0)
                """);
            foreach (var service in new[] { "spotify", "youtube" })
            {
                var account = new ConnectedServiceAccount { UserId = 9001, Service = service,
                    ExternalAccountId = "external-account", ConnectionState = "disconnected" };
                db.ConnectedServiceAccounts.Add(account);
                await db.SaveChangesAsync();
                foreach (var kind in new[] { "baseline", "pending", "pending-bare", "legacy", "duplicates", "foreign", "bad-json", "bare", "foreign-proof", "placeholder" })
                {
                    var playlist = new Playlist { Id = Guid.NewGuid(), UserId = 9001, Name = kind };
                    var entry = new PlaylistEntry { Id = Guid.NewGuid(), PlaylistId = playlist.Id, TrackId = track.Id, Position = 0 };
                    var link = new ServicePlaylistMapping { Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = 9001,
                        ConnectedServiceAccountId = account.Id, ExternalAccountId = account.ExternalAccountId,
                        Service = service, ServicePlaylistId = kind == "placeholder" ? "pending:unknown" : kind,
                        SyncMode = "bidirectional", State = "unlinked" };
                    var item = PlaylistSyncItem.From(entry) with { ExternalId = "chosen-id", Service = service,
                        DestinationBinding = PlaylistDestinationBinding.From(link, entry) };
                    if (kind == "foreign") item = item with { DestinationBinding = item.DestinationBinding! with { ExternalAccountId = "foreign" } };
                    if (kind is "legacy" or "bare" or "foreign-proof" or "pending-bare") item = item with { DestinationBinding = null };
                    var receipt = new PlaylistSyncBaseline(kind == "duplicates" ? [item, item] : [item]).Serialize();
                    if (kind is "pending" or "pending-bare") link.PendingWriteJson = receipt;
                    else link.BaselineJson = kind == "bad-json" ? "{malformed" : receipt;
                    if (kind == "duplicates") link.PendingWriteJson = receipt;
                    if (kind is "legacy" or "foreign-proof")
                    {
                        // This fixture stops before the proof-version-3 rewrite,
                        // so its historical receipts must use the old version-2 format.
                        var proof = PlaylistMatchingProgress.Create(link, entry, "chosen-id") with { ProofVersion = 2 };
                        if (kind == "foreign-proof") proof = proof with { Scope = proof.Scope! with { ExternalAccountId = "foreign" } };
                        link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(new() { [entry.Id] = proof });
                    }
                    // Seed playlists and mappings with the columns available at this migration.
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "Playlists" ("Id", "UserId", "Name", "SyncEnabled", "AllowDuplicateTracks", "SyncRevision")
                        VALUES ({playlist.Id}, {playlist.UserId}, {playlist.Name}, false, false, 0)
                        """);
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "ServicePlaylistMappings" ("Id", "PlaylistId", "UserId", "ConnectedServiceAccountId",
                            "ExternalAccountId", "Service", "ServicePlaylistId", "SyncMode", "State", "BaselineJson",
                            "PendingWriteJson", "MatchingProgressJson", "AttemptCount", "CanonicalRevision",
                            "MatchingProcessedCount", "MatchingTotalCount", "UnresolvedCount")
                        VALUES ({link.Id}, {link.PlaylistId}, {link.UserId}, {link.ConnectedServiceAccountId},
                            {link.ExternalAccountId}, {link.Service}, {link.ServicePlaylistId}, {link.SyncMode}, {link.State},
                            {link.BaselineJson}, {link.PendingWriteJson}, {link.MatchingProgressJson}, 0, 0, 0, 0, 0)
                        """);
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "PlaylistEntries" ("Id", "PlaylistId", "TrackId", "Position", "AddedAt")
                        VALUES ({entry.Id}, {playlist.Id}, {track.Id}, {entry.Position}, {entry.AddedAt})
                        """);
                }
                await db.SaveChangesAsync();
            }
            // Backfill suppression survives metadata-proof expiry and grants no
            // new permission to export these IDs after migration.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "Tracks" SET "SearchTitle" = 'Canonical A changed after proof' WHERE "Id" = {track.Id}
                """);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
        await CatalogReductionMigrator.ApplyAsync(db);
        Assert.False(db.Database.HasPendingModelChanges());
        var records = await db.PlaylistExportAttempts.AsNoTracking().ToArrayAsync();
        Assert.Equal(populated ? 10 : 0, records.Length);
        Assert.All(records, row =>
        {
            Assert.Equal((9001, "external-account", "chosen-id"), (row.UserId, row.ExternalAccountId, row.ExternalTrackId));
            Assert.Contains(row.ServicePlaylistId, new[] { "baseline", "pending", "pending-bare", "legacy", "duplicates" });
        });
        if (populated)
        {
            await db.Playlists.ExecuteDeleteAsync();
            await db.ConnectedServiceAccounts.ExecuteDeleteAsync();
            Assert.Equal(10, await db.PlaylistExportAttempts.CountAsync());
            await db.Users.ExecuteDeleteAsync();
            Assert.Empty(await db.PlaylistExportAttempts.ToArrayAsync());
        }
        // The reduction cannot invent discarded payload copies during rollback.
        await Assert.ThrowsAsync<NotSupportedException>(() => migrator.MigrateAsync(previous));
        await CatalogReductionMigrator.ApplyAsync(db);
        Assert.Empty(await db.PlaylistExportAttempts.ToArrayAsync());
    }
}
