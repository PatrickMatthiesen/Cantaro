using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Cantaro.Api.Services.Spotify;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class SpotifyPlaylistMetadataRecoveryTests : PlaylistUnmatchedReviewTestBase
{
    [Fact]
    public async Task Read_RenewsOwnerDisplayInputWithoutChangingTheRecordingOrReceipt()
    {
        await using var scenario = await Scenario.CreateAsync(1);
        var db = scenario.Scope.Db;
        var library = new MusicLibraryQueryService(db);
        var before = await db.TrackObservations.AsNoTracking().Include(source => source.ProviderCatalogItem).SingleAsync();
        Assert.Equal("Unavailable source", Assert.Single((await library.GetLibraryAsync(scenario.Account.UserId, default)).Songs).Title);

        var track = Assert.Single((await scenario.ReadAsync()).Tracks);

        Assert.Equal([before.ExternalId], scenario.Handler.CatalogRequests);
        Assert.Equal(before.TrackId, track.TrackId);
        Assert.Equal(before.Id, track.ObservationId);
        Assert.NotNull(track.ReadScope);
        Assert.Null(track.ReadScope.DeferredSpotify);
        var after = await db.TrackObservations.AsNoTracking().Include(source => source.ProviderCatalogItem).SingleAsync();
        Assert.Equal(before.TrackId, after.TrackId);
        Assert.Equal(before.ProviderCatalogItemId, after.ProviderCatalogItemId);
        Assert.Equal(TrackMatchingStatuses.Matched, after.MatchStatus);
        Assert.Equal(ObservationInputKind.Public, after.InputKind);
        Assert.Null(after.MatchProvenanceJson);
        Assert.Null(after.PrivateInputJson);
        Assert.Null(after.Title);
        Assert.Null(after.ProviderCatalogItem!.TrackId);
        Assert.Equal(RecordingAssociationState.Unknown, after.ProviderCatalogItem.AssociationState);
        Assert.Null(after.ProviderCatalogItem.AssociationFactsRevision);
        var song = Assert.Single((await library.GetLibraryAsync(scenario.Account.UserId, default)).Songs);
        Assert.Equal("Public track 0", song.Title);
        Assert.Equal("Public artist", song.Artist);
        Assert.Null(ObservationInput.Read(after, scenario.Account.UserId + 1, DateTimeOffset.UtcNow));
        Assert.Equal(scenario.Scope.Link.BaselineJson,
            await db.ServicePlaylistMappings.Select(link => link.BaselineJson).SingleAsync());
    }

    [Fact]
    public async Task Sync_ContinuesBoundedMetadataRefreshEvenWithAnUnreadableYouTubeLink()
    {
        var count = SpotifyPlaylistCatalogRefresh.MaxLookups * 2 + 1;
        await using var scenario = await Scenario.CreateAsync(count);
        var db = scenario.Scope.Db;
        var scope = scenario.Scope;
        var account = new ConnectedServiceAccount
        {
            UserId = scope.UserId, Service = "youtube", ExternalAccountId = "youtube-account", ConnectionState = "connected"
        };
        var youtubeLink = new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), PlaylistId = scope.Playlist.Id, UserId = scope.UserId, Service = "youtube",
            ConnectedServiceAccount = account, ExternalAccountId = account.ExternalAccountId,
            ServicePlaylistId = "youtube-playlist", SyncMode = "bidirectional"
        };
        db.ServicePlaylistMappings.Add(youtubeLink);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var youtube = new UnreadableYouTube();
        var coordinator = new PlaylistSyncCoordinator(db, [scenario.Provider, youtube], [], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);

        for (var pass = 1; pass <= 2; pass++)
        {
            await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, null, default);

            Assert.Equal(pass * SpotifyPlaylistCatalogRefresh.MaxLookups, scenario.Handler.CatalogRequests.Count);
            // The first pass tries both providers. Spotify's continuation
            // leaves the failed YouTube copy on its own backoff.
            Assert.Equal(1, youtube.Reads);
            var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(item => item.Id == scope.Link.Id);
            Assert.Equal("pending", link.LastSyncStatus);
            Assert.NotNull(link.NextAttemptAt);
            Assert.Equal(0, link.AttemptCount);
        }

        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, null, default);

        Assert.Equal(scenario.Handler.Ids, scenario.Handler.CatalogRequests);
        Assert.Equal(1, youtube.Reads);
        Assert.Equal("error", await db.ServicePlaylistMappings.Where(link => link.Id == youtubeLink.Id)
            .Select(link => link.LastSyncStatus).SingleAsync());
        var observations = await db.TrackObservations.AsNoTracking().Include(source => source.ProviderCatalogItem).ToListAsync();
        Assert.Equal(count, observations.Count);
        Assert.All(observations, source =>
        {
            Assert.NotNull(ObservationInput.Read(source, scenario.Account.UserId, DateTimeOffset.UtcNow));
            Assert.Null(source.ProviderCatalogItem!.TrackId);
        });
        Assert.Equal(count, await db.PlaylistEntries.CountAsync());
    }

    [Fact]
    public async Task Sync_SchedulesCatalogContinuationWhileSpotifyRecordingRemainsHeld()
    {
        var budget = SpotifyPlaylistCatalogRefresh.MaxLookups;
        await using var scenario = await Scenario.CreateAsync(budget + 2);
        var scope = scenario.Scope;
        var db = scope.Db;
        var baseline = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(scope.Link.BaselineJson));
        var heldReceipt = baseline.Items[0];
        var candidate = new Track { Id = Guid.NewGuid() };
        db.ChangeTracker.Clear();
        foreach (var receipt in baseline.Items)
            Assert.NotNull(await scenario.Catalog.EnsureSpotifyAsync(receipt.ExternalId!, default));
        scenario.Handler.CatalogRequests.Clear();

        db.Tracks.Add(candidate);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var expiredAt = clock.GetUtcNow().AddDays(-1);
        foreach (var receipt in baseline.Items)
        {
            var item = await db.ProviderCatalogItems.SingleAsync(item => item.ExternalId == receipt.ExternalId);
            CatalogFixture.Associate(item, receipt == heldReceipt ? candidate.Id : receipt.TrackId);
            if (receipt == heldReceipt) continue;
            item.VerifiedAt = expiredAt.AddDays(-30);
            item.RevalidateAfter = expiredAt;
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var coordinator = new PlaylistSyncCoordinator(db, [scenario.Provider], [scenario.Writer], clock,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);

        Assert.Equal(budget, scenario.Handler.CatalogRequests.Count);
        Assert.DoesNotContain(heldReceipt.ExternalId!, scenario.Handler.CatalogRequests);
        var pending = await CheckHeldRecordingAsync();
        Assert.Contains(pending.LastSyncStatus, new[] { "pending", "matching" });
        Assert.Equal(0, pending.AttemptCount);
        Assert.NotNull(pending.NextAttemptAt);
        Assert.InRange(pending.NextAttemptAt.Value, clock.GetUtcNow(),
            clock.GetUtcNow() + SpotifyPlaylistCatalogRefresh.ContinuationDelay);

        clock.Advance(pending.NextAttemptAt.Value - clock.GetUtcNow());
        db.ChangeTracker.Clear();
        await coordinator.RunScheduledLinkAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id, automaticEnabled: true, default);

        Assert.Equal(scenario.Handler.Ids.Skip(1).Order(), scenario.Handler.CatalogRequests.Order());
        var completed = await CheckHeldRecordingAsync();
        Assert.Equal("partial", completed.LastSyncStatus);
        Assert.Equal(PlaylistSyncIssue.RecordingConflict, completed.LastSyncIssueCode);
        Assert.Null(completed.NextAttemptAt);

        async Task<ServicePlaylistMapping> CheckHeldRecordingAsync()
        {
            Assert.Empty(scenario.Handler.PlaylistWrites);
            Assert.Equal(scenario.Handler.Ids, scenario.Handler.RemoteIds);
            var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
            Assert.Null(link.PendingWriteJson);
            var saved = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(db, link, default));
            Assert.Contains(heldReceipt, saved.Items);
            Assert.Equal(candidate.Id, saved.HeldRecordings?[scope.Entry.Id]);
            var held = await db.PlaylistSourceOccurrences.AsNoTracking().SingleAsync(slot => slot.Position == 0);
            Assert.Equal((scope.Entry.Id, PlaylistSyncIssue.RecordingConflict, candidate.Id),
                (held.EntryId, held.IssueCode, held.CandidateTrackId));
            Assert.Equal(heldReceipt.TrackId, await db.PlaylistEntries.Where(entry => entry.Id == scope.Entry.Id)
                .Select(entry => entry.TrackId).SingleAsync());
            return link;
        }
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("catalog evidence")]
    [InlineData("saved match evidence")]
    public async Task Sync_CancelsSpotifyAppendWhenItsScopeChangesAtSendTime(string change)
    {
        const string addedId = "localAddition";
        await using var scenario = await Scenario.CreateAsync(1);
        var scope = scenario.Scope;
        var db = scope.Db;
        var local = scope.AddEntry("Independent local track", "local-source");
        string? progress = null;
        if (change == "saved match evidence")
        {
            progress = PlaylistMatchingProgress.Serialize(new()
            {
                [local.Id] = PlaylistMatchingProgress.Create(scope.Link, local, addedId)
            });
            scope.Link.MatchingProgressJson = progress;
        }
        else AddVerifiedDestination(scope, local, addedId);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // The metadata response is the real writer's last HTTP preflight before beforeSend.
        var preflights = 0;
        string? pendingAtPreflight = null;
        scenario.Handler.BeforeWriteMetadataReturns = async ct =>
        {
            preflights++;
            await using var concurrent = scope.NewContext();
            var link = await concurrent.ServicePlaylistMappings.SingleAsync(ct);
            pendingAtPreflight = link.PendingWriteJson;
            if (change == "revision")
                (await concurrent.Playlists.SingleAsync(ct)).SyncRevision++;
            else if (change == "catalog evidence")
                (await concurrent.ProviderCatalogItems.SingleAsync(item => item.ExternalId == addedId, ct))
                    .VisibilityState = CatalogVisibility.Withdrawn;
            else
                link.MatchingProgressJson = null;
            await concurrent.SaveChangesAsync(ct);
        };

        var coordinator = new PlaylistSyncCoordinator(db, [scenario.Provider], [scenario.Writer], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);

        Assert.Equal(1, preflights);
        Assert.Null(pendingAtPreflight);
        Assert.Empty(scenario.Handler.PlaylistWrites);
        Assert.Equal(scenario.Handler.Ids, scenario.Handler.RemoteIds);
        var rejected = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Null(rejected.PendingWriteJson);
        if (change == "saved match evidence") Assert.Null(rejected.MatchingProgressJson);

        scenario.Handler.BeforeWriteMetadataReturns = null;
        db.ChangeTracker.Clear();
        if (change == "catalog evidence")
            (await db.ProviderCatalogItems.SingleAsync(item => item.ExternalId == addedId)).VisibilityState = CatalogVisibility.Public;
        else if (change == "saved match evidence")
            (await db.ServicePlaylistMappings.SingleAsync()).MatchingProgressJson = progress;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);

        Assert.Equal(HttpMethod.Post, Assert.Single(scenario.Handler.PlaylistWrites));
        Assert.Equal(scenario.Handler.Ids.Append(addedId), scenario.Handler.RemoteIds);
        var saved = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.True(saved.LastSyncStatus == "success", saved.LastError);
        Assert.Null(saved.PendingWriteJson);
        var baseline = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(db, saved, default));
        Assert.Equal(local.Id, baseline.Items[^1].DestinationBinding?.EntryId);
    }

    [Fact]
    public async Task Sync_ReportsAllSpotifyRecordingConflictsWithoutChangingPlaylist()
    {
        await using var scenario = await Scenario.CreateAsync(13);
        var scope = scenario.Scope;
        var db = scope.Db;
        var baseline = PlaylistSyncBaseline.Parse(scope.Link.BaselineJson)!;
        var matches = PlaylistMatchingProgress.Serialize(new()
        {
            [scope.Entry.Id] = PlaylistMatchingProgress.Create(scope.Link, scope.Entry, scenario.Handler.Ids[0])
        });
        scope.Link.MatchingProgressJson = matches;
        scope.Link.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        var candidates = await SeedRecordingConflictsAsync(scope);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var entries = ReadEntryState(db);
        var observations = ReadObservationState(db);
        var canonical = ReadCanonicalState(db);
        var entriesBefore = await entries.ToArrayAsync();
        var observationsBefore = await observations.ToArrayAsync();
        var canonicalBefore = await canonical.ToArrayAsync();

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => scenario.ReadAsync());
        Assert.Equal("remote_changed", error.Code);
        Assert.Equal("binding.spotify_recording_conflict", error.DiagnosticReason);
        Assert.Contains("13", error.Message);
        Assert.Empty(await db.PlaylistSourceOccurrences.ToArrayAsync());
        var writer = new ConflictWriteRecorder("spotify");
        await new PlaylistSyncCoordinator(db, [scenario.Provider], [writer], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance).RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);

        var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal(scope.Playlist.Name, link.BaselineName);
        Assert.Equal(baseline.Items, (await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items);
        Assert.Equal(matches, link.MatchingProgressJson);
        Assert.Null(link.PendingWriteJson);
        Assert.Equal(entriesBefore, await entries.ToArrayAsync());
        Assert.Equal(observationsBefore, await observations.ToArrayAsync());
        Assert.Equal(canonicalBefore, await canonical.ToArrayAsync());
        Assert.Equal(scenario.Handler.Ids, scenario.Handler.RemoteIds);
        var slots = await ReadSourceOccurrencesAsync(db, scope.Link, scenario.Handler.Revision, baseline.Items.Count);
        foreach (var (slot, receipt) in slots.Zip(baseline.Items))
        {
            Assert.Equal(receipt.ExternalId, slot.ExternalId);
            Assert.Equal(receipt.DestinationBinding!.EntryId, slot.EntryId);
            Assert.Null(slot.RemoteItemId);
            Assert.True(slot.IsAvailable);
            Assert.Equal("recording_conflict", slot.IssueCode);
            Assert.Equal(candidates[receipt.ExternalId!], slot.CandidateTrackId);
        }
        Assert.Equal(0, writer.Writes);
        Assert.Empty(writer.Appends);
        Assert.Empty(scenario.Handler.CatalogRequests);
        Assert.True(link.LastSyncStatus == "partial", $"Sync status '{link.LastSyncStatus}'. {link.LastError}");
        Assert.Equal("recording_conflict", link.LastSyncIssueCode);
        Assert.Null(link.NextAttemptAt);
        Assert.Equal(0, link.AttemptCount);
    }

    [Fact]
    public async Task Sync_AppendsAndImportsIndependentSpotifyTracksWhileRecordingConflictsRemainHeld()
    {
        const string localId = "localAddition";
        const string remoteId = "remoteAddition";
        await using var scenario = await Scenario.CreateAsync(3);
        var scope = scenario.Scope;
        var db = scope.Db;
        var baseline = PlaylistSyncBaseline.Parse(scope.Link.BaselineJson)!;
        var candidates = await SeedRecordingConflictsAsync(scope);
        var local = scope.AddEntry("Independent local track", "local-source");
        local.Position = baseline.Items.Count;
        AddVerifiedDestination(scope, local, localId);
        await db.SaveChangesAsync();
        var originalEntries = await ReadEntryState(db).ToArrayAsync();
        var heldObservationIds = baseline.Items.Select(item => item.ObservationId!.Value).ToHashSet();
        var originalObservations = (await ReadObservationState(db).ToArrayAsync()).Where(source => heldObservationIds.Contains(source.Id)).ToArray();
        scenario.Handler.RemoteIds.Add(remoteId);
        scenario.Handler.Revision = "snapshot-with-remote-addition";
        var writer = new ConflictWriteRecorder("spotify", additions =>
        {
            scenario.Handler.RemoteIds.AddRange(additions);
            return scenario.Handler.Revision = "snapshot-after-append";
        });
        var coordinator = new PlaylistSyncCoordinator(db, [scenario.Provider], [writer], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        Guid? importedEntryId = null;
        for (var pass = 0; pass < 2; pass++)
        {
            db.ChangeTracker.Clear();
            await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);

            var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
            Assert.True(link.LastSyncStatus == "partial", $"Sync status '{link.LastSyncStatus}'. {link.LastError}");
            Assert.Equal("recording_conflict", link.LastSyncIssueCode);
            Assert.Null(link.NextAttemptAt);
            Assert.Null(link.PendingWriteJson);
            var after = await ReadEntryState(db).ToArrayAsync();
            var imported = Assert.Single(after, entry => originalEntries.All(original => original.Id != entry.Id));
            importedEntryId ??= imported.Id;
            Assert.Equal(importedEntryId, imported.Id);
            Assert.Equal(originalEntries.Select(entry => entry with { Position = 0 }),
                after.Where(entry => entry.Id != imported.Id).Select(entry => entry with { Position = 0 }));
            Assert.Equal(originalObservations, (await ReadObservationState(db).ToArrayAsync())
                .Where(source => heldObservationIds.Contains(source.Id)));
            var importedSource = await db.TrackObservations.AsNoTracking().SingleAsync(item => item.Id == imported.ObservationId);
            Assert.Equal(("spotify", remoteId, scope.UserId), (importedSource.SourceType, importedSource.ExternalId, importedSource.OwnerUserId));
            var saved = (await PlaylistReceiptStore.ReadAsync(db, link, default))!;
            Assert.Equal(baseline.Items, saved.Items.Take(baseline.Items.Count));
            Assert.Equal(scenario.Handler.Ids.Concat([remoteId, localId]), saved.Items.Select(item => item.ExternalId));
            var slots = await ReadSourceOccurrencesAsync(db, scope.Link, scenario.Handler.Revision, saved.Items.Count);
            foreach (var (slot, receipt) in slots.Take(baseline.Items.Count).Zip(baseline.Items))
            {
                Assert.Equal(receipt.ExternalId, slot.ExternalId);
                Assert.Equal(receipt.DestinationBinding!.EntryId, slot.EntryId);
                Assert.Equal("recording_conflict", slot.IssueCode);
                Assert.Equal(candidates[receipt.ExternalId!], slot.CandidateTrackId);
            }
            Assert.All(slots.Skip(baseline.Items.Count), slot => Assert.Null(slot.IssueCode));
        }

        var append = Assert.Single(writer.Appends);
        Assert.Equal(scenario.Account, append.Account);
        Assert.Equal(scope.Link.ServicePlaylistId, append.PlaylistId);
        Assert.Equal([localId], append.Additions);
        Assert.True(append.Expected.IsComplete);
        Assert.Equal("snapshot-with-remote-addition", append.Expected.Revision);
        Assert.Equal(scenario.Handler.Ids.Append(remoteId), append.Expected.Tracks.Select(item => item.ExternalId));
        Assert.Equal(scenario.Handler.Ids.Concat([remoteId, localId]), scenario.Handler.RemoteIds);
        Assert.Equal(0, writer.Writes);
        Assert.Empty(scenario.Handler.CatalogRequests);
    }

    private static async Task<Dictionary<string, Guid>> SeedRecordingConflictsAsync(Scope scope)
    {
        var catalogItems = await scope.Db.ProviderCatalogItems.ToListAsync();
        var candidates = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var catalogItem in catalogItems)
        {
            var track = new Track { Id = Guid.NewGuid() };
            scope.Db.Tracks.Add(track);
            catalogItem.TrackId = track.Id;
            scope.VerifyMapping(catalogItem);
            candidates.Add(catalogItem.ExternalId, track.Id);
        }
        return candidates;
    }

    [Fact]
    public async Task Read_DoesNotRecoverMetadataFromAnExportWithAnInvalidReceipt()
    {
        await using var scenario = await Scenario.CreateAsync(1);
        var scope = scenario.Scope;
        var baseline = PlaylistSyncBaseline.Parse(scope.Link.BaselineJson)!;
        var receipt = baseline.Items[0];
        baseline.Items[0] = receipt with { DestinationBinding = receipt.DestinationBinding! with { MappingId = Guid.NewGuid() } };
        scope.Link.BaselineJson = baseline.Serialize();
        await scope.Db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => scenario.ReadAsync());

        Assert.Equal("binding.protected_export_unverified", error.DiagnosticReason);
        Assert.Equal("remote_changed", error.Code);
        Assert.Empty(scenario.Handler.CatalogRequests);
        var item = await scope.Db.ProviderCatalogItems.AsNoTracking().SingleAsync();
        Assert.Null(ProviderCatalogPolicy.ReadFacts(item, DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, CatalogVisibility.Public)]
    [InlineData(HttpStatusCode.NotFound, CatalogVisibility.Withdrawn)]
    public async Task Read_KeepsMetadataHiddenWhenSpotifyCannotVerifyTheItem(HttpStatusCode status, CatalogVisibility visibility)
    {
        await using var scenario = await Scenario.CreateAsync(1);
        scenario.Handler.CatalogFailure = status;

        if (visibility == CatalogVisibility.Withdrawn)
        {
            var error = await Assert.ThrowsAsync<PlatformApiException>(() => scenario.ReadAsync());
            Assert.Equal("remote_changed", error.Code);
        }
        else
        {
            var track = Assert.Single((await scenario.ReadAsync()).Tracks);
            Assert.NotNull(track.ReadScope);
        }

        Assert.Single(scenario.Handler.CatalogRequests);
        var source = await scenario.Scope.Db.TrackObservations.AsNoTracking().Include(item => item.ProviderCatalogItem).SingleAsync();
        Assert.Equal(visibility, source.ProviderCatalogItem!.VisibilityState);
        Assert.Null(ObservationInput.Read(source, scenario.Account.UserId, DateTimeOffset.UtcNow));
        Assert.Null(source.PrivateInputJson);
    }

    private sealed class Scenario(Scope scope, HttpClient http, SpotifyHandler handler, SpotifyPlaylistSyncProvider provider,
        SpotifyPlaylistWriter writer, ProviderCatalogAcquisition catalog, PlatformAccountContext account) : IAsyncDisposable
    {
        public Scope Scope => scope;
        public SpotifyHandler Handler => handler;
        public SpotifyPlaylistSyncProvider Provider => provider;
        public SpotifyPlaylistWriter Writer => writer;
        public ProviderCatalogAcquisition Catalog => catalog;
        public PlatformAccountContext Account => account;

        public Task<PlaylistRemoteSnapshot> ReadAsync() => provider.ReadAsync(account, scope.Link.ServicePlaylistId, default);

        public static async Task<Scenario> CreateAsync(int count)
        {
            var scope = await Scope.CreateAsync("spotify", relational: true);
            var db = scope.Db;
            var linked = await db.ConnectedServiceAccounts.SingleAsync();
            var encryption = new TokenEncryptionService(new EphemeralDataProtectionProvider());
            linked.EncryptedAccessToken = encryption.Encrypt("account-read-token");
            linked.Scopes = "playlist-modify-private";
            var account = new PlatformAccountContext(scope.UserId, linked.Id, linked.ExternalAccountId);
            var now = DateTimeOffset.UtcNow;
            var ids = Enumerable.Range(0, count).Select(index => $"track{index}").ToArray();
            var receipts = new List<PlaylistSyncItem>(count);
            for (var index = 0; index < count; index++)
            {
                var id = ids[index];
                var entry = index == 0 ? scope.Entry : scope.AddEntry("Unused", id);
                var source = entry.TrackObservation ?? db.TrackObservations.Local.Single(item => item.Id == entry.TrackObservationId);
                var catalogItem = new ProviderCatalogItem
                {
                    Id = Guid.NewGuid(), SourceType = "spotify", ExternalId = id,
                    FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts { Title = $"Expired title {index}" }),
                    VisibilityState = CatalogVisibility.Public, VerificationMethod = CatalogVerificationMethods.SpotifyApplication,
                    VerifiedAt = now.AddDays(-31), RevalidateAfter = now.AddDays(-1), Revision = 1
                };
                source.SourceType = "spotify";
                source.ExternalId = id;
                ObservationInput.SetPublic(source, catalogItem);
                entry.SourceService = "spotify";
                entry.Position = index;
                db.Add(catalogItem);
                db.Add(new PlaylistExportAttempt
                {
                    UserId = scope.UserId, Service = "spotify", ExternalAccountId = linked.ExternalAccountId,
                    ServicePlaylistId = scope.Link.ServicePlaylistId, ExternalTrackId = id
                });
                receipts.Add(new(entry.TrackId, source.Id, id, "spotify", PlaylistDestinationBinding.From(scope.Link, entry)));
            }
            scope.Link.BaselineName = scope.Playlist.Name;
            scope.Link.BaselineJson = new PlaylistSyncBaseline(receipts, "snapshot").Serialize();
            await db.SaveChangesAsync();

            var handler = new SpotifyHandler(scope.Link.ServicePlaylistId, scope.Playlist.Name, ids);
            var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };
            var options = Options.Create(new SpotifyOptions { ClientId = "client", ClientSecret = "secret" });
            var api = new SpotifyApiClient(http, options, new NoDelay(), new SpotifyCooldown(TimeProvider.System));
            var dbOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(db.Database.GetConnectionString()).Options;
            var scopes = new SpotifyTestServiceScopeFactory(dbOptions);
            var tokens = new SpotifyTokenManager(db, api, encryption, TimeProvider.System, scopes);
            var catalogTokens = new SpotifyCatalogTokenProvider(api, options, TimeProvider.System, new SpotifyCatalogTokenCache());
            var catalog = new ProviderCatalogAcquisition(new ProviderCatalogStore(scopes, TimeProvider.System),
                api, catalogTokens, TimeProvider.System);
            var provider = new SpotifyPlaylistSyncProvider(db, api, tokens, [new SpotifySearchProvider(api, catalogTokens)],
                new TrackMatchingService(db, [], NullLogger<TrackMatchingService>.Instance),
                new PlaylistCanonicalReconciliationService(db), Options.Create(new TrackMatchingOptions()), catalog);
            return new(scope, http, handler, provider, new SpotifyPlaylistWriter(db, api, tokens), catalog, account);
        }

        public async ValueTask DisposeAsync()
        {
            http.Dispose();
            await scope.DisposeAsync();
        }
    }

    private sealed class SpotifyHandler(string playlistId, string name, string[] ids) : HttpMessageHandler
    {
        public IReadOnlyList<string> Ids => ids;
        public List<string> RemoteIds { get; } = [.. ids];
        public string Revision { get; set; } = "snapshot";
        public string? VisibleRevisionAfterWrite { get; set; }
        public IReadOnlyList<string>? VisibleIdsAfterWrite { get; set; }
        public List<string> CatalogRequests { get; } = [];
        public List<HttpMethod> PlaylistWrites { get; } = [];
        public List<int> ReorderLengths { get; } = [];
        public List<string> SearchQueries { get; } = [];
        public (string Id, string Title)? SearchResult { get; set; }
        public Func<CancellationToken, Task>? BeforeSearchReturns { get; set; }
        public bool RejectAppendAfterReplacement { get; set; }
        public List<(string? Revision, string[]? Ids)> PlaylistReadsAfterWrite { get; } = [];
        public HttpStatusCode? CatalogFailure { get; set; }
        public Func<CancellationToken, Task>? BeforeWriteMetadataReturns { get; set; }
        public Func<CancellationToken, Task>? AfterPlaylistMutation { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/token")
                return Reply(new { access_token = "application-token", expires_in = 3600, token_type = "Bearer" });
            if (path == "/v1/search")
            {
                Assert.Equal("application-token", request.Headers.Authorization?.Parameter);
                SearchQueries.Add(request.RequestUri.Query);
                if (BeforeSearchReturns is not null) await BeforeSearchReturns(ct);
                var matches = SearchResult is { } result ? new[] { Track(result.Id, result.Title) } : [];
                return Reply(new { tracks = new { items = matches } });
            }
            if (path.StartsWith("/v1/tracks/", StringComparison.Ordinal))
            {
                Assert.Equal("application-token", request.Headers.Authorization?.Parameter);
                var id = path["/v1/tracks/".Length..];
                CatalogRequests.Add(id);
                if (CatalogFailure is { } status)
                    return new HttpResponseMessage(status)
                    {
                        Content = JsonContent.Create(new { error = new { status = (int)status } })
                    };
                return Reply(Track(id, $"Public track {Array.IndexOf(ids, id)}"));
            }

            Assert.Equal("account-read-token", request.Headers.Authorization?.Parameter);
            if (request.Method != HttpMethod.Get)
            {
                if (RejectAppendAfterReplacement && request.Method == HttpMethod.Post
                    && PlaylistWrites.Contains(HttpMethod.Put) && ReorderLengths.Count == 0)
                    return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    {
                        Content = JsonContent.Create(new
                        {
                            error = new { status = 429, reason = "QUOTA_EXCEEDED", message = "Simulated quota" }
                        })
                    };
                PlaylistWrites.Add(request.Method);
                Assert.Equal($"/v1/playlists/{playlistId}/items", path);
                var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                if (request.Method == HttpMethod.Put && payload.TryGetProperty("snapshot_id", out var snapshot))
                {
                    Assert.Equal(Revision, snapshot.GetString());
                    var length = payload.GetProperty("range_length").GetInt32();
                    ReorderLengths.Add(length);
                    var from = payload.GetProperty("range_start").GetInt32();
                    var insertBefore = payload.GetProperty("insert_before").GetInt32();
                    var moved = RemoteIds.GetRange(from, length);
                    RemoteIds.RemoveRange(from, length);
                    RemoteIds.InsertRange(insertBefore > from ? insertBefore - length : insertBefore, moved);
                }
                else if (request.Method == HttpMethod.Delete)
                {
                    Assert.Equal(Revision, payload.GetProperty("snapshot_id").GetString());
                    var removed = Assert.Single(payload.GetProperty("items").EnumerateArray());
                    Assert.Equal($"spotify:track:{RemoteIds[^1]}", removed.GetProperty("uri").GetString());
                    RemoteIds.RemoveAt(RemoteIds.Count - 1);
                }
                else
                {
                    if (request.Method == HttpMethod.Put) RemoteIds.Clear();
                    else Assert.Equal(HttpMethod.Post, request.Method);
                    foreach (var item in payload.GetProperty("uris").EnumerateArray())
                    {
                        const string prefix = "spotify:track:";
                        var uri = item.GetString()!;
                        Assert.StartsWith(prefix, uri);
                        RemoteIds.Add(uri[prefix.Length..]);
                    }
                }
                Revision = $"snapshot-after-{PlaylistWrites.Count}";
                if (AfterPlaylistMutation is not null) await AfterPlaylistMutation(ct);
                return Reply(new { snapshot_id = Revision });
            }
            var afterWrite = PlaylistWrites.Count > 0;
            if (path == $"/v1/playlists/{playlistId}")
            {
                if (request.RequestUri.Query.Contains("collaborative", StringComparison.Ordinal)
                    && BeforeWriteMetadataReturns is { } beforeWriteMetadataReturns)
                    await beforeWriteMetadataReturns(ct);
                var visibleRevision = afterWrite ? VisibleRevisionAfterWrite ?? Revision : Revision;
                if (afterWrite) PlaylistReadsAfterWrite.Add((visibleRevision, null));
                return Reply(new
                {
                    id = playlistId, name, snapshot_id = visibleRevision, owner = new { id = "account" }, @public = false
                });
            }
            if (path == $"/v1/playlists/{playlistId}/items")
            {
                var visibleIds = (afterWrite ? VisibleIdsAfterWrite ?? RemoteIds : RemoteIds).ToArray();
                if (afterWrite) PlaylistReadsAfterWrite.Add((null, visibleIds));
                return Reply(new
                {
                    items = visibleIds.Select(id => new
                    {
                        is_local = false,
                        item = Track(id, ids.Contains(id) ? "Private playlist title" : $"Playlist track {id}")
                    }),
                    total = visibleIds.Length
                });
            }
            if (path == "/v1/me") return Reply(new { id = "account" });
            throw new InvalidOperationException($"Unexpected Spotify request {path}");
        }

        private static object Track(string id, string name) => new
        {
            id, name, type = "track", duration_ms = 180000,
            artists = new[] { new { name = "Public artist" } }
        };

        private static HttpResponseMessage Reply(object body)
            => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }

    private sealed class UnreadableYouTube : IPlaylistSyncProvider
    {
        public string PlatformId => "youtube";
        public int Reads { get; private set; }

        public Task<PlaylistRemoteSnapshot> ReadAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
        {
            Reads++;
            throw new PlatformApiException("remote_changed", "YouTube occurrence could not be verified.", 409);
        }

        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(PlatformAccountContext account,
            CancellationToken ct) => throw new InvalidOperationException();
        public Task<string?> ResolveAsync(PlatformAccountContext account, PlaylistEntry entry, CancellationToken ct)
            => throw new InvalidOperationException();
        public Task RenameAsync(PlatformAccountContext account, string playlistId, string name, CancellationToken ct)
            => throw new InvalidOperationException();
        public Task DeleteAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
            => throw new InvalidOperationException();
    }
}
