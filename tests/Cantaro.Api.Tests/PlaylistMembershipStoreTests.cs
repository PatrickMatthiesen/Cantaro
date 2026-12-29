using System.Data.Common;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class PlaylistMembershipStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private const string PrivateTitle = "Private display data";

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public async Task PublishesOrderedSlotsAndReusesRowsOnUnchangedRead(string database)
    {
        var commands = new OccurrenceWrites();
        await using var scope = await Scope.CreateAsync(database, "youtube", commands);
        var raw = scope.Read(Slot("video", 0, "item-a"), Slot("!unavailable:item-b", 1, "item-b", false),
            Slot("video", 2, "item-c"), Slot("!unavailable:3", 3, "!missing-playlist-item:3", false));
        scope.Link.LastError = "Unsaved caller change";

        var first = await scope.PublishAsync(raw);
        var rows = await scope.RowsAsync();
        Assert.Collection(rows,
            row => AssertSlot(row, 0, "video", "item-a", true),
            row => AssertSlot(row, 1, "!unavailable:item-b", "item-b", false),
            row => AssertSlot(row, 2, "video", "item-c", true),
            row => AssertSlot(row, 3, "!unavailable:3", null, false));
        Assert.All(rows, row =>
        {
            Assert.Equal(scope.Link.Id, row.MappingId);
            Assert.Null(row.EntryId);
            Assert.Null(row.IssueCode);
            Assert.Null(row.CandidateTrackId);
        });
        Assert.Null(await scope.Db.ServicePlaylistMappings.AsNoTracking().Select(link => link.LastError).SingleAsync());
        Assert.Equal(EntityState.Modified, scope.Db.Entry(scope.Link).State);
        Assert.Empty(scope.Db.ChangeTracker.Entries<PlaylistSourceSnapshot>());
        Assert.Empty(scope.Db.ChangeTracker.Entries<PlaylistSourceOccurrence>());
        if (scope.Db.Database.IsRelational()) Assert.True(commands.Count > 0);

        await Assert.ThrowsAsync<PlatformApiException>(() => scope.PublishAsync(
            scope.Read(Slot("video", 0, "duplicate"), Slot("video", 1, "duplicate")), Now.AddSeconds(1)));
        Assert.Equal(first, (await scope.LatestAsync()).Generation);

        var snapshotProperties = scope.Db.Model.FindEntityType(typeof(PlaylistSourceSnapshot))!.GetProperties();
        var occurrenceProperties = scope.Db.Model.FindEntityType(typeof(PlaylistSourceOccurrence))!.GetProperties();
        Assert.Equal(new[] { "CompletedAt", "ConnectedServiceAccountId", "ExternalAccountId", "Generation", "IsClassified", "MappingId",
                "OccurrenceCount", "PlaylistId", "ProviderRevision", "Service", "ServicePlaylistId", "TokenVersion", "UserId" },
            snapshotProperties.Select(item => item.Name).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "AcceptedEntryId", "AcceptedExternalId", "AcceptedObservationId", "AcceptedObservationTrackId",
                "AcceptedRemoteItemId", "AcceptedService", "AcceptedTrackId", "CandidateTrackId", "EntryId", "ExternalId",
                "HasReceipt", "IsAvailable", "IssueCode", "MappingId", "Position", "ReceiptOnly", "RemoteItemId" },
            occurrenceProperties.Select(item => item.Name).Order(StringComparer.Ordinal));

        commands.Count = 0;
        var next = await scope.PublishAsync(raw with { Name = "Renamed", ArtworkUrl = "another URL" }, Now.AddSeconds(1));
        Assert.NotEqual(first, next);
        Assert.Equal(0, commands.Count);
        var latest = await scope.LatestAsync();
        Assert.Equal((scope.Link.Id, scope.Link.UserId, scope.Link.PlaylistId, next),
            (latest.MappingId, latest.UserId, latest.PlaylistId, latest.Generation));
        Assert.Equal((scope.Link.ConnectedServiceAccountId, scope.Link.ExternalAccountId, scope.Link.Service,
                scope.Link.ServicePlaylistId, scope.Account.TokenVersion),
            (latest.ConnectedServiceAccountId, latest.ExternalAccountId, latest.Service, latest.ServicePlaylistId, latest.TokenVersion));
        Assert.Equal((Now.AddSeconds(1), raw.Revision, 4), (latest.CompletedAt, latest.ProviderRevision, latest.OccurrenceCount));

        await Assert.ThrowsAsync<PlatformApiException>(() => scope.ClassifyAsync(first, raw));
        var empty = await scope.PublishAsync(scope.Read(), Now.AddSeconds(2));
        Assert.Equal(empty, (await scope.LatestAsync()).Generation);
        Assert.Empty(await scope.RowsAsync());
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public async Task ShrinkAndRegrowthPreserveReceiptsAtTheirOriginalPositions(string database)
    {
        await using var scope = await Scope.CreateAsync(database, "youtube");
        var first = scope.Bind(Slot("video-a", 0, "item-a"), scope.HeldEntry);
        var second = scope.Bind(Slot("video-b", 1, "item-b"), scope.BoundEntry);
        var raw = scope.Read(first, second, Slot("video-c", 2, "item-c"));
        await scope.ClassifyAsync(await scope.PublishAsync(raw), raw);
        var toAccept = await scope.Db.PlaylistSourceOccurrences.AsTracking()
            .Where(item => item.Position <= 1).OrderBy(item => item.Position).ToListAsync();
        foreach (var row in toAccept)
        {
            row.HasReceipt = true;
            row.AcceptedExternalId = row.ExternalId;
            row.AcceptedRemoteItemId = row.RemoteItemId;
            row.AcceptedEntryId = row.EntryId;
            row.AcceptedService = scope.Link.Service;
        }
        await scope.Db.SaveChangesAsync();
        scope.Db.ChangeTracker.Clear();

        var shrunk = scope.Read(Slot("replacement-a", 0, "item-replacement-a"));
        await scope.ClassifyAsync(await scope.PublishAsync(shrunk, Now.AddSeconds(1)), shrunk);
        var active = Assert.Single(await scope.RowsAsync());
        Assert.Equal(("replacement-a", "video-a", scope.HeldEntry.Id),
            (active.ExternalId, active.AcceptedExternalId, active.AcceptedEntryId));
        var parked = await scope.Db.PlaylistSourceOccurrences.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(row => row.ReceiptOnly);
        Assert.Equal(1, parked.Position);
        Assert.True(parked.HasReceipt);
        Assert.Equal(("video-b", "item-b", scope.BoundEntry.Id, "youtube"),
            (parked.AcceptedExternalId, parked.AcceptedRemoteItemId, parked.AcceptedEntryId, parked.AcceptedService));
        Assert.Null(parked.ExternalId);
        Assert.Null(parked.RemoteItemId);
        Assert.False(parked.IsAvailable);
        Assert.Null(parked.EntryId);
        Assert.Null(parked.IssueCode);
        Assert.Null(parked.CandidateTrackId);
        Assert.False(await scope.Db.PlaylistSourceOccurrences.IgnoreQueryFilters().AnyAsync(row => row.Position == 2));

        var grown = scope.Read(shrunk.Tracks[0], Slot("replacement-b", 1, "item-replacement-b"));
        await scope.ClassifyAsync(await scope.PublishAsync(grown, Now.AddSeconds(2)), grown);
        var reactivated = (await scope.RowsAsync())[1];
        Assert.False(reactivated.ReceiptOnly);
        Assert.True(reactivated.HasReceipt);
        Assert.Equal(("replacement-b", "video-b", "item-b", scope.BoundEntry.Id),
            (reactivated.ExternalId, reactivated.AcceptedExternalId, reactivated.AcceptedRemoteItemId, reactivated.AcceptedEntryId));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public async Task RejectedCaptureLeavesPreviousGenerationIntact(string database)
    {
        await using var scope = await Scope.CreateAsync(database, "spotify");
        var raw = scope.Read(Slot("a", 0), Slot("a", 1), Slot("b", 2));
        var generation = await scope.PublishAsync(raw);

        foreach (var invalid in new[]
        {
            raw with { IsComplete = false },
            raw with { Tracks = [Slot("a", 0), Slot("b", 2)] },
            raw with { Tracks = [Slot("a", 1), Slot("b", 0)] },
            raw with { Tracks = [Slot("a", 0, available: false)] },
            raw with { Id = "different-playlist" }
        })
            await Assert.ThrowsAsync<PlatformApiException>(() => scope.PublishAsync(invalid, Now.AddSeconds(1)));
        await Assert.ThrowsAsync<PlatformApiException>(() => scope.PublishAsync(scope.Read(), Now.AddTicks(-1)));

        var account = await scope.Db.ConnectedServiceAccounts.SingleAsync();
        account.TokenVersion++;
        await scope.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<PlatformApiException>(() => scope.PublishAsync(scope.Read(), Now.AddSeconds(1)));
        scope.Account = scope.Account with { TokenVersion = account.TokenVersion };
        account.ConnectionState = "disconnected";
        await scope.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<PlatformApiException>(() => scope.PublishAsync(scope.Read(), Now.AddSeconds(1)));
        account.ConnectionState = "connected";
        scope.Link.State = "unlinked";
        await scope.Db.SaveChangesAsync();
        scope.Link.State = "active";
        await Assert.ThrowsAsync<PlatformApiException>(() => scope.PublishAsync(scope.Read(), Now.AddSeconds(1)));

        Assert.Equal(generation, (await scope.LatestAsync()).Generation);
        Assert.Equal(new[] { "a", "a", "b" }, (await scope.RowsAsync()).Select(item => item.ExternalId));
        Assert.Equal(("baseline", "pending"), await scope.Db.ServicePlaylistMappings.AsNoTracking()
            .Select(link => new ValueTuple<string?, string?>(link.BaselineJson, link.PendingWriteJson)).SingleAsync());
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public async Task AFailedFinalAccountCheckRollsBackUpdatedAndInsertedRows(string database)
    {
        var accountLock = new RejectAccountLock();
        await using var scope = await Scope.CreateAsync(database, "spotify", accountLock);
        var generation = await scope.PublishAsync(scope.Read(Slot("a", 0), Slot("b", 1)));
        accountLock.Reject = true;
        await Assert.ThrowsAsync<PlatformApiException>(() => scope.PublishAsync(
            scope.Read(Slot("replacement", 0), Slot("a", 1), Slot("new", 2)), Now.AddSeconds(1)));
        Assert.True(accountLock.Rejected);
        Assert.Equal(generation, (await scope.LatestAsync()).Generation);
        Assert.Equal(new[] { "a", "b" }, (await scope.RowsAsync()).Select(item => item.ExternalId));
    }

    [Fact]
    public async Task ConcurrentCapturesLeaveTheNewerGenerationPublished()
    {
        await using var scope = await Scope.CreateAsync("postgres", "spotify");
        await using var competing = PlaylistReadIngestion.CreateContext(scope.Db);
        var older = TryPublishOlderAsync();
        var newer = await scope.PublishAsync(scope.Read(Slot("newer", 0), Slot("second", 1)), Now.AddSeconds(1));
        await older;
        Assert.Equal(newer, (await scope.LatestAsync()).Generation);
        Assert.Equal(new[] { "newer", "second" }, (await scope.RowsAsync()).Select(item => item.ExternalId));

        async Task TryPublishOlderAsync()
        {
            try
            {
                await PlaylistMembershipStore.PublishAsync(competing, scope.Link, scope.Account,
                    scope.Read(Slot("older", 0)), Now, CancellationToken.None);
            }
            catch (PlatformApiException exception) when (exception.DiagnosticReason == "membership.stale_capture")
            {
                // The newer read won the mapping lock.
            }
        }
    }

    [Theory]
    [InlineData("sqlite", "spotify", PlaylistReadConflicts.SpotifyRecording, PlaylistSyncIssue.RecordingConflict)]
    [InlineData("sqlite", "youtube", PlaylistReadConflicts.YouTubeDuplicate, PlaylistSyncIssue.DuplicateMatch)]
    [InlineData("postgres", "youtube", PlaylistReadConflicts.YouTubeDuplicate, PlaylistSyncIssue.DuplicateMatch)]
    [InlineData("memory", "spotify", PlaylistReadConflicts.SpotifyRecording, PlaylistSyncIssue.RecordingConflict)]
    public async Task ClassifiesExactHeldAndBoundSlotsWithoutAssigningCandidate(string database, string service,
        string reason, string issue)
    {
        var commands = new OccurrenceWrites();
        await using var scope = await Scope.CreateAsync(database, service, commands);
        var raw = scope.Read(Slot("held", 0, "item-a"), Slot("bound", 1, "item-b"),
            Slot("foreign", 2, "item-c"), Slot("!unavailable:item-d", 3, "item-d", false));
        var generation = await scope.PublishAsync(raw);
        var a = scope.Bind(raw.Tracks[0], scope.HeldEntry);
        var b = scope.Bind(raw.Tracks[1], scope.BoundEntry);
        var c = scope.Bind(raw.Tracks[2], scope.ForeignEntry);
        var candidate = scope.BoundEntry.TrackId;
        var receipt = PlaylistSyncItem.From(a, service) with { RemoteItemId = a.RemoteItemId };
        var held = new PlaylistReadScope(scope.Link.UserId, scope.Link.ConnectedServiceAccountId,
            scope.Link.ExternalAccountId, service, scope.Link.ServicePlaylistId, null)
        {
            Held = new(receipt, reason, candidate)
        };
        var materialized = raw with
        {
            Tracks = [a with { ReadScope = held, DestinationBinding = null, TrackId = null, ObservationId = null },
                b, c, raw.Tracks[3]]
        };
        Assert.False((await scope.LatestAsync()).IsClassified);
        await scope.ClassifyAsync(generation, materialized);
        Assert.True((await scope.LatestAsync()).IsClassified);
        var classifiedVersions = await scope.OccurrenceVersionsAsync();
        commands.Count = 0;
        await scope.ClassifyAsync(generation, materialized);
        Assert.Equal(database == "postgres" ? 1 : 0, commands.Count);
        Assert.Equal(classifiedVersions, await scope.OccurrenceVersionsAsync());

        var rows = await scope.RowsAsync();
        Assert.Equal((scope.HeldEntry.Id, issue, candidate), (rows[0].EntryId, rows[0].IssueCode, rows[0].CandidateTrackId));
        Assert.Equal(scope.BoundEntry.Id, rows[1].EntryId);
        Assert.Null(rows[2].EntryId);
        Assert.Null(rows[3].EntryId);
        Assert.Equal(scope.HeldEntry.TrackId, await scope.Db.PlaylistEntries.AsNoTracking().Where(entry => entry.Id == scope.HeldEntry.Id)
            .Select(entry => entry.TrackId).SingleAsync());

        await Assert.ThrowsAsync<PlatformApiException>(() => scope.ClassifyAsync(generation,
            materialized with { Revision = "new-revision" }));
        await Assert.ThrowsAsync<PlatformApiException>(() => scope.ClassifyAsync(generation, materialized with
        {
            Tracks = [materialized.Tracks[0], materialized.Tracks[1], materialized.Tracks[3] with { Position = 2 },
                materialized.Tracks[2] with { Position = 3 }]
        }));
        await Assert.ThrowsAsync<PlatformApiException>(() => scope.ClassifyAsync(generation, materialized with
        {
            Tracks = [materialized.Tracks[0], b with { IsAvailable = false }, c, raw.Tracks[3]], UnavailableItemCount = 2
        }));
        if (service == "youtube")
            await Assert.ThrowsAsync<PlatformApiException>(() => scope.ClassifyAsync(generation, materialized with
            {
                Tracks = [materialized.Tracks[0] with { RemoteItemId = "substitute-item" }, b, c, raw.Tracks[3]]
            }));
        await Assert.ThrowsAsync<PlatformApiException>(() => scope.ClassifyAsync(generation, materialized with
        {
            Tracks = [materialized.Tracks[0] with { ReadScope = held with
                { Held = held.Held! with { Receipt = receipt with { ExternalId = "other-id" } } } }, b, c, raw.Tracks[3]]
        }));
        Assert.Equal(issue, (await scope.RowsAsync())[0].IssueCode);
        var stale = receipt with { ObservationId = Guid.NewGuid() };
        await Assert.ThrowsAsync<PlatformApiException>(() => scope.ClassifyAsync(generation, materialized with
        {
            Tracks = [materialized.Tracks[0] with { ReadScope = held with
                { Held = held.Held! with { Receipt = stale } } }, b, c, raw.Tracks[3]]
        }));
        Assert.Equal(scope.HeldEntry.Id, (await scope.RowsAsync())[0].EntryId);

        // A newly published capture cannot present the previous hold as current.
        var unclassified = await scope.PublishAsync(raw, Now.AddSeconds(1));
        Assert.False((await scope.LatestAsync()).IsClassified);
        Assert.All(await scope.RowsAsync(), row => Assert.Null(row.IssueCode));
        await scope.ClassifyAsync(unclassified, materialized);
        Assert.Equal(issue, (await scope.RowsAsync())[0].IssueCode);

        // A changed generation with the same ordinal cannot inherit the previous issue.
        await scope.PublishAsync(scope.Read(Slot("different", 0, "item-a")), Now.AddSeconds(2));
        Assert.Null(Assert.Single(await scope.RowsAsync()).IssueCode);
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    [InlineData("memory")]
    public async Task ReusesOnlyPlainOrderHintsWhenSlotsMoveInTheSameScope(string database)
    {
        await using var scope = await Scope.CreateAsync(database, "youtube");
        var first = scope.Bind(Slot("first", 0, "item-a"), scope.HeldEntry);
        var second = scope.Bind(Slot("second", 1, "item-b"), scope.BoundEntry);
        var raw = scope.Read(first, second);
        await scope.ClassifyAsync(await scope.PublishAsync(raw), raw);

        var shifted = scope.Read(Slot("new", 0, "item-new"), first with { Position = 1 }, second with { Position = 2 });
        var generation = await scope.PublishAsync(shifted, Now.AddSeconds(1));
        Assert.False((await scope.LatestAsync()).IsClassified);
        Assert.Equal(new Guid?[] { null, scope.HeldEntry.Id, scope.BoundEntry.Id },
            (await scope.RowsAsync()).Select(row => row.EntryId));
        await scope.ClassifyAsync(generation, shifted);
        var account = await scope.Db.ConnectedServiceAccounts.SingleAsync();
        account.TokenVersion++;
        await scope.Db.SaveChangesAsync();
        scope.Account = scope.Account with { TokenVersion = account.TokenVersion };

        await scope.PublishAsync(shifted, Now.AddSeconds(2));
        Assert.False((await scope.LatestAsync()).IsClassified);
        Assert.All(await scope.RowsAsync(), row => Assert.Null(row.EntryId));
        await Assert.ThrowsAsync<PlatformApiException>(() => scope.ClassifyAsync(generation, shifted));
    }

    [PostgresFact]
    public async Task LargeShiftUsesOneOccurrenceWriteAndReclassificationChangesOnlyNewLocalAssignments()
    {
        const int size = 1024;
        var commands = new OccurrenceWrites();
        await using var scope = await Scope.CreateAsync("postgres", "youtube", commands);
        var tracks = Enumerable.Range(0, size).Select(index => Slot($"video-{index}", index, $"item-{index}")).ToArray();
        tracks[0] = scope.Bind(tracks[0], scope.BoundEntry);
        var original = scope.Read(tracks);
        await scope.ClassifyAsync(await scope.PublishAsync(original), original);

        var originalVersions = await scope.OccurrenceVersionsAsync();
        tracks[^1] = Slot("replacement", size - 1, "item-replacement");
        commands.Reset();
        await scope.PublishAsync(scope.Read(tracks), Now.AddSeconds(1));
        Assert.Equal(1, commands.Count);
        var replacementVersions = await scope.OccurrenceVersionsAsync();
        Assert.Equal(originalVersions.Take(size - 1), replacementVersions.Take(size - 1));
        Assert.NotEqual(originalVersions[^1], replacementVersions[^1]);

        commands.Reset();
        var incoming = Slot("inserted", 0, "item-inserted");
        var shifted = scope.Read([incoming, .. tracks.Select((track, index) => track with { Position = index + 1 })]);
        var generation = await scope.PublishAsync(shifted, Now.AddSeconds(2));
        Assert.Equal(1, commands.Count);
        Assert.InRange(commands.Total, 1, 7);
        Assert.Equal(2, commands.RowLocks);
        Assert.Equal(0, commands.ScopeUpdates);
        var versions = await scope.OccurrenceVersionsAsync();

        commands.Reset();
        await scope.ClassifyAsync(generation, shifted);
        Assert.Equal(1, commands.Count);
        Assert.InRange(commands.Total, 1, 8);
        Assert.Equal(0, commands.OccurrenceLoads);
        Assert.Equal(1, commands.EntryLoads);
        Assert.Equal(0, commands.ScopeUpdates);
        Assert.Equal(versions, await scope.OccurrenceVersionsAsync());

        var added = new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = scope.Link.UserId, PlaylistId = scope.Link.PlaylistId,
            TrackId = scope.BoundEntry.TrackId, Position = 2
        };
        scope.Db.PlaylistEntries.Add(added);
        await scope.Db.SaveChangesAsync();
        commands.Reset();
        var materialized = shifted with { Tracks = [scope.Bind(incoming, added), .. shifted.Tracks.Skip(1)] };
        await scope.ClassifyAsync(generation, materialized);
        Assert.Equal(1, commands.Count);
        Assert.InRange(commands.Total, 1, 7);
        Assert.Equal(0, commands.OccurrenceLoads);
        Assert.Equal(1, commands.EntryLoads);
        var updated = await scope.OccurrenceVersionsAsync();
        Assert.NotEqual(versions[0], updated[0]);
        Assert.Equal(versions.Skip(1), updated.Skip(1));
        Assert.Equal(added.Id, (await scope.RowsAsync())[0].EntryId);
    }

    [Fact]
    public async Task ShiftedSpotifyRepeatsDoNotReuseAmbiguousOrderHints()
    {
        await using var scope = await Scope.CreateAsync("sqlite", "spotify");
        var first = scope.Bind(Slot("repeated", 0), scope.HeldEntry);
        var second = scope.Bind(Slot("repeated", 1), scope.BoundEntry);
        var original = scope.Read(first, second);
        await scope.ClassifyAsync(await scope.PublishAsync(original), original);
        Assert.Equal(new Guid?[] { scope.HeldEntry.Id, scope.BoundEntry.Id },
            (await scope.RowsAsync()).Select(row => row.EntryId));

        await scope.PublishAsync(scope.Read(Slot("another", 0), first with { Position = 1 }, second with { Position = 2 }),
            Now.AddSeconds(1));
        Assert.All(await scope.RowsAsync(), row => Assert.Null(row.EntryId));
    }

    [PostgresFact]
    public async Task ShiftedMembershipPublishesWhileAnOptionalHintEntryIsLocked()
    {
        await using var scope = await Scope.CreateAsync("postgres", "youtube");
        var bound = scope.Bind(Slot("video", 0, "item"), scope.BoundEntry);
        var original = scope.Read(bound);
        await scope.ClassifyAsync(await scope.PublishAsync(original), original);

        await using var competing = PlaylistReadIngestion.CreateContext(scope.Db);
        var shifted = scope.Read(Slot("inserted", 0, "item-inserted"), bound with { Position = 1 });
        var generation = await new PlaylistSyncCoordinator.PlaylistTransactionStrategy(competing).ExecuteAsync(async () =>
        {
            await using var transaction = await competing.Database.BeginTransactionAsync();
            await competing.Database.SqlQuery<Guid>($"""
                SELECT "Id" AS "Value" FROM "PlaylistEntries" WHERE "Id" = {scope.BoundEntry.Id} FOR UPDATE
                """).ToListAsync();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return await PlaylistMembershipStore.PublishAsync(scope.Db, scope.Link, scope.Account,
                shifted, Now.AddSeconds(1), timeout.Token);
        });
        Assert.All(await scope.RowsAsync(), row => Assert.Null(row.EntryId));
        await scope.ClassifyAsync(generation, shifted);
        Assert.Equal(scope.BoundEntry.Id, (await scope.RowsAsync())[1].EntryId);
    }

    [Fact]
    public async Task CrossServiceOrderAnnotationNeedsOneRecordingOnBothSidesAndDefersToAnExactReceipt()
    {
        await using var scope = await Scope.CreateAsync("sqlite", "youtube");
        var local = scope.BoundEntry;
        var first = Slot("one", 0, "item-one") with { TrackId = local.TrackId, ObservationId = Guid.NewGuid() };
        var second = Slot("two", 1, "item-two") with { TrackId = local.TrackId };
        var single = scope.Read(first);
        await scope.ClassifyAsync(await scope.PublishAsync(single), single);
        Assert.Equal(local.Id, Assert.Single(await scope.RowsAsync()).EntryId);

        var twice = scope.Read(first, second);
        var generation = await scope.PublishAsync(twice);
        await scope.ClassifyAsync(generation, twice);
        Assert.All(await scope.RowsAsync(), row => Assert.Null(row.EntryId));

        await scope.ClassifyAsync(generation, scope.Read(first, scope.Bind(second, local)));
        Assert.Collection(await scope.RowsAsync(), row => Assert.Null(row.EntryId), row => Assert.Equal(local.Id, row.EntryId));

        scope.Db.PlaylistEntries.Add(new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = local.OwnerUserId, PlaylistId = local.PlaylistId,
            TrackId = local.TrackId, Position = 2
        });
        await scope.Db.SaveChangesAsync();
        await scope.ClassifyAsync(await scope.PublishAsync(single), single);
        Assert.Null(Assert.Single(await scope.RowsAsync()).EntryId);
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("postgres")]
    public async Task MappingDeletionCascadesOnlyToMembership(string database)
    {
        await using var scope = await Scope.CreateAsync(database, "youtube");
        var raw = scope.Read(Slot("video", 0, "item"));
        var generation = await scope.PublishAsync(raw);
        await scope.ClassifyAsync(generation, raw with { Tracks = [scope.Bind(raw.Tracks[0], scope.BoundEntry)] });
        Assert.Equal(scope.BoundEntry.Id, Assert.Single(await scope.RowsAsync()).EntryId);
        await scope.Db.PlaylistEntries.Where(entry => entry.Id == scope.BoundEntry.Id).ExecuteDeleteAsync();
        Assert.Null(Assert.Single(await scope.RowsAsync()).EntryId);
        await scope.ClassifyAsync(generation, raw with { Tracks = [scope.Bind(raw.Tracks[0], scope.HeldEntry)] });
        Assert.Equal(scope.HeldEntry.Id, Assert.Single(await scope.RowsAsync()).EntryId);
        scope.Db.PlaylistSourceOccurrences.Add(new PlaylistSourceOccurrence
        {
            MappingId = scope.Link.Id, Position = 1, ReceiptOnly = true, HasReceipt = true, AcceptedExternalId = "accepted"
        });
        await scope.Db.SaveChangesAsync();

        await scope.Db.ServicePlaylistMappings.Where(link => link.Id == scope.Link.Id).ExecuteDeleteAsync();
        Assert.Empty(await scope.Db.PlaylistSourceSnapshots.ToListAsync());
        Assert.Empty(await scope.Db.PlaylistSourceOccurrences.IgnoreQueryFilters().ToListAsync());
        Assert.True(await scope.Db.PlaylistEntries.AnyAsync(entry => entry.Id == scope.HeldEntry.Id));
    }

    private static PlaylistRemoteTrack Slot(string id, int position, string? itemId = null, bool available = true)
        => new(id, null, null, PrivateTitle, position, available, RemoteItemId: itemId);

    private static void AssertSlot(PlaylistSourceOccurrence row, int position, string id, string? itemId, bool available)
        => Assert.Equal((position, id, itemId, available), (row.Position, row.ExternalId, row.RemoteItemId, row.IsAvailable));

    private sealed class OccurrenceWrites : DbCommandInterceptor
    {
        public int Count { get; set; }
        public int RowLocks { get; private set; }
        public int ScopeUpdates { get; private set; }
        public int OccurrenceLoads { get; private set; }
        public int EntryLoads { get; private set; }
        public int Total { get; private set; }

        public void Reset() => Count = RowLocks = ScopeUpdates = OccurrenceLoads = EntryLoads = Total = 0;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            CountCommand(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            CountCommand(command);
            return ValueTask.FromResult(result);
        }

        private void CountCommand(DbCommand command)
        {
            Total++;
            var sql = command.CommandText;
            if (sql.Contains("FOR UPDATE", StringComparison.Ordinal)
                || sql.Contains("FOR NO KEY UPDATE", StringComparison.Ordinal)) RowLocks++;
            if (sql.StartsWith("UPDATE \"ServicePlaylistMappings\"", StringComparison.Ordinal)
                || sql.StartsWith("UPDATE \"ConnectedServiceAccounts\"", StringComparison.Ordinal)) ScopeUpdates++;
            if (sql.StartsWith("SELECT", StringComparison.Ordinal)
                && sql.Contains("FROM \"PlaylistEntries\"", StringComparison.Ordinal)) EntryLoads++;
            if (!sql.Contains("\"PlaylistSourceOccurrences\"", StringComparison.Ordinal)) return;
            if (sql.StartsWith("SELECT", StringComparison.Ordinal)) OccurrenceLoads++;
            else Count++;
        }
    }

    private sealed class RejectAccountLock : DbCommandInterceptor
    {
        public bool Reject { get; set; }
        public bool Rejected { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Reject || !command.CommandText.Contains("FROM \"ConnectedServiceAccounts\"", StringComparison.Ordinal)
                || !command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal))
                return ValueTask.FromResult(result);
            Rejected = true;
            var empty = new System.Data.DataTable();
            empty.Columns.Add("Value", typeof(int));
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(empty.CreateDataReader()));
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Reject || eventData.CommandSource != CommandSource.ExecuteUpdate
                || !command.CommandText.StartsWith("UPDATE \"ConnectedServiceAccounts\"", StringComparison.Ordinal))
                return ValueTask.FromResult(result);
            Rejected = true;
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(0));
        }
    }

    private sealed class Scope(ApplicationDbContext db, ServicePlaylistMapping link, PlaylistReadAccount account,
        PlaylistEntry heldEntry, PlaylistEntry boundEntry, PlaylistEntry foreignEntry, SqliteConnection? sqlite,
        PostgresTestSchema? postgres) : IAsyncDisposable
    {
        internal ApplicationDbContext Db { get; } = db;
        internal ServicePlaylistMapping Link { get; } = link;
        internal PlaylistReadAccount Account { get; set; } = account;
        internal PlaylistEntry HeldEntry { get; } = heldEntry;
        internal PlaylistEntry BoundEntry { get; } = boundEntry;
        internal PlaylistEntry ForeignEntry { get; } = foreignEntry;

        internal static async Task<Scope> CreateAsync(string database, string service, IInterceptor? interceptor = null)
        {
            SqliteConnection? sqlite = null;
            PostgresTestSchema? postgres = null;
            var builder = new DbContextOptionsBuilder<ApplicationDbContext>();
            if (database == "sqlite")
            {
                sqlite = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
                await sqlite.OpenAsync();
                builder.UseSqlite(sqlite);
            }
            else if (database == "postgres")
                postgres = await PostgresTestSchema.CreateAsync(interceptor: interceptor);
            else builder.UseInMemoryDatabase(Guid.NewGuid().ToString());
            if (interceptor is not null) builder.AddInterceptors(interceptor);
            var db = postgres?.Db ?? new ApplicationDbContext(builder.Options);
            if (sqlite is not null) await db.Database.EnsureCreatedAsync();

            var user = TestUserFactory.Create(1, "membership@example.test");
            var playlist = new Playlist { Id = Guid.NewGuid(), UserId = user.Id, Name = PrivateTitle };
            var other = new Playlist { Id = Guid.NewGuid(), UserId = user.Id, Name = PrivateTitle };
            var account = new ConnectedServiceAccount
            {
                Id = 20, UserId = user.Id, Service = service, ExternalAccountId = "account", TokenVersion = 2
            };
            var link = new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = user.Id, ConnectedServiceAccountId = account.Id,
                Service = service, ExternalAccountId = account.ExternalAccountId, ServicePlaylistId = "remote-id",
                SyncMode = "bidirectional", BaselineJson = "baseline", PendingWriteJson = "pending"
            };
            var track = new Track { Id = Guid.NewGuid() };
            var original = new Track { Id = Guid.NewGuid() };
            var observation = new TrackObservation
            {
                Id = Guid.NewGuid(), OwnerUserId = user.Id, SourceType = service, ExternalId = "held", Title = PrivateTitle,
                TrackId = service == "spotify" ? original.Id : track.Id, MatchStatus = TrackMatchingStatuses.Matched,
                InputKind = ObservationInputKind.Private
            };
            var held = new PlaylistEntry
            {
                Id = Guid.NewGuid(), OwnerUserId = user.Id, PlaylistId = playlist.Id,
                TrackId = service == "spotify" ? original.Id : null, TrackObservationId = observation.Id
            };
            var bound = new PlaylistEntry
            {
                Id = Guid.NewGuid(), OwnerUserId = user.Id, PlaylistId = playlist.Id, Position = 1, TrackId = track.Id
            };
            var foreign = new PlaylistEntry { Id = Guid.NewGuid(), OwnerUserId = user.Id, PlaylistId = other.Id };
            db.AddRange(user, playlist, other, account, link, track, original, observation, held, bound, foreign);
            await db.SaveChangesAsync();
            return new Scope(db, link, new(new(user.Id, account.Id, account.ExternalAccountId),
                service, account.ExternalAccountId, account.TokenVersion), held, bound, foreign, sqlite, postgres);
        }

        internal PlaylistRemoteSnapshot Read(params PlaylistRemoteTrack[] tracks)
            => new(Link.ServicePlaylistId, PrivateTitle, tracks, "revision",
                UnavailableItemCount: tracks.Count(item => !item.IsAvailable)) { ArtworkUrl = PrivateTitle };

        internal PlaylistRemoteTrack Bind(PlaylistRemoteTrack slot, PlaylistEntry entry)
            => slot with { TrackId = entry.TrackId, ObservationId = entry.TrackObservationId,
                DestinationBinding = PlaylistDestinationBinding.From(Link, entry) };

        internal Task<Guid> PublishAsync(PlaylistRemoteSnapshot snapshot, DateTimeOffset? now = null)
            => PlaylistMembershipStore.PublishAsync(Db, Link, Account, snapshot, now ?? Now, CancellationToken.None);

        internal Task ClassifyAsync(Guid generation, PlaylistRemoteSnapshot materialized)
            => PlaylistMembershipStore.ClassifyAsync(Db, Link, Account, generation, materialized, CancellationToken.None);

        internal Task<PlaylistSourceSnapshot> LatestAsync() => Db.PlaylistSourceSnapshots.AsNoTracking().SingleAsync();

        internal Task<List<PlaylistSourceOccurrence>> RowsAsync()
            => Db.PlaylistSourceOccurrences.AsNoTracking().OrderBy(item => item.Position).ToListAsync();

        internal Task<List<string>> OccurrenceVersionsAsync() => Db.Database.IsNpgsql()
            ? Db.Database.SqlQuery<string>($"""
                SELECT xmin::text AS "Value" FROM "PlaylistSourceOccurrences"
                WHERE "MappingId" = {Link.Id} ORDER BY "Position"
                """).ToListAsync()
            : Task.FromResult(new List<string>());

        public async ValueTask DisposeAsync()
        {
            if (postgres is not null) await postgres.DisposeAsync();
            else await Db.DisposeAsync();
            if (sqlite is not null) await sqlite.DisposeAsync();
        }
    }
}
