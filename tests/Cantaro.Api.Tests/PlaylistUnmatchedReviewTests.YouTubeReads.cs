using System.Data.Common;
using System.Net;
using System.Text;
using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Google.Apis.Http;
using Google.Apis.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class PlaylistUnmatchedReviewYouTubeReadsTests : PlaylistUnmatchedReviewTestBase
{
    [Theory]
    [InlineData(false, "new", false)]
    [InlineData(true, "new", false)]
    [InlineData(true, "leased", false)]
    [InlineData(true, "capped", false)]
    [InlineData(true, "new", true)]
    public async Task ProductionYouTubeRead_RecoversExactOwnedPublicReference(bool invalidated, string queue, bool acknowledgedCopies)
    {
        const string videoId = "original-source";
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var (observation, receipt) = SeedBoundReference(scope, videoId, invalidated);
        List<PlaylistSyncItem> baseline = acknowledgedCopies
            ? [receipt with { RemoteItemId = "item-0" }, receipt with { RemoteItemId = "item-1" }]
            : [receipt];
        scope.Link.BaselineJson = new PlaylistSyncBaseline(baseline).Serialize();
        var retryAt = DateTime.UtcNow.AddHours(1);
        var leaseId = Guid.NewGuid();
        if (queue == "capped") observation.MatchAttemptCount = new TrackMatchingOptions().MaximumAutomaticAttempts;
        if (queue == "leased")
            scope.Db.TrackMatchQueueItems.Add(new TrackMatchQueueItem
            {
                TrackObservationId = observation.Id, RetryCount = 2,
                NextAttemptAt = retryAt, LeaseId = leaseId, LeaseExpiresAt = retryAt
            });
        await scope.Db.SaveChangesAsync();

        using var handler = new ProductionYouTubeReadHandler(scope.Playlist.Name)
        {
            RemoteIds = [videoId, videoId], PrivatePlaylistPositions = [0]
        };
        await using var services = CreateCatalogServices(scope);
        await using var db = scope.NewContext();
        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
        var provider = CreateYouTubeReadProvider(db, handler, CreateCatalogStore(services));
        var snapshot = await provider.ReadAsync(account, "playlist", default);
        Assert.False(snapshot.Tracks[0].IsAvailable);
        var readable = snapshot.Tracks[1];
        Assert.True(readable.IsAvailable);
        Assert.Equal("item-1", readable.RemoteItemId);
        Assert.Equal(observation.Id, readable.ObservationId);
        Assert.Null(readable.TrackId);
        Assert.Null(readable.DestinationBinding);
        Assert.Equal(new PlaylistReadScope(scope.UserId, account.ConnectedServiceAccountId,
            "account", "youtube", "playlist", null), readable.ReadScope);
        Assert.Equal(1, handler.VideoReads);

        var saved = await db.TrackObservations.AsNoTracking().Include(item => item.ProviderCatalogItem)
            .SingleAsync(item => item.Id == observation.Id);
        Assert.Equal(ObservationInputKind.Public, saved.InputKind);
        Assert.Equal("Provider song", ObservationInput.Read(saved, scope.UserId, DateTimeOffset.UtcNow)?.Title);
        Assert.Equal(observation.MatchProvenanceJson, saved.MatchProvenanceJson);
        Assert.Equal(observation.LastMatchAttemptedAt, saved.LastMatchAttemptedAt);
        Assert.Equal(observation.MatchAttemptCount, saved.MatchAttemptCount);
        Assert.Null(saved.TrackId);
        Assert.Null(saved.AcceptedCandidateId);
        Assert.Null(saved.Title);
        Assert.Null(saved.PrivateInputJson);
        Assert.Equal(RecordingAssociationState.Unknown, saved.ProviderCatalogItem!.AssociationState);
        Assert.Null(saved.ProviderCatalogItem.TrackId);
        Assert.Equal(1, await db.Tracks.CountAsync());

        var link = await db.ServicePlaylistMappings.Include(item => item.ConnectedServiceAccount).SingleAsync();
        var savedBaseline = await PlaylistReceiptStore.ReadAsync(db, link, default);
        Assert.Equal(baseline, savedBaseline!.Items);
        Assert.Empty(PlaylistMatchingProgress.Read(link.MatchingProgressJson));
        Assert.Single(await db.PlaylistExportAttempts.ToListAsync());
        var rebound = await PlaylistDestinationReadBindings.BindAsync(db, link, account,
            [PlaylistSyncItem.From(readable, "youtube")], default);
        Assert.Equal(receipt, Assert.Single(rebound) with { RemoteItemId = null });

        var jobs = await db.TrackMatchQueueItems.AsNoTracking().ToListAsync();
        if (queue == "capped") Assert.Empty(jobs);
        else
        {
            var job = Assert.Single(jobs);
            Assert.Equal(observation.Id, job.TrackObservationId);
            if (queue == "new")
            {
                var claim = await new TrackMatchQueue(db, TimeProvider.System).TryClaimNextAsync(default);
                Assert.Equal(observation.Id, claim?.ObservationId);
                Assert.Equal(observation.MatchAttemptCount, claim?.RetryCount);
            }
            else
            {
                Assert.Equal(retryAt, job.NextAttemptAt);
                Assert.Equal(retryAt, job.LeaseExpiresAt);
                Assert.Equal(leaseId, job.LeaseId);
                Assert.Equal(2, job.RetryCount);
            }
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task LegacyYouTubeRetry_DefersLocalMatchingThatWouldCollapseAnExistingEntry(
        bool duringRead, bool notMusic, bool removeLocal)
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var source = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = scope.UserId,
            SourceType = duringRead ? "youtube" : "spotify", ExternalId = duringRead ? "added" : "second-source",
            Title = "Everything Goes On", Artist = "Porter Robinson", DurationSeconds = 160,
            InputKind = ObservationInputKind.Private, MatchStatus = notMusic ? TrackMatchingStatuses.NotMusic : TrackMatchingStatuses.Pending
        };
        var unresolved = new PlaylistEntry
        {
            Id = Guid.NewGuid(), PlaylistId = scope.Playlist.Id, OwnerUserId = scope.UserId,
            TrackObservation = source, Position = 1, SourceService = source.SourceType
        };
        var original = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = scope.UserId, SourceType = "youtube", ExternalId = "original",
            TrackId = scope.Entry.TrackId, InputKind = ObservationInputKind.Reference, MatchStatus = TrackMatchingStatuses.Matched
        };
        scope.Db.AddRange(unresolved, original);
        if (!duringRead) scope.Db.Add(CatalogFixture.Associate(new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = "spotify", ExternalId = source.ExternalId,
            VisibilityState = CatalogVisibility.Public, VerificationMethod = CatalogVerificationMethods.SpotifyApplication,
            VerifiedAt = DateTimeOffset.UtcNow.AddDays(-1), RevalidateAfter = DateTimeOffset.UtcNow.AddDays(1),
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts { Title = source.Title, Artist = source.Artist }),
            Revision = 1
        }, scope.Entry.TrackId));
        var receipt = new PlaylistSyncItem(original.TrackId, original.Id, original.ExternalId, "youtube");
        scope.Link.BaselineJson = new PlaylistSyncBaseline([receipt], "before").Serialize();
        scope.Link.PendingWriteJson = new PlaylistSyncBaseline([receipt, new(null, source.Id, "planned", "youtube")]).Serialize();
        AddYouTubeExportAttempts(scope, ["original", "planned"]);
        await scope.Db.SaveChangesAsync();

        using var handler = new ProductionYouTubeReadHandler(scope.Playlist.Name) { RemoteIds = ["original", "added"] };
        await using var services = CreateCatalogServices(scope);
        var store = CreateCatalogStore(services);
        if (duringRead)
        {
            handler.RemoteIds = ["added"];
            await using var seed = scope.NewContext();
            var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
            await CreateYouTubeReadProvider(seed, handler, store).ReadAsync(account, "playlist", default);
            var catalog = await scope.Db.ProviderCatalogItems.SingleAsync(item => item.ExternalId == "added");
            CatalogFixture.Associate(catalog, scope.Entry.TrackId);
            await scope.Db.SaveChangesAsync();
            handler.RemoteIds = ["original", "added"];
        }

        Task SyncAsync(ApplicationDbContext db)
            => new PlaylistSyncCoordinator(db, [CreateYouTubeReadProvider(db, handler, store)],
                [new ProductionYouTubeReadWriter(handler)], TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance)
                .RunAsync(scope.UserId, scope.Playlist.Id, "youtube", default);

        for (var run = 0; run < 2; run++)
        {
            await using var db = scope.NewContext();
            await SyncAsync(db);

            var entries = await db.PlaylistEntries.AsNoTracking().ToDictionaryAsync(entry => entry.Id);
            Assert.Equal(duringRead ? 2 : 3, entries.Count);
            Assert.Equal(scope.Entry.TrackObservationId, entries[scope.Entry.Id].TrackObservationId);
            Assert.Equal(source.Id, entries[unresolved.Id].TrackObservationId);
            Assert.Null(entries[unresolved.Id].TrackId);
            Assert.Null(await db.TrackObservations.Where(item => item.Id == source.Id).Select(item => item.TrackId).SingleAsync());
            Assert.Equal(["original", "added"], handler.RemoteIds);
            var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
            Assert.Equal(duringRead ? "error" : notMusic ? "success" : "partial", link.LastSyncStatus);
            Assert.Equal(YouTubeRecoveryMode.None, PlaylistSyncBaseline.Parse(link.BaselineJson)!.YouTubeRecovery);
            if (duringRead)
            {
                Assert.Contains("combine existing playlist entries", link.LastError);
                Assert.Equal(scope.Link.PendingWriteJson, link.PendingWriteJson);
            }
        }

        if (duringRead) return;
        if (notMusic)
        {
            handler.RemoteIds = ["original"];
            await using var retry = scope.NewContext();
            await SyncAsync(retry);
            Assert.Equal("success", (await retry.ServicePlaylistMappings.AsNoTracking().SingleAsync()).LastSyncStatus);
            Assert.Equal(2, await retry.PlaylistEntries.CountAsync());
            return;
        }
        await using var worker = scope.NewContext();
        var target = scope.Entry.TrackId;
        if (removeLocal)
        {
            var local = new Track { Id = Guid.NewGuid() };
            worker.Tracks.Add(local);
            (await worker.PlaylistEntries.SingleAsync(item => item.Id == unresolved.Id)).TrackId = local.Id;
            target = local.Id;
            await worker.SaveChangesAsync();
        }
        var before = await worker.PlaylistEntries.OrderBy(item => item.Position).Select(item => item.Id).ToListAsync();
        var added = await worker.TrackObservations.SingleAsync(item => item.ExternalId == "added");
        Assert.True(await worker.TrackMatchQueueItems.AnyAsync(item => item.TrackObservationId == added.Id));
        var verified = await worker.ProviderCatalogItems.SingleAsync(item => item.ExternalId == "added");
        CatalogFixture.Associate(verified, target);
        await worker.SaveChangesAsync();
        var result = await new TrackMatchingService(worker, [], NullLogger<TrackMatchingService>.Instance)
            .ProcessObservationAsync(added.Id, default);
        Assert.Equal(target, result.TrackId);
        Assert.Equal(before, await worker.PlaylistEntries.OrderBy(item => item.Position).Select(item => item.Id).ToListAsync());
        await using var next = scope.NewContext();
        await SyncAsync(next);
        Assert.Equal(before, await next.PlaylistEntries.OrderBy(item => item.Position).Select(item => item.Id).ToListAsync());
        Assert.Equal(["original", "added"], handler.RemoteIds);
        // The exact YouTube occurrence is still there. Keep both playlist
        // entries while the newly matched recording belongs to another row.
        var partial = await next.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal("partial", partial.LastSyncStatus);
        Assert.Equal("duplicate_match", partial.LastSyncIssueCode);
        Assert.Null(partial.LastError);
        Assert.Null(partial.NextAttemptAt);
        Assert.Null(partial.PendingWriteJson);
        var held = await next.PlaylistSourceOccurrences.AsNoTracking().SingleAsync(slot => slot.IssueCode != null);
        Assert.Equal(("added", target, "duplicate_match"), (held.ExternalId, held.CandidateTrackId, held.IssueCode));
        var heldEntry = await next.PlaylistEntries.AsNoTracking().SingleAsync(row => row.Id == held.EntryId);
        Assert.Null(heldEntry.TrackId);
        Assert.Equal(added.Id, heldEntry.TrackObservationId);
        if (removeLocal)
        {
            await next.PlaylistEntries.Where(entry => entry.Id == unresolved.Id).ExecuteDeleteAsync();
            // Removing the local collision is insufficient if a different
            // video for the same recording appeared on YouTube meanwhile.
            handler.RemoteIds = ["another"];
            await using var seed = scope.NewContext();
            var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
            await CreateYouTubeReadProvider(seed, handler, store).ReadAsync(account, "playlist", default);
            CatalogFixture.Associate(await seed.ProviderCatalogItems.SingleAsync(item => item.ExternalId == "another"), target);
            await seed.SaveChangesAsync();
            handler.RemoteIds = ["original", "added", "another"];
            await using var conflict = scope.NewContext();
            await SyncAsync(conflict);
            Assert.Equal(["original", "added", "another"], handler.RemoteIds);
            Assert.Contains("combine existing playlist entries",
                (await conflict.ServicePlaylistMappings.AsNoTracking().SingleAsync()).LastError);
            Assert.Null((await conflict.PlaylistEntries.SingleAsync(row => row.TrackObservationId == added.Id)).TrackId);

            handler.RemoteIds = ["original", "added"];
            await using var retry = scope.NewContext();
            await SyncAsync(retry);
            Assert.Equal("success", (await retry.ServicePlaylistMappings.AsNoTracking().SingleAsync()).LastSyncStatus);
            var retained = await retry.PlaylistEntries.OrderBy(item => item.Position).ToListAsync();
            Assert.Equal(before.Where(id => id != unresolved.Id), retained.Select(item => item.Id));
            Assert.Equal(target, retained.Single(item => item.TrackObservationId == added.Id).TrackId);
            Assert.Equal(["original", "added"], handler.RemoteIds);
            return;
        }
        handler.RemoteIds = ["original"];
        await using var resumed = scope.NewContext();
        await SyncAsync(resumed);
        Assert.Equal("partial", (await resumed.ServicePlaylistMappings.AsNoTracking().SingleAsync()).LastSyncStatus);
        Assert.Equal([scope.Entry.Id, unresolved.Id],
            await resumed.PlaylistEntries.OrderBy(item => item.Position).Select(item => item.Id).ToListAsync());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    public async Task ProductionYouTubeRead_RecoversMixedLegacyReferencesWithPendingMembership(
        bool staleProgress, bool refreshed, bool remoteAddition)
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var oldTrack = new Track { Id = Guid.NewGuid() };
        var matched = AddSource("matched-reference", scope.Entry.TrackId);
        var invalidated = AddSource("invalidated-reference", oldTrack.Id);
        var pending = AddSource("pending-reference", null);
        var invalidatedEntry = AddEntry(invalidated, 1);
        var pendingEntry = AddEntry(pending, 2);
        var extra = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = scope.UserId, SourceType = "spotify", ExternalId = "local-source",
            TrackId = oldTrack.Id, MatchStatus = TrackMatchingStatuses.Matched
        };
        ObservationInput.SetPublic(extra, new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = "spotify", ExternalId = extra.ExternalId,
            VisibilityState = CatalogVisibility.Public, VerificationMethod = CatalogVerificationMethods.SpotifyApplication,
            VerifiedAt = DateTimeOffset.UtcNow.AddDays(-31), RevalidateAfter = DateTimeOffset.UtcNow.AddDays(refreshed ? 1 : -1),
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts { Title = "Spotify source" })
        });
        scope.Db.AddRange(oldTrack, extra);
        var extraEntry = AddEntry(extra, 3);
        var baseline = new PlaylistSyncBaseline([Receipt(matched), Receipt(invalidated), Receipt(pending)], "before");
        scope.Link.BaselineJson = baseline.Serialize();
        var planned = remoteAddition ? baseline.Items.AsEnumerable().Reverse() : baseline.Items;
        scope.Link.PendingWriteJson = new PlaylistSyncBaseline([.. planned,
            new(oldTrack.Id, extra.Id, "pending-only-video", "youtube")], remoteAddition ? null : "before").Serialize();
        if (staleProgress)
            scope.Link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(new()
            {
                [invalidatedEntry.Id] = PlaylistMatchingProgress.Create(scope.Link, invalidatedEntry, invalidated.ExternalId)
            });
        var originalProgress = scope.Link.MatchingProgressJson;
        ProviderRecordingAssociations.InvalidateResult(invalidated);
        invalidatedEntry.TrackId = null;
        AddYouTubeExportAttempts(scope, [matched.ExternalId, invalidated.ExternalId, pending.ExternalId, "pending-only-video"]);
        await scope.Db.SaveChangesAsync();

        using var handler = new ProductionYouTubeReadHandler(scope.Playlist.Name)
            { RemoteIds = [matched.ExternalId, invalidated.ExternalId, pending.ExternalId] };
        if (remoteAddition) handler.RemoteIds.Insert(0, "added-on-youtube");
        var remoteBefore = handler.RemoteIds.ToArray();
        await using var services = CreateCatalogServices(scope);
        await using var db = scope.NewContext();
        var provider = CreateYouTubeReadProvider(db, handler, CreateCatalogStore(services));
        await new PlaylistSyncCoordinator(db, [provider], [new ProductionYouTubeReadWriter(handler)], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance).RunAsync(scope.UserId, scope.Playlist.Id, "youtube", default,
                readOnly: staleProgress);
        Assert.Equal(remoteBefore, handler.RemoteIds);

        var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Null(link.LastError);
        if (!staleProgress) Assert.Equal("success", link.LastSyncStatus);
        Assert.Null(link.PendingWriteJson);
        if (!remoteAddition) Assert.Equal(originalProgress, link.MatchingProgressJson);
        var entries = await db.PlaylistEntries.AsNoTracking().OrderBy(item => item.Position).ToListAsync();
        var receipts = (await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items;
        Assert.Equal(remoteBefore, receipts.Select(item => item.ExternalId));
        Assert.Equal(Enumerable.Range(0, remoteBefore.Length).Select(index => $"item-{index}"),
            receipts.Select(item => item.RemoteItemId));
        if (remoteAddition)
        {
            var proof = Assert.Single(PlaylistMatchingProgress.Read(link.MatchingProgressJson));
            Assert.Equal((entries[0].Id, "added-on-youtube"), (proof.Key, proof.Value.ExternalId));
            Assert.NotNull(entries[0].TrackObservationId);
            Assert.Equal(receipts[0].ObservationId, entries[0].TrackObservationId);
            entries.RemoveAt(0);
            receipts.RemoveAt(0);
        }
        Assert.Equal(new[] { scope.Entry.Id, invalidatedEntry.Id, pendingEntry.Id, extraEntry.Id }, entries.Select(item => item.Id));
        Assert.Equal(new Guid?[] { matched.TrackId, null, null, oldTrack.Id }, entries.Select(item => item.TrackId));
        Assert.Equal(new Guid?[] { scope.Entry.TrackObservationId, invalidated.Id, pending.Id, extra.Id },
            entries.Select(item => item.TrackObservationId));
        Assert.Equal(entries.Take(3).Select(item => (item.TrackId, item.TrackObservationId, (Guid?)item.Id)),
            receipts.Select(item => (item.TrackId, item.ObservationId, item.DestinationBinding?.EntryId)));

        var saved = await db.TrackObservations.AsNoTracking().Include(item => item.ProviderCatalogItem)
            .Where(item => item.SourceType == "youtube").ToDictionaryAsync(item => item.Id);
        Assert.Equal(remoteBefore.Length, saved.Count);
        Assert.Equal(ObservationInputKind.Reference, saved[matched.Id].InputKind);
        Assert.Null(saved[matched.Id].ProviderCatalogItemId);
        foreach (var source in new[] { invalidated, pending })
        {
            var observation = saved[source.Id];
            Assert.Equal(ObservationInputKind.Public, observation.InputKind);
            Assert.Equal(source.MatchProvenanceJson, observation.MatchProvenanceJson);
            Assert.Null(observation.TrackId);
            Assert.Equal(TrackMatchingStatuses.Pending, observation.MatchStatus);
            Assert.Equal(source.ExternalId, observation.ProviderCatalogItem!.ExternalId);
            Assert.Null(observation.ProviderCatalogItem.TrackId);
            Assert.Equal(RecordingAssociationState.Unknown, observation.ProviderCatalogItem.AssociationState);
        }
        var expectedQueue = new List<Guid> { invalidated.Id, pending.Id };
        if (remoteAddition) expectedQueue.Add(saved.Values.Single(row => row.ExternalId == "added-on-youtube").Id);
        Assert.Equal(expectedQueue.Order(),
            (await db.TrackMatchQueueItems.AsNoTracking().Select(item => item.TrackObservationId).ToListAsync()).Order());
        Assert.Equal(remoteBefore.Append("pending-only-video").Order(),
            (await db.PlaylistExportAttempts.Select(item => item.ExternalTrackId).ToListAsync()).Order());
        if (remoteAddition)
        {
            await using var worker = scope.NewContext();
            var before = await worker.PlaylistEntries.OrderBy(item => item.Position).Select(item => item.Id).ToListAsync();
            var catalog = await worker.ProviderCatalogItems.SingleAsync(item => item.ExternalId == pending.ExternalId);
            CatalogFixture.Associate(catalog, scope.Entry.TrackId);
            await worker.SaveChangesAsync();
            var result = await new TrackMatchingService(worker, [], NullLogger<TrackMatchingService>.Instance)
                .ProcessObservationAsync(pending.Id, default);
            Assert.Equal(scope.Entry.TrackId, result.TrackId);
            Assert.Equal(before, await worker.PlaylistEntries.OrderBy(item => item.Position).Select(item => item.Id).ToListAsync());
        }

        TrackObservation AddSource(string videoId, Guid? trackId)
        {
            var source = new TrackObservation
            {
                Id = Guid.NewGuid(), OwnerUserId = scope.UserId, ExternalId = videoId, SourceType = "youtube",
                InputKind = ObservationInputKind.Reference, TrackId = trackId,
                MatchStatus = trackId is null ? TrackMatchingStatuses.Pending : TrackMatchingStatuses.Matched
            };
            scope.Db.TrackObservations.Add(source);
            return source;
        }

        PlaylistEntry AddEntry(TrackObservation source, int position)
        {
            var entry = new PlaylistEntry
            {
                Id = Guid.NewGuid(), OwnerUserId = scope.UserId, PlaylistId = scope.Playlist.Id, Position = position,
                TrackId = source.TrackId, TrackObservation = source, SourceService = source.SourceType
            };
            scope.Db.PlaylistEntries.Add(entry);
            return entry;
        }

        static PlaylistSyncItem Receipt(TrackObservation source)
            => new(source.TrackId, source.Id, source.ExternalId, "youtube");
    }

    [Theory]
    [InlineData("duplicate-video")]
    [InlineData("different-pending-receipt")]
    [InlineData("write-checkpoint")]
    public async Task ProductionYouTubeRead_RejectsAmbiguousLegacyInvalidation(string guard)
    {
        const string videoId = "invalidated-reference";
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var oldTrackId = scope.Entry.TrackId;
        var (observation, receipt) = SeedBoundReference(scope, videoId, invalidated: true);
        var legacy = receipt with { TrackId = oldTrackId, DestinationBinding = null };
        var baseline = new PlaylistSyncBaseline([legacy], "before");
        scope.Link.BaselineJson = baseline.Serialize();
        scope.Link.PendingWriteJson = guard switch
        {
            "different-pending-receipt" => new PlaylistSyncBaseline([legacy with { TrackId = null }], "before").Serialize(),
            "write-checkpoint" => (baseline with { TrackWrite = new([videoId], [videoId], []) }).Serialize(),
            _ => baseline.Serialize()
        };
        await scope.Db.SaveChangesAsync();

        using var handler = new ProductionYouTubeReadHandler(scope.Playlist.Name)
            { RemoteIds = guard == "duplicate-video" ? [videoId, videoId] : [videoId] };
        await using var services = CreateCatalogServices(scope);
        await using var db = scope.NewContext();
        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
        var provider = CreateYouTubeReadProvider(db, handler, CreateCatalogStore(services));
        var error = await Assert.ThrowsAsync<PlatformApiException>(() => provider.ReadAsync(account, "playlist", default));
        Assert.Equal("binding.legacy_export_unverified", error.DiagnosticReason);
        Assert.Equal("remote_changed", error.Code);
        Assert.Null((await db.TrackObservations.AsNoTracking().SingleAsync(item => item.Id == observation.Id)).ProviderCatalogItemId);
        Assert.Empty(await db.TrackMatchQueueItems.ToListAsync());
    }

    [Theory]
    [InlineData("unlisted")]
    [InlineData("private")]
    [InlineData("legacy")]
    [InlineData("pending-write")]
    [InlineData("foreign-source")]
    [InlineData("cached-only")]
    [InlineData("conflicted")]
    [InlineData("manual")]
    [InlineData("manual-destination")]
    [InlineData("inactive")]
    [InlineData("conflicting-receipt")]
    [InlineData("stale-entry")]
    [InlineData("rejected")]
    public async Task ProductionYouTubeRead_LeavesUnprovenReferenceUntouched(string guard)
    {
        const string videoId = "original-source";
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var (observation, receipt) = SeedBoundReference(scope, videoId, invalidated: false);
        if (guard == "legacy")
        {
            scope.Link.BaselineJson = new PlaylistSyncBaseline([receipt with { DestinationBinding = null }]).Serialize();
            scope.Entry.SourceService = null;
        }
        if (guard == "pending-write") scope.Link.PendingWriteJson = scope.Link.BaselineJson;
        if (guard == "foreign-source") scope.Entry.SourceService = "spotify";
        if (guard == "manual") ObservationInput.RecordMatch(observation, new(ObservationMatchKind.Manual));
        if (guard == "manual-destination")
            scope.Link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(new()
            {
                [scope.Entry.Id] = PlaylistMatchingProgress.Create(scope.Link, scope.Entry, videoId, manualConfirmation: true)
            });
        if (guard == "inactive") scope.Link.State = "paused";
        if (guard == "conflicting-receipt")
            scope.Link.BaselineJson = new PlaylistSyncBaseline([receipt, receipt with { ObservationId = Guid.NewGuid() }]).Serialize();
        if (guard == "stale-entry")
            scope.Link.BaselineJson = new PlaylistSyncBaseline([receipt with
                { DestinationBinding = receipt.DestinationBinding! with { EntryId = Guid.NewGuid() } }]).Serialize();
        if (guard == "rejected") observation.MatchStatus = TrackMatchingStatuses.NotMusic;
        await scope.Db.SaveChangesAsync();

        using var handler = new ProductionYouTubeReadHandler(scope.Playlist.Name) { RemoteIds = [videoId] };
        if (guard is "unlisted" or "private") handler.VideoPrivacy[videoId] = guard;
        await using var services = CreateCatalogServices(scope);
        var catalog = CreateCatalogStore(services);
        if (guard is "cached-only" or "conflicted")
        {
            await catalog.RecordVerifiedAsync("youtube", videoId, CatalogVerificationMethods.YouTubePublicVideo,
                new ProviderCatalogFacts { Title = "Previously acquired title" }, default);
            if (guard == "conflicted")
                await scope.Db.ProviderCatalogItems.ExecuteUpdateAsync(
                    set => set.SetProperty(item => item.AssociationState, RecordingAssociationState.Conflicted));
        }
        await using var db = scope.NewContext();
        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
        var provider = CreateYouTubeReadProvider(db, handler, guard == "cached-only" ? null : catalog);
        if (guard is "stale-entry" or "rejected")
        {
            var error = await Assert.ThrowsAsync<PlatformApiException>(() => provider.ReadAsync(account, "playlist", default));
            Assert.Equal("remote_changed", error.Code);
        }
        else
        {
            var snapshot = await provider.ReadAsync(account, "playlist", default);
            Assert.Null(Assert.Single(snapshot.Tracks).TrackId);
        }
        var saved = await db.TrackObservations.AsNoTracking().SingleAsync(item => item.Id == observation.Id);
        Assert.Equal(ObservationInputKind.Reference, saved.InputKind);
        Assert.Equal(observation.UpdatedAt, saved.UpdatedAt);
        Assert.Null(saved.ProviderCatalogItemId);
        Assert.Empty(await db.TrackMatchQueueItems.ToListAsync());
        Assert.Equal(1, handler.VideoReads);
    }

    [Fact]
    public async Task ProductionYouTubeRead_LateRejectionRollsBackRecoveredReferenceAndJob()
    {
        const string videoId = "original-source";
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var (observation, _) = SeedBoundReference(scope, videoId, invalidated: true);
        await scope.Db.SaveChangesAsync();

        using var handler = new ProductionYouTubeReadHandler(scope.Playlist.Name) { RemoteIds = [videoId] };
        await using var services = CreateCatalogServices(scope);
        var rejection = new RejectAccountLock();
        await using var db = scope.NewContext(rejection);
        var provider = CreateYouTubeReadProvider(db, handler, CreateCatalogStore(services));
        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
        var exception = await Assert.ThrowsAsync<PlatformApiException>(() => provider.ReadAsync(account, "playlist", default));
        Assert.Equal("youtube_account_changed", exception.Code);
        Assert.True(rejection.SawMatchingInsert);
        await using var verify = scope.NewContext();
        var saved = await verify.TrackObservations.SingleAsync(item => item.Id == observation.Id);
        Assert.Equal(ObservationInputKind.Reference, saved.InputKind);
        Assert.Equal(observation.UpdatedAt, saved.UpdatedAt);
        Assert.Null(saved.ProviderCatalogItemId);
        Assert.Empty(await verify.TrackMatchQueueItems.ToListAsync());
        // Independently acquired public facts use their own transaction.
        Assert.Single(await verify.ProviderCatalogItems.ToListAsync());
    }

    [Fact]
    public async Task ProductionYouTubeRead_RecoveredReferenceKeepsMembershipThroughMatchingAndInvalidation()
    {
        const string videoId = "original-source";
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var (observation, receipt) = SeedBoundReference(scope, videoId, invalidated: true);
        await scope.Db.SaveChangesAsync();
        using var handler = new ProductionYouTubeReadHandler(scope.Playlist.Name) { RemoteIds = [videoId] };
        await using var services = CreateCatalogServices(scope);
        var catalog = CreateCatalogStore(services);

        await using var db = scope.NewContext();
        var reconciler = new PlaylistCanonicalReconciliationService(db);
        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
        var provider = CreateYouTubeReadProvider(db, handler, catalog);
        await provider.ReadAsync(account, "playlist", default);

        var otherCatalogItem = await catalog.RecordVerifiedAsync("spotify", "matching-recording",
            CatalogVerificationMethods.SpotifyApplication,
            new ProviderCatalogFacts { Title = "Provider song", Artist = "Provider artist", DurationSeconds = 160 }, default);
        var matching = new TrackMatchingService(db, [], NullLogger<TrackMatchingService>.Instance);
        var matched = await matching.CreateTrackFromMatchAsync(observation.Id,
            ProviderCatalogPolicy.Candidate(otherCatalogItem, ProviderCatalogPolicy.ReadFacts(otherCatalogItem, DateTimeOffset.UtcNow)!),
            default);
        var trackId = Assert.IsType<Guid>(matched.TrackId);
        await AssertMembershipAsync(trackId);

        var input = await db.TrackObservations.SingleAsync(item => item.Id == observation.Id);
        ProviderRecordingAssociations.InvalidateResult(input);
        await reconciler.ReconcileObservationAsync(input.Id, null, default);
        await db.SaveChangesAsync();
        await AssertMembershipAsync(trackId: null);

        async Task AssertMembershipAsync(Guid? trackId)
        {
            db.ChangeTracker.Clear();
            await new PlaylistSyncCoordinator(db, [provider], [], TimeProvider.System,
                NullLogger<PlaylistSyncCoordinator>.Instance)
                .RunAsync(scope.UserId, scope.Playlist.Id, "youtube", default, readOnly: true);
            var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
            Assert.Null(link.LastError);
            var entry = await db.PlaylistEntries.AsNoTracking().SingleAsync();
            Assert.Equal((scope.Entry.Id, trackId, (Guid?)observation.Id), (entry.Id, entry.TrackId, entry.TrackObservationId));
            var baseline = await PlaylistReceiptStore.ReadAsync(db, link, default);
            Assert.Equal(receipt with { TrackId = trackId, RemoteItemId = "item-0",
                DestinationBinding = receipt.DestinationBinding! with { ObservationTrackId = trackId } },
                Assert.Single(baseline!.Items));
            Assert.Empty(PlaylistMatchingProgress.Read(link.MatchingProgressJson));
        }
    }

    [Fact]
    public async Task Sync_ReportsYouTubeDuplicateMatchWithoutChangingPlaylist()
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var (receipt, otherEntry) = SeedDuplicateMatch(scope);
        var baseline = new PlaylistSyncBaseline([receipt]);
        var matches = PlaylistMatchingProgress.Serialize(new()
        {
            [otherEntry.Id] = PlaylistMatchingProgress.Create(scope.Link, otherEntry, "other-video")
        });
        scope.Link.BaselineName = scope.Playlist.Name;
        scope.Link.BaselineJson = baseline.Serialize();
        scope.Link.MatchingProgressJson = matches;
        scope.Link.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await scope.Db.SaveChangesAsync();

        using var handler = new ProductionYouTubeReadHandler(scope.Playlist.Name) { RemoteIds = [receipt.ExternalId!] };
        await using var db = scope.NewContext();
        var entriesBefore = await ReadEntryState(db).ToArrayAsync();
        var observationsBefore = await ReadObservationState(db).ToArrayAsync();
        var canonicalBefore = await ReadCanonicalState(db).ToArrayAsync();
        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
        var provider = CreateYouTubeReadProvider(db, handler);
        var error = await Assert.ThrowsAsync<PlatformApiException>(() => provider.ReadAsync(account, "playlist", default));
        Assert.Equal("remote_changed", error.Code);
        Assert.Equal("binding.youtube_duplicate_match", error.DiagnosticReason);
        Assert.Empty(await db.PlaylistSourceOccurrences.ToArrayAsync());
        var writer = new ConflictWriteRecorder("youtube");
        await new PlaylistSyncCoordinator(db, [provider], [writer], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance).RunAsync(scope.UserId, scope.Playlist.Id, "youtube", default);

        var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal(scope.Playlist.Name, link.BaselineName);
        var savedBaseline = await PlaylistReceiptStore.ReadAsync(db, link, default);
        Assert.Equal(baseline.Items, savedBaseline!.Items);
        Assert.Equal(matches, link.MatchingProgressJson);
        Assert.Null(link.PendingWriteJson);
        Assert.Equal(entriesBefore, await ReadEntryState(db).ToArrayAsync());
        Assert.Equal(observationsBefore, await ReadObservationState(db).ToArrayAsync());
        Assert.Equal(canonicalBefore, await ReadCanonicalState(db).ToArrayAsync());
        Assert.Equal([receipt.ExternalId!], handler.RemoteIds);
        var slots = await ReadSourceOccurrencesAsync(db, scope.Link, handler.Revision, 1);
        AssertDuplicateMatchSlot(Assert.Single(slots), receipt, otherEntry);
        Assert.False(await db.ProviderCatalogItems.AnyAsync());
        Assert.False(await db.TrackMatchQueueItems.AnyAsync());
        Assert.Equal(0, writer.Writes);
        Assert.Empty(writer.Appends);
        Assert.Equal(2, handler.VideoReads);
        Assert.True(link.LastSyncStatus == "partial", $"Sync status '{link.LastSyncStatus}'. {link.LastError}");
        Assert.Equal("duplicate_match", link.LastSyncIssueCode);
        Assert.Null(link.NextAttemptAt);
        Assert.Equal(0, link.AttemptCount);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "platform")]
    [InlineData(true, "cantaro")]
    public async Task Sync_AppendsAndImportsIndependentYouTubeVideosWhileDuplicateMatchRemainsHeld(
        bool orderConflict, string? orderChoice)
    {
        const string localId = "independent-local";
        const string remoteId = "independent-remote";
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var (receipt, otherEntry) = SeedDuplicateMatch(scope);
        AddVerifiedDestination(scope, otherEntry, "other-video");
        var local = scope.AddEntry("Independent local track", "local-source");
        local.TrackObservation!.SourceType = "spotify";
        AddVerifiedDestination(scope, local, localId);
        List<PlaylistSyncItem> originalMembership = [receipt];
        List<Guid> survivorOrder = [];
        if (orderConflict)
        {
            var first = scope.AddEntry("First acknowledged recording", "source-first");
            var second = scope.AddEntry("Second acknowledged recording", "source-second");
            first.Position = 3;
            second.Position = 2;
            first.TrackObservation!.SourceType = second.TrackObservation!.SourceType = "spotify";
            originalMembership.AddRange([Receipt(first, "remote-first", "item-1"), Receipt(second, "remote-second", "item-2")]);
            AddYouTubeExportAttempts(scope, ["remote-first", "remote-second"]);
            survivorOrder = [second.Id, first.Id];
        }
        local.Position = originalMembership.Count + 1;
        var baseline = new PlaylistSyncBaseline(originalMembership)
        {
            YouTubeRecovery = orderConflict ? YouTubeRecoveryMode.KeepOrder : YouTubeRecoveryMode.None,
            OrderConflict = orderConflict,
            YouTubeLocalOrder = orderConflict ? [receipt.ExternalId!, "remote-second", "remote-first"] : null
        };
        scope.Link.BaselineName = scope.Playlist.Name;
        scope.Link.BaselineJson = baseline.Serialize();
        if (orderConflict) scope.Link.LastSyncStatus = "order_conflict";
        await scope.Db.SaveChangesAsync();

        var before = originalMembership.Select(item => item.ExternalId!).Append(remoteId).ToArray();
        using var handler = new ProductionYouTubeReadHandler(scope.Playlist.Name) { RemoteIds = [.. before] };
        var revisionBeforeAppend = handler.Revision;
        var writer = new ConflictWriteRecorder("youtube", additions =>
        {
            var itemId = $"item-{handler.RemoteIds.Count}";
            handler.RemoteIds.Add(Assert.Single(additions));
            return itemId;
        });
        await using var db = scope.NewContext();
        var provider = CreateYouTubeReadProvider(db, handler);
        var coordinator = new PlaylistSyncCoordinator(db, [provider], [writer], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        var originalEntries = await ReadEntryState(db).ToArrayAsync();
        var disputedIds = new[] { scope.Entry.Id, otherEntry.Id };
        var disputedSources = new[] { receipt.ObservationId, otherEntry.TrackObservationId };
        var disputedObservations = (await ReadObservationState(db).ToArrayAsync())
            .Where(item => disputedSources.Contains(item.Id)).ToArray();
        Guid? importedEntryId = null;
        for (var pass = 0; pass < 2; pass++)
        {
            db.ChangeTracker.Clear();
            await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "youtube", default);

            var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
            Assert.True(link.LastSyncStatus == (orderConflict ? "order_conflict" : "partial"),
                $"Sync status '{link.LastSyncStatus}'. {link.LastError}");
            Assert.Equal("duplicate_match", link.LastSyncIssueCode);
            Assert.Null(link.NextAttemptAt);
            Assert.Null(link.PendingWriteJson);
            var saved = (await PlaylistReceiptStore.ReadAsync(db, link, default))!;
            Assert.Equal(orderConflict, saved.OrderConflict);
            Assert.Equal(baseline.YouTubeRecovery, saved.YouTubeRecovery);
            Assert.Equal(baseline.YouTubeLocalOrder, saved.YouTubeLocalOrder);
            Assert.Equal(originalMembership, saved.Items.Take(originalMembership.Count));
            Assert.Equal(before.Append(localId), saved.Items.Select(item => item.ExternalId));
            Assert.Equal(Enumerable.Range(0, before.Length + 1).Select(index => $"item-{index}"),
                saved.Items.Select(item => item.RemoteItemId));
            var after = await ReadEntryState(db).ToArrayAsync();
            // A new remote song follows its predecessor, so the local-only
            // companion moves down one slot when no other survivors intervene.
            Assert.Equal(originalEntries.Where(entry => disputedIds.Contains(entry.Id)).Select(entry =>
                !orderConflict && entry.Id == otherEntry.Id ? entry with { Position = entry.Position + 1 } : entry),
                after.Where(entry => disputedIds.Contains(entry.Id)));
            Assert.Equal(survivorOrder, after.Where(entry => survivorOrder.Contains(entry.Id)).Select(entry => entry.Id));
            Assert.Equal(disputedObservations, (await ReadObservationState(db).ToArrayAsync())
                .Where(item => disputedSources.Contains(item.Id)));
            var imported = Assert.Single(after, entry => originalEntries.All(original => original.Id != entry.Id));
            importedEntryId ??= imported.Id;
            Assert.Equal(importedEntryId, imported.Id);
            Assert.Contains(after, entry => entry.Id == local.Id && entry.TrackId == local.TrackId);
            var importedSource = await db.TrackObservations.AsNoTracking().SingleAsync(item => item.Id == imported.ObservationId);
            Assert.Equal(("youtube", remoteId, scope.UserId), (importedSource.SourceType, importedSource.ExternalId, importedSource.OwnerUserId));
            Assert.Contains(await db.TrackMatchQueueItems.AsNoTracking().ToArrayAsync(),
                job => job.TrackObservationId == importedSource.Id);
            var slots = await ReadSourceOccurrencesAsync(db, scope.Link, handler.Revision, saved.Items.Count);
            AssertDuplicateMatchSlot(Assert.Single(slots, slot => slot.IssueCode is not null), receipt, otherEntry);
            Assert.Equal(handler.RemoteIds, slots.Select(slot => slot.ExternalId));
            Assert.Equal(saved.Items.Select(item => item.RemoteItemId), slots.Select(slot => slot.RemoteItemId));
        }

        if (orderChoice is not null)
        {
            db.ChangeTracker.Clear();
            await coordinator.ResolveOrderAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id, orderChoice, default);
            for (var pass = 0; pass < 2; pass++)
            {
                db.ChangeTracker.Clear();
                await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "youtube", default);
                var active = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
                var saved = PlaylistSyncBaseline.Parse(active.BaselineJson)!;
                Assert.False(saved.OrderConflict);
                Assert.Equal(orderChoice == "platform" ? YouTubeRecoveryMode.KeepOrder : YouTubeRecoveryMode.AllowReorder,
                    saved.YouTubeRecovery);
                Assert.Equal(("partial", "duplicate_match"), (active.LastSyncStatus, active.LastSyncIssueCode));
                var after = await ReadEntryState(db).ToArrayAsync();
                Assert.Equal(orderChoice == "platform" ? survivorOrder.AsEnumerable().Reverse() : survivorOrder,
                    after.Where(entry => survivorOrder.Contains(entry.Id)).Select(entry => entry.Id));
                Assert.All(disputedIds, id => Assert.Contains(after, entry => entry.Id == id));
            }
        }
        var append = Assert.Single(writer.Appends);
        Assert.Equal(new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account"), append.Account);
        Assert.Equal(scope.Link.ServicePlaylistId, append.PlaylistId);
        Assert.Equal([localId], append.Additions);
        Assert.True(append.Expected.IsComplete);
        Assert.Equal(revisionBeforeAppend, append.Expected.Revision);
        Assert.Equal(before, append.Expected.Tracks.Select(item => item.ExternalId));
        Assert.Equal(Enumerable.Range(0, before.Length).Select(index => $"item-{index}"),
            append.Expected.Tracks.Select(item => item.RemoteItemId));
        Assert.Equal(before.Append(localId), handler.RemoteIds);
        Assert.Equal(0, writer.Writes);

        PlaylistSyncItem Receipt(PlaylistEntry entry, string videoId, string itemId)
            => new(entry.TrackId, entry.TrackObservationId, videoId, "youtube", PlaylistDestinationBinding.From(scope.Link, entry))
            {
                RemoteItemId = itemId
            };
    }

    private static (PlaylistSyncItem Receipt, PlaylistEntry OtherEntry) SeedDuplicateMatch(Scope scope)
    {
        var (observation, receipt) = SeedBoundReference(scope, "duplicate-match", invalidated: false);
        var other = scope.AddEntry("Existing recording", "other-video");
        observation.TrackId = other.TrackId;
        observation.MatchStatus = TrackMatchingStatuses.Matched;
        return (receipt with { RemoteItemId = "item-0" }, other);
    }

    private static void AssertDuplicateMatchSlot(PlaylistSourceOccurrence slot, PlaylistSyncItem receipt, PlaylistEntry otherEntry)
    {
        Assert.Equal(0, slot.Position);
        Assert.Equal(receipt.ExternalId, slot.ExternalId);
        Assert.Equal(receipt.RemoteItemId, slot.RemoteItemId);
        Assert.True(slot.IsAvailable);
        Assert.Equal(receipt.DestinationBinding!.EntryId, slot.EntryId);
        Assert.Equal("duplicate_match", slot.IssueCode);
        Assert.Equal(otherEntry.TrackId, slot.CandidateTrackId);
    }

    private static (TrackObservation Observation, PlaylistSyncItem Receipt) SeedBoundReference(
        Scope scope, string videoId, bool invalidated)
    {
        var observation = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = scope.UserId, SourceType = "youtube", ExternalId = videoId,
            InputKind = ObservationInputKind.Reference, MatchStatus = TrackMatchingStatuses.Pending,
            UpdatedAt = DateTimeOffset.UtcNow.AddDays(-2), LastMatchAttemptedAt = DateTimeOffset.UtcNow.AddDays(-3),
            MatchAttemptCount = 1
        };
        if (invalidated) ObservationInput.RecordMatch(observation, new(ObservationMatchKind.Invalidated));
        scope.Db.TrackObservations.Add(observation);
        scope.Entry.TrackId = null;
        scope.Entry.TrackObservation = observation;
        scope.Entry.SourceService = "youtube";
        var receipt = new PlaylistSyncItem(null, observation.Id, videoId, "youtube",
            PlaylistDestinationBinding.From(scope.Link, scope.Entry));
        scope.Link.BaselineJson = new PlaylistSyncBaseline([receipt]).Serialize();
        AddYouTubeExportAttempts(scope, [videoId]);
        return (observation, receipt);
    }

    private static ServiceProvider CreateCatalogServices(Scope scope)
        => new ServiceCollection().AddScoped<ApplicationDbContext>(_ => scope.NewContext()).BuildServiceProvider();

    private static ProviderCatalogStore CreateCatalogStore(ServiceProvider services)
        => new(services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);

    private sealed class RejectAccountLock : DbCommandInterceptor
    {
        public bool SawMatchingInsert { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("INSERT INTO \"TrackMatchQueueItems\"", StringComparison.Ordinal))
                SawMatchingInsert = true;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
            => ValueTask.FromResult(command.CommandText.StartsWith("UPDATE \"ConnectedServiceAccounts\"", StringComparison.Ordinal)
                ? InterceptionResult<int>.SuppressWithResult(0) : result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionYouTubeRead_ScopedExportsDoNotCreateMatchingWorkButNewContentDoes(bool addNew)
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        scope.Db.ChangeTracker.Clear();
        await scope.Review.ConfirmAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id, scope.Entry.Id,
            scope.Token(new TrackMatchSearchCandidate { CandidateSource = "youtube", ExternalId = "chosen-id",
                Title = "Everything Goes On", Artist = "Porter Robinson", DurationSeconds = 160 }), default);
        var link = await scope.Db.ServicePlaylistMappings.SingleAsync();
        link.BaselineJson = new PlaylistSyncBaseline([]).Serialize();
        link.BaselineName = scope.Playlist.Name;
        await scope.Db.SaveChangesAsync();
        using var handler = new ProductionYouTubeReadHandler(scope.Playlist.Name);
        await using var services = CreateCatalogServices(scope);
        var provider = CreateYouTubeReadProvider(scope.Db, handler, CreateCatalogStore(services));
        var writer = new ProductionYouTubeReadWriter(handler);
        async Task SyncAsync()
        {
            scope.Db.ChangeTracker.Clear();
            await new PlaylistSyncCoordinator(scope.Db, [provider], [writer], TimeProvider.System,
                NullLogger<PlaylistSyncCoordinator>.Instance).RunAsync(scope.UserId, scope.Playlist.Id, "youtube", default);
        }
        await SyncAsync();
        CatalogFixture.SetArtwork(await scope.Db.Tracks.Include(track => track.ProviderItems).SingleAsync(), "https://example.invalid/local-art.jpg");
        await CatalogFixture.AddNewItemsAsync(scope.Db);
        await scope.Db.SaveChangesAsync();
        handler.RemoteIds = addNew ? ["chosen-id", "fresh-id"] : ["chosen-id", "chosen-id"];
        for (var pass = 0; pass < 2; pass++) await SyncAsync();
        var original = await scope.Db.PlaylistEntries.AsNoTracking().SingleAsync(item => item.Id == scope.Entry.Id);
        Assert.Equal((scope.Entry.TrackId, scope.Entry.TrackObservationId), (original.TrackId, original.TrackObservationId));
        var observedCatalog = await scope.Db.ProviderCatalogItems.AsNoTracking()
            .SingleAsync(item => item.SourceType == "youtube" && item.ExternalId == "chosen-id");
        Assert.Null(observedCatalog.TrackId);
        Assert.Equal(RecordingAssociationState.Unknown, observedCatalog.AssociationState);
        Assert.False(await scope.Db.TrackObservations.AnyAsync(item => item.SourceType == "youtube" && item.ExternalId == "chosen-id"));
        Assert.Empty(await scope.Db.TrackArtistCredits.ToArrayAsync());
        var synced = await scope.Db.ServicePlaylistMappings.SingleAsync();
        Assert.Equal(addNew ? "success" : "partial", synced.LastSyncStatus);
        Assert.Equal(addNew ? null : PlaylistSyncIssue.RepeatedItems, synced.LastSyncIssueCode);
        Assert.Equal(addNew ? new[] { "chosen-id", "fresh-id" } : ["chosen-id", "chosen-id"], handler.RemoteIds);
        if (addNew)
        {
            var fresh = await scope.Db.TrackObservations.SingleAsync(item => item.ExternalId == "fresh-id");
            Assert.Null(fresh.TrackId);
            Assert.Equal(TrackMatchingStatuses.Pending, fresh.MatchStatus);
            Assert.Equal(fresh.Id, (await scope.Db.TrackMatchQueueItems.SingleAsync()).TrackObservationId);
            Assert.True(await scope.Db.PlaylistEntries.AnyAsync(item => item.TrackObservationId == fresh.Id));
        }
        else Assert.Empty(await scope.Db.TrackMatchQueueItems.ToArrayAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionYouTubeRead_PreservesUnavailableSlotsAndExactLegacyMembership(bool observationOnlyReceipt)
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        using var handler = new ProductionYouTubeReadHandler(scope.Playlist.Name)
        {
            RemoteIds = ["legacy-readable", "private-video", "deleted-video", "stale-video", "", "unlisted-video", "deleted-video", "unlisted-video"],
            PrivatePlaylistPositions = [7]
        };
        handler.VideoPrivacy["private-video"] = "private";
        handler.VideoPrivacy["deleted-video"] = null;
        handler.VideoPrivacy["stale-video"] = null;
        handler.VideoPrivacy["unlisted-video"] = "unlisted";
        var old = DateTimeOffset.UtcNow.AddDays(-2);
        var readable = LegacyObservation("legacy-readable", scope.Entry.TrackId, TrackMatchingStatuses.Matched);
        var unavailable = new[] { LegacyObservation("private-video"), LegacyObservation("deleted-video"), LegacyObservation("stale-video") };
        var readableReceipt = Receipt(readable);
        if (observationOnlyReceipt) readableReceipt = readableReceipt with { TrackId = null };
        var membership = new PlaylistSyncBaseline([readableReceipt, .. unavailable.Select(Receipt)]);
        scope.Link.BaselineJson = membership.Serialize();
        scope.Link.PendingWriteJson = membership.Serialize();
        scope.Db.TrackObservations.AddRange([readable, .. unavailable]);
        scope.Db.PlaylistEntries.AddRange(unavailable.Select((observation, index) => new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = scope.UserId, PlaylistId = scope.Playlist.Id,
            Position = index + 1, TrackObservationId = observation.Id
        }));
        // The latest observation no longer matches the observation-only baseline.
        unavailable[2].TrackId = scope.Entry.TrackId;
        unavailable[2].MatchStatus = TrackMatchingStatuses.Matched;
        AddYouTubeExportAttempts(scope, [readable.ExternalId, .. unavailable.Select(item => item.ExternalId)]);
        await scope.Db.SaveChangesAsync();

        await using var readDb = scope.NewContext();
        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
        var snapshot = await CreateYouTubeReadProvider(readDb, handler).ReadAsync(account, "playlist", default);
        Assert.True(snapshot.IsComplete);
        Assert.Equal(6, snapshot.UnavailableItemCount);
        Assert.Equal(Enumerable.Range(0, handler.RemoteIds.Count), snapshot.Tracks.Select(item => item.Position));
        Assert.Equal(new[] { "legacy-readable", "private-video", "deleted-video", "stale-video",
            "!unavailable:item-4", "unlisted-video", "deleted-video", "unlisted-video" }, snapshot.Tracks.Select(item => item.ExternalId));
        Assert.Equal(new[] { true, false, false, false, false, true, false, false }, snapshot.Tracks.Select(item => item.IsAvailable));
        Assert.Equal((readable.TrackId, (Guid?)readable.Id), (snapshot.Tracks[0].TrackId, snapshot.Tracks[0].ObservationId));
        Assert.NotNull(snapshot.Tracks[0].ReadScope);
        Assert.Null(snapshot.Tracks[0].DestinationBinding);
        Assert.Null(snapshot.Tracks[1].TrackId);
        Assert.Equal(unavailable[0].Id, snapshot.Tracks[1].ObservationId);
        Assert.Null(snapshot.Tracks[2].TrackId);
        Assert.Equal(unavailable[1].Id, snapshot.Tracks[2].ObservationId);
        Assert.Equal(unavailable[1].Id, snapshot.Tracks[6].ObservationId);
        Assert.All(snapshot.Tracks.Skip(3).Take(2), item => { Assert.Null(item.TrackId); Assert.Null(item.ObservationId); });
        Assert.Null(snapshot.Tracks[7].TrackId);
        Assert.Null(snapshot.Tracks[7].ObservationId);

        var link = await readDb.ServicePlaylistMappings.Include(item => item.ConnectedServiceAccount).SingleAsync();
        var confirmedEntries = new HashSet<Guid>();
        var bound = Assert.Single(await PlaylistDestinationReadBindings.BindAsync(readDb, link, account,
            [PlaylistSyncItem.From(snapshot.Tracks[0], "youtube")], default, confirmedEntries));
        Assert.Equal(readable.TrackId, bound.TrackId);
        Assert.Equal(scope.Entry.TrackObservationId, bound.ObservationId);
        Assert.Equal(scope.Entry.Id, bound.DestinationBinding?.EntryId);
        Assert.Equal(scope.Entry.Id, Assert.Single(confirmedEntries));
        var entry = await readDb.PlaylistEntries.Include(item => item.TrackObservation).SingleAsync(item => item.Id == scope.Entry.Id);
        Assert.Null(await PlaylistDestinationIdentityEvidence.FindAsync(readDb, account, "youtube", entry, default, link));
        Assert.Empty(PlaylistMatchingProgress.Read(link.MatchingProgressJson));
        Assert.Equal(membership.Serialize(), link.BaselineJson);
        Assert.Equal(membership.Serialize(), link.PendingWriteJson);
        Assert.Equal(4, await readDb.PlaylistExportAttempts.CountAsync());
        Assert.Empty(await readDb.ProviderCatalogItems.ToListAsync());
        var saved = await readDb.TrackObservations.Where(item => item.SourceType == "youtube").ToListAsync();
        Assert.Equal(5, saved.Count);
        Assert.All(saved.Where(item => item.ExternalId != "unlisted-video"), item =>
        {
            Assert.Equal(ObservationInputKind.Reference, item.InputKind);
            Assert.Null(item.PrivateInputJson);
            Assert.Equal(old, item.UpdatedAt);
        });
        var unlisted = Assert.Single(saved, item => item.ExternalId == "unlisted-video");
        Assert.Equal(ObservationInputKind.Private, unlisted.InputKind);
        Assert.Null(unlisted.ProviderCatalogItemId);
        Assert.Equal(unlisted.Id, (await readDb.TrackMatchQueueItems.SingleAsync()).TrackObservationId);

        TrackObservation LegacyObservation(string externalId, Guid? trackId = null, string status = TrackMatchingStatuses.Pending)
            => new() { Id = Guid.NewGuid(), OwnerUserId = scope.UserId, SourceType = "youtube", ExternalId = externalId,
                MatchStatus = status, TrackId = trackId, UpdatedAt = old };
        static PlaylistSyncItem Receipt(TrackObservation observation)
            => new(observation.TrackId, observation.Id, observation.ExternalId, "youtube");
    }

    [Fact]
    public async Task ProductionYouTubeRead_BindsReadableObservationOnlyLegacyExportWithoutIngestion()
    {
        const string videoId = "legacy-observation-only";
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        using var handler = new ProductionYouTubeReadHandler(scope.Playlist.Name) { RemoteIds = [videoId] };
        var old = DateTimeOffset.UtcNow.AddDays(-2);
        var observation = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = scope.UserId, SourceType = "youtube", ExternalId = videoId,
            InputKind = ObservationInputKind.Reference, MatchStatus = TrackMatchingStatuses.Pending, UpdatedAt = old
        };
        scope.Db.TrackObservations.Add(observation);
        scope.Entry.Track = null;
        scope.Entry.TrackId = null;
        scope.Entry.TrackObservation = observation;
        var receipt = new PlaylistSyncBaseline([new(null, observation.Id, videoId, "youtube")]).Serialize();
        scope.Link.BaselineJson = receipt;
        scope.Link.PendingWriteJson = receipt;
        AddYouTubeExportAttempts(scope, [videoId]);
        await scope.Db.SaveChangesAsync();

        await using var readDb = scope.NewContext();
        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
        var snapshot = await CreateYouTubeReadProvider(readDb, handler).ReadAsync(account, "playlist", default);
        Assert.True(snapshot.IsComplete);
        var remote = Assert.Single(snapshot.Tracks);
        Assert.True(remote.IsAvailable);
        Assert.Null(remote.TrackId);
        Assert.Equal(observation.Id, remote.ObservationId);
        Assert.Equal(new PlaylistReadScope(scope.UserId, scope.Link.ConnectedServiceAccountId, "account", "youtube", "playlist", null),
            remote.ReadScope);
        Assert.Null(remote.DestinationBinding);

        var link = await readDb.ServicePlaylistMappings.Include(item => item.ConnectedServiceAccount).SingleAsync();
        var confirmedEntries = new HashSet<Guid>();
        var bound = Assert.Single(await PlaylistDestinationReadBindings.BindAsync(readDb, link, account,
            [PlaylistSyncItem.From(remote, "youtube")], default, confirmedEntries));
        var entry = await readDb.PlaylistEntries.Include(item => item.TrackObservation).SingleAsync();
        Assert.Equal(scope.Entry.Id, entry.Id);
        Assert.Null(entry.TrackId);
        Assert.Equal(observation.Id, entry.TrackObservationId);
        Assert.Null(bound.TrackId);
        Assert.Equal(observation.Id, bound.ObservationId);
        Assert.Equal(PlaylistDestinationBinding.From(link, entry), bound.DestinationBinding);
        Assert.Null(bound.ReadScope);
        Assert.Equal(entry.Id, Assert.Single(confirmedEntries));

        await AssertNoIngestionOrWriteAuthorityAsync(readDb, link, entry);
        Assert.Equal(receipt, link.BaselineJson);
        Assert.Equal(receipt, link.PendingWriteJson);

        var boundBaseline = new PlaylistSyncBaseline([bound]).Serialize();
        link.BaselineJson = boundBaseline;
        link.PendingWriteJson = null;
        await readDb.SaveChangesAsync();

        await using var rereadDb = scope.NewContext();
        var reread = await CreateYouTubeReadProvider(rereadDb, handler).ReadAsync(account, "playlist", default);
        Assert.True(reread.IsComplete);
        var rereadItem = Assert.Single(reread.Tracks);
        Assert.Equal(remote, rereadItem);

        var reloadedLink = await rereadDb.ServicePlaylistMappings.Include(item => item.ConnectedServiceAccount).SingleAsync();
        Assert.Equal(boundBaseline, reloadedLink.BaselineJson);
        Assert.Null(reloadedLink.PendingWriteJson);
        confirmedEntries.Clear();
        var rebound = Assert.Single(await PlaylistDestinationReadBindings.BindAsync(rereadDb, reloadedLink, account,
            [PlaylistSyncItem.From(rereadItem, "youtube")], default, confirmedEntries));
        Assert.Equal(bound, rebound);
        Assert.Equal(entry.Id, Assert.Single(confirmedEntries));
        var reloadedEntry = await rereadDb.PlaylistEntries.Include(item => item.TrackObservation).SingleAsync();
        await AssertNoIngestionOrWriteAuthorityAsync(rereadDb, reloadedLink, reloadedEntry);

        async Task AssertNoIngestionOrWriteAuthorityAsync(ApplicationDbContext db, ServicePlaylistMapping mapping, PlaylistEntry member)
        {
            var saved = await db.TrackObservations.AsNoTracking().SingleAsync(item => item.SourceType == "youtube");
            Assert.Equal(observation.Id, saved.Id);
            Assert.Null(saved.TrackId);
            Assert.Equal(ObservationInputKind.Reference, saved.InputKind);
            Assert.Equal(TrackMatchingStatuses.Pending, saved.MatchStatus);
            Assert.Equal(old, saved.UpdatedAt);
            Assert.Null(saved.PrivateInputJson);
            Assert.Null(await PlaylistDestinationIdentityEvidence.FindAsync(db, account, "youtube", member, default, mapping));
            Assert.Empty(PlaylistMatchingProgress.Read(mapping.MatchingProgressJson));
            Assert.Single(await db.PlaylistExportAttempts.ToListAsync());
            Assert.Empty(await db.ProviderCatalogItems.ToListAsync());
            Assert.Empty(await db.TrackMatchQueueItems.ToListAsync());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProductionYouTubeRead_RebasesScopedMembershipThroughMatchingChanges(bool matched)
    {
        const string videoId = "scoped-video";
        const string neighborId = "neighbor-video";
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        using var handler = new ProductionYouTubeReadHandler(scope.Playlist.Name) { RemoteIds = [neighborId, videoId] };
        var old = DateTimeOffset.UtcNow.AddDays(-2);
        var trackId = scope.Entry.TrackId!.Value;
        var observation = scope.Entry.TrackObservation!;
        observation.SourceType = "youtube";
        observation.ExternalId = videoId;
        observation.InputKind = ObservationInputKind.Reference;
        observation.Title = null;
        observation.Artist = null;
        observation.DurationSeconds = null;
        observation.PrivateInputJson = null;
        observation.UpdatedAt = old;
        var previousTrackId = matched ? (Guid?)null : trackId;
        var currentTrackId = matched ? trackId : (Guid?)null;
        var receipt = new PlaylistSyncItem(previousTrackId, observation.Id, videoId, "youtube",
            PlaylistDestinationBinding.From(scope.Link, scope.Entry) with { ObservationTrackId = previousTrackId });
        observation.MatchStatus = matched ? TrackMatchingStatuses.Matched : TrackMatchingStatuses.Pending;
        observation.TrackId = currentTrackId;
        scope.Entry.TrackId = currentTrackId;

        var neighbor = scope.AddEntry("Neighbor", "neighbor-source");
        neighbor.TrackObservation!.SourceType = "spotify";
        var neighborReceipt = new PlaylistSyncItem(neighbor.TrackId, neighbor.TrackObservationId, neighborId, "youtube",
            PlaylistDestinationBinding.From(scope.Link, neighbor));
        var localOnly = new PlaylistEntry { Id = Guid.NewGuid(), OwnerUserId = scope.UserId,
            PlaylistId = scope.Playlist.Id, TrackId = trackId, Position = 2 };
        if (!matched) scope.Db.PlaylistEntries.Add(localOnly);
        scope.Link.BaselineJson = new PlaylistSyncBaseline([receipt, neighborReceipt]).Serialize();
        AddYouTubeExportAttempts(scope, [videoId, neighborId]);
        await scope.Db.SaveChangesAsync();

        await using var db = scope.NewContext();
        var provider = CreateYouTubeReadProvider(db, handler);
        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
        handler.VideoPrivacy[videoId] = "private";
        var unavailable = Assert.Single((await provider.ReadAsync(account, "playlist", default)).Tracks,
            item => item.ExternalId == videoId);
        Assert.False(unavailable.IsAvailable);
        Assert.Null(unavailable.TrackId);
        Assert.Null(unavailable.ObservationId);
        handler.VideoPrivacy.Remove(videoId);
        var snapshot = await provider.ReadAsync(account, "playlist", default);
        var remote = Assert.Single(snapshot.Tracks, item => item.ExternalId == videoId);
        Assert.Equal((currentTrackId, (Guid?)observation.Id), (remote.TrackId, remote.ObservationId));
        Assert.Equal(new PlaylistReadScope(scope.UserId, account.ConnectedServiceAccountId, "account", "youtube",
            "playlist", currentTrackId), remote.ReadScope);

        await new PlaylistSyncCoordinator(db, [provider], [], TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance)
            .RunAsync(scope.UserId, scope.Playlist.Id, "youtube", default, readOnly: true);

        var entries = await db.PlaylistEntries.AsNoTracking().Include(item => item.TrackObservation)
            .OrderBy(item => item.Position).ToListAsync();
        Assert.Equal(matched ? [neighbor.Id, scope.Entry.Id] : new[] { neighbor.Id, scope.Entry.Id, localOnly.Id },
            entries.Select(entry => entry.Id));
        var retained = entries[1];
        Assert.Equal((currentTrackId, (Guid?)observation.Id), (retained.TrackId, retained.TrackObservationId));
        var link = await db.ServicePlaylistMappings.Include(item => item.ConnectedServiceAccount).SingleAsync();
        var acknowledged = (await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items;
        Assert.Equal([neighborId, videoId], acknowledged.Select(item => item.ExternalId));
        Assert.Equal(receipt with { TrackId = currentTrackId, RemoteItemId = "item-1",
            DestinationBinding = PlaylistDestinationBinding.From(link, retained) },
            acknowledged[1]);
        Assert.Null(await PlaylistDestinationIdentityEvidence.FindAsync(db, account, "youtube", retained, default, link));
        Assert.Empty(PlaylistMatchingProgress.Read(link.MatchingProgressJson));
        Assert.Empty(await db.ProviderCatalogItems.ToListAsync());
        Assert.Empty(await db.TrackMatchQueueItems.ToListAsync());
        Assert.Equal(2, await db.PlaylistExportAttempts.CountAsync());
        var saved = Assert.IsType<TrackObservation>(retained.TrackObservation);
        Assert.Equal((currentTrackId, observation.MatchStatus, ObservationInputKind.Reference, old),
            (saved.TrackId, saved.MatchStatus, saved.InputKind, saved.UpdatedAt));
        Assert.Null(saved.PrivateInputJson);
    }

    [Theory]
    [InlineData("wrong-entry")]
    [InlineData("wrong-account")]
    [InlineData("wrong-video")]
    [InlineData("reassigned")]
    [InlineData("conflicting-catalog")]
    public async Task ProductionYouTubeRead_RejectsConflictingScopedMembershipChanges(string mismatch)
    {
        const string videoId = "scoped-video";
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        using var handler = new ProductionYouTubeReadHandler(scope.Playlist.Name) { RemoteIds = [videoId] };
        var trackId = scope.Entry.TrackId;
        var observation = scope.Entry.TrackObservation!;
        var binding = PlaylistDestinationBinding.From(scope.Link, scope.Entry);
        if (mismatch == "wrong-entry") binding = binding with { EntryId = Guid.NewGuid() };
        if (mismatch == "wrong-account") binding = binding with { ExternalAccountId = "previous-account" };
        observation.SourceType = "youtube";
        observation.ExternalId = mismatch == "wrong-video" ? "different-video" : videoId;
        observation.InputKind = ObservationInputKind.Reference;
        observation.Title = null;
        observation.Artist = null;
        observation.DurationSeconds = null;
        observation.PrivateInputJson = null;
        observation.MatchStatus = TrackMatchingStatuses.Pending;
        observation.TrackId = null;
        scope.Entry.TrackId = null;
        if (mismatch == "reassigned")
        {
            var otherTrack = new Track { Id = Guid.NewGuid() };
            scope.Db.Tracks.Add(otherTrack);
            observation.MatchStatus = TrackMatchingStatuses.Matched;
            observation.TrackId = otherTrack.Id;
            scope.Entry.TrackId = otherTrack.Id;
        }
        if (mismatch == "conflicting-catalog")
        {
            var source = new ProviderCatalogItem { Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = videoId,
                TrackId = trackId, FactsJson = "{}" };
            scope.VerifyMapping(source);
            scope.Db.ProviderCatalogItems.Add(source);
        }
        scope.Link.BaselineJson = new PlaylistSyncBaseline([new(trackId, observation.Id, videoId, "youtube", binding)]).Serialize();
        AddYouTubeExportAttempts(scope, [videoId]);
        await scope.Db.SaveChangesAsync();

        await using var db = scope.NewContext();
        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
        var error = await Assert.ThrowsAsync<PlatformApiException>(() => CreateYouTubeReadProvider(db, handler)
            .ReadAsync(account, "playlist", default));
        Assert.Equal("remote_changed", error.Code);
        Assert.Empty(await db.TrackMatchQueueItems.ToListAsync());
        Assert.Equal(observation.TrackId, (await db.PlaylistEntries.SingleAsync()).TrackId);
    }

    [Theory]
    [InlineData(TrackMatchingStatuses.Pending)]
    [InlineData(TrackMatchingStatuses.Ambiguous)]
    [InlineData(TrackMatchingStatuses.NoMatch)]
    public async Task ProductionYouTubeRead_RevalidatesPublicObservationWithLegacyReceipt(string matchStatus)
    {
        const string videoId = "legacy-public-video";
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        using var handler = new ProductionYouTubeReadHandler(scope.Playlist.Name) { RemoteIds = [videoId] };
        await using var services = new ServiceCollection().AddScoped<ApplicationDbContext>(_ => scope.NewContext()).BuildServiceProvider();
        var catalog = new ProviderCatalogStore(services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var verified = await catalog.RecordVerifiedAsync("youtube", videoId, CatalogVerificationMethods.YouTubePublicVideo,
            new ProviderCatalogFacts { Title = "Independently verified song", Artist = "Provider artist" }, default);
        var source = await scope.Db.ProviderCatalogItems.SingleAsync();
        var observation = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = scope.UserId, SourceType = "youtube", ExternalId = videoId,
            MatchStatus = matchStatus, UpdatedAt = DateTimeOffset.UtcNow.AddDays(-2)
        };
        ObservationInput.SetPublic(observation, source);
        scope.Db.TrackObservations.Add(observation);
        var trackId = scope.Entry.TrackId;
        var hasProgress = matchStatus != TrackMatchingStatuses.Pending;
        if (hasProgress)
        {
            scope.Entry.TrackId = null;
            scope.Entry.TrackObservation = observation;
            scope.Link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(new()
            {
                [scope.Entry.Id] = PlaylistMatchingProgress.Create(scope.Link, scope.Entry, videoId)
            });
        }
        var receipt = new PlaylistSyncBaseline([new(hasProgress ? null : trackId, observation.Id, videoId, "youtube")]).Serialize();
        scope.Link.BaselineJson = receipt;
        AddYouTubeExportAttempts(scope, [videoId]);
        await scope.Db.SaveChangesAsync();

        await using var readDb = scope.NewContext();
        var youtube = new YouTubeService(new ConfigurationBuilder().Build(), readDb,
            new TokenEncryptionService(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()),
            NullLogger<YouTubeService>.Instance, (_, _) => Task.FromResult(new Google.Apis.YouTube.v3.YouTubeService(
                new BaseClientService.Initializer { ApplicationName = "Cantaro read tests", HttpClientFactory = handler })), catalog);
        var provider = new YouTubePlaylistSyncProvider(readDb, youtube, new TrackMatchQueue(readDb, TimeProvider.System),
            new TrackMatchingService(readDb, [], NullLogger<TrackMatchingService>.Instance),
            new PlaylistCanonicalReconciliationService(readDb), Options.Create(new TrackMatchingOptions()));
        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
        var snapshot = await provider.ReadAsync(account, "playlist", default);
        Assert.True(snapshot.IsComplete);
        var remote = Assert.Single(snapshot.Tracks);
        Assert.True(remote.IsAvailable);
        Assert.Equal(observation.Id, remote.ObservationId);
        Assert.Null(remote.TrackId);
        Assert.Null(remote.ReadScope);
        Assert.Null(remote.DestinationBinding);

        var saved = await readDb.TrackObservations.Include(item => item.ProviderCatalogItem).SingleAsync(item => item.SourceType == "youtube");
        Assert.Equal(observation.Id, saved.Id);
        Assert.Null(saved.TrackId);
        Assert.Equal(matchStatus, saved.MatchStatus);
        Assert.Equal(ObservationInputKind.Public, saved.InputKind);
        Assert.Equal("Provider song", ObservationInput.Read(saved, scope.UserId, DateTimeOffset.UtcNow)?.Title);
        var current = Assert.IsType<ProviderCatalogItem>(saved.ProviderCatalogItem);
        Assert.Equal(verified.Id, current.Id);
        Assert.True(current.Revision > verified.Revision);
        Assert.Null(current.TrackId);
        Assert.Equal(RecordingAssociationState.Unknown, current.AssociationState);
        if (hasProgress) Assert.Empty(await readDb.TrackMatchQueueItems.ToListAsync());
        else Assert.Equal(observation.Id, (await readDb.TrackMatchQueueItems.SingleAsync()).TrackObservationId);

        var link = await readDb.ServicePlaylistMappings.Include(item => item.ConnectedServiceAccount).SingleAsync();
        var incoming = PlaylistSyncItem.From(remote, "youtube");
        Assert.Equal(incoming, Assert.Single(await PlaylistDestinationReadBindings.BindAsync(readDb, link, account, [incoming], default)));
        Assert.Equal(receipt, link.BaselineJson);
        Assert.Equal(hasProgress ? null : trackId, (await readDb.PlaylistEntries.SingleAsync()).TrackId);
    }

    [Theory]
    [InlineData("wrong-video")]
    [InlineData("missing-entry")]
    [InlineData("other-remote")]
    [InlineData("other-account")]
    [InlineData("conflicting-observation")]
    [InlineData("conflicting-catalog")]
    public async Task ProductionYouTubeRead_RejectsUncorroboratedReadableLegacyExport(string mismatch)
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        using var handler = new ProductionYouTubeReadHandler(scope.Playlist.Name) { RemoteIds = ["chosen-id"] };
        var remoteId = mismatch == "other-remote" ? "another-playlist" : "playlist";
        var observation = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = scope.UserId, SourceType = "youtube",
            ExternalId = mismatch == "wrong-video" ? "different-id" : "chosen-id",
            MatchStatus = TrackMatchingStatuses.Matched, TrackId = scope.Entry.TrackId
        };
        scope.Link.BaselineJson = new PlaylistSyncBaseline([new(scope.Entry.TrackId, observation.Id, "chosen-id", "youtube")]).Serialize();
        scope.Link.PendingWriteJson = scope.Link.BaselineJson;
        if (mismatch == "other-account") scope.Link.ExternalAccountId = "previous-account";
        scope.Db.TrackObservations.Add(observation);
        if (mismatch == "missing-entry") scope.Db.PlaylistEntries.Remove(scope.Entry);
        if (mismatch is "conflicting-observation" or "conflicting-catalog")
        {
            var otherTrack = new Track { Id = Guid.NewGuid() };
            scope.Db.Tracks.Add(otherTrack);
            if (mismatch == "conflicting-catalog")
            {
                var source = new ProviderCatalogItem { Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "chosen-id",
                    TrackId = otherTrack.Id, FactsJson = "{}" };
                scope.VerifyMapping(source);
                scope.Db.ProviderCatalogItems.Add(source);
            }
            else
            {
                observation.TrackId = otherTrack.Id;
                ObservationInput.SetPrivate(observation, "Conflicting recording", null, null, null, new());
            }
        }
        AddYouTubeExportAttempts(scope, ["chosen-id"], remoteId);
        await scope.Db.SaveChangesAsync();

        await using var readDb = scope.NewContext();
        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
        var exception = await Assert.ThrowsAsync<PlatformApiException>(() => CreateYouTubeReadProvider(readDb, handler)
            .ReadAsync(account, remoteId, default));
        Assert.Equal("remote_changed", exception.Code);
        Assert.Empty(await readDb.TrackMatchQueueItems.ToListAsync());
        var unchanged = await readDb.TrackObservations.SingleAsync(item => item.SourceType == "youtube");
        Assert.Equal((observation.Id, observation.TrackId, observation.InputKind), (unchanged.Id, unchanged.TrackId, unchanged.InputKind));
    }

    private static void AddYouTubeExportAttempts(Scope scope, IEnumerable<string> ids, string remoteId = "playlist")
        => scope.Db.PlaylistExportAttempts.AddRange(ids.Select(id => new PlaylistExportAttempt
        {
            UserId = scope.UserId, Service = "youtube", ExternalAccountId = "account",
            ServicePlaylistId = remoteId, ExternalTrackId = id
        }));
}

public abstract partial class PlaylistUnmatchedReviewTestBase
{
    protected sealed record EntryState(Guid Id, int OwnerUserId, Guid PlaylistId, Guid? TrackId,
        Guid? ObservationId, int Position, DateTimeOffset AddedAt, string? SourceService);

    protected sealed record ObservationState(Guid Id, int OwnerUserId, string SourceType, string ExternalId, Guid? TrackId,
        Guid? CatalogId, ObservationInputKind InputKind, string Status, string? Title, string? PrivateInputJson,
        string? Provenance, int Attempts, DateTimeOffset? LastAttempt, DateTimeOffset UpdatedAt);

    protected sealed record CanonicalState(Guid Id, string? RecordingId, string? Isrc, TrackVersionFlags VersionFlags,
        string? VersionEvidence, DateTimeOffset UpdatedAt);

    protected static IQueryable<EntryState> ReadEntryState(ApplicationDbContext db)
        => db.PlaylistEntries.AsNoTracking().OrderBy(item => item.Position).Select(item => new EntryState(
            item.Id, item.OwnerUserId, item.PlaylistId, item.TrackId, item.TrackObservationId, item.Position, item.AddedAt, item.SourceService));

    protected static IQueryable<ObservationState> ReadObservationState(ApplicationDbContext db)
        => db.TrackObservations.AsNoTracking().OrderBy(item => item.Id).Select(item => new ObservationState(
            item.Id, item.OwnerUserId, item.SourceType, item.ExternalId, item.TrackId, item.ProviderCatalogItemId,
            item.InputKind, item.MatchStatus, item.Title, item.PrivateInputJson, item.MatchProvenanceJson,
            item.MatchAttemptCount, item.LastMatchAttemptedAt, item.UpdatedAt));

    protected static IQueryable<CanonicalState> ReadCanonicalState(ApplicationDbContext db)
        => db.Tracks.AsNoTracking().OrderBy(item => item.Id).Select(item => new CanonicalState(
            item.Id, item.MbidRecording, item.Isrc, item.VersionFlags, item.VersionEvidence, item.UpdatedAt));

    protected static void AddVerifiedDestination(Scope scope, PlaylistEntry entry, string externalId)
    {
        var catalogItem = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = scope.Link.Service, ExternalId = externalId, TrackId = entry.TrackId, FactsJson = "{}"
        };
        scope.VerifyMapping(catalogItem, entry.TrackObservation!.Title!);
        scope.Db.ProviderCatalogItems.Add(catalogItem);
    }

    protected static async Task<PlaylistSourceOccurrence[]> ReadSourceOccurrencesAsync(
        ApplicationDbContext db, ServicePlaylistMapping link, string revision, int count)
    {
        var snapshot = await db.PlaylistSourceSnapshots.AsNoTracking().SingleAsync();
        Assert.Equal(link.Id, snapshot.MappingId);
        Assert.Equal(link.PlaylistId, snapshot.PlaylistId);
        Assert.Equal(link.UserId, snapshot.UserId);
        Assert.Equal(link.ConnectedServiceAccountId, snapshot.ConnectedServiceAccountId);
        Assert.Equal(link.ExternalAccountId, snapshot.ExternalAccountId);
        Assert.Equal(link.Service, snapshot.Service);
        Assert.Equal(link.ServicePlaylistId, snapshot.ServicePlaylistId);
        Assert.Equal(revision, snapshot.ProviderRevision);
        Assert.Equal(count, snapshot.OccurrenceCount);
        var slots = await db.PlaylistSourceOccurrences.AsNoTracking().OrderBy(item => item.Position).ToArrayAsync();
        Assert.Equal(Enumerable.Range(0, count), slots.Select(slot => slot.Position));
        Assert.All(slots, slot => Assert.Equal(link.Id, slot.MappingId));
        return slots;
    }

    protected sealed class ConflictWriteRecorder(string platformId, Func<IReadOnlyList<string>, string>? append = null)
        : IPlaylistAppendWriter
    {
        public string PlatformId => platformId;
        public int Writes { get; private set; }
        public List<AppendRequest> Appends { get; } = [];

        public sealed record AppendRequest(PlatformAccountContext Account, string PlaylistId, string[] Additions,
            PlaylistRemoteSnapshot Expected);

        public Task ValidateCreationAsync(PlatformAccountContext account, CancellationToken ct) => Task.CompletedTask;
        public Task ValidateDestinationAsync(PlatformAccountContext account, string id, CancellationToken ct) => Task.CompletedTask;

        public async Task<string> AppendAsync(PlatformAccountContext account, string playlistId, IReadOnlyList<string> additions,
            PlaylistRemoteSnapshot expected, CancellationToken ct, Func<CancellationToken, Task>? beforeSend = null)
        {
            if (beforeSend is not null) await beforeSend(ct);
            Appends.Add(new(account, playlistId, additions.ToArray(), expected));
            return append is not null ? append(additions) : throw new InvalidOperationException("Unexpected append.");
        }

        public Task<string> CreatePlaylistAsync(PlatformAccountContext account, string name, CancellationToken ct)
        {
            Writes++;
            return Task.FromResult("unexpected-playlist");
        }

        public Task ReconcileAsync(PlatformAccountContext account, string id, IReadOnlyList<string> ids,
            PlaylistRemoteSnapshot expected, CancellationToken ct)
        {
            Writes++;
            return Task.CompletedTask;
        }
    }

    protected static async Task InitializeYouTubeReadAsync(Scope scope, ProductionYouTubeReadHandler handler, bool export = true)
    {
        scope.Db.ChangeTracker.Clear();
        await scope.Review.ConfirmAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id, scope.Entry.Id,
            scope.Token(new TrackMatchSearchCandidate { CandidateSource = "youtube", ExternalId = "chosen-id",
                Title = "Everything Goes On", Artist = "Porter Robinson", DurationSeconds = 160 }), default);
        var link = await scope.Db.ServicePlaylistMappings.SingleAsync();
        link.BaselineJson = new PlaylistSyncBaseline([]).Serialize();
        link.BaselineName = scope.Playlist.Name;
        await scope.Db.SaveChangesAsync();
        if (!export) return;
        scope.Db.ChangeTracker.Clear();
        await new PlaylistSyncCoordinator(scope.Db, [CreateYouTubeReadProvider(scope.Db, handler)], [new ProductionYouTubeReadWriter(handler)],
            TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance).RunAsync(scope.UserId, scope.Playlist.Id, "youtube", default);
        Assert.Equal("success", (await scope.Db.ServicePlaylistMappings.SingleAsync()).LastSyncStatus);
    }

    protected static YouTubePlaylistSyncProvider CreateYouTubeReadProvider(ApplicationDbContext db, ProductionYouTubeReadHandler handler,
        ProviderCatalogStore? catalogStore = null)
    {
        var service = new YouTubeService(new ConfigurationBuilder().Build(), db,
            new TokenEncryptionService(new EphemeralDataProtectionProvider()), NullLogger<YouTubeService>.Instance,
            (_, _) => Task.FromResult(new Google.Apis.YouTube.v3.YouTubeService(new BaseClientService.Initializer
            { ApplicationName = "Cantaro rejected read tests", HttpClientFactory = handler })), catalogStore);
        return new(db, service, new TrackMatchQueue(db, TimeProvider.System),
            new TrackMatchingService(db, [], NullLogger<TrackMatchingService>.Instance),
            new PlaylistCanonicalReconciliationService(db), Options.Create(new TrackMatchingOptions()));
    }

    protected sealed class ProductionYouTubeReadHandler(string name) : HttpMessageHandler, Google.Apis.Http.IHttpClientFactory
    {
        public List<string> RemoteIds { get; set; } = [];
        public string Revision => "snapshot-" + string.Join(',', RemoteIds);
        public Dictionary<string, string?> VideoPrivacy { get; } = new(StringComparer.Ordinal);
        public HashSet<int> PrivatePlaylistPositions { get; init; } = [];
        public Action? OnItemsRead { get; set; }
        public int ReportedItemCountDelta { get; set; }
        public int VideoReads { get; private set; }
        public ConfigurableHttpClient CreateHttpClient(CreateHttpClientArgs args) => new(new ConfigurableMessageHandler(this));
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            object response;
            if (path.EndsWith("/playlists", StringComparison.Ordinal))
                response = new { items = new[] { new { id = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query)["id"].ToString(),
                    etag = Revision,
                    snippet = new { title = name }, contentDetails = new { itemCount = RemoteIds.Count + ReportedItemCountDelta } } } };
            else if (path.EndsWith("/playlistItems", StringComparison.Ordinal))
            {
                OnItemsRead?.Invoke();
                response = new { items = RemoteIds.Select((id, index) => new { id = "item-" + index,
                    snippet = new { title = id == "chosen-id" ? "Porter Robinson - Everything Goes On" : "New artist - New song",
                        position = index, videoOwnerChannelTitle = "Provider artist", resourceId = new { videoId = id } },
                    contentDetails = new { videoId = id }, status = new { privacyStatus = PrivatePlaylistPositions.Contains(index) ? "private" : "public" } }) };
            }
            else if (path.EndsWith("/search", StringComparison.Ordinal))
                response = new { items = Array.Empty<object>() };
            else if (path.EndsWith("/videos", StringComparison.Ordinal))
            {
                VideoReads++;
                response = new { items = RemoteIds.Distinct().Where(id => id.Length > 0 && VideoPrivacy.GetValueOrDefault(id, "public") is not null).Select(id => new { id,
                    snippet = new { title = "Provider song", channelTitle = "Provider artist", description = "Provider-only details" },
                    contentDetails = new { duration = "PT2M40S" }, status = new { privacyStatus = VideoPrivacy.GetValueOrDefault(id, "public") } }) };
            }
            else throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(response), Encoding.UTF8, "application/json") });
        }
    }

    protected sealed class ProductionYouTubeReadWriter(ProductionYouTubeReadHandler handler) : IPlaylistWriter
    {
        public string PlatformId => "youtube";
        public string CreatedPlaylistId { get; set; } = "playlist";
        public Task ValidateCreationAsync(PlatformAccountContext account, CancellationToken ct) => Task.CompletedTask;
        public Task<string> CreatePlaylistAsync(PlatformAccountContext account, string name, CancellationToken ct) => Task.FromResult(CreatedPlaylistId);
        public Task ValidateDestinationAsync(PlatformAccountContext account, string id, CancellationToken ct) => Task.CompletedTask;
        public Task ReconcileAsync(PlatformAccountContext account, string id, IReadOnlyList<string> ids,
            PlaylistRemoteSnapshot expected, CancellationToken ct)
        { handler.RemoteIds = ids.ToList(); return Task.CompletedTask; }
    }
}
