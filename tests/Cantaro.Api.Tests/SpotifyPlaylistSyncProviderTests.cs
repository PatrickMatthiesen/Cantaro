using System.Net;
using System.Text;
using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Cantaro.Api.Services.Spotify;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class SpotifyPlaylistSyncProviderTests : PlaylistUnmatchedReviewTestBase
{
    private static readonly DateTimeOffset Now = new(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task PlaylistOperations_ReuseProfileAndRenamePreflightUsesPlaylistCredits()
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackTitle = "Song";

        Assert.Single(await scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None));
        var snapshot = await scope.Provider.ReadAsync(scope.Account, "playlist1", CancellationToken.None);
        scope.Handler.Requests.Clear();
        await scope.Provider.RenameAsync(scope.Account, "playlist1", "Renamed", CancellationToken.None);

        Assert.Equal("playlist1", snapshot.Id);
        Assert.Single(scope.Handler.ProfileRequests);
        Assert.Equal([
            (HttpMethod.Get, "/v1/playlists/playlist1"),
            (HttpMethod.Get, "/v1/playlists/playlist1/items"),
            (HttpMethod.Get, "/v1/playlists/playlist1"),
            (HttpMethod.Put, "/v1/playlists/playlist1")
        ], scope.Handler.Requests);
    }

    [Fact]
    public async Task SyncReadsAcrossScopes_UseFreshProfileItemsAndRevisionsWithoutArtistRequests()
    {
        await using var fixture = await TestScope.CreateAsync();
        await using var services = fixture.CreateProviderServices();
        fixture.Handler.Tracks = [("original", "Original song")];
        string[] readPaths = ["/v1/me", "/v1/playlists/playlist1", "/v1/playlists/playlist1/items", "/v1/playlists/playlist1"];

        var first = await ReadInNewScopeAsync(services, fixture.Account);
        Assert.True(first.IsComplete);
        Assert.Equal("snapshot1", first.Revision);
        Assert.Equal("original", Assert.Single(first.Tracks).ExternalId);
        Assert.Equal(readPaths, fixture.Handler.Requests.Select(request => request.Path));

        fixture.Handler.Requests.Clear();
        fixture.Handler.Revision = "snapshot2";
        fixture.Handler.Tracks = [("replacement", "Replacement song")];
        var second = await ReadInNewScopeAsync(services, fixture.Account);

        Assert.True(second.IsComplete);
        Assert.Equal("snapshot2", second.Revision);
        Assert.Equal("replacement", Assert.Single(second.Tracks).ExternalId);
        Assert.Equal(readPaths, fixture.Handler.Requests.Select(request => request.Path));

        fixture.Handler.Requests.Clear();
        fixture.Handler.ProfileId = "wrong-user";
        var error = await Assert.ThrowsAsync<PlatformApiException>(() => ReadInNewScopeAsync(services, fixture.Account));
        Assert.Equal("spotify_account_changed", error.Code);
        Assert.Equal((HttpMethod.Get, "/v1/me"), Assert.Single(fixture.Handler.Requests));
    }

    [Theory]
    [InlineData("token version")]
    [InlineData("external account")]
    [InlineData("connected account and user")]
    public async Task SyncRead_RevalidatesConnectionIdentityEvenWithTheSameBearer(string changed)
    {
        await using var fixture = await TestScope.CreateAsync();
        fixture.Handler.TrackTitle = "Song";
        await fixture.Provider.ReadAsync(fixture.Account, "playlist1", default);
        fixture.Handler.Requests.Clear();

        var account = fixture.Account;
        switch (changed)
        {
            case "token version":
                await fixture.ChangeTokenAsync("first-token", 1);
                break;
            case "external account":
                fixture.Handler.ProfileId = "changed-account";
                await fixture.ChangeExternalAccountIdAsync(fixture.Handler.ProfileId);
                break;
            default:
                account = await fixture.AddSecondAccountAsync(fixture.Handler.ProfileId);
                break;
        }

        var snapshot = await fixture.Provider.ReadAsync(account, "playlist1", default);

        Assert.True(snapshot.IsComplete);
        Assert.Equal(["first-token", "first-token"], fixture.Handler.ProfileRequests);
        Assert.Equal(["/v1/me", "/v1/playlists/playlist1", "/v1/playlists/playlist1/items", "/v1/playlists/playlist1"],
            fixture.Handler.Requests.Select(request => request.Path));
    }

    [Fact]
    public async Task SyncRead_RejectsRevisionChangeBeforeIngestingPlaylistCredits()
    {
        await using var fixture = await TestScope.CreateAsync();
        fixture.Handler.TrackTitle = "Song";
        fixture.Handler.RevisionAfterItems = "snapshot2";

        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            fixture.Provider.ReadAsync(fixture.Account, "playlist1", default));

        Assert.Equal("incomplete_playlist", error.Code);
        Assert.Equal(["/v1/me", "/v1/playlists/playlist1", "/v1/playlists/playlist1/items", "/v1/playlists/playlist1"],
            fixture.Handler.Requests.Select(request => request.Path));
        Assert.Empty(await fixture.Db.TrackObservations.ToArrayAsync());
    }

    private static async Task<PlaylistRemoteSnapshot> ReadInNewScopeAsync(ServiceProvider services, PlatformAccountContext account)
    {
        await using var scope = services.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredService<SpotifyPlaylistSyncProvider>();
        return await provider.ReadAsync(account, "playlist1", default);
    }

    [Theory]
    [InlineData("Playlist", true)]
    [InlineData("Old title", false)]
    public async Task GuardedRenameChecksTheCurrentTitleWithoutReadingTracks(string expectedName, bool writes)
    {
        await using var scope = await TestScope.CreateAsync();

        var failure = await Record.ExceptionAsync(() =>
            scope.Provider.RenameAsync(scope.Account, "playlist1", "New title", expectedName, default));

        if (writes)
            Assert.Null(failure);
        else
            Assert.Equal("remote_changed", Assert.IsType<PlatformApiException>(failure).Code);
        Assert.Equal(writes ? 1 : 0, scope.Handler.Requests.Count(request => request.Method == HttpMethod.Put));
        Assert.DoesNotContain(scope.Handler.Requests, request => request.Path.EndsWith("/items"));
    }

    [Fact]
    public async Task ProfileValidation_RechecksWhenTokenOrLinkedAccountChanges()
    {
        await using var scope = await TestScope.CreateAsync();

        await scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None);
        await scope.ChangeTokenAsync("second-token", 1);
        await scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None);
        Assert.Equal(["first-token", "second-token"], scope.Handler.ProfileRequests);

        await scope.ChangeExternalAccountIdAsync("new-account");
        scope.Handler.ProfileId = "new-account";
        await scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None);
        Assert.Equal(["first-token", "second-token", "second-token"], scope.Handler.ProfileRequests);

        await scope.ChangeTokenAsync("third-token", 2);
        scope.Handler.ProfileId = "wrong-account";
        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None));
        Assert.Equal("spotify_account_changed", error.Code);
        Assert.Equal(4, scope.Handler.ProfileRequests.Count);
        Assert.Equal(3, scope.Handler.Requests.Count(request => request.Path == "/v1/me/playlists"));
    }

    [Fact]
    public async Task ProfileValidation_RechecksWhenProviderInstanceSwitchesAccounts()
    {
        await using var scope = await TestScope.CreateAsync();
        await scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None);

        var otherAccount = await scope.AddSecondAccountAsync();
        scope.Handler.ProfileId = "other-user";
        await scope.Provider.ListPlaylistsAsync(otherAccount, CancellationToken.None);

        Assert.Equal(2, scope.Handler.ProfileRequests.Count);
        Assert.Equal(["first-token", "first-token"], scope.Handler.ProfileRequests);

        scope.Handler.ProfileId = "spotify-user";
        await scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None);
        Assert.Equal(3, scope.Handler.ProfileRequests.Count);
    }

    [Fact]
    public async Task DisconnectedAccount_CannotReuseValidatedProfile()
    {
        await using var scope = await TestScope.CreateAsync();
        await scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None);

        await scope.ChangeConnectionStateAsync("reconnect_required");
        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None));

        Assert.Equal("spotify_account_changed", error.Code);
        Assert.Single(scope.Handler.ProfileRequests);
        Assert.Single(scope.Handler.Requests, request => request.Path == "/v1/me/playlists");
    }

    [Fact]
    public async Task CatalogueResolution_UsesLocalConnectionWithoutProfileRequestPerTrack()
    {
        await using var scope = await TestScope.CreateAsync();
        var entries = await scope.AddUnmatchedEntriesAsync(3);

        foreach (var entry in entries)
            Assert.Null(await scope.Provider.ResolveAsync(scope.Account, entry, CancellationToken.None));

        Assert.Contains(scope.Handler.Requests, request => request.Path == "/v1/search");
        Assert.Empty(scope.Handler.ProfileRequests);
        await scope.ChangeConnectionStateAsync("reconnect_required");
        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Provider.ResolveAsync(scope.Account, entries[0], CancellationToken.None));
        Assert.Equal("spotify_account_changed", error.Code);
        Assert.Empty(scope.Handler.ProfileRequests);
    }

    [Fact]
    public async Task ResolveAsync_FindsDestinationWithoutFetchingArtistDetails()
    {
        await using var scope = await TestScope.CreateAsync();
        var entry = Assert.Single(await scope.AddUnmatchedEntriesAsync(1));
        var observation = await scope.Db.TrackObservations.SingleAsync();
        observation.DurationSeconds = 180;
        var track = new Track { Id = Guid.NewGuid(), CreatedAt = Now, UpdatedAt = Now };
        scope.Db.Tracks.Add(track);
        entry.TrackId = track.Id;
        await scope.Db.SaveChangesAsync();
        scope.Handler.SearchTrackTitle = observation.Title;

        var destinationId = await scope.Provider.ResolveAsync(scope.Account, entry, CancellationToken.None);

        Assert.Equal("destination-track", destinationId);
        Assert.Equal([(HttpMethod.Post, "/api/token"), (HttpMethod.Get, "/v1/search")], scope.Handler.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TracklessSearchMatch_CannotReassignAcknowledgedSpotifySlot(bool resumeFromCheckpoint)
    {
        const string acknowledgedId = "acknowledged-track";
        const string acknowledgedTitle = "Already on the playlist";
        const string unrelatedId = "new-destination";
        const string unrelatedTitle = "Different recording";
        await using var scope = await TestScope.CreateAsync(coordinateSync: true);
        var db = scope.Db;
        var pending = await scope.AddUnmatchedEntriesAsync(2);
        var playlist = await db.Playlists.SingleAsync();
        playlist.Name = "Playlist";
        playlist.SyncEnabled = true;
        var observations = await db.TrackObservations.OrderBy(item => item.ExternalId).ToArrayAsync();
        observations[0].Title = acknowledgedTitle;
        observations[1].Title = unrelatedTitle;
        foreach (var observation in observations) observation.DurationSeconds = 180;
        pending[0].Position = 1;
        pending[1].Position = 2;

        var originalTrack = new Track { Id = Guid.NewGuid() };
        var catalogItem = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = "spotify", ExternalId = acknowledgedId,
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts
            {
                Title = acknowledgedTitle, Artist = "Artist", DurationSeconds = 180
            }),
            VisibilityState = CatalogVisibility.Public, VerificationMethod = CatalogVerificationMethods.SpotifyApplication,
            VerifiedAt = DateTimeOffset.UtcNow.AddMinutes(-1), RevalidateAfter = DateTimeOffset.UtcNow.AddDays(1), Revision = 1
        };
        var originalObservation = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = playlist.UserId, SourceType = "spotify", ExternalId = acknowledgedId,
            TrackId = originalTrack.Id, MatchStatus = TrackMatchingStatuses.Matched
        };
        ObservationInput.SetPublic(originalObservation, catalogItem);
        ObservationInput.RecordMatch(originalObservation, new(ObservationMatchKind.OwnerSource));
        var originalEntry = new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = playlist.UserId, PlaylistId = playlist.Id,
            TrackId = originalTrack.Id, TrackObservationId = originalObservation.Id, TrackObservation = originalObservation
        };
        var link = new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = playlist.UserId, Service = "spotify",
            ServicePlaylistId = "playlist1", ConnectedServiceAccountId = scope.Account.ConnectedServiceAccountId,
            ExternalAccountId = "spotify-user", SyncMode = "bidirectional", State = "active", BaselineName = playlist.Name
        };
        var receipt = PlaylistSyncItem.From(originalEntry) with
        {
            ExternalId = acknowledgedId, Service = link.Service, DestinationBinding = PlaylistDestinationBinding.From(link, originalEntry)
        };
        link.BaselineJson = new PlaylistSyncBaseline([receipt]).Serialize();
        db.AddRange(originalTrack, catalogItem, originalObservation, originalEntry, link);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var tracks = new Dictionary<string, string> { [acknowledgedId] = acknowledgedTitle, [unrelatedId] = unrelatedTitle };
        scope.Handler.Tracks = [(acknowledgedId, acknowledgedTitle)];
        scope.Handler.SearchTracks = tracks;
        var writer = new StubPlaylistWriter(scope.Handler, tracks);
        var coordinator = new PlaylistSyncCoordinator(db, [scope.Provider], [writer], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);

        if (resumeFromCheckpoint)
        {
            scope.Handler.UnavailableSearchTitle = unrelatedTitle;
            await coordinator.RunAsync(playlist.UserId, playlist.Id, link.Service, default);
            var interrupted = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
            Assert.NotNull(interrupted.LastError);
            var progress = PlaylistMatchingProgress.Read(interrupted.MatchingProgressJson);
            Assert.True(progress.ContainsKey(pending[0].Id), interrupted.LastError);
            Assert.Null(progress[pending[0].Id].ExternalId);
            Assert.DoesNotContain(pending[1].Id, progress.Keys);
            Assert.Empty(writer.Writes);
            scope.Handler.UnavailableSearchTitle = null;
            db.ChangeTracker.Clear();
        }

        await coordinator.RunAsync(playlist.UserId, playlist.Id, link.Service, default);

        var saved = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.True(saved.LastSyncStatus == "partial", saved.LastError);
        Assert.Equal(1, saved.UnresolvedCount);
        var persistedCatalog = await db.ProviderCatalogItems.AsNoTracking().SingleAsync(item => item.Id == catalogItem.Id);
        Assert.Null(persistedCatalog.TrackId);
        Assert.Equal([acknowledgedId, unrelatedId], Assert.Single(writer.Writes));
        Assert.Null((await db.PlaylistEntries.AsNoTracking().SingleAsync(entry => entry.Id == pending[0].Id)).TrackId);
        Assert.Null((await db.TrackObservations.AsNoTracking().SingleAsync(item => item.Id == observations[0].Id)).TrackId);
        Assert.Equal(receipt, Assert.Single((await PlaylistReceiptStore.ReadAsync(db, saved, default))!.Items,
            item => item.ExternalId == acknowledgedId));
        Assert.DoesNotContain(PlaylistMatchingProgress.Read(saved.MatchingProgressJson),
            pair => pair.Key != originalEntry.Id && pair.Value.ExternalId == acknowledgedId);
        Assert.Single(scope.Handler.SearchQueries, query => query.Contains(acknowledgedTitle, StringComparison.OrdinalIgnoreCase));

        db.ChangeTracker.Clear();
        var snapshot = await scope.Provider.ReadAsync(scope.Account, link.ServicePlaylistId, default);
        var retained = Assert.Single(snapshot.Tracks, item => item.ExternalId == acknowledgedId);
        Assert.Equal((originalTrack.Id, originalObservation.Id), (retained.TrackId, retained.ObservationId));
        Assert.NotNull(Assert.Single(snapshot.Tracks, item => item.ExternalId == unrelatedId).TrackId);
    }

    [Fact]
    public async Task AccountReadsKeepDifferentOwnersPlaylistCreditsPrivate()
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackTitle = "Alice account title";
        scope.Handler.ArtistName = "Alice credit";
        var alice = await scope.Provider.ReadAsync(scope.Account, "playlist1", default);
        var bobAccount = await scope.AddSecondAccountAsync();
        scope.Handler.ProfileId = "other-user";
        scope.Handler.TrackTitle = "Bob account title";
        scope.Handler.ArtistName = "Bob credit";
        var bob = await scope.Provider.ReadAsync(bobAccount, "playlist1", default);

        var observations = await scope.Db.TrackObservations.AsNoTracking().OrderBy(x => x.OwnerUserId).ToArrayAsync();
        Assert.Collection(observations,
            observation => CheckPrivateInput(observation, alice, scope.Account.UserId, bobAccount.UserId, "Alice"),
            observation => CheckPrivateInput(observation, bob, bobAccount.UserId, scope.Account.UserId, "Bob"));
        Assert.Equal(["first-token", "first-token"], scope.Handler.ProfileRequests);
        Assert.DoesNotContain(scope.Handler.Requests, request => request.Path.StartsWith("/v1/artists/", StringComparison.Ordinal));
        Assert.Empty(await scope.Db.ProviderCatalogItems.ToArrayAsync());

        static void CheckPrivateInput(TrackObservation observation, PlaylistRemoteSnapshot snapshot,
            int ownerUserId, int otherUserId, string name)
        {
            Assert.Equal(ownerUserId, observation.OwnerUserId);
            Assert.Equal(observation.Id, Assert.Single(snapshot.Tracks).ObservationId);
            Assert.Null(ObservationInput.Read(observation, otherUserId, Now));
            var input = Assert.IsType<ObservationInput>(ObservationInput.Read(observation, ownerUserId, Now));
            Assert.Equal($"{name} account title", input.Title);
            Assert.Equal("https://images/album", input.ThumbnailUrl);
            Assert.Equal("Album", input.Metadata.Album);
            var credit = Assert.Single(input.Metadata.ArtistIdentities);
            Assert.Equal($"{name} credit", credit.Name);
            Assert.Equal("artist", credit.ExternalId);
            Assert.Equal("spotify", credit.Provider);
            Assert.Null(credit.ProfileUrl);
            Assert.Null(credit.ArtworkUrl);
            Assert.Null(credit.RawMetadata);
        }
    }

    [Fact]
    public async Task AccountReadPreservesNotMusic()
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.Tracks = [("rejected", "New provider title")];
        var observation = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = scope.Account.UserId, SourceType = "spotify", ExternalId = "rejected",
            InputKind = ObservationInputKind.Private, Title = "Old provider title", MatchStatus = TrackMatchingStatuses.NotMusic
        };
        scope.Db.Add(observation);
        await scope.Db.SaveChangesAsync();

        var item = Assert.Single((await scope.Provider.ReadAsync(scope.Account, "playlist1", default)).Tracks);
        Assert.Equal(observation.Id, item.ObservationId);
        Assert.Null(item.TrackId);
        var stored = await scope.Db.TrackObservations.AsNoTracking().SingleAsync();
        Assert.Equal(TrackMatchingStatuses.NotMusic, stored.MatchStatus);
        Assert.Null(stored.TrackId);
        Assert.Empty(await scope.Db.Tracks.ToListAsync());
    }

    [Fact]
    public async Task LargeColdPlaylist_UsesBoundedRequestsAndKeepsPrivateObservations()
    {
        await using var scope = await TestScope.CreateAsync();
        var tracks = Enumerable.Range(0, 150).Select(index => (Id: $"track-{index}", Title: $"Song {index}")).ToArray();
        scope.Handler.Tracks = [.. tracks, tracks[0]];

        var snapshot = await scope.Provider.ReadAsync(scope.Account, "playlist1", default);

        Assert.Equal(scope.Handler.Tracks.Select(track => track.Id), snapshot.Tracks.Select(track => track.ExternalId));
        Assert.Equal(snapshot.Tracks[0].ObservationId, snapshot.Tracks[^1].ObservationId);
        Assert.Single(scope.Handler.ProfileRequests);
        Assert.Equal(2, scope.Handler.Requests.Count(request => request.Path == "/v1/playlists/playlist1"));
        Assert.Equal(4, scope.Handler.Requests.Count(request => request.Path == "/v1/playlists/playlist1/items"));
        Assert.Equal(7, scope.Handler.Requests.Count);
        var observations = await scope.Db.TrackObservations.AsNoTracking().ToArrayAsync();
        Assert.Equal(tracks.Length, observations.Length);
        Assert.All(observations, observation =>
        {
            Assert.Equal(scope.Account.UserId, observation.OwnerUserId);
            Assert.Equal(ObservationInputKind.Private, observation.InputKind);
            Assert.Null(observation.ProviderCatalogItemId);
            Assert.NotNull(observation.TrackId);
        });
        Assert.Empty(await scope.Db.ProviderCatalogItems.ToArrayAsync());
    }

    [Fact]
    public async Task PlaylistRead_UsesIndependentCurrentFactsAndPreservesVerifiedTrackIdentity()
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.Tracks = [("current", "Account title"), ("unassociated", "Another account title"), ("expired", "Private title")];
        var now = DateTimeOffset.UtcNow;
        var canonical = new Track { Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
        var current = CatalogItem("current", now.AddDays(1));
        var unassociated = CatalogItem("unassociated", now.AddDays(1));
        var expired = CatalogItem("expired", now.AddMinutes(-1));
        scope.Db.Tracks.Add(canonical);
        scope.Db.ProviderCatalogItems.AddRange(current, unassociated, expired);
        Assert.True(await new ProviderRecordingAssociations(scope.Db)
            .TryAssociateAsync(canonical, current, null, providerOrigin: true, default));
        await scope.Db.SaveChangesAsync();

        var snapshot = await scope.Provider.ReadAsync(scope.Account, "playlist1", default);

        Assert.Equal(canonical.Id, snapshot.Tracks[0].TrackId);
        var observations = await scope.Db.TrackObservations.AsNoTracking().Include(item => item.ProviderCatalogItem)
            .ToDictionaryAsync(item => item.ExternalId);
        Assert.Equal(current.Id, observations["current"].ProviderCatalogItemId);
        Assert.Equal(new ObservationMatchProvenance(ObservationMatchKind.ExactProvider, current.Id),
            ObservationInput.ReadMatchProvenance(observations["current"]));
        Assert.Equal(unassociated.Id, observations["unassociated"].ProviderCatalogItemId);
        Assert.All(new[] { observations["current"], observations["unassociated"] }, observation =>
        {
            Assert.Equal(ObservationInputKind.Public, observation.InputKind);
            Assert.Null(observation.Title);
            Assert.Equal($"Catalog title {observation.ExternalId}", ObservationInput.Read(observation, scope.Account.UserId, now)?.Title);
        });
        Assert.Equal(ObservationInputKind.Private, observations["expired"].InputKind);
        Assert.Equal("Private title", observations["expired"].Title);
        Assert.Null(observations["expired"].ProviderCatalogItemId);
        var storedExpired = await scope.Db.ProviderCatalogItems.AsNoTracking().SingleAsync(item => item.Id == expired.Id);
        Assert.Equal(expired.RevalidateAfter, storedExpired.RevalidateAfter);
        Assert.Null(storedExpired.TrackId);
        Assert.DoesNotContain(scope.Handler.Requests, request => request.Path == "/api/token"
            || request.Path.StartsWith("/v1/tracks", StringComparison.Ordinal));

        ProviderCatalogItem CatalogItem(string id, DateTimeOffset revalidateAfter) => new()
        {
            Id = Guid.NewGuid(), SourceType = SpotifyService.ServiceName, ExternalId = id,
            Revision = 1, VisibilityState = CatalogVisibility.Public,
            VerificationMethod = CatalogVerificationMethods.SpotifyApplication,
            VerifiedAt = now.AddDays(-1), RevalidateAfter = revalidateAfter,
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts { Title = $"Catalog title {id}", Artist = "Catalog artist" })
        };
    }

    [Theory]
    [InlineData(false, "Public title")]
    [InlineData(true, "")]
    public async Task PlaylistRead_UsesVerifiedRecordingWhileKeepingAccountInputPrivate(bool acquireCatalog, string catalogTitle)
    {
        await using var scope = await TestScope.CreateAsync(acquireCatalog: acquireCatalog);
        scope.Handler.Tracks = [("current", "Private title")];
        var track = new Track { Id = Guid.NewGuid() };
        var source = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = SpotifyService.ServiceName, ExternalId = "current", TrackId = track.Id, FactsJson = "{}"
        };
        CatalogFixture.Verify(source, new ProviderCatalogFacts { Title = catalogTitle });
        scope.Db.AddRange(track, source);
        await scope.Db.SaveChangesAsync();

        var initial = Assert.Single((await scope.Provider.ReadAsync(scope.Account, "playlist1", default)).Tracks);
        var repeated = Assert.Single((await scope.Provider.ReadAsync(scope.Account, "playlist1", default)).Tracks);

        var stored = await scope.Db.TrackObservations.AsNoTracking().SingleAsync();
        Assert.Equal((track.Id, stored.Id), (initial.TrackId, initial.ObservationId));
        Assert.Equal((initial.TrackId, initial.ObservationId), (repeated.TrackId, repeated.ObservationId));
        Assert.Equal(track.Id, stored.TrackId);
        Assert.Equal(ObservationInputKind.Private, stored.InputKind);
        Assert.Equal("Private title", stored.Title);
        Assert.Null(stored.ProviderCatalogItemId);
        Assert.Equal(new ObservationMatchProvenance(ObservationMatchKind.ExactProvider, source.Id),
            ObservationInput.ReadMatchProvenance(stored));
    }

    [Fact]
    public async Task PlaylistRead_RefreshesOnlyReadableAcknowledgedExpiredRecordsAndDeduplicatesRequests()
    {
        await using var scope = await TestScope.CreateAsync();
        await scope.AddAcknowledgedCatalogAsync("playlist1",
            [("expired", true), ("fresh", false), ("expired", true), ("absent", true)]);
        await scope.AddAcknowledgedCatalogAsync("otherplaylist", [("unrelated", true)]);
        scope.Handler.Tracks =
        [
            ("expired", "Private title"), ("fresh", "Private title"), ("expired", "Private title"),
            ("unrelated", "Private title"), ("newitem", "Private title")
        ];
        var before = await scope.Db.ProviderCatalogItems.AsNoTracking().ToDictionaryAsync(item => item.ExternalId);

        var snapshot = await scope.Provider.ReadAsync(scope.Account, "playlist1", default);

        Assert.Equal(["expired"], scope.Handler.CatalogRequests);
        Assert.Equal(before["expired"].TrackId, snapshot.Tracks[0].TrackId);
        Assert.Equal(snapshot.Tracks[0].TrackId, snapshot.Tracks[2].TrackId);
        var after = await scope.Db.ProviderCatalogItems.AsNoTracking().ToDictionaryAsync(item => item.ExternalId);
        Assert.Equal(before["expired"].Revision, after["expired"].Revision);
        Assert.True(after["expired"].RevalidateAfter > DateTimeOffset.UtcNow);
        Assert.Equal("Catalog expired", ProviderCatalogPolicy.ReadFacts(after["expired"], DateTimeOffset.UtcNow)?.Title);
        Assert.All(new[] { "fresh", "absent", "unrelated" }, id =>
            Assert.Equal(before[id].RevalidateAfter, after[id].RevalidateAfter));
        Assert.False(after.ContainsKey("newitem"));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task PlaylistRead_StopsCatalogLookupAcrossReadsOfTheSameSyncOnProviderFailure(HttpStatusCode status)
    {
        await using var scope = await TestScope.CreateAsync();
        var link = await scope.AddAcknowledgedCatalogAsync("playlist1", [("expired", true), ("later", true)]);
        scope.Handler.Tracks = [("expired", "Private title"), ("later", "Private title"), ("newitem", "Private title")];
        scope.Handler.CatalogFailures["expired"] = status;
        var before = await scope.Db.ProviderCatalogItems.AsNoTracking().ToDictionaryAsync(item => item.ExternalId);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var read = await scope.Provider.ReadAsync(scope.Account, "playlist1", default);
            Assert.All(read.Tracks.Take(2), item => Assert.NotNull(item.ReadScope?.DeferredSpotify));
            Assert.NotNull(read.Tracks[2].TrackId);
            if (attempt == 0 && status == HttpStatusCode.TooManyRequests)
            {
                var rateLimit = await Assert.ThrowsAsync<PlatformApiException>(() =>
                    scope.Provider.ReadAsync(scope.Account, "playlist1", default));
                Assert.Equal(429, rateLimit.StatusCode);
                scope.CatalogClock.Advance(TimeSpan.FromHours(2));
            }
        }

        Assert.Equal(["expired"], scope.Handler.CatalogRequests);
        var after = await scope.Db.ProviderCatalogItems.AsNoTracking().ToDictionaryAsync(item => item.ExternalId);
        Assert.All(before.Keys, id => Assert.Equal(before[id].RevalidateAfter, after[id].RevalidateAfter));

        scope.Handler.CatalogFailures.Clear();
        await scope.Db.Playlists.Where(item => item.Id == link.PlaylistId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(playlist => playlist.SyncLeaseId, Guid.NewGuid()));
        var next = await scope.Provider.ReadAsync(scope.Account, "playlist1", default);
        Assert.Equal(["expired", "expired", "later"], scope.Handler.CatalogRequests);
        Assert.All(next.Tracks, item => Assert.Null(item.ReadScope));
    }

    [Fact]
    public async Task PlaylistRead_DoesNotRetryRateLimitedCatalogTokenRequest()
    {
        await using var scope = await TestScope.CreateAsync();
        await scope.AddAcknowledgedCatalogAsync("playlist1", [("expired", true)]);
        scope.Handler.Tracks = [("expired", "Private title")];
        scope.CatalogClock.Advance(TimeSpan.FromHours(2));
        scope.Handler.Requests.Clear();
        scope.Handler.CatalogTokenStatus = HttpStatusCode.TooManyRequests;

        var snapshot = await scope.Provider.ReadAsync(scope.Account, "playlist1", default);

        Assert.NotNull(Assert.Single(snapshot.Tracks).ReadScope?.DeferredSpotify);
        Assert.Single(scope.Handler.Requests, request => request.Path == "/api/token");
        Assert.Empty(scope.Handler.CatalogRequests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlaylistRead_DoesNotRefreshPendingOrWrongAccountReceipts(bool pending)
    {
        await using var scope = await TestScope.CreateAsync();
        var link = await scope.AddAcknowledgedCatalogAsync("playlist1", [("expired", true)]);
        scope.Handler.Tracks = [("expired", "Private title")];
        if (pending)
        {
            link.PendingWriteJson = link.BaselineJson;
            link.BaselineJson = null;
        }
        else
        {
            var baseline = PlaylistSyncBaseline.Parse(link.BaselineJson)!;
            var receipt = Assert.Single(baseline.Items);
            baseline.Items[0] = receipt with
            {
                DestinationBinding = receipt.DestinationBinding! with { ExternalAccountId = "different-user" }
            };
            link.BaselineJson = baseline.Serialize();
        }
        await scope.Db.SaveChangesAsync();

        var outcome = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Provider.ReadAsync(scope.Account, "playlist1", default));

        Assert.Equal("remote_changed", outcome.Code);
        Assert.Empty(scope.Handler.CatalogRequests);
        var stored = await scope.Db.ProviderCatalogItems.AsNoTracking().SingleAsync();
        Assert.True(stored.RevalidateAfter < DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task PlaylistRead_RejectsConflictedAcknowledgedCatalogWithoutRefreshingIt()
    {
        await using var scope = await TestScope.CreateAsync();
        await scope.AddAcknowledgedCatalogAsync("playlist1", [("expired", true)]);
        scope.Handler.Tracks = [("expired", "Private title")];
        await scope.Db.ProviderCatalogItems.ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.AssociationState, RecordingAssociationState.Conflicted));

        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Provider.ReadAsync(scope.Account, "playlist1", default));

        Assert.Equal("remote_changed", error.Code);
        Assert.Empty(scope.Handler.CatalogRequests);
    }

    [Fact]
    public async Task PlaylistRead_RejectsMismatchedExactReceiptRevisionWithoutRefreshingIt()
    {
        await using var scope = await TestScope.CreateAsync();
        await scope.AddAcknowledgedCatalogAsync("playlist1", [("expired", true)]);
        scope.Handler.Tracks = [("expired", "Private title")];
        var catalog = await scope.Db.ProviderCatalogItems.AsNoTracking().SingleAsync();
        var observation = await scope.Db.TrackObservations.SingleAsync(item => item.SourceType == "spotify");
        ObservationInput.RecordMatch(observation, new(ObservationMatchKind.ExactProvider,
            catalog.Id, CatalogRevision: catalog.Revision - 1));
        await scope.Db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Provider.ReadAsync(scope.Account, "playlist1", default));

        Assert.Equal("remote_changed", error.Code);
        Assert.Empty(scope.Handler.CatalogRequests);
        var stored = await scope.Db.ProviderCatalogItems.AsNoTracking().SingleAsync();
        Assert.Equal(catalog.RevalidateAfter, stored.RevalidateAfter);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.OK)]
    public async Task PlaylistRead_RejectsWithdrawalOrChangedCatalogFactsOnFirstAndLaterReads(HttpStatusCode status)
    {
        await using var scope = await TestScope.CreateAsync();
        await scope.AddAcknowledgedCatalogAsync("playlist1", [("expired", true)]);
        scope.Handler.Tracks = [("expired", "Private title"), ("newitem", "Private title")];
        if (status == HttpStatusCode.OK)
            scope.Handler.CatalogTitles["expired"] = "Different recording";
        else
            scope.Handler.CatalogFailures["expired"] = status;
        var before = await scope.Db.ProviderCatalogItems.AsNoTracking().SingleAsync();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
                scope.Provider.ReadAsync(scope.Account, "playlist1", default));
            Assert.Equal("remote_changed", error.Code);
        }

        Assert.Equal(["expired"], scope.Handler.CatalogRequests);
        var after = await scope.Db.ProviderCatalogItems.AsNoTracking().SingleAsync();
        Assert.True(after.Revision > before.Revision);
        Assert.Equal(before.AssociationFactsRevision, after.AssociationFactsRevision);
        Assert.Equal(before.TrackId, after.TrackId);
        Assert.Equal(status == HttpStatusCode.NotFound ? CatalogVisibility.Withdrawn : CatalogVisibility.Public,
            after.VisibilityState);
        Assert.False(await scope.Db.TrackObservations.AnyAsync(item => item.ExternalId == "newitem"));
    }

    [Fact]
    public async Task PlaylistRead_CapsCatalogLookupsAcrossRepeatedReadsOfOneSync()
    {
        await using var scope = await TestScope.CreateAsync();
        var items = Enumerable.Range(0, SpotifyPlaylistCatalogRefresh.MaxLookups + 1)
            .Select(index => ($"catalog{index}", true)).ToArray();
        var link = await scope.AddAcknowledgedCatalogAsync("playlist1", [.. items, items[^1]]);
        var receipts = PlaylistSyncBaseline.Parse(link.BaselineJson)!.Items.TakeLast(2).ToArray();
        scope.Handler.Tracks = [.. items.Select(item => (item.Item1, "Private title")), ("newitem", "New title"),
            (items[^1].Item1, "Private title")];

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var snapshot = await scope.Provider.ReadAsync(scope.Account, "playlist1", default);
            var deferred = new[] { snapshot.Tracks[^3], snapshot.Tracks[^1] };
            Assert.Equal(receipts, deferred.Select(item => item.ReadScope?.DeferredSpotify?.Receipt));
            Assert.All(deferred, item =>
            {
                Assert.Null(item.TrackId);
                Assert.Null(item.ObservationId);
                Assert.Null(item.DestinationBinding);
            });
            Assert.NotNull(snapshot.Tracks[^2].TrackId);

            var incoming = snapshot.Tracks.Select(item => PlaylistSyncItem.From(item, "spotify")).ToList();
            var confirmed = new HashSet<Guid>();
            await PlaylistDestinationReadBindings.BindAsync(scope.Db, link, scope.Account, incoming, default, confirmed);
            Assert.All(receipts, receipt => Assert.Contains(receipt.DestinationBinding!.EntryId, confirmed));

            incoming[^1] = incoming[^3];
            var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
                PlaylistDestinationReadBindings.BindAsync(scope.Db, link, scope.Account, incoming, default));
            Assert.Equal("remote_changed", error.Code);
        }

        Assert.Equal(items.Take(SpotifyPlaylistCatalogRefresh.MaxLookups).Select(item => item.Item1),
            scope.Handler.CatalogRequests);
    }

    [Theory]
    [InlineData("removed occurrence")]
    [InlineData("added occurrence")]
    [InlineData("reused entry")]
    [InlineData("wrong mapping")]
    [InlineData("deleted entry with wrong mapping")]
    public async Task PlaylistRead_RejectsAmbiguousExpiredDuplicatesWithoutRefreshing(string change)
    {
        await using var scope = await TestScope.CreateAsync();
        var link = await scope.AddAcknowledgedCatalogAsync("playlist1", [("expired", true), ("expired", true)]);
        var baseline = PlaylistSyncBaseline.Parse(link.BaselineJson)!;
        var count = change == "removed occurrence" ? 1 : change == "added occurrence" ? 3 : 2;
        scope.Handler.Tracks = [.. Enumerable.Repeat(("expired", "Private title"), count), ("newitem", "New title")];
        if (change == "reused entry") baseline.Items[1] = baseline.Items[0];
        if (change is "wrong mapping" or "deleted entry with wrong mapping")
            baseline.Items[1] = baseline.Items[1] with
            {
                DestinationBinding = baseline.Items[1].DestinationBinding! with { MappingId = Guid.NewGuid() }
            };
        if (change == "deleted entry with wrong mapping")
            await scope.Db.PlaylistEntries.Where(entry => entry.Id == baseline.Items[1].DestinationBinding!.EntryId)
                .ExecuteDeleteAsync();
        link.BaselineJson = baseline.Serialize();
        await scope.Db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Provider.ReadAsync(scope.Account, "playlist1", default));

        Assert.Equal("remote_changed", error.Code);
        Assert.Empty(scope.Handler.CatalogRequests);
        Assert.False(await scope.Db.TrackObservations.AnyAsync(item => item.ExternalId == "newitem"));
    }

    [Fact]
    public async Task Sync_PreservesExpiredDuplicateEntriesAndReceiptsWithoutExportingToSpotify()
    {
        await using var scope = await TestScope.CreateAsync(coordinateSync: true);
        var link = await scope.AddAcknowledgedCatalogAsync("playlist1", [("expired", true), ("expired", true)]);
        var receipts = PlaylistSyncBaseline.Parse(link.BaselineJson)!.Items;
        var entries = await scope.Db.PlaylistEntries.AsNoTracking().OrderBy(entry => entry.Position).ToArrayAsync();
        link.DesiredName = "New name";
        await scope.Db.SaveChangesAsync();
        scope.Db.ChangeTracker.Clear();
        scope.Handler.Tracks = [("expired", "Private title"), ("newitem", "New title"), ("expired", "Private title")];
        scope.Handler.CatalogFailures["expired"] = HttpStatusCode.ServiceUnavailable;
        var writer = new StubPlaylistWriter(scope.Handler, new Dictionary<string, string>());
        var coordinator = new PlaylistSyncCoordinator(scope.Db, [scope.Provider], [writer], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);

        await coordinator.RunAsync(link.UserId, link.PlaylistId, link.Service, default);

        var saved = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.True(saved.LastSyncStatus == "partial", saved.LastError);
        var acknowledged = (await PlaylistReceiptStore.ReadAsync(scope.Db, saved, default))!.Items;
        Assert.Equal(new[] { "expired", "newitem", "expired" }, acknowledged.Select(item => item.ExternalId));
        Assert.Equal(receipts, acknowledged.Where(item => item.ExternalId == "expired"));
        var current = await scope.Db.PlaylistEntries.AsNoTracking().OrderBy(entry => entry.Position).ToArrayAsync();
        Assert.Equal(3, current.Length);
        Assert.Equal(entries.Select(entry => (entry.Id, entry.TrackObservationId)),
            current.Where(entry => entry.TrackId == entries[0].TrackId).Select(entry => (entry.Id, entry.TrackObservationId)));
        Assert.Empty(writer.Writes);
        Assert.DoesNotContain(scope.Handler.Requests, request => request.Method == HttpMethod.Put);
        Assert.Empty(scope.Handler.SearchQueries);
        Assert.False(await scope.Db.PlaylistExportAttempts.AnyAsync());
        Assert.Equal(["expired"], scope.Handler.CatalogRequests);
    }

    [Fact]
    public async Task Sync_RemovesOnlyTheDeletedOccurrenceOfAnExpiredSpotifyTrack()
    {
        await using var scope = await TestScope.CreateAsync(coordinateSync: true);
        var link = await scope.AddAcknowledgedCatalogAsync("playlist1", [("expired", true), ("expired", true)]);
        var receipts = PlaylistSyncBaseline.Parse(link.BaselineJson)!.Items;
        var keptEntry = receipts[0].DestinationBinding!.EntryId;
        var removedEntry = receipts[1].DestinationBinding!.EntryId;
        await scope.Db.PlaylistEntries.Where(entry => entry.Id == removedEntry).ExecuteDeleteAsync();
        scope.Db.ChangeTracker.Clear();
        scope.Handler.Tracks = [("expired", "Private title"), ("expired", "Private title")];
        var writer = new StubPlaylistWriter(scope.Handler, new Dictionary<string, string> { ["expired"] = "Private title" });
        var coordinator = new PlaylistSyncCoordinator(scope.Db, [scope.Provider], [writer], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);

        await coordinator.RunAsync(link.UserId, link.PlaylistId, link.Service, default);

        var saved = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.True(saved.LastSyncStatus == "success", saved.LastError);
        Assert.Equal(keptEntry, (await scope.Db.PlaylistEntries.SingleAsync()).Id);
        Assert.Equal(["expired"], Assert.Single(writer.Writes));
        Assert.Equal(["expired"], scope.Handler.CatalogRequests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(17)]
    public async Task Scheduler_ContinuesCatalogRefreshAcrossLeasesAndPropagatesLocalRemovals(int removed)
    {
        await using var scope = await TestScope.CreateAsync(coordinateSync: true);
        const int expiredCount = 17;
        var catalogIds = Enumerable.Range(0, expiredCount).Select(index => $"catalog{index}").ToArray();
        var link = await scope.AddAcknowledgedCatalogAsync("playlist1",
            [.. catalogIds.Select(id => (id, true)), ("kept", false)]);
        scope.Handler.Tracks = [.. catalogIds.Select(id => (id, "Private title")), ("kept", "Private title")];
        var expected = catalogIds.Take(expiredCount - removed).Append("kept").ToArray();
        var deleteIds = PlaylistSyncBaseline.Parse(link.BaselineJson)!.Items.Take(expiredCount).TakeLast(removed)
            .Select(item => item.DestinationBinding!.EntryId).ToArray();
        await scope.Db.PlaylistEntries.Where(entry => deleteIds.Contains(entry.Id)).ExecuteDeleteAsync();
        var other = await scope.AddOtherProviderAsync(link.PlaylistId);
        var now = scope.CatalogClock.GetUtcNow();
        var fullRun = removed == expiredCount;
        await scope.Db.Playlists.Where(item => item.Id == link.PlaylistId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(playlist => playlist.SyncEnabled, true)
                .SetProperty(playlist => playlist.NextSyncAt, fullRun ? now : now.AddDays(1)));
        if (!fullRun) link.NextAttemptAt = now;
        await scope.Db.SaveChangesAsync();
        scope.Db.ChangeTracker.Clear();

        var writer = new StubPlaylistWriter(scope.Handler, expected.ToDictionary(id => id, _ => "Private title"));
        using var services = SchedulerServices(scope, writer, other);
        var scheduler = CreateScheduler(scope, services);
        for (var pass = 1; pass <= 2; pass++)
        {
            Assert.True(await scheduler.ProcessNextAsync(default));
            Assert.Equal(pass * SpotifyPlaylistCatalogRefresh.MaxLookups, scope.Handler.CatalogRequests.Count);
            Assert.Equal(fullRun ? 1 : 0, other.ReadCount);
            var pending = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync(item => item.Id == link.Id);
            Assert.Equal("pending", pending.LastSyncStatus);
            Assert.Null(pending.LastError);
            Assert.Equal(0, pending.AttemptCount);
            Assert.Equal(scope.CatalogClock.GetUtcNow() + SpotifyPlaylistCatalogRefresh.ContinuationDelay,
                pending.NextAttemptAt);
            Assert.Empty(writer.Writes);
            Assert.Equal(expected.Length, await scope.Db.PlaylistEntries.CountAsync());
            Assert.False(await scheduler.ProcessNextAsync(default));
            scope.CatalogClock.Advance(SpotifyPlaylistCatalogRefresh.ContinuationDelay);
        }

        Assert.True(await scheduler.ProcessNextAsync(default));
        Assert.Equal(catalogIds.Order(), scope.Handler.CatalogRequests.Order());
        Assert.Equal(fullRun ? 1 : 0, other.ReadCount);
        if (removed == 0) Assert.Empty(writer.Writes);
        else Assert.Equal(expected, Assert.Single(writer.Writes));
        var saved = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync(item => item.Id == link.Id);
        Assert.True(saved.LastSyncStatus == "success", saved.LastError);
        Assert.Null(saved.NextAttemptAt);
        Assert.Equal(expected, (await PlaylistReceiptStore.ReadAsync(scope.Db, saved, default))!.Items.Select(item => item.ExternalId));
        Assert.Equal(expected.Length, await scope.Db.PlaylistEntries.CountAsync());
        Assert.False(await scheduler.ProcessNextAsync(default));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Scheduler_StopsCatalogContinuationAfterFailedCheckDespiteProgress(HttpStatusCode status)
    {
        await using var scope = await TestScope.CreateAsync(coordinateSync: true);
        var ids = Enumerable.Range(0, SpotifyPlaylistCatalogRefresh.MaxLookups + 3)
            .Select(index => $"catalog{index}").ToArray();
        var link = await scope.AddAcknowledgedCatalogAsync("playlist1", ids.Select(id => (id, true)).ToArray());
        scope.Handler.Tracks = ids.Select(id => (id, "Private title")).ToArray();
        link.NextAttemptAt = scope.CatalogClock.GetUtcNow();
        await scope.Db.SaveChangesAsync();
        scope.Db.ChangeTracker.Clear();

        var writer = new StubPlaylistWriter(scope.Handler, new Dictionary<string, string>());
        using var services = SchedulerServices(scope, writer);
        var scheduler = CreateScheduler(scope, services);
        Assert.True(await scheduler.ProcessNextAsync(default));
        var failedIndex = SpotifyPlaylistCatalogRefresh.MaxLookups + 1;
        scope.Handler.CatalogFailures[ids[failedIndex]] = status;
        scope.CatalogClock.Advance(SpotifyPlaylistCatalogRefresh.ContinuationDelay);

        Assert.True(await scheduler.ProcessNextAsync(default));
        Assert.Equal(ids.Take(failedIndex + 1), scope.Handler.CatalogRequests);
        var saved = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal("partial", saved.LastSyncStatus);
        Assert.Null(saved.NextAttemptAt);
        Assert.Equal(0, saved.AttemptCount);
        Assert.Empty(writer.Writes);
        scope.CatalogClock.Advance(SpotifyPlaylistCatalogRefresh.ContinuationDelay);
        Assert.False(await scheduler.ProcessNextAsync(default));
    }

    private static ServiceProvider SchedulerServices(TestScope scope, StubPlaylistWriter writer, OtherProvider? other = null)
    {
        IPlaylistSyncProvider[] providers = other is null ? [scope.Provider] : [scope.Provider, other];
        return new ServiceCollection().AddSingleton(scope.Db)
            .AddSingleton(new PlaylistSyncCoordinator(scope.Db, providers, [writer], scope.CatalogClock,
                NullLogger<PlaylistSyncCoordinator>.Instance))
            .BuildServiceProvider();
    }

    private static PlaylistSyncScheduler CreateScheduler(TestScope scope, ServiceProvider services)
        => new(services.GetRequiredService<IServiceScopeFactory>(), new ConfigurationBuilder().Build(), scope.CatalogClock,
            NullLogger<PlaylistSyncScheduler>.Instance);

    private sealed class TestScope : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly HttpClient _httpClient;
        private readonly ApplicationDbContext _dbContext;
        private readonly TokenEncryptionService _encryption;

        private TestScope(SqliteConnection connection, HttpClient httpClient,
            ApplicationDbContext dbContext, TokenEncryptionService encryption,
            PlaylistHandler handler, SpotifyPlaylistSyncProvider provider, PlatformAccountContext account,
            ProviderCatalogAcquisition catalog, FakeTimeProvider catalogClock)
        {
            _connection = connection;
            _httpClient = httpClient;
            _dbContext = dbContext;
            _encryption = encryption;
            Handler = handler;
            Provider = provider;
            Account = account;
            Catalog = catalog;
            CatalogClock = catalogClock;
        }

        public ApplicationDbContext Db => _dbContext;
        public PlaylistHandler Handler { get; }
        public SpotifyPlaylistSyncProvider Provider { get; }
        public PlatformAccountContext Account { get; }
        public FakeTimeProvider CatalogClock { get; }
        private ProviderCatalogAcquisition Catalog { get; }

        public async Task<OtherProvider> AddOtherProviderAsync(Guid playlistId)
        {
            var account = new ConnectedServiceAccount
            {
                UserId = Account.UserId, Service = "youtube", ExternalAccountId = "youtube-user",
                CreatedAt = Now.UtcDateTime, UpdatedAt = Now.UtcDateTime
            };
            Db.ServicePlaylistMappings.Add(new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(), PlaylistId = playlistId, UserId = Account.UserId, Service = account.Service,
                ConnectedServiceAccount = account, ExternalAccountId = account.ExternalAccountId,
                ServicePlaylistId = "youtube-playlist", SyncMode = "import_only"
            });
            await Db.SaveChangesAsync();
            return new OtherProvider();
        }

        public async Task<ServicePlaylistMapping> AddAcknowledgedCatalogAsync(string remoteId,
            (string Id, bool Expired)[] tracks)
        {
            var playlist = new Playlist
            {
                Id = Guid.NewGuid(), UserId = Account.UserId, Name = "Source",
                CreatedAt = Now, UpdatedAt = Now, SyncLeaseId = Guid.NewGuid(),
                AllowDuplicateTracks = tracks.Select(track => track.Id).Distinct().Count() != tracks.Length
            };
            var link = new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = Account.UserId,
                ConnectedServiceAccountId = Account.ConnectedServiceAccountId, ExternalAccountId = "spotify-user",
                Service = "spotify", ServicePlaylistId = remoteId, SyncMode = "bidirectional"
            };
            Db.Playlists.Add(playlist);
            Db.ServicePlaylistMappings.Add(link);
            var baseline = new List<PlaylistSyncItem>();
            var identities = new Dictionary<string, (Guid TrackId, Guid ObservationId, Guid LocalObservationId)>(StringComparer.Ordinal);
            foreach (var (id, expired) in tracks)
            {
                if (identities.TryGetValue(id, out var identity))
                {
                    AddEntry(id, identity);
                    continue;
                }
                var seeded = (await Catalog.EnsureSpotifyAsync(id, default))!;
                var item = await Db.ProviderCatalogItems.SingleAsync(row => row.Id == seeded.Id);
                var track = new Track { Id = Guid.NewGuid(), CreatedAt = Now, UpdatedAt = Now };
                Db.Tracks.Add(track);
                Assert.True(await new ProviderRecordingAssociations(Db)
                    .TryAssociateAsync(track, item, null, providerOrigin: true, default));
                if (expired)
                {
                    item.VerifiedAt = DateTimeOffset.UtcNow.AddDays(-31);
                    item.RevalidateAfter = DateTimeOffset.UtcNow.AddDays(-1);
                }
                var observation = new TrackObservation
                {
                    Id = Guid.NewGuid(), OwnerUserId = Account.UserId, SourceType = "spotify", ExternalId = id,
                    MatchStatus = TrackMatchingStatuses.Pending
                };
                ObservationInput.SetPublic(observation, item);
                ProviderRecordingAssociations.SetExactResult(observation, item);
                var local = new TrackObservation
                {
                    Id = Guid.NewGuid(), OwnerUserId = Account.UserId, SourceType = "youtube", ExternalId = id,
                    TrackId = track.Id, InputKind = ObservationInputKind.Private, Title = "Local title",
                    MatchStatus = TrackMatchingStatuses.Matched
                };
                Db.TrackObservations.AddRange(observation, local);
                identity = (track.Id, observation.Id, local.Id);
                identities.Add(id, identity);
                AddEntry(id, identity);
            }
            link.BaselineJson = new PlaylistSyncBaseline(baseline).Serialize();
            await Db.SaveChangesAsync();
            Handler.CatalogRequests.Clear();
            return link;

            void AddEntry(string id, (Guid TrackId, Guid ObservationId, Guid LocalObservationId) identity)
            {
                var entry = new PlaylistEntry
                {
                    Id = Guid.NewGuid(), PlaylistId = playlist.Id, OwnerUserId = Account.UserId, TrackId = identity.TrackId,
                    TrackObservationId = identity.LocalObservationId, Position = baseline.Count, AddedAt = Now
                };
                Db.PlaylistEntries.Add(entry);
                baseline.Add(new(identity.TrackId, identity.ObservationId, id, "spotify",
                    PlaylistDestinationBinding.From(link, entry) with { ObservationTrackId = identity.TrackId }));
            }
        }

        public Task ChangeTokenAsync(string token, long version)
        {
            var encryptedToken = _encryption.Encrypt(token);
            return _dbContext.ConnectedServiceAccounts
                .Where(account => account.Id == Account.ConnectedServiceAccountId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(account => account.EncryptedAccessToken, encryptedToken)
                    .SetProperty(account => account.TokenVersion, version));
        }

        public Task ChangeExternalAccountIdAsync(string externalAccountId)
            => _dbContext.ConnectedServiceAccounts
                .Where(account => account.Id == Account.ConnectedServiceAccountId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(account => account.ExternalAccountId, externalAccountId));

        public Task ChangeConnectionStateAsync(string state)
            => _dbContext.ConnectedServiceAccounts
                .Where(account => account.Id == Account.ConnectedServiceAccountId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(account => account.ConnectionState, state));

        public async Task<PlatformAccountContext> AddSecondAccountAsync(string externalAccountId = "other-user")
        {
            const int userId = 88;
            _dbContext.Users.Add(new User
            {
                Id = userId, UserName = "other-spotify-provider-test",
                CreatedAt = Now.UtcDateTime, UpdatedAt = Now.UtcDateTime
            });
            var account = new ConnectedServiceAccount
            {
                UserId = userId, Service = SpotifyService.ServiceName,
                ExternalAccountId = externalAccountId, ConnectionState = "connected",
                EncryptedAccessToken = _encryption.Encrypt("first-token"),
                EncryptedRefreshToken = _encryption.Encrypt("refresh-token"),
                TokenExpiresAt = Now.AddHours(1).UtcDateTime,
                RefreshTokenExpiresAt = Now.AddDays(1).UtcDateTime,
                Scopes = "playlist-read-private playlist-modify-private",
                CreatedAt = Now.UtcDateTime, UpdatedAt = Now.UtcDateTime
            };
            _dbContext.ConnectedServiceAccounts.Add(account);
            await _dbContext.SaveChangesAsync();
            return new PlatformAccountContext(userId, account.Id);
        }

        public ServiceProvider CreateProviderServices()
        {
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(_connection.ConnectionString));
            services.AddLogging();
            services.AddSingleton<TimeProvider>(new FixedTimeProvider());
            services.AddSingleton(new SpotifyCooldown(TimeProvider.System));
            services.AddSingleton<ISpotifyRetryDelay, SpotifyRetryDelay>();
            services.AddSingleton(_encryption);
            services.AddSpotifyApiClient().ConfigurePrimaryHttpMessageHandler(() => Handler);
            services.AddScoped<SpotifyTokenManager>();
            services.AddScoped<TrackMatchingService>();
            services.AddScoped<PlaylistCanonicalReconciliationService>();
            services.AddScoped<SpotifyPlaylistSyncProvider>();
            return services.BuildServiceProvider();
        }

        public async Task<PlaylistEntry[]> AddUnmatchedEntriesAsync(int count)
        {
            var playlist = new Playlist
            {
                Id = Guid.NewGuid(), UserId = Account.UserId, Name = "Source",
                CreatedAt = Now, UpdatedAt = Now
            };
            _dbContext.Playlists.Add(playlist);
            var entries = Enumerable.Range(0, count).Select(index =>
            {
                var observation = new TrackObservation
                {
            InputKind = ObservationInputKind.Private,
                    Id = Guid.NewGuid(), OwnerUserId = Account.UserId,
                    SourceType = "youtube", ExternalId = $"video-{index}",
                    Title = $"Song {index}", Artist = "Artist", MatchStatus = TrackMatchingStatuses.Pending
                };
                _dbContext.TrackObservations.Add(observation);
                return new PlaylistEntry
                { OwnerUserId = Account.UserId,
                    Id = Guid.NewGuid(), PlaylistId = playlist.Id, TrackObservationId = observation.Id,
                    Position = index, AddedAt = Now
                };
            }).ToArray();
            _dbContext.PlaylistEntries.AddRange(entries);
            await _dbContext.SaveChangesAsync();
            return entries;
        }

        public static async Task<TestScope> CreateAsync(bool coordinateSync = false, bool acquireCatalog = true)
        {
            var connectionString = $"Data Source=spotify-sync-provider-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync();
            var dbOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connectionString).Options;
            var dbContext = coordinateSync ? new SqliteSchedulerDbContext(dbOptions) : new ApplicationDbContext(dbOptions);
            await dbContext.Database.EnsureCreatedAsync();
            const int userId = 87;
            dbContext.Users.Add(new User
            {
                Id = userId, UserName = "spotify-provider-test",
                CreatedAt = Now.UtcDateTime, UpdatedAt = Now.UtcDateTime
            });
            var encryption = new TokenEncryptionService(new EphemeralDataProtectionProvider());
            var account = new ConnectedServiceAccount
            {
                UserId = userId, Service = SpotifyService.ServiceName,
                ExternalAccountId = "spotify-user", ConnectionState = "connected",
                EncryptedAccessToken = encryption.Encrypt("first-token"),
                EncryptedRefreshToken = encryption.Encrypt("refresh-token"),
                TokenExpiresAt = Now.AddHours(1).UtcDateTime,
                RefreshTokenExpiresAt = Now.AddDays(1).UtcDateTime,
                Scopes = "playlist-read-private playlist-modify-private",
                CreatedAt = Now.UtcDateTime, UpdatedAt = Now.UtcDateTime
            };
            dbContext.ConnectedServiceAccounts.Add(account);
            await dbContext.SaveChangesAsync();

            var handler = new PlaylistHandler();
            var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };
            var spotifyOptions = Options.Create(new SpotifyOptions
            {
                ClientId = "client", ClientSecret = "secret"
            });
            var catalogClock = new FakeTimeProvider(DateTimeOffset.UtcNow);
            var apiClient = new SpotifyApiClient(httpClient, spotifyOptions, new NoDelay(), new SpotifyCooldown(catalogClock));
            var scopeFactory = new SpotifyTestServiceScopeFactory(dbOptions);
            var tokenManager = new SpotifyTokenManager(dbContext, apiClient, encryption,
                new FixedTimeProvider(), scopeFactory);
            var catalogTokens = new SpotifyCatalogTokenProvider(apiClient, spotifyOptions, catalogClock,
                new SpotifyCatalogTokenCache());
            var publicCatalog = new ProviderCatalogAcquisition(new ProviderCatalogStore(scopeFactory, TimeProvider.System),
                apiClient, catalogTokens, TimeProvider.System);
            var searchProvider = new SpotifySearchProvider(apiClient, catalogTokens,
                catalogAcquisition: coordinateSync ? publicCatalog : null);
            var provider = new SpotifyPlaylistSyncProvider(dbContext, apiClient, tokenManager,
                [searchProvider], new TrackMatchingService(dbContext, [], NullLogger<TrackMatchingService>.Instance),
                new PlaylistCanonicalReconciliationService(dbContext),
                Options.Create(new TrackMatchingOptions()), acquireCatalog ? publicCatalog : null);
            return new TestScope(connection, httpClient, dbContext, encryption, handler, provider,
                new PlatformAccountContext(userId, account.Id), publicCatalog, catalogClock);
        }

        public async ValueTask DisposeAsync()
        {
            _httpClient.Dispose();
            await _dbContext.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed class SqliteSchedulerDbContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            var timestamps = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTimeOffset, long>(
                value => value.UtcTicks, value => new DateTimeOffset(value, TimeSpan.Zero));
            builder.Entity<Playlist>().Property(item => item.SyncLeaseExpiresAt).HasConversion(timestamps);
            builder.Entity<Playlist>().Property(item => item.NextSyncAt).HasConversion(timestamps);
            builder.Entity<ServicePlaylistMapping>().Property(item => item.NextAttemptAt).HasConversion(timestamps);
        }
    }

    private sealed class OtherProvider : IPlaylistSyncProvider
    {
        public string PlatformId => "youtube";
        public int ReadCount { get; private set; }

        public Task<PlaylistRemoteSnapshot> ReadAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
        {
            ReadCount++;
            return Task.FromResult(new PlaylistRemoteSnapshot(playlistId, "YouTube playlist", []));
        }

        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(PlatformAccountContext account, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<string?> ResolveAsync(PlatformAccountContext account, PlaylistEntry entry, CancellationToken ct)
            => throw new NotSupportedException();

        public Task RenameAsync(PlatformAccountContext account, string playlistId, string name, CancellationToken ct)
            => throw new NotSupportedException();

        public Task DeleteAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
            => throw new NotSupportedException();
    }

    private sealed class StubPlaylistWriter(PlaylistHandler handler, IReadOnlyDictionary<string, string> tracks) : IPlaylistWriter
    {
        public string PlatformId => "spotify";
        public List<string[]> Writes { get; } = [];

        public Task ValidateCreationAsync(PlatformAccountContext account, CancellationToken ct)
            => throw new InvalidOperationException("The Spotify link is already active.");

        public Task<string> CreatePlaylistAsync(PlatformAccountContext account, string name, CancellationToken ct)
            => throw new InvalidOperationException("The Spotify link is already active.");

        public Task ValidateDestinationAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
            => Task.CompletedTask;

        public Task ReconcileAsync(PlatformAccountContext account, string playlistId, IReadOnlyList<string> trackIds,
            PlaylistRemoteSnapshot expected, CancellationToken ct)
        {
            Writes.Add(trackIds.ToArray());
            handler.Tracks = trackIds.Select(id => (id, tracks[id])).ToArray();
            return Task.CompletedTask;
        }
    }

    private sealed class PlaylistHandler : HttpMessageHandler
    {
        public string? TrackTitle { get; set; }
        public string ArtistName { get; set; } = "Artist";
        public string? SearchTrackTitle { get; set; }
        public IReadOnlyDictionary<string, string>? SearchTracks { get; set; }
        public string? UnavailableSearchTitle { get; set; }
        public List<string> SearchQueries { get; } = [];
        public IReadOnlyList<(string Id, string Title)>? Tracks { get; set; }
        public string Revision { get; set; } = "snapshot1";
        public string? RevisionAfterItems { get; set; }
        public string ProfileId { get; set; } = "spotify-user";
        public List<string> ProfileRequests { get; } = [];
        public List<(HttpMethod Method, string Path)> Requests { get; } = [];
        public List<string> CatalogRequests { get; } = [];
        public HttpStatusCode CatalogTokenStatus { get; set; } = HttpStatusCode.OK;
        public Dictionary<string, HttpStatusCode> CatalogFailures { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> CatalogTitles { get; } = new(StringComparer.Ordinal);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((request.Method, path));
            if (request.Method == HttpMethod.Get && path == "/v1/me")
            {
                ProfileRequests.Add(request.Headers.Authorization?.Parameter ?? "");
                return Task.FromResult(Json(HttpStatusCode.OK, new { id = ProfileId }));
            }
            if (request.Method == HttpMethod.Post && path == "/api/token")
                return Task.FromResult(CatalogTokenStatus == HttpStatusCode.OK
                    ? Json(HttpStatusCode.OK, new { access_token = "catalogue-token", expires_in = 3600, token_type = "Bearer" })
                    : Json(CatalogTokenStatus, new { error = "token_failed" }));
            if (request.Method == HttpMethod.Get && path.StartsWith("/v1/tracks/", StringComparison.Ordinal))
            {
                Assert.Equal("catalogue-token", request.Headers.Authorization?.Parameter);
                var id = path["/v1/tracks/".Length..];
                CatalogRequests.Add(id);
                if (CatalogFailures.TryGetValue(id, out var status))
                    return Task.FromResult(Json(status, new { error = new { status = (int)status } }));
                return Task.FromResult(Json(HttpStatusCode.OK, new
                {
                    id, name = CatalogTitles.GetValueOrDefault(id, $"Catalog {id}"), type = "track", duration_ms = 180000,
                    artists = new[] { new { id = "artist", name = "Artist" } },
                    external_urls = new { spotify = $"https://open.spotify.com/track/{id}" }
                }));
            }
            if (request.Method == HttpMethod.Get && path == "/v1/search")
            {
                var query = QueryHelpers.ParseQuery(request.RequestUri.Query)["q"].ToString();
                SearchQueries.Add(query);
                if (UnavailableSearchTitle is not null && query.Contains(UnavailableSearchTitle, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(Json(HttpStatusCode.ServiceUnavailable, new { error = new { status = 503 } }));
                var tracks = SearchTracks?.Where(track => query.Contains(track.Value, StringComparison.OrdinalIgnoreCase))
                    ?? (SearchTrackTitle is null ? [] : [new KeyValuePair<string, string>("destination-track", SearchTrackTitle)]);
                var items = tracks.Select(track => new
                {
                    id = track.Key, name = track.Value, type = "track", duration_ms = 180000,
                    artists = new[] { new { id = "artist", name = "Artist" } }
                });
                return Task.FromResult(Json(HttpStatusCode.OK,
                    new { tracks = new { items } }));
            }
            if (request.Method == HttpMethod.Get && path == "/v1/me/playlists")
                return Task.FromResult(Json(HttpStatusCode.OK,
                    new { items = new[] { new { id = "playlist1", name = "Playlist" } }, next = (string?)null }));
            if (request.Method == HttpMethod.Get && path == "/v1/playlists/playlist1")
                return Task.FromResult(Json(HttpStatusCode.OK, new
                {
                    id = "playlist1", name = "Playlist", snapshot_id = Revision,
                    owner = new { id = ProfileId }, @public = false
                }));
            if (request.Method == HttpMethod.Get && path == "/v1/playlists/playlist1/items")
            {
                var tracks = Tracks ?? (TrackTitle is null ? [] : [("same-provider-id", TrackTitle)]);
                var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
                var offset = int.Parse(query["offset"].ToString());
                var limit = int.Parse(query["limit"].ToString());
                Revision = RevisionAfterItems ?? Revision;
                return Task.FromResult(Json(HttpStatusCode.OK,
                    new { items = tracks.Skip(offset).Take(limit).Select(track => new {
                        is_local = false, item = new { id = track.Id, name = track.Title, type = "track", duration_ms = 180000,
                            artists = new[] { new { id = "artist", name = ArtistName, external_urls = new { spotify = "https://open.spotify.com/artist/artist" } } },
                            album = new { name = "Album", images = new[] { new { url = "https://images/album" } } },
                            external_urls = new { spotify = $"https://open.spotify.com/track/{track.Id}" } }
                    }), total = tracks.Count, next = offset + limit < tracks.Count ? "next-page" : null }));
            }
            if (request.Method == HttpMethod.Put && path == "/v1/playlists/playlist1")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            throw new InvalidOperationException($"Unexpected Spotify request: {request.Method} {request.RequestUri}");
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body)
            => new(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
            };
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
