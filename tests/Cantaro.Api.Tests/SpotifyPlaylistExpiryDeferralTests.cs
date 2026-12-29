using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class SpotifyPlaylistExpiryDeferralTests
{
    [Fact]
    public async Task Sync_PreservesExactReceiptAndEntryWhileImportingAnUnrelatedOccurrence()
    {
        await using var scenario = await Scenario.CreateAsync();
        scenario.Spotify.Ids.Add(Scenario.NewSpotifyId);
        scenario.SpotifyMapping.DesiredName = "Approved rename";
        await scenario.Db.SaveChangesAsync();

        var bound = await scenario.BindRawAsync();
        Assert.Null(bound[0].TrackId);
        Assert.Null(bound[0].ObservationId);
        var deferred = bound[0].ReadScope?.DeferredSpotify;
        Assert.NotNull(deferred);
        Assert.Equal(scenario.Receipt, deferred.Receipt);
        Assert.Equal(scenario.Entry.TrackObservationId, deferred.EntryObservationId);
        Assert.NotEqual(deferred.Receipt.ObservationId, deferred.EntryObservationId);
        Assert.Null(bound[1].ReadScope);

        await scenario.SyncAsync();
        var entries = await scenario.Db.PlaylistEntries.OrderBy(entry => entry.Position).ToListAsync();
        Assert.Collection(entries,
            entry =>
            {
                Assert.Equal(scenario.Entry.Id, entry.Id);
                Assert.Equal(scenario.Entry.TrackObservationId, entry.TrackObservationId);
            },
            entry => Assert.Equal(scenario.NewTrackId, entry.TrackId));
        var saved = await scenario.ReadAcceptedBaselineAsync();
        Assert.Equal(scenario.Receipt, saved.Items[0]);
        Assert.Equal(Scenario.NewSpotifyId, saved.Items[1].ExternalId);
        Assert.DoesNotContain("DeferredSpotify", scenario.SpotifyMapping.BaselineJson);
        Assert.Equal("partial", scenario.SpotifyMapping.LastSyncStatus);
        Assert.Empty(scenario.Spotify.Writes);
        Assert.Equal(0, scenario.Spotify.ResolveCount);
        Assert.Equal(0, scenario.Spotify.RenameCount);
        Assert.Null(scenario.SpotifyMapping.MatchingProgressJson);
        Assert.False(await scenario.Db.PlaylistExportAttempts.AnyAsync(row => row.Service == "spotify"));
        Assert.Null(ObservationInput.Read(scenario.SpotifyObservation, scenario.SpotifyAccount.UserId, DateTimeOffset.UtcNow));
        Assert.Equal(new[] { "localSource", "newYouTube" }, Assert.Single(scenario.YouTube.Writes));

        // A later successful revalidation uses the normal read and write paths.
        scenario.Catalog.RevalidateAfter = DateTimeOffset.UtcNow.AddDays(1);
        scenario.SpotifyMapping.DesiredName = null;
        await scenario.Db.SaveChangesAsync();
        await scenario.SyncAsync();
        Assert.Equal("success", scenario.SpotifyMapping.LastSyncStatus);
        Assert.Empty(scenario.Spotify.Writes);
        Assert.Null((await scenario.BindRawAsync())[0].ReadScope?.DeferredSpotify);
    }

    [Fact]
    public async Task Sync_DoesNotReplaceSpotifyToExportAnUnrelatedLocalEntry()
    {
        await using var scenario = await Scenario.CreateAsync();
        var source = await scenario.Db.TrackObservations.SingleAsync(item => item.ExternalId == Scenario.NewSpotifyId);
        scenario.Db.PlaylistEntries.Add(new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = source.OwnerUserId, PlaylistId = scenario.Entry.PlaylistId,
            TrackId = source.TrackId, TrackObservationId = source.Id, SourceService = "spotify", Position = 1
        });
        await scenario.Db.SaveChangesAsync();

        await scenario.SyncAsync("spotify");
        Assert.Empty(scenario.Spotify.Writes);
        Assert.Equal(Scenario.ExpiredSpotifyId, Assert.Single(scenario.Spotify.Ids));
        Assert.Equal(2, await scenario.Db.PlaylistEntries.CountAsync());

        scenario.Catalog.RevalidateAfter = DateTimeOffset.UtcNow.AddDays(1);
        await scenario.Db.SaveChangesAsync();
        await scenario.SyncAsync("spotify");
        Assert.Equal(new[] { Scenario.ExpiredSpotifyId, Scenario.NewSpotifyId }, Assert.Single(scenario.Spotify.Writes));
    }

    [Theory]
    [InlineData("cantaro")]
    [InlineData("platform")]
    public async Task ResolveOrder_WaitsForDeferredSpotifyOccurrenceBeforeApplyingPlatformOrder(string use)
    {
        await using var scenario = await Scenario.CreateAsync();
        const string third = "thirdSpotify";
        await scenario.AcknowledgeAsync(Scenario.NewSpotifyId, third);
        var link = scenario.SpotifyMapping;
        var baseline = PlaylistSyncBaseline.Parse(link.BaselineJson)! with { OrderConflict = true };
        var conflict = baseline.Serialize();
        link.BaselineJson = conflict;
        link.LastSyncStatus = "order_conflict";
        var local = await scenario.Db.PlaylistEntries.OrderBy(entry => entry.Position).ToListAsync();
        (local[0].Position, local[1].Position) = (local[1].Position, local[0].Position);
        await scenario.Db.SaveChangesAsync();
        scenario.Spotify.Ids.Reverse();

        var coordinator = new PlaylistSyncCoordinator(scenario.Db, [scenario.Spotify, scenario.YouTube],
            [scenario.Spotify, scenario.YouTube], TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance);
        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            coordinator.ResolveOrderAsync(link.UserId, link.PlaylistId, link.Id, use, default));
        Assert.Equal(409, error.StatusCode);
        Assert.Equal("spotify_order_verification_pending", error.Code);
        Assert.Contains("try again", error.Message);
        var pending = await scenario.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync(item => item.Id == link.Id);
        Assert.Equal("order_conflict", pending.LastSyncStatus);
        Assert.Equal(conflict, pending.BaselineJson);
        Assert.Equal(new[] { Scenario.NewSpotifyId, Scenario.ExpiredSpotifyId, third }, await scenario.ReadLocalOrderAsync());
        Assert.Empty(scenario.Spotify.Writes);

        scenario.Catalog.RevalidateAfter = DateTimeOffset.UtcNow.AddDays(1);
        await scenario.Db.SaveChangesAsync();
        await coordinator.ResolveOrderAsync(link.UserId, link.PlaylistId, link.Id, "platform", default);
        var spotifyOrder = new[] { third, Scenario.NewSpotifyId, Scenario.ExpiredSpotifyId };
        Assert.Equal(spotifyOrder, await scenario.ReadLocalOrderAsync());
        Assert.False(PlaylistSyncBaseline.Parse(link.BaselineJson)!.OrderConflict);

        await scenario.SyncAsync("spotify");
        Assert.Equal("success", link.LastSyncStatus);
        Assert.Equal(spotifyOrder, scenario.Spotify.Ids);
        Assert.Empty(scenario.Spotify.Writes);
    }

    [Fact]
    public async Task Sync_AppliesSpotifyReorderAfterTheDeferredOccurrenceRefreshes()
    {
        await using var scenario = await Scenario.CreateAsync();
        await scenario.AcknowledgeAsync(Scenario.NewSpotifyId);
        scenario.Spotify.Ids.Reverse();

        await scenario.SyncAsync("spotify");
        Assert.Equal(new[] { Scenario.ExpiredSpotifyId, Scenario.NewSpotifyId }, await scenario.ReadLocalOrderAsync());
        Assert.Empty(scenario.Spotify.Writes);
        Assert.Equal(0, scenario.Spotify.ResolveCount);
        Assert.Null(scenario.SpotifyMapping.MatchingProgressJson);
        Assert.False(await scenario.Db.PlaylistExportAttempts.AnyAsync(row => row.Service == "spotify"));

        await scenario.RefreshAndSyncAsync();
        Assert.Equal(new[] { Scenario.NewSpotifyId, Scenario.ExpiredSpotifyId }, await scenario.ReadLocalOrderAsync());
        Assert.Equal("success", scenario.SpotifyMapping.LastSyncStatus);
        Assert.Empty(scenario.Spotify.Writes);
    }

    [Fact]
    public async Task Sync_ReportsConflictingLocalOrderAfterTheDeferredOccurrenceRefreshes()
    {
        await using var scenario = await Scenario.CreateAsync();
        const string third = "thirdSpotify";
        await scenario.AcknowledgeAsync(Scenario.NewSpotifyId, third);
        scenario.Spotify.Ids.Reverse(0, 2);
        var local = await scenario.Db.PlaylistEntries.OrderBy(entry => entry.Position).ToListAsync();
        (local[1].Position, local[2].Position) = (local[2].Position, local[1].Position);
        await scenario.Db.SaveChangesAsync();

        await scenario.SyncAsync("spotify");
        Assert.Equal("partial", scenario.SpotifyMapping.LastSyncStatus);

        await scenario.RefreshAndSyncAsync();
        Assert.Equal(new[] { Scenario.ExpiredSpotifyId, third, Scenario.NewSpotifyId }, await scenario.ReadLocalOrderAsync());
        Assert.Equal("order_conflict", scenario.SpotifyMapping.LastSyncStatus);
        Assert.Empty(scenario.Spotify.Writes);
    }

    [Fact]
    public async Task Sync_AppliesMembershipChangesDuringDeferralAndReordersDuplicatesAfterRefresh()
    {
        await using var scenario = await Scenario.CreateAsync();
        const string removed = "removedSpotify";
        const string added = "addedSpotify";
        (await scenario.Db.Playlists.SingleAsync()).AllowDuplicateTracks = true;
        await scenario.AcknowledgeAsync(Scenario.NewSpotifyId, Scenario.ExpiredSpotifyId, Scenario.NewSpotifyId, removed);
        var oldReceipts = PlaylistSyncBaseline.Parse(scenario.SpotifyMapping.BaselineJson)!.Items
            .Where(item => item.ExternalId == Scenario.ExpiredSpotifyId).ToArray();
        await scenario.RegisterAsync(added);
        scenario.Spotify.Ids.Clear();
        scenario.Spotify.Ids.AddRange([Scenario.NewSpotifyId, Scenario.NewSpotifyId, added,
            Scenario.ExpiredSpotifyId, Scenario.ExpiredSpotifyId]);

        await scenario.SyncAsync("spotify");
        Assert.Equal(new[] { Scenario.ExpiredSpotifyId, Scenario.NewSpotifyId, Scenario.ExpiredSpotifyId,
            Scenario.NewSpotifyId, added }, await scenario.ReadLocalOrderAsync());
        var saved = await scenario.ReadAcceptedBaselineAsync();
        Assert.Equal(oldReceipts, saved.Items.Where(item => item.ExternalId == Scenario.ExpiredSpotifyId));
        Assert.Empty(scenario.Spotify.Writes);

        await scenario.RefreshAndSyncAsync();
        Assert.Equal(new[] { Scenario.NewSpotifyId, Scenario.NewSpotifyId, added,
            Scenario.ExpiredSpotifyId, Scenario.ExpiredSpotifyId }, await scenario.ReadLocalOrderAsync());
        Assert.Equal("success", scenario.SpotifyMapping.LastSyncStatus);
        Assert.Empty(scenario.Spotify.Writes);
    }

    [Fact]
    public async Task Sync_UsesTheSameAdditionPlacementWhenSpotifyIdsShareATrack()
    {
        await using var scenario = await Scenario.CreateAsync();
        const string alternate = "alternateSpotify";
        const string added = "addedSpotify";
        scenario.SpotifyMapping.SyncMode = "import_only";
        await scenario.AcknowledgeAsync(Scenario.NewSpotifyId);
        await scenario.RegisterAsync(alternate, scenario.Entry.TrackId);
        await scenario.RegisterAsync(added);
        scenario.Spotify.Ids.Clear();
        scenario.Spotify.Ids.AddRange([Scenario.NewSpotifyId, alternate, added, Scenario.ExpiredSpotifyId]);

        await scenario.SyncAsync("spotify");
        Assert.Equal(new[] { Scenario.ExpiredSpotifyId, added, Scenario.NewSpotifyId }, await scenario.ReadLocalOrderAsync());

        await scenario.RefreshAndSyncAsync();
        Assert.Equal(new[] { Scenario.NewSpotifyId, Scenario.ExpiredSpotifyId, added }, await scenario.ReadLocalOrderAsync());
        Assert.Equal("success", scenario.SpotifyMapping.LastSyncStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sync_RemovesAnAliasWithoutReplacingTheDeferredOccurrence(bool sharedLocalSource)
    {
        await using var scenario = await Scenario.CreateAsync();
        const string alternate = "alternateSpotify";
        var sourceId = scenario.Entry.TrackObservationId;
        (await scenario.Db.Playlists.SingleAsync()).AllowDuplicateTracks = true;
        var aliasObservation = await scenario.RegisterAsync(alternate, scenario.Entry.TrackId);
        await scenario.AcknowledgeAsync(alternate, Scenario.NewSpotifyId);
        var before = await scenario.Db.PlaylistEntries.OrderBy(entry => entry.Position).ToListAsync();
        Assert.Equal(aliasObservation.Id, before[1].TrackObservationId);
        if (sharedLocalSource)
        {
            before[1].TrackObservationId = sourceId;
            before[1].SourceService = scenario.Entry.SourceService;
        }
        before[0].Position = 2;
        before[1].Position = 0;
        before[2].Position = 1;
        var previous = PlaylistSyncBaseline.Parse(scenario.SpotifyMapping.BaselineJson)!;
        scenario.SpotifyMapping.BaselineJson = (previous with
        {
            Items = [previous.Items[1], previous.Items[2], previous.Items[0]]
        }).Serialize();
        await scenario.Db.SaveChangesAsync();
        scenario.Spotify.Ids.Remove(alternate);

        var remote = await scenario.BindRawAsync();
        Assert.Equal(scenario.Receipt, remote[0].ReadScope?.DeferredSpotify?.Receipt);
        await scenario.SyncAsync("spotify");

        var entries = await scenario.Db.PlaylistEntries.AsNoTracking().OrderBy(entry => entry.Position).ToListAsync();
        Assert.Equal(new[] { before[2].Id, scenario.Entry.Id }, entries.Select(entry => entry.Id));
        Assert.Equal(before[2].TrackObservationId, entries[0].TrackObservationId);
        Assert.Equal(sourceId, entries[1].TrackObservationId);
        Assert.Equal("youtube", entries[1].SourceService);
        var saved = await scenario.ReadAcceptedBaselineAsync();
        Assert.Equal(new[] { previous.Items[2], scenario.Receipt }, saved.Items);
        Assert.Equal(scenario.SpotifyObservation.Id, saved.Items[1].ObservationId);
        Assert.Equal("partial", scenario.SpotifyMapping.LastSyncStatus);
        Assert.Empty(scenario.Spotify.Writes);
        Assert.Equal(0, scenario.Spotify.ResolveCount);

        await scenario.RefreshAndSyncAsync();

        entries = await scenario.Db.PlaylistEntries.AsNoTracking().OrderBy(entry => entry.Position).ToListAsync();
        Assert.Equal(new[] { scenario.Entry.Id, before[2].Id }, entries.Select(entry => entry.Id));
        Assert.Equal(scenario.SpotifyObservation.Id, entries[0].TrackObservationId);
        Assert.Equal(before[2].TrackObservationId, entries[1].TrackObservationId);
        saved = await scenario.ReadAcceptedBaselineAsync();
        Assert.Equal(new[] { Scenario.ExpiredSpotifyId, Scenario.NewSpotifyId }, saved.Items.Select(item => item.ExternalId));
        Assert.Equal(scenario.Entry.Id, saved.Items[0].DestinationBinding?.EntryId);
        Assert.Equal("success", scenario.SpotifyMapping.LastSyncStatus);
        Assert.Empty(scenario.Spotify.Writes);
    }

    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(false, false, true, false, false)]
    [InlineData(true, false, true, false, false)]
    [InlineData(false, true, true, false, false)]
    [InlineData(true, true, true, false, false)]
    [InlineData(true, false, true, true, false)]
    [InlineData(true, true, true, true, false)]
    [InlineData(true, false, true, false, true)]
    [InlineData(true, true, true, false, true)]
    public async Task Sync_PreservesBothSpotifyAliasEntriesWhenTheirOrderChanges(bool sharedLocalSource, bool resolveOrder,
        bool bindAlias, bool verifiedAlias, bool expireLocalSource)
    {
        await using var scenario = await Scenario.CreateAsync();
        const string alternate = "alternateSpotify";
        (await scenario.Db.Playlists.SingleAsync()).AllowDuplicateTracks = true;
        var spotifyAliasObservation = await scenario.RegisterAsync(alternate, scenario.Entry.TrackId);
        await scenario.AcknowledgeAsync(alternate, Scenario.NewSpotifyId);
        var link = scenario.SpotifyMapping;
        var before = await scenario.Db.PlaylistEntries.OrderBy(entry => entry.Position).ToListAsync();
        var aliasEntry = before[1];
        var middleEntry = before[2];
        if (sharedLocalSource)
        {
            aliasEntry.TrackObservationId = scenario.Entry.TrackObservationId;
            aliasEntry.SourceService = scenario.Entry.SourceService;
        }
        var localSource = scenario.Entry.TrackObservation!;
        ProviderCatalogItem? localCatalog = null;
        if (expireLocalSource)
        {
            var now = DateTimeOffset.UtcNow;
            localCatalog = CatalogFixture.Associate(new ProviderCatalogItem
            {
                Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = localSource.ExternalId, Revision = 1,
                FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts { Title = "Acknowledged track" }),
                VisibilityState = CatalogVisibility.Public, VerificationMethod = CatalogVerificationMethods.YouTubePublicVideo,
                VerifiedAt = now.AddDays(-1), RevalidateAfter = now.AddDays(1)
            }, scenario.Entry.TrackId!.Value);
            scenario.Db.Add(localCatalog);
            ObservationInput.SetPublic(localSource, localCatalog);
            ProviderRecordingAssociations.SetExactResult(localSource, localCatalog);
            Assert.True(ProviderCatalogPolicy.IsVerified(localCatalog, now));
            Assert.NotNull(ObservationInput.Read(localSource, link.UserId, now));
        }
        if (verifiedAlias)
        {
            var now = DateTimeOffset.UtcNow;
            var aliasCatalog = CatalogFixture.Associate(new ProviderCatalogItem
            {
                Id = Guid.NewGuid(), SourceType = "spotify", ExternalId = alternate, Revision = 1,
                FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts { Title = alternate }),
                VisibilityState = CatalogVisibility.Public, VerificationMethod = CatalogVerificationMethods.SpotifyApplication,
                VerifiedAt = now, RevalidateAfter = now.AddDays(1)
            }, scenario.Entry.TrackId!.Value);
            scenario.Db.Add(aliasCatalog);
            ObservationInput.SetPublic(spotifyAliasObservation, aliasCatalog);
            ProviderRecordingAssociations.SetExactResult(spotifyAliasObservation, aliasCatalog);
        }
        scenario.Entry.Position = 2;
        aliasEntry.Position = 0;
        middleEntry.Position = 1;
        var baseline = PlaylistSyncBaseline.Parse(link.BaselineJson)!;
        var boundAlias = PlaylistSyncItem.From(aliasEntry) with { ExternalId = alternate, Service = link.Service,
            DestinationBinding = PlaylistDestinationBinding.From(link, aliasEntry) };
        var aliasReceipt = bindAlias ? boundAlias : baseline.Items[1];
        var middleReceipt = baseline.Items[2] with { DestinationBinding = PlaylistDestinationBinding.From(link, middleEntry) };
        link.BaselineJson = (baseline with { Items = [aliasReceipt, middleReceipt, scenario.Receipt] }).Serialize();
        var localSources = before.ToDictionary(entry => entry.Id, entry => (entry.TrackId, entry.TrackObservationId, entry.SourceService));
        await scenario.Db.SaveChangesAsync();
        scenario.Spotify.Ids.Clear();
        string[] spotifyOrder = [Scenario.ExpiredSpotifyId, Scenario.NewSpotifyId, alternate];
        scenario.Spotify.Ids.AddRange(spotifyOrder);

        var remote = await scenario.BindRawAsync();
        Assert.Equal(scenario.Receipt, remote[0].ReadScope?.DeferredSpotify?.Receipt);
        if (sharedLocalSource)
        {
            var aliasSlot = Assert.Single(remote, item => item.ExternalId == alternate);
            var snapshot = await scenario.Spotify.ReadAsync(scenario.SpotifyAccount, link.ServicePlaylistId, default);
            var observedAlias = Assert.Single(snapshot.Tracks, item => item.ExternalId == alternate);
            if (verifiedAlias)
            {
                Assert.Null(aliasSlot.ReadScope);
                Assert.Equal(spotifyAliasObservation.Id, observedAlias.ObservationId);
            }
            else
            {
                Assert.NotNull(aliasSlot.ReadScope);
                Assert.Equal(aliasEntry.TrackObservationId, observedAlias.ObservationId);
            }
        }
        await scenario.SyncAsync("spotify");
        Assert.Equal("partial", link.LastSyncStatus);
        await AssertEntriesAndReceiptsAsync([aliasEntry.Id, middleEntry.Id, scenario.Entry.Id],
            [alternate, Scenario.NewSpotifyId, Scenario.ExpiredSpotifyId], aliasReceipt);

        if (localCatalog is not null)
        {
            localCatalog.RevalidateAfter = DateTimeOffset.UtcNow.AddMinutes(-1);
            Assert.Null(ObservationInput.Read(localSource, link.UserId, DateTimeOffset.UtcNow));
        }
        scenario.Catalog.RevalidateAfter = DateTimeOffset.UtcNow.AddDays(1);
        if (resolveOrder)
        {
            link.BaselineJson = (PlaylistSyncBaseline.Parse(link.BaselineJson)! with { OrderConflict = true }).Serialize();
            link.LastSyncStatus = "order_conflict";
        }
        await scenario.Db.SaveChangesAsync();
        if (resolveOrder)
        {
            var coordinator = new PlaylistSyncCoordinator(scenario.Db, [scenario.Spotify, scenario.YouTube],
                [scenario.Spotify, scenario.YouTube], TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance);
            await coordinator.ResolveOrderAsync(link.UserId, link.PlaylistId, link.Id, "platform", default);
            Assert.False(PlaylistSyncBaseline.Parse(link.BaselineJson)!.OrderConflict);
        }
        else await scenario.SyncAsync("spotify");

        Guid[] entryOrder = [scenario.Entry.Id, middleEntry.Id, aliasEntry.Id];
        await AssertEntriesAndReceiptsAsync(entryOrder, spotifyOrder, boundAlias);
        await scenario.SyncAsync("spotify");
        await AssertEntriesAndReceiptsAsync(entryOrder, spotifyOrder, boundAlias);
        Assert.Equal("success", link.LastSyncStatus);

        async Task AssertEntriesAndReceiptsAsync(Guid[] entryIds, string[] externalIds, PlaylistSyncItem expectedAlias)
        {
            var entries = await scenario.Db.PlaylistEntries.AsNoTracking().OrderBy(entry => entry.Position).ToListAsync();
            Assert.Equal(entryIds, entries.Select(entry => entry.Id));
            Assert.All(entries, entry => Assert.Equal(localSources[entry.Id], (entry.TrackId, entry.TrackObservationId, entry.SourceService)));
            var receipts = (await scenario.ReadAcceptedBaselineAsync()).Items;
            Assert.Equal(externalIds, receipts.Select(item => item.ExternalId));
            Assert.Equal(scenario.Receipt, Assert.Single(receipts, item => item.ExternalId == Scenario.ExpiredSpotifyId));
            Assert.Equal(expectedAlias, Assert.Single(receipts, item => item.ExternalId == alternate));
            Assert.Equal(spotifyOrder, scenario.Spotify.Ids);
            Assert.Empty(scenario.Spotify.Writes);
            Assert.Equal(0, scenario.Spotify.RenameCount);
            Assert.Equal(0, scenario.Spotify.ResolveCount);
            Assert.False(await scenario.Db.PlaylistExportAttempts.AnyAsync(row => row.Service == "spotify"
                && (row.ExternalTrackId != alternate || bindAlias)));
            if (bindAlias) Assert.Null(link.MatchingProgressJson);
        }
    }

    [Theory]
    [InlineData("wrong mapping")]
    [InlineData("reused entry")]
    [InlineData("repeated slot")]
    [InlineData("different read observation")]
    public async Task BindForCoordinator_DoesNotReserveAnUnprovenSpotifyAlias(string change)
    {
        await using var scenario = await Scenario.CreateAsync();
        const string alternate = "alternateSpotify";
        (await scenario.Db.Playlists.SingleAsync()).AllowDuplicateTracks = true;
        scenario.Catalog.RevalidateAfter = DateTimeOffset.UtcNow.AddDays(1);
        var aliasObservation = await scenario.RegisterAsync(alternate, scenario.Entry.TrackId);
        await scenario.AcknowledgeAsync(alternate);
        var link = scenario.SpotifyMapping;
        var aliasEntry = await scenario.Db.PlaylistEntries.SingleAsync(entry => entry.TrackObservationId == aliasObservation.Id);
        var baseline = PlaylistSyncBaseline.Parse(link.BaselineJson)!;
        var binding = PlaylistDestinationBinding.From(link, aliasEntry);
        if (change == "wrong mapping") binding = binding with { MappingId = Guid.NewGuid() };
        if (change == "reused entry") binding = binding with { EntryId = scenario.Entry.Id };
        link.BaselineJson = (baseline with { Items = [scenario.Receipt, baseline.Items[1] with { DestinationBinding = binding }] }).Serialize();
        await scenario.Db.SaveChangesAsync();
        if (change == "repeated slot") scenario.Spotify.Ids.Add(alternate);

        var snapshot = await scenario.Spotify.ReadAsync(scenario.SpotifyAccount, link.ServicePlaylistId, default);
        var items = snapshot.Tracks.Select(item => PlaylistSyncItem.From(item, "spotify")).ToList();
        if (change == "different read observation")
            snapshot = snapshot with { Tracks = [snapshot.Tracks[0], snapshot.Tracks[1] with { ObservationId = Guid.NewGuid() }] };
        var bound = await PlaylistDestinationReadBindings.BindAsync(scenario.Db, link, scenario.SpotifyAccount, items, default,
            spotifyAliasRead: snapshot);

        Assert.Equal(scenario.Spotify.Ids, bound.Select(item => item.ExternalId));
        Assert.All(bound.Where(item => item.ExternalId == alternate), item => Assert.False(item.IsSpotifyAlias));
    }

    [Fact]
    public async Task BindRaw_ExpiredPublicInputWithoutRecordingAssociationKeepsOrdinaryReadBinding()
    {
        await using var scenario = await Scenario.CreateAsync();
        scenario.Catalog.TrackId = null;
        scenario.Catalog.AssociationState = RecordingAssociationState.Unknown;
        scenario.Catalog.AssociationFactsRevision = null;
        scenario.Entry.TrackObservationId = scenario.SpotifyObservation.Id;
        await scenario.Db.SaveChangesAsync();

        var bound = Assert.Single(await scenario.BindRawAsync());
        Assert.NotNull(bound.ReadScope);
        Assert.Null(bound.ReadScope.DeferredSpotify);
        Assert.Equal(scenario.Receipt.TrackId, bound.TrackId);
        Assert.Equal(scenario.Receipt.ObservationId, bound.ObservationId);
        var rebound = Assert.Single(await PlaylistDestinationReadBindings.BindAsync(scenario.Db, scenario.SpotifyMapping,
            scenario.SpotifyAccount, [PlaylistSyncItem.From(bound, "spotify")], default));
        Assert.Equal(scenario.Receipt, rebound);
    }

    [Theory]
    [InlineData("withdrawn")]
    [InlineData("conflicted")]
    [InlineData("catalog revision")]
    [InlineData("fresh catalog revision")]
    [InlineData("observation revision")]
    [InlineData("different recording")]
    [InlineData("not music")]
    [InlineData("wrong user")]
    [InlineData("wrong account")]
    [InlineData("wrong external account")]
    [InlineData("wrong mapping")]
    [InlineData("wrong playlist")]
    [InlineData("wrong external playlist")]
    [InlineData("pending write")]
    [InlineData("duplicate occurrence")]
    public async Task BindRaw_RejectsExpiredReceiptWithAnotherReasonToDistrustIt(string change)
    {
        await using var scenario = await Scenario.CreateAsync();
        var binding = scenario.Receipt.DestinationBinding!;
        switch (change)
        {
            case "withdrawn":
                scenario.Catalog.VisibilityState = CatalogVisibility.Withdrawn;
                break;
            case "conflicted":
                scenario.Catalog.AssociationState = RecordingAssociationState.Conflicted;
                break;
            case "catalog revision":
                scenario.Catalog.Revision++;
                break;
            case "fresh catalog revision":
                scenario.Catalog.Revision++;
                scenario.Catalog.RevalidateAfter = DateTimeOffset.UtcNow.AddDays(1);
                break;
            case "observation revision":
                ObservationInput.RecordMatch(scenario.SpotifyObservation, new(ObservationMatchKind.ExactProvider,
                    scenario.Catalog.Id, CatalogRevision: scenario.Catalog.Revision - 1));
                break;
            case "different recording":
                scenario.Catalog.TrackId = scenario.NewTrackId;
                break;
            case "not music":
                scenario.SpotifyObservation.MatchStatus = TrackMatchingStatuses.NotMusic;
                break;
            case "wrong user":
                scenario.SaveReceipt(binding with { UserId = binding.UserId + 1 });
                break;
            case "wrong account":
                scenario.SaveReceipt(binding with { ConnectedServiceAccountId = binding.ConnectedServiceAccountId + 1 });
                break;
            case "wrong external account":
                scenario.SaveReceipt(binding with { ExternalAccountId = "otherAccount" });
                break;
            case "wrong mapping":
                scenario.SaveReceipt(binding with { MappingId = Guid.NewGuid() });
                break;
            case "wrong playlist":
                scenario.SaveReceipt(binding with { PlaylistId = Guid.NewGuid() });
                break;
            case "wrong external playlist":
                scenario.SaveReceipt(binding with { ServicePlaylistId = "otherPlaylist" });
                break;
            case "pending write":
                scenario.SpotifyMapping.PendingWriteJson = scenario.SpotifyMapping.BaselineJson;
                break;
            case "duplicate occurrence":
                scenario.Spotify.Ids.Add(Scenario.ExpiredSpotifyId);
                break;
        }
        await scenario.Db.SaveChangesAsync();

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => scenario.BindRawAsync());
        Assert.Equal("remote_changed", failure.Code);
    }

    [Theory]
    [InlineData("association revision")]
    [InlineData("withdrawn")]
    [InlineData("conflicted")]
    [InlineData("different recording")]
    [InlineData("different local observation")]
    [InlineData("missing receipt")]
    public async Task BindForCoordinator_RechecksDeferredEvidence(string change)
    {
        await using var scenario = await Scenario.CreateAsync();
        var saved = Assert.Single(await scenario.BindRawAsync());
        Assert.NotNull(saved.ReadScope?.DeferredSpotify);
        switch (change)
        {
            case "association revision":
                scenario.Catalog.AssociationRevision++;
                break;
            case "withdrawn":
                scenario.Catalog.VisibilityState = CatalogVisibility.Withdrawn;
                break;
            case "conflicted":
                scenario.Catalog.AssociationState = RecordingAssociationState.Conflicted;
                break;
            case "different recording":
                scenario.Catalog.TrackId = scenario.NewTrackId;
                break;
            case "different local observation":
                scenario.Entry.TrackObservationId = scenario.SpotifyObservation.Id;
                break;
            case "missing receipt":
                scenario.SpotifyMapping.BaselineJson = new PlaylistSyncBaseline([]).Serialize();
                break;
        }
        await scenario.Db.SaveChangesAsync();

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => PlaylistDestinationReadBindings.BindAsync(
            scenario.Db, scenario.SpotifyMapping, scenario.SpotifyAccount,
            [PlaylistSyncItem.From(saved, "spotify")], default));
        Assert.Equal("remote_changed", failure.Code);
    }

    private sealed class Scenario(ApplicationDbContext db, ServicePlaylistMapping spotifyMapping, PlaylistEntry entry,
        TrackObservation spotifyObservation, ProviderCatalogItem catalog, PlaylistSyncItem receipt, Guid newTrackId,
        FakeProvider spotify, FakeProvider youTube) : IAsyncDisposable
    {
        public const string ExpiredSpotifyId = "expiredSpotify";
        public const string NewSpotifyId = "newSpotify";
        private const int UserId = 71;
        public ApplicationDbContext Db => db;
        public ServicePlaylistMapping SpotifyMapping => spotifyMapping;
        public PlaylistEntry Entry => entry;
        public TrackObservation SpotifyObservation => spotifyObservation;
        public ProviderCatalogItem Catalog => catalog;
        public PlaylistSyncItem Receipt => receipt;
        public Guid NewTrackId => newTrackId;
        public FakeProvider Spotify => spotify;
        public FakeProvider YouTube => youTube;
        public PlatformAccountContext SpotifyAccount => new(UserId, spotifyMapping.ConnectedServiceAccountId, spotifyMapping.ExternalAccountId);

        public static async Task<Scenario> CreateAsync()
        {
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            var user = TestUserFactory.Create(UserId, "spotify-deferral@example.com");
            var playlist = new Playlist { Id = Guid.NewGuid(), UserId = UserId, Name = "Playlist" };
            var track = new Track { Id = Guid.NewGuid() };
            var added = new Track { Id = Guid.NewGuid() };
            var now = DateTimeOffset.UtcNow;
            var catalog = CatalogFixture.Associate(new ProviderCatalogItem
            {
                Id = Guid.NewGuid(), SourceType = "spotify", ExternalId = ExpiredSpotifyId, Revision = 2,
                FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts { Title = "Acknowledged track" }),
                VisibilityState = CatalogVisibility.Public, VerificationMethod = CatalogVerificationMethods.SpotifyApplication,
                VerifiedAt = now.AddDays(-40), RevalidateAfter = now.AddDays(-10)
            }, track.Id);
            var local = Observation(track, "youtube", "localSource");
            var previous = Observation(track, "spotify", ExpiredSpotifyId);
            ObservationInput.SetPublic(previous, catalog);
            ProviderRecordingAssociations.SetExactResult(previous, catalog);
            var newObservation = Observation(added, "spotify", NewSpotifyId);
            var entry = new PlaylistEntry
            {
                Id = Guid.NewGuid(), PlaylistId = playlist.Id, OwnerUserId = UserId, TrackId = track.Id,
                TrackObservation = local, TrackObservationId = local.Id, SourceService = "youtube"
            };
            var spotify = Mapping("spotify", 80);
            var youTube = Mapping("youtube", 81);
            var receipt = new PlaylistSyncItem(track.Id, previous.Id, previous.ExternalId, "spotify",
                PlaylistDestinationBinding.From(spotify, entry));
            spotify.BaselineJson = new PlaylistSyncBaseline([receipt], "oldRevision").Serialize();
            youTube.BaselineJson = new PlaylistSyncBaseline([PlaylistSyncItem.From(entry)]).Serialize();
            db.AddRange(user, playlist, track, added, catalog, local, previous, newObservation, entry, spotify, youTube);
            await db.SaveChangesAsync();
            var spotifyProvider = new FakeProvider(db, "spotify",
                new() { [ExpiredSpotifyId] = (track.Id, previous.Id), [NewSpotifyId] = (added.Id, newObservation.Id) },
                [ExpiredSpotifyId]);
            var youTubeProvider = new FakeProvider(db, "youtube",
                new() { ["localSource"] = (track.Id, local.Id), ["newYouTube"] = (added.Id, null) }, ["localSource"]);
            return new(db, spotify, entry, previous, catalog, receipt, added.Id, spotifyProvider, youTubeProvider);

            static TrackObservation Observation(Track track, string service, string externalId) => new()
            {
                Id = Guid.NewGuid(), OwnerUserId = UserId, SourceType = service, ExternalId = externalId,
                Title = externalId, TrackId = track.Id, InputKind = ObservationInputKind.Private,
                MatchStatus = TrackMatchingStatuses.Matched
            };

            ServicePlaylistMapping Mapping(string service, int accountId)
            {
                var account = new ConnectedServiceAccount
                {
                    Id = accountId, UserId = UserId, Service = service,
                    ExternalAccountId = service + "Account", ConnectionState = "connected"
                };
                return new()
                {
                    Id = Guid.NewGuid(), Service = service, UserId = UserId, State = "active",
                    ServicePlaylistId = service + "Playlist", PlaylistId = playlist.Id, SyncMode = "bidirectional",
                    ConnectedServiceAccount = account, ConnectedServiceAccountId = account.Id,
                    ExternalAccountId = account.ExternalAccountId, BaselineName = playlist.Name
                };
            }
        }

        public Task<IReadOnlyList<PlaylistRemoteTrack>> BindRawAsync()
            => spotify.BindRawAsync(SpotifyAccount, spotifyMapping.ServicePlaylistId, default);

        public async Task<PlaylistSyncBaseline> ReadAcceptedBaselineAsync()
        {
            var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(mapping => mapping.Id == spotifyMapping.Id);
            return (await PlaylistReceiptStore.ReadAsync(db, link, default))!;
        }

        public Task SyncAsync(string? service = null)
            => new PlaylistSyncCoordinator(db, [spotify, youTube], [spotify, youTube], TimeProvider.System,
                NullLogger<PlaylistSyncCoordinator>.Instance).RunAsync(UserId, spotifyMapping.PlaylistId, service, default);

        public async Task RefreshAndSyncAsync()
        {
            catalog.RevalidateAfter = DateTimeOffset.UtcNow.AddDays(1);
            await db.SaveChangesAsync();
            await SyncAsync("spotify");
        }

        public async Task<string[]> ReadLocalOrderAsync()
            => await db.PlaylistEntries.OrderBy(item => item.Position)
                .Select(item => item.TrackId == entry.TrackId ? ExpiredSpotifyId : item.TrackObservation!.ExternalId).ToArrayAsync();

        public async Task<TrackObservation> RegisterAsync(string id, Guid? existingTrackId = null)
        {
            var observation = await db.TrackObservations.SingleOrDefaultAsync(item => item.ExternalId == id);
            if (observation is not null) return observation;
            var trackId = existingTrackId ?? Guid.NewGuid();
            if (existingTrackId is null) db.Add(new Track { Id = trackId });
            observation = new TrackObservation
            {
                Id = Guid.NewGuid(), OwnerUserId = UserId, SourceType = "spotify", ExternalId = id,
                Title = id, TrackId = trackId, InputKind = ObservationInputKind.Private,
                MatchStatus = TrackMatchingStatuses.Matched
            };
            db.Add(observation);
            await db.SaveChangesAsync();
            spotify.Register(id, trackId, observation.Id);
            return observation;
        }

        public async Task AcknowledgeAsync(params string[] ids)
        {
            var items = new List<PlaylistSyncItem> { receipt };
            foreach (var id in ids)
            {
                var expired = id == ExpiredSpotifyId;
                var observation = expired ? entry.TrackObservation! : await RegisterAsync(id);
                var member = new PlaylistEntry
                {
                    Id = Guid.NewGuid(), OwnerUserId = UserId, PlaylistId = entry.PlaylistId,
                    SourceService = observation.SourceType, Position = items.Count, TrackId = observation.TrackId,
                    TrackObservationId = observation.Id
                };
                db.Add(member);
                items.Add(expired ? receipt with { DestinationBinding = receipt.DestinationBinding! with { EntryId = member.Id } }
                    : new(observation.TrackId, observation.Id, id, "spotify"));
            }
            spotify.Ids.AddRange(ids);
            spotifyMapping.BaselineJson = new PlaylistSyncBaseline(items, "oldRevision").Serialize();
            await db.SaveChangesAsync();
        }

        public void SaveReceipt(PlaylistDestinationBinding binding)
            => spotifyMapping.BaselineJson = new PlaylistSyncBaseline([receipt with { DestinationBinding = binding }]).Serialize();

        public ValueTask DisposeAsync() => db.DisposeAsync();
    }

    private sealed class FakeProvider(ApplicationDbContext db, string service,
        Dictionary<string, (Guid TrackId, Guid? ObservationId)> identities, List<string> ids)
        : IPlaylistSyncProvider, IPlaylistWriter
    {
        public string PlatformId => service;
        public List<string> Ids { get; private set; } = ids;
        public List<string[]> Writes { get; } = [];
        public int ResolveCount { get; private set; }
        public int RenameCount { get; private set; }

        public void Register(string id, Guid trackId, Guid observationId) => identities.Add(id, (trackId, observationId));

        public Task<IReadOnlyList<PlaylistRemoteTrack>> BindRawAsync(PlatformAccountContext account, string playlistId,
            CancellationToken ct) => PlaylistDestinationReadBindings.BindReadAsync(db, account, service, playlistId,
                Ids.Select((id, position) => new PlaylistRemoteTrack(id, null, null, id, position)).ToList(), ct);

        public async Task<PlaylistRemoteSnapshot> ReadAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
        {
            var tracks = await BindRawAsync(account, playlistId, ct);
            return new(playlistId, "Playlist", tracks.Select(item => item.ReadScope is not null ? item : item with
            {
                TrackId = identities[item.ExternalId].TrackId, ObservationId = identities[item.ExternalId].ObservationId
            }).ToArray(), $"revision{Ids.Count}");
        }

        public Task<string?> ResolveAsync(PlatformAccountContext account, PlaylistEntry entry, CancellationToken ct)
        {
            ResolveCount++;
            return Task.FromResult(identities.Keys.FirstOrDefault(id => identities[id].TrackId == entry.TrackId));
        }

        public Task RenameAsync(PlatformAccountContext account, string id, string name, CancellationToken ct)
        {
            RenameCount++;
            return Task.CompletedTask;
        }

        public Task ReconcileAsync(PlatformAccountContext account, string id, IReadOnlyList<string> trackIds,
            PlaylistRemoteSnapshot expected, CancellationToken ct)
        {
            Writes.Add(trackIds.ToArray());
            Ids = trackIds.ToList();
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(PlatformAccountContext account, CancellationToken ct)
            => throw new InvalidOperationException();
        public Task DeleteAsync(PlatformAccountContext account, string id, CancellationToken ct)
            => throw new InvalidOperationException();
        public Task ValidateCreationAsync(PlatformAccountContext account, CancellationToken ct)
            => throw new InvalidOperationException();
        public Task<string> CreatePlaylistAsync(PlatformAccountContext account, string name, CancellationToken ct)
            => throw new InvalidOperationException();
        public Task ValidateDestinationAsync(PlatformAccountContext account, string id, CancellationToken ct)
            => Task.CompletedTask;
    }
}
