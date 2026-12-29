using System.Data.Common;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class PlaylistReceiptStorageTests
{
    private const int UserId = 42;
    private const int OccurrenceCount = 445;
    private const string PreviousMigration = "20261228210238_PlaylistSourceMembership";
    private const string ReceiptMigration = "20261228235810_PlaylistSyncDecisions";
    private const string PositionIndex = "IX_PlaylistEntries_PlaylistId_Position";

    [Fact]
    public async Task ReuseRequiresSameMappingAndHeaderEvenWhenOnlyOneSongChanged()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        var commands = new ReceiptCommands();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection)
            .AddInterceptors(commands).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var link = AddLink(db, "spotify");
        var entry = AddEntry(db, link, 0, AddObservation(db, link.Service, "source"));
        var initial = new PlaylistSyncBaseline([BoundItem(link, entry, "original")], "rev");
        await PlaylistReceiptStore.StageAsync(db, link, initial, default);
        await db.SaveChangesAsync();
        var loaded = Assert.IsType<PlaylistLoadedReceipt>(link.LoadedReceipt);
        var stale = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        var copy = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        commands.Reset();
        Assert.Same(loaded.Value, await PlaylistReceiptStore.ReadAsync(db, copy, default, loaded));
        Assert.Empty(commands.Occurrences);

        var unrelated = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        var foreign = loaded with { MappingId = Guid.NewGuid(), Value = null };
        Assert.Equal(initial.Items, (await PlaylistReceiptStore.ReadAsync(db, unrelated, default, foreign))!.Items);
        Assert.NotEmpty(commands.Occurrences);
        var updated = BoundItem(link, entry, "updated");
        await PlaylistReceiptStore.StageAsync(db, link, initial with { Items = [updated] }, default);
        await db.SaveChangesAsync();
        var current = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        var reread = await PlaylistReceiptStore.ReadAsync(db, current, default, loaded);
        Assert.Equal(updated, Assert.Single(reread!.Items));
        await Assert.ThrowsAsync<PlatformApiException>(() => PlaylistReceiptStore.ReadAsync(db, stale, default));
    }

    [Fact]
    public async Task SqliteStagesAndClearsPendingRowsUsingOnlyDurableReceiptEvidence()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        var commands = new ReceiptCommands();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection)
            .AddInterceptors(commands).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var link = AddLink(db, "spotify");
        var entry = AddEntry(db, link, 0, AddObservation(db, link.Service, "source"));
        var durable = BoundItem(link, entry, "original-remote");
        var transient = durable with
        {
            LocalEntryId = entry.Id, PreserveLocalEntry = true, IsSpotifyAlias = true, CompareYouTubeSlot = true,
            ReadScope = new(link.UserId, link.ConnectedServiceAccountId, link.ExternalAccountId, link.Service,
                link.ServicePlaylistId, entry.TrackId)
        };
        var baseline = new PlaylistSyncBaseline([transient, durable], "original");
        var raw = AddRawSlot(db, link, 0);
        raw.EntryId = entry.Id;

        await PlaylistReceiptStore.StageAsync(db, link, baseline, default);
        var version = PlaylistReceiptStore.Header(link)!.ReceiptIndex!.Version;
        var staged = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(db, link, default));
        Assert.Equal(new[] { durable, durable }, staged.Items);
        Assert.Null(staged.ReceiptIndex);
        commands.Reset();
        await PlaylistReceiptStore.StageAsync(db, link, baseline with { Items = [durable, durable] }, default);
        Assert.Equal(version, PlaylistReceiptStore.Header(link)!.ReceiptIndex!.Version);
        Assert.Empty(commands.Occurrences);
        await db.SaveChangesAsync();

        await using var inspection = new ApplicationDbContext(options);
        var restored = await inspection.ServicePlaylistMappings.SingleAsync();
        Assert.Equal(staged.Items, (await PlaylistReceiptStore.ReadAsync(inspection, restored, default))!.Items);
        await PlaylistReceiptStore.StageAsync(db, link, new([], "empty"), default);
        await PlaylistReceiptStore.StageAsync(db, link, baseline with { Items = [durable, durable, durable] }, default);
        await db.SaveChangesAsync();
        Assert.Equal(3, (await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items.Count);
        Assert.Equal(3, await inspection.PlaylistSourceOccurrences.IgnoreQueryFilters().CountAsync(slot => slot.HasReceipt));

        await PlaylistReceiptStore.StageAsync(db, link, baseline with { Items = [durable, durable, durable, durable] }, default);
        await PlaylistReceiptStore.ClearAsync(db, link, default);
        Assert.Null(link.BaselineJson);
        Assert.Null(link.LoadedReceipt);
        Assert.Equal(3, await inspection.PlaylistSourceOccurrences.IgnoreQueryFilters().CountAsync(slot => slot.HasReceipt));
        await db.SaveChangesAsync();
        var surviving = await inspection.PlaylistSourceOccurrences.IgnoreQueryFilters().AsNoTracking().SingleAsync();
        AssertRawSlotPreserved(raw, surviving);
        AssertReceiptCleared(surviving);
        Assert.Null(await inspection.ServicePlaylistMappings.Select(item => item.BaselineJson).SingleAsync());
    }

    [PostgresFact]
    public async Task PollingSkipsFullReceiptsAndShiftedReceiptsUseOneWriteCommand()
    {
        var commands = new ReceiptCommands();
        await using var schema = await PostgresTestSchema.CreateAsync(interceptor: commands);
        var link = AddLink(schema.Db, "youtube");
        var entry = AddEntry(schema.Db, link, 0, AddObservation(schema.Db, link.Service, "source"));
        var raw = AddRawSlot(schema.Db, link, 0);
        raw.EntryId = entry.Id;
        var retiredRaw = AddRawSlot(schema.Db, link, OccurrenceCount - 2);
        var items = Enumerable.Range(0, OccurrenceCount)
            .Select(i => new PlaylistSyncItem(null, null, $"video-{i}", link.Service) { RemoteItemId = $"slot-{i}" })
            .ToList();
        items[0] = BoundItem(link, entry, "original-remote");
        await PlaylistReceiptStore.StageAsync(schema.Db, link, new(items, "before"), default);
        await schema.Db.SaveChangesAsync();

        await using var db = new ApplicationDbContext(schema.Options);
        var saved = await db.ServicePlaylistMappings.SingleAsync();
        var coordinator = new PlaylistSyncCoordinator(db, [], [], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        var lifecycle = new PlaylistLinkLifecycleService(db, new PlatformRegistry([]), [], coordinator,
            new EphemeralDataProtectionProvider());
        var version = PlaylistReceiptStore.Header(saved)!.ReceiptIndex!.Version;
        commands.Reset();
        Assert.Empty(PlaylistReceiptStore.Header(saved)!.Items);
        Assert.Single((await lifecycle.GetStatusAsync(UserId, link.PlaylistId, default)).Links);
        Assert.DoesNotContain(commands.Occurrences, sql => sql.Split('\n')
            .Any(line => line.Contains("WHERE", StringComparison.Ordinal)
                && line.Contains("\"HasReceipt\"", StringComparison.Ordinal)));
        Assert.Null(saved.LoadedReceipt);

        commands.Reset();
        var baseline = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(db, saved, default));
        Assert.Contains("\"HasReceipt\"", Assert.Single(commands.Occurrences));
        commands.Reset();
        var shifted = baseline with
        {
            ProviderRevision = "shifted",
            Items = [new(null, null, "front", link.Service), .. baseline.Items.Take(OccurrenceCount - 3)]
        };
        await new PlaylistSyncCoordinator.PlaylistTransactionStrategy(db).ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await PlaylistReceiptStore.StageAsync(db, saved, baseline with { ProviderRevision = "same-items" }, default);
            Assert.Equal(version, PlaylistReceiptStore.Header(saved)!.ReceiptIndex!.Version);
            Assert.Empty(commands.Occurrences);
            await db.SaveChangesAsync();

            await PlaylistReceiptStore.StageAsync(db, saved, shifted, default);
            Assert.NotEqual(version, PlaylistReceiptStore.Header(saved)!.ReceiptIndex!.Version);
            Assert.Contains("WITH cleared", Assert.Single(commands.Occurrences));
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        });

        await using var inspection = new ApplicationDbContext(schema.Options);
        var restored = await inspection.ServicePlaylistMappings.SingleAsync();
        Assert.Equal(shifted.Items, (await PlaylistReceiptStore.ReadAsync(inspection, restored, default))!.Items);
        var rows = await inspection.PlaylistSourceOccurrences.IgnoreQueryFilters().OrderBy(slot => slot.Position).ToListAsync();
        Assert.Equal(OccurrenceCount - 1, rows.Count);
        AssertRawSlotPreserved(raw, rows[0]);
        AssertRawSlotPreserved(retiredRaw, rows[^1]);
        AssertReceiptCleared(rows[^1]);
    }

    [PostgresFact]
    public async Task EfClearRacingWithAccountRetirementCannotStrandAReceiptOnlyRow()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        var link = AddLink(db, "spotify");
        AddRawSlot(db, link, 0);
        var item = new PlaylistSyncItem(null, null, "receipt", link.Service);
        await PlaylistReceiptStore.StageAsync(db, link, new([item], "original"), default);
        await db.SaveChangesAsync();

        // The clear observed a live slot. Retiring the account parks it while
        // the clear is still pending in another context.
        await PlaylistReceiptStore.ClearAsync(db, link, default);
        await using (var retirement = new ApplicationDbContext(schema.Options))
            await PlaylistSourceRetirement.SaveAsync(retirement,
                retirement.ServicePlaylistMappings.Where(candidate => candidate.Id == link.Id), default,
                () => retirement.ConnectedServiceAccounts.Where(account => account.Id == link.ConnectedServiceAccountId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(account => account.TokenVersion,
                        account => account.TokenVersion + 1)));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());

        await using var inspection = new ApplicationDbContext(schema.Options);
        var restored = await inspection.ServicePlaylistMappings.SingleAsync();
        Assert.Equal(item, Assert.Single((await PlaylistReceiptStore.ReadAsync(inspection, restored, default))!.Items));
        var parked = await inspection.PlaylistSourceOccurrences.IgnoreQueryFilters().SingleAsync();
        Assert.True(parked.ReceiptOnly);
        Assert.True(parked.HasReceipt);

        await new PlaylistSyncCoordinator.PlaylistTransactionStrategy(inspection).ExecuteAsync(async () =>
        {
            await using var transaction = await inspection.Database.BeginTransactionAsync();
            await PlaylistReceiptStore.ClearAsync(inspection, restored, default);
            await inspection.SaveChangesAsync();
            await transaction.CommitAsync();
        });
        Assert.Empty(await inspection.PlaylistSourceOccurrences.IgnoreQueryFilters().ToListAsync());
        Assert.Null(await inspection.ServicePlaylistMappings.Select(candidate => candidate.BaselineJson).SingleAsync());
    }

    [PostgresFact]
    public async Task LegacyReceiptRoundTripsThroughAHeaderAndOrderedOccurrenceRows()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        var link = AddLink(db, "youtube");
        var first = AddEntry(db, link, 0, AddObservation(db, "spotify", "source-first"));
        var last = AddEntry(db, link, 1, AddObservation(db, "youtube", "source-last"));
        var candidate = AddObservation(db, "youtube", "disputed").TrackId!.Value;
        var items = Enumerable.Range(0, OccurrenceCount)
            .Select(position => new PlaylistSyncItem(null, null, $"video-{position}", link.Service)
            {
                RemoteItemId = $"playlist-item-{position}"
            }).ToList();
        items[0] = BoundItem(link, first, "legacy-first");
        items[^1] = BoundItem(link, last, "legacy-last");
        var expected = new PlaylistSyncBaseline(items, "legacy-revision")
        {
            PreserveRepeatedItems = true,
            HeldRecordings = new() { [first.Id] = candidate },
            DeferredRemovals = [new(last.Id, last.TrackId, last.TrackObservationId, items[^1])]
        };
        link.BaselineJson = expected.Serialize();
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var legacy = await db.ServicePlaylistMappings.SingleAsync();
        Assert.Equal(expected.Serialize(), await ReadRawReceiptAsync(db, link.Id));
        Assert.Empty(await db.PlaylistSourceOccurrences.IgnoreQueryFilters().Where(item => item.HasReceipt).ToListAsync());
        await PlaylistReceiptStore.StageAsync(db, legacy, Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(db, legacy, default)), default);
        await db.SaveChangesAsync();

        await using var inspection = new ApplicationDbContext(schema.Options);
        var header = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(await ReadRawReceiptAsync(inspection, link.Id)));
        Assert.Empty(header.Items);
        var index = Assert.IsType<PlaylistReceiptIndex>(header.ReceiptIndex);
        Assert.Equal(OccurrenceCount, index.Count);
        Assert.Equal(items[0].DestinationBinding! with { EntryId = Guid.Empty, ObservationTrackId = null }, index.Scope);
        Assert.Equal(OccurrenceCount, await inspection.PlaylistSourceOccurrences.IgnoreQueryFilters().CountAsync(item => item.HasReceipt));

        var restored = await inspection.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal(header.Serialize(), restored.BaselineJson);
        Assert.Equal(expected.Serialize(), (await PlaylistReceiptStore.ReadAsync(inspection, restored, default))!.Serialize());
        var protection = PlaylistRecordingProtection.FromAcknowledgments([restored]);
        Assert.True(protection.Includes(first.Id, null));
        Assert.True(protection.Includes(last.Id, candidate));
        Assert.False(protection.Includes(last.Id, last.TrackId));
        restored.ExternalAccountId = "different-account";
        Assert.False(PlaylistRecordingProtection.FromAcknowledgments([restored]).Includes(first.Id, candidate));
    }

    [PostgresFact]
    public async Task FrontInsertionKeepsEntryIdsAndUpdatesAllPositionsInOneCommand()
    {
        var writes = new EntryUpdates();
        await using var schema = await PostgresTestSchema.CreateAsync(interceptor: writes);
        var db = schema.Db;
        var link = AddLink(db, "spotify");
        var original = Enumerable.Range(0, OccurrenceCount)
            .Select(position => AddEntry(db, link, position, AddObservation(db, link.Service, $"track-{position}")))
            .ToArray();
        var added = AddObservation(db, link.Service, "front-insertion");
        await PlaylistReceiptStore.StageAsync(db, link, new(original.Select(PlaylistSyncItem.From).ToList(), "before"), default);
        await db.SaveChangesAsync();

        var remote = new[] { added }.Concat(original.Select(entry => entry.TrackObservation!))
            .Select((item, position) => new PlaylistRemoteTrack(item.ExternalId, item.TrackId, item.Id, item.ExternalId, position))
            .ToArray();
        var snapshot = new PlaylistRemoteSnapshot(link.ServicePlaylistId, link.Playlist!.Name, remote, "after");
        var account = new PlaylistReadAccount(new(UserId, link.ConnectedServiceAccountId, link.ExternalAccountId),
            link.Service, link.ExternalAccountId, link.ConnectedServiceAccount!.TokenVersion);
        var provider = new SnapshotProvider(account, snapshot);

        await ReadAsync();
        Assert.Equal(1, writes.Commands);
        Assert.Equal(1, writes.Statements);
        var entries = await ReadEntriesAsync();
        Assert.Equal(added.Id, entries[0].TrackObservationId);
        Assert.Equal(original.Select(entry => entry.Id), entries.Skip(1).Select(entry => entry.Id));
        Assert.Equal(Enumerable.Range(0, OccurrenceCount + 1), entries.Select(entry => entry.Position));
        var revision = await db.Playlists.Select(playlist => playlist.SyncRevision).SingleAsync();

        await ReadAsync();
        Assert.Equal(2, provider.Reads);
        Assert.Equal(1, writes.Commands);
        Assert.Equal(1, writes.Statements);
        Assert.Equal(entries, await ReadEntriesAsync());
        Assert.Equal(revision, await db.Playlists.Select(playlist => playlist.SyncRevision).SingleAsync());

        async Task ReadAsync()
        {
            await using var context = new ApplicationDbContext(schema.Options);
            var coordinator = new PlaylistSyncCoordinator(context, [provider], [], TimeProvider.System,
                NullLogger<PlaylistSyncCoordinator>.Instance);
            await coordinator.RunAsync(UserId, link.PlaylistId, link.Service, default, readOnly: true);
        }

        Task<EntryState[]> ReadEntriesAsync() => db.PlaylistEntries.AsNoTracking().OrderBy(entry => entry.Position)
            .Select(entry => new EntryState(entry.Id, entry.Position, entry.TrackObservationId)).ToArrayAsync();
    }

    [PostgresFact]
    public async Task MigrationPreservesBoundLegacyReceiptsAcrossUpgradeDowngradeAndReapply()
    {
        await using var schema = await PostgresTestSchema.CreateAsync(createTables: false, reusable: false);
        var db = schema.Db;
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration);

        var account = AddAccount(db, "youtube");
        var link = AddMapping(account, Guid.NewGuid(), "remote-playlist");
        await db.SaveChangesAsync();
        // The current EF model has an additional column on Playlists.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Playlists" ("Id", "UserId", "Name", "SyncEnabled", "AllowDuplicateTracks", "SyncRevision")
            VALUES ({link.PlaylistId}, {UserId}, 'Migration playlist', FALSE, FALSE, 0)
            """);
        var retained = AddEntry(db, link, 0, AddObservation(db, link.Service, "original-video"));
        var item = BoundItem(link, retained, "legacy-slot");
        var unbound = new PlaylistSyncItem(null, null, "unmatched-video", link.Service) { RemoteItemId = "unmatched-slot" };
        var receipt = new PlaylistSyncBaseline([item, unbound], "before-upgrade")
        {
            HeldRecordings = new() { [retained.Id] = null }, PreserveRepeatedItems = true
        };
        link.BaselineJson = receipt.Serialize();
        db.ServicePlaylistMappings.Add(link);
        var other = AddMapping(account, link.PlaylistId, "untouched-legacy");
        other.State = "unlinked";
        other.BaselineJson = new PlaylistSyncBaseline([unbound], "standalone").Serialize();
        db.ServicePlaylistMappings.Add(other);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await migrator.MigrateAsync(ReceiptMigration);
        Assert.True(await HasDeferrablePositionConstraintAsync(db));
        Assert.Equal(receipt.Serialize(), await ReadRawReceiptAsync(db, link.Id));
        var upgraded = await db.ServicePlaylistMappings.SingleAsync(mapping => mapping.Id == link.Id);
        await PlaylistReceiptStore.StageAsync(db, upgraded, receipt, default);
        await db.SaveChangesAsync();
        Assert.NotNull(PlaylistSyncBaseline.Parse(await ReadRawReceiptAsync(db, link.Id))!.ReceiptIndex);
        db.ChangeTracker.Clear();

        await migrator.MigrateAsync(PreviousMigration);
        Assert.False(await HasDeferrablePositionConstraintAsync(db));
        Assert.True(await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT FROM pg_index WHERE indrelid = '"PlaylistEntries"'::regclass
                    AND indexrelid = to_regclass(quote_ident({PositionIndex})) AND indisunique AND indimmediate
            ) AS "Value"
            """).SingleAsync());
        var downgraded = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(await ReadRawReceiptAsync(db, link.Id)));
        Assert.Null(downgraded.ReceiptIndex);
        Assert.Equal(receipt.Serialize(), downgraded.Serialize());
        Assert.Equal(other.BaselineJson, await ReadRawReceiptAsync(db, other.Id));

        await migrator.MigrateAsync(ReceiptMigration);
        Assert.True(await HasDeferrablePositionConstraintAsync(db));
        var reapplied = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(mapping => mapping.Id == link.Id);
        Assert.Equal(receipt.Serialize(), Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(db, reapplied, default)).Serialize());
        Assert.Equal((retained.Id, retained.TrackId, retained.TrackObservationId),
            await db.PlaylistEntries.Select(entry => new ValueTuple<Guid, Guid?, Guid?>(
                entry.Id, entry.TrackId, entry.TrackObservationId)).SingleAsync());
        Assert.Equal(other.BaselineJson, await ReadRawReceiptAsync(db, other.Id));
    }

    private static ServicePlaylistMapping AddLink(ApplicationDbContext db, string service)
    {
        var account = AddAccount(db, service);
        var playlist = new Playlist { Id = Guid.NewGuid(), UserId = UserId, Name = "Receipt playlist" };
        var link = AddMapping(account, playlist.Id, "remote-playlist");
        link.Playlist = playlist;
        link.BaselineName = playlist.Name;
        db.ServicePlaylistMappings.Add(link);
        return link;
    }

    private static ConnectedServiceAccount AddAccount(ApplicationDbContext db, string service)
    {
        var account = new ConnectedServiceAccount
        {
            Id = 51, UserId = UserId, Service = service, ExternalAccountId = "owner", TokenVersion = 2
        };
        db.AddRange(TestUserFactory.Create(UserId, "playlist-receipt@example.test"), account);
        return account;
    }

    private static ServicePlaylistMapping AddMapping(ConnectedServiceAccount account, Guid playlistId, string remoteId)
        => new()
        {
            Id = Guid.NewGuid(), PlaylistId = playlistId, UserId = account.UserId, ConnectedServiceAccountId = account.Id,
            ConnectedServiceAccount = account, Service = account.Service, ExternalAccountId = account.ExternalAccountId,
            ServicePlaylistId = remoteId, SyncMode = "import_only"
        };

    private static TrackObservation AddObservation(ApplicationDbContext db, string service, string externalId)
    {
        var track = new Track { Id = Guid.NewGuid() };
        var observation = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = UserId, SourceType = service, ExternalId = externalId, Title = externalId,
            Track = track, TrackId = track.Id, InputKind = ObservationInputKind.Private, MatchStatus = TrackMatchingStatuses.Matched
        };
        db.TrackObservations.Add(observation);
        return observation;
    }

    private static PlaylistEntry AddEntry(ApplicationDbContext db, ServicePlaylistMapping link, int position, TrackObservation source)
    {
        var entry = new PlaylistEntry
        {
            Id = Guid.NewGuid(), PlaylistId = link.PlaylistId, OwnerUserId = UserId, Position = position,
            TrackId = source.TrackId, TrackObservation = source, TrackObservationId = source.Id, SourceService = source.SourceType
        };
        db.PlaylistEntries.Add(entry);
        return entry;
    }

    private static PlaylistSyncItem BoundItem(ServicePlaylistMapping link, PlaylistEntry entry, string remoteItemId)
        => new(entry.TrackId, entry.TrackObservationId, $"video-{remoteItemId}", link.Service,
            PlaylistDestinationBinding.From(link, entry)) { RemoteItemId = remoteItemId };

    private static PlaylistSourceOccurrence AddRawSlot(ApplicationDbContext db, ServicePlaylistMapping link, int position)
    {
        var slot = new PlaylistSourceOccurrence
        {
            MappingId = link.Id, Position = position, ExternalId = $"raw-{position}", RemoteItemId = $"raw-slot-{position}",
            IsAvailable = true, IssueCode = PlaylistSyncIssue.RecordingConflict, CandidateTrackId = Guid.NewGuid()
        };
        db.PlaylistSourceOccurrences.Add(slot);
        return slot;
    }

    private static void AssertRawSlotPreserved(PlaylistSourceOccurrence original, PlaylistSourceOccurrence current)
    {
        Assert.False(current.ReceiptOnly);
        Assert.Equal((original.MappingId, original.Position, original.ExternalId, original.RemoteItemId,
            original.IsAvailable, original.IssueCode, original.CandidateTrackId, original.EntryId),
            (current.MappingId, current.Position, current.ExternalId, current.RemoteItemId,
                current.IsAvailable, current.IssueCode, current.CandidateTrackId, current.EntryId));
    }

    private static void AssertReceiptCleared(PlaylistSourceOccurrence slot)
    {
        Assert.False(slot.HasReceipt);
        Assert.Null(slot.AcceptedTrackId);
        Assert.Null(slot.AcceptedObservationId);
        Assert.Null(slot.AcceptedExternalId);
        Assert.Null(slot.AcceptedService);
        Assert.Null(slot.AcceptedRemoteItemId);
        Assert.Null(slot.AcceptedEntryId);
        Assert.Null(slot.AcceptedObservationTrackId);
    }

    private static Task<string> ReadRawReceiptAsync(ApplicationDbContext db, Guid id)
        => db.Database.SqlQuery<string>($"""
            SELECT "BaselineJson" AS "Value" FROM "ServicePlaylistMappings" WHERE "Id" = {id}
            """).SingleAsync();

    private static Task<bool> HasDeferrablePositionConstraintAsync(ApplicationDbContext db)
        => db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT FROM pg_constraint WHERE conrelid = '"PlaylistEntries"'::regclass
                    AND conname = {PositionIndex} AND contype = 'u' AND condeferrable AND NOT condeferred
            ) AS "Value"
            """).SingleAsync();

    private sealed record EntryState(Guid Id, int Position, Guid? TrackObservationId);

    private sealed class ReceiptCommands : DbCommandInterceptor
    {
        public List<string> Occurrences { get; } = [];

        public void Reset() => Occurrences.Clear();

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        private void Record(DbCommand command)
        {
            if (command.CommandText.Contains("\"PlaylistSourceOccurrences\"", StringComparison.Ordinal))
                Occurrences.Add(command.CommandText);
        }
    }

    private sealed class EntryUpdates : DbCommandInterceptor
    {
        public int Commands { get; private set; }
        public int Statements { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count(command);
            return ValueTask.FromResult(result);
        }

        private void Count(DbCommand command)
        {
            var statements = command.CommandText.Split(';').Count(sql =>
                sql.TrimStart().StartsWith("UPDATE \"PlaylistEntries\"", StringComparison.Ordinal));
            if (statements == 0) return;
            Commands++;
            Statements += statements;
        }
    }

    private sealed class SnapshotProvider(PlaylistReadAccount account, PlaylistRemoteSnapshot snapshot)
        : IPlaylistSyncProvider, IPlaylistSnapshotSource
    {
        public string PlatformId => account.Service;
        public int Reads { get; private set; }

        public Task<PlaylistCapturedRead> CaptureAsync(PlatformAccountContext requested, string id, CancellationToken ct)
        {
            Assert.Equal(account.Context, requested);
            Assert.Equal(snapshot.Id, id);
            Reads++;
            return Task.FromResult(new PlaylistCapturedRead(account, snapshot, (_, _) => Task.FromResult(snapshot)));
        }

        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(PlatformAccountContext account, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<PlaylistRemoteSnapshot> ReadAsync(PlatformAccountContext account, string id, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<string?> ResolveAsync(PlatformAccountContext account, PlaylistEntry entry, CancellationToken ct)
            => throw new NotSupportedException();

        public Task RenameAsync(PlatformAccountContext account, string id, string name, CancellationToken ct)
            => throw new NotSupportedException();

        public Task DeleteAsync(PlatformAccountContext account, string id, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
