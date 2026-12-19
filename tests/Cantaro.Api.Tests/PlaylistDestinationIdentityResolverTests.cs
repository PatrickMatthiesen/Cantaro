using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class PlaylistDestinationIdentityResolverTests
{
    [Fact]
    public async Task ResolveAsync_DoesNotExportObservationMarkedNotMusic()
    {
        await using var db = CreateDb();
        var entry = await SeedUnresolvedAsync(db);
        entry.TrackObservation!.MatchStatus = TrackMatchingStatuses.NotMusic;
        await db.SaveChangesAsync();
        var account = new PlatformAccountContext(42, 7);

        Assert.Null(await PlaylistDestinationIdentityEvidence.FindAsync(db, account, "youtube", entry, default));
        Assert.Null(await PlaylistDestinationIdentityResolver.ResolveAsync(db, new TrackMatchingOptions(),
            (_, _, _) => throw new InvalidOperationException("Rejected observation must not materialize."),
            (_, _, _) => throw new InvalidOperationException("Rejected observation must not reconcile."),
            account, "spotify", entry,
            (_, _) => throw new InvalidOperationException("Rejected observation must not search."), default));
    }

    [Fact]
    public async Task ResolveAsync_ConcurrentUsersEachValidateSharedDestinationIdentity()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        Guid firstEntryId;
        Guid secondEntryId;
        await using (var setup = new ApplicationDbContext(options))
        {
            var first = await SeedUnresolvedAsync(setup);
            firstEntryId = first.Id;
            var playlist = new Playlist { Id = Guid.NewGuid(), UserId = 99, Name = "Another listener" };
            setup.Users.Add(TestUserFactory.Create(99, "another-listener@example.test"));
            var firstObservation = await setup.TrackObservations.SingleAsync(item => item.Id == first.TrackObservationId);
            var secondObservation = new TrackObservation {  InputKind = ObservationInputKind.Private,
                Id = Guid.NewGuid(), OwnerUserId = 99, SourceType = firstObservation.SourceType,
                ExternalId = firstObservation.ExternalId, Title = firstObservation.Title, Artist = firstObservation.Artist,
                DurationSeconds = firstObservation.DurationSeconds, MatchStatus = TrackMatchingStatuses.Pending
             };
            var second = new PlaylistEntry { OwnerUserId = playlist.UserId, Id = Guid.NewGuid(), Playlist = playlist,
                PlaylistId = playlist.Id, TrackObservationId = secondObservation.Id, TrackObservation = secondObservation };
            setup.PlaylistEntries.Add(second);
            await setup.SaveChangesAsync();
            secondEntryId = second.Id;
        }
        var searching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSearch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var searches = 0;

        async Task<string?> Resolve(Guid entryId, int userId)
        {
            await using var db = new ApplicationDbContext(options);
            var entry = await db.PlaylistEntries.SingleAsync(item => item.Id == entryId);
            var reconciler = new PlaylistCanonicalReconciliationService(db);
            return await PlaylistDestinationIdentityResolver.ResolveAsync(db, new TrackMatchingOptions(),
                async (observationId, candidate, ct) =>
                {
                    var track = new Track {  Id = Guid.NewGuid() };
                    db.Tracks.Add(track);
                    var observation = await db.TrackObservations.SingleAsync(item => item.Id == observationId, ct);
                    observation.TrackId = track.Id;
                    observation.MatchStatus = TrackMatchingStatuses.Matched;
                    await reconciler.ReconcileObservationAsync(observationId, track.Id, ct);
                    await db.SaveChangesAsync(ct);
                    return track.Id;
                },
                (observation, track, ct) => reconciler.ReconcileObservationAsync(observation, track, ct),
                new PlatformAccountContext(userId, 7), "spotify", entry,
                async (_, ct) =>
                {
                    Interlocked.Increment(ref searches);
                    searching.TrySetResult();
                    await releaseSearch.Task.WaitAsync(ct);
                    return [Candidate("shared-match", "spotify")];
                }, CancellationToken.None);
        }

        var firstRun = Resolve(firstEntryId, 42);
        await searching.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var secondRun = Resolve(secondEntryId, 99);
        releaseSearch.SetResult();
        Assert.Equal(new[] { "shared-match", "shared-match" }, await Task.WhenAll(firstRun, secondRun));
        Assert.Equal(2, searches);
        await using var verify = new ApplicationDbContext(options);
        Assert.Equal(2, await verify.Tracks.CountAsync());
        Assert.Empty(await verify.ProviderCatalogItems.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveAsync_AnotherUsersPlaylistDoesNotReuseGlobalIdentityWithoutSearching(bool observationAlreadyResolved)
    {
        var databaseName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(databaseName).Options;
        Guid entryId;
        Guid trackId;
        await using (var setup = new ApplicationDbContext(options))
        {
            var original = await SeedCanonicalAsync(setup);
            trackId = original.TrackId!.Value;
            setup.ProviderCatalogItems.AddRange(
                new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = trackId, SourceType = "youtube", ExternalId = "video1", FactsJson = "{}" },
                new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = trackId, SourceType = "spotify", ExternalId = "already-found", FactsJson = "{}" });
            if (!observationAlreadyResolved) original.TrackObservation!.TrackId = null;
            var otherPlaylist = new Playlist { Id = Guid.NewGuid(), UserId = 99, Name = "Other user's playlist" };
            var otherEntry = new PlaylistEntry { OwnerUserId = otherPlaylist.UserId, Id = Guid.NewGuid(), Playlist = otherPlaylist,
                PlaylistId = otherPlaylist.Id, TrackObservationId = original.TrackObservationId };
            setup.PlaylistEntries.Add(otherEntry);
            await setup.SaveChangesAsync();
            entryId = otherEntry.Id;
        }

        // A fresh DbContext models a restarted worker, not an in-memory result cache.
        await using var db = new ApplicationDbContext(options);
        var entry = await db.PlaylistEntries.SingleAsync(item => item.Id == entryId);
        var reconciler = new PlaylistCanonicalReconciliationService(db);
        var searches = 0;
        var result = await PlaylistDestinationIdentityResolver.ResolveAsync(db, new TrackMatchingOptions(),
            (_, _, _) => throw new InvalidOperationException("Must not create another track."),
            (observation, track, ct) => reconciler.ReconcileObservationAsync(observation, track, ct),
            new PlatformAccountContext(99, 8), "spotify", entry,
            (_, _) =>
            {
                searches++;
                return Task.FromResult<IReadOnlyList<TrackMatchSearchCandidate>>([]);
            }, CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(0, searches);
        Assert.Null((await db.PlaylistEntries.AsNoTracking().SingleAsync(item => item.Id == entryId)).TrackId);
        Assert.Equal(observationAlreadyResolved ? trackId : null,
            (await db.TrackObservations.AsNoTracking().SingleAsync()).TrackId);
        Assert.Single(await db.Tracks.Include(track => track.ProviderItems).ToListAsync());
        Assert.Equal(2, await db.ProviderCatalogItems.CountAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveAsync_BobReusesFreshVerifiedPublicSpotifyAssociationWithoutSearching(bool referenceOnly)
    {
        await using var db = CreateDb();
        var entry = await SeedCanonicalAsync(db);
        if (referenceOnly) { entry.TrackObservation!.Title = ""; entry.TrackObservation.PrivateInputJson = null; }
        if (!await db.Users.AnyAsync(user => user.Id == 99))
        {
            db.Users.Add(TestUserFactory.Create(99, "alice@example.test"));
            await db.SaveChangesAsync();
        }
        db.TrackObservations.Add(new TrackObservation {  InputKind = ObservationInputKind.Private,
            OwnerUserId = 99,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "alice-private-video",
            Title = "Alice's private title",
            Artist = "Private artist",
            ThumbnailUrl = "https://private.example/alice-artwork",
            MatchStatus = TrackMatchingStatuses.Matched,
            TrackId = entry.TrackId
         });
        var now = DateTimeOffset.UtcNow;
        var catalogItem = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(),
            SourceType = "spotify",
            ExternalId = "verified-spotify-recording",
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts
            {
                Title = "Song", Artist = "Artist", DurationSeconds = 180
            }),
            VerificationMethod = "spotify_application_catalog",
            VerifiedAt = now.AddMinutes(-1),
            RevalidateAfter = now.AddHours(1),
            VisibilityState = CatalogVisibility.Public,
            Revision = 1
        };
        db.ProviderCatalogItems.Add(catalogItem);
        db.ProviderCatalogItems.Add(CatalogFixture.Associate(catalogItem, entry.TrackId!.Value, RecordingAssociationState.Verified, catalogItem.Revision));
        await db.SaveChangesAsync();
        var searches = 0;

        var result = await PlaylistDestinationIdentityResolver.ResolveAsync(db, new TrackMatchingOptions(),
            (_, _, _) => throw new InvalidOperationException("Known public association must not materialize."),
            (_, _, _) => throw new InvalidOperationException("The entry is already attached."),
            new PlatformAccountContext(42, 7), "spotify", entry,
            (_, _) =>
            {
                searches++;
                return Task.FromResult<IReadOnlyList<TrackMatchSearchCandidate>>([]);
            }, CancellationToken.None);

        Assert.Equal("verified-spotify-recording", result);
        Assert.Equal(0, searches);
        Assert.DoesNotContain("alice-private-video", await db.ProviderCatalogItems
            .Select(source => source.ExternalId).ToArrayAsync());
        Assert.DoesNotContain("Alice's private title", await db.ProviderCatalogItems
            .Select(item => item.FactsJson).ToArrayAsync());
        Assert.DoesNotContain("https://private.example/alice-artwork", await db.ProviderCatalogItems
            .Select(item => item.FactsJson).ToArrayAsync());
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("withdrawn")]
    [InlineData("conflicted")]
    [InlineData("selected-conflict")]
    [InlineData("selected-elsewhere")]
    public async Task ResolveAsync_SearchesWhenPublicAssociationIsNotUsable(string invalidation)
    {
        await using var db = CreateDb();
        var entry = await SeedCanonicalAsync(db);
        var now = DateTimeOffset.UtcNow;
        var catalogItem = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(),
            SourceType = "spotify",
            ExternalId = "stale-spotify-recording",
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts
            {
                Title = "Song", Artist = "Artist", DurationSeconds = 180
            }),
            VerificationMethod = "spotify_application_catalog",
            VerifiedAt = now.AddDays(-2),
            RevalidateAfter = invalidation == "expired" ? now.AddMinutes(-1) : now.AddHours(1),
            VisibilityState = invalidation == "withdrawn" ? CatalogVisibility.Withdrawn : CatalogVisibility.Public,
            Revision = 1
        };
        var assignment = entry.TrackId!.Value;
        if (invalidation == "selected-elsewhere")
        {
            assignment = Guid.NewGuid();
            db.Tracks.Add(new Track { Id = assignment });
        }
        var mapping = CatalogFixture.Associate(catalogItem, assignment, invalidation is "conflicted" or "selected-conflict"
            ? RecordingAssociationState.Conflicted : RecordingAssociationState.Verified, catalogItem.Revision);
        db.AddRange(catalogItem, mapping);
        await db.SaveChangesAsync();
        var searches = 0;

        var selectsRestrictedId = invalidation is "selected-conflict" or "selected-elsewhere";
        var result = await PlaylistDestinationIdentityResolver.ResolveAsync(db, new TrackMatchingOptions(),
            (_, _, _) => throw new InvalidOperationException("Known track should not be recreated."),
            (_, _, _) => throw new InvalidOperationException("The entry is already attached."),
            new PlatformAccountContext(42, 7), "spotify", entry,
            (_, _) =>
            {
                searches++;
                return Task.FromResult<IReadOnlyList<TrackMatchSearchCandidate>>(
                    [Candidate(selectsRestrictedId ? catalogItem.ExternalId : "fresh-search-id", "spotify")]);
            }, CancellationToken.None);

        Assert.Equal(selectsRestrictedId ? null : "fresh-search-id", result);
        Assert.Equal(1, searches);
        Assert.Equal("stale-spotify-recording", (await db.ProviderCatalogItems.SingleAsync()).ExternalId);
    }

    [Theory]
    [InlineData(RecordingAssociationState.Verified)]
    [InlineData(RecordingAssociationState.Conflicted)]
    public async Task ResolveAsync_DoesNotExportMappingRestrictedDuringMaterialization(RecordingAssociationState state)
    {
        await using var db = CreateDb();
        var entry = await SeedUnresolvedAsync(db);
        var resolvedTrackId = Guid.NewGuid();
        var otherTrackId = Guid.NewGuid();

        var result = await PlaylistDestinationIdentityResolver.ResolveAsync(db, new TrackMatchingOptions(),
            async (_, _, ct) =>
            {
                db.Tracks.AddRange(new Track {  Id = resolvedTrackId  }, new Track {  Id = otherTrackId  });
                var now = DateTimeOffset.UtcNow;
                var catalog = new ProviderCatalogItem { Id = Guid.NewGuid(), SourceType = "spotify", ExternalId = "claimed-match",
                    FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts { Title = "Song", Artist = "Artist", DurationSeconds = 180 }),
                    VerificationMethod = CatalogVerificationMethods.SpotifyApplication,
                    VisibilityState = CatalogVisibility.Public, Revision = 1, VerifiedAt = now.AddMinutes(-1),
                    RevalidateAfter = now.AddDays(1) };
                db.ProviderCatalogItems.Add(CatalogFixture.Associate(catalog, otherTrackId, state, catalog.Revision));
                await db.SaveChangesAsync(ct);
                return resolvedTrackId;
            },
            (_, _, _) => throw new InvalidOperationException("Must not reconcile a conflicting identity."),
            new PlatformAccountContext(42, 7), "spotify", entry,
            (_, _) => Task.FromResult<IReadOnlyList<TrackMatchSearchCandidate>>([Candidate("claimed-match", "spotify")]),
            CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(otherTrackId, (await db.ProviderCatalogItems.SingleAsync()).TrackId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResolveAsync_UnknownLegacyIdentityDoesNotReuseTrackOrGlobalizeDestination(bool existingDestination)
    {
        await using var db = CreateDb();
        var known = await SeedCanonicalAsync(db);
        known.TrackObservation!.Title = ""; known.TrackObservation.PrivateInputJson = null;
        db.ProviderCatalogItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = known.TrackId!.Value, SourceType = "spotify", ExternalId = "existing-song", FactsJson = "{}" });
        var source = new TrackObservation {  InputKind = ObservationInputKind.Private, Id = Guid.NewGuid(), OwnerUserId = 42, SourceType = "youtube", ExternalId = "another-video",
            Title = "Song", Artist = "Artist", DurationSeconds = 180, MatchStatus = TrackMatchingStatuses.Pending  };
        var playlist = new Playlist { Id = Guid.NewGuid(), UserId = 42, Name = "Another playlist" };
        var entry = new PlaylistEntry { OwnerUserId = playlist.UserId, Id = Guid.NewGuid(), Playlist = playlist, PlaylistId = playlist.Id,
            TrackObservation = source, TrackObservationId = source.Id };
        db.PlaylistEntries.Add(entry);
        await db.SaveChangesAsync();
        var reconciler = new PlaylistCanonicalReconciliationService(db);

        var searches = 0;
        var destination = existingDestination ? "existing-song" : "new-song";
        var materializedTrackId = Guid.NewGuid();
        var result = await PlaylistDestinationIdentityResolver.ResolveAsync(db, new TrackMatchingOptions(),
            async (observationId, _, ct) =>
            {
                db.Tracks.Add(new Track {  Id = materializedTrackId  });
                (await db.TrackObservations.SingleAsync(item => item.Id == observationId, ct)).TrackId = materializedTrackId;
                (await db.PlaylistEntries.SingleAsync(item => item.Id == entry.Id, ct)).TrackId = materializedTrackId;
                await db.SaveChangesAsync(ct);
                return materializedTrackId;
            },
            (observation, track, ct) => reconciler.ReconcileObservationAsync(observation, track, ct),
            new PlatformAccountContext(42, 7), "spotify", entry,
            (_, _) =>
            {
                searches++;
                return Task.FromResult<IReadOnlyList<TrackMatchSearchCandidate>>([Candidate(destination, "spotify")]);
            }, CancellationToken.None);

        Assert.Equal(destination, result);
        Assert.Equal(1, searches);
        Assert.Equal(materializedTrackId, source.TrackId);
        Assert.DoesNotContain(await db.ProviderCatalogItems.ToListAsync(), item => item.SourceType == "youtube"
            && item.ExternalId == "another-video");
        Assert.False(await db.ProviderCatalogItems.AnyAsync(item => item.SourceType == "spotify" && item.ExternalId == "new-song"));
    }

    [Fact]
    public async Task ResolveAsync_UnmatchedSourceObservationKeepsItsExactProviderId()
    {
        await using var db = CreateDb();
        var entry = await SeedUnresolvedAsync(db);
        var searches = 0;

        var id = await PlaylistDestinationIdentityResolver.ResolveAsync(db, new TrackMatchingOptions(),
            (_, _, _) => throw new InvalidOperationException("Must not create a canonical track."),
            (_, _, _) => throw new InvalidOperationException("Must not reconcile."),
            new PlatformAccountContext(42, 7), "youtube", entry,
            (_, _) => { searches++; return Task.FromResult<IReadOnlyList<TrackMatchSearchCandidate>>([]); },
            CancellationToken.None);

        Assert.Equal("video1", id);
        Assert.Equal(0, searches);
        Assert.Null((await db.PlaylistEntries.SingleAsync()).TrackId);
    }

    [Fact]
    public async Task ResolveAsync_StrongCrossProviderMatchKeepsDestinationChoiceScoped()
    {
        await using var db = CreateDb();
        var entry = await SeedUnresolvedAsync(db);
        var createdTrackId = Guid.NewGuid();

        var id = await PlaylistDestinationIdentityResolver.ResolveAsync(db, new TrackMatchingOptions(),
            async (observationId, candidate, ct) =>
            {
                Assert.Equal("spotify1", candidate.ExternalId);
                Assert.Equal("Song", candidate.Title);
                db.Tracks.Add(new Track {  Id = createdTrackId });
                (await db.TrackObservations.SingleAsync(item => item.Id == observationId, ct)).TrackId = createdTrackId;
                (await db.PlaylistEntries.SingleAsync(item => item.Id == entry.Id, ct)).TrackId = createdTrackId;
                await db.SaveChangesAsync(ct);
                return createdTrackId;
            },
            (_, _, _) => throw new InvalidOperationException("Must not reconcile an unknown destination."),
            new PlatformAccountContext(42, 7), "spotify", entry,
            (_, _) => Task.FromResult<IReadOnlyList<TrackMatchSearchCandidate>>(
            [
                new TrackMatchSearchCandidate
                {
                    CandidateSource = "spotify", ExternalId = "spotify1", Title = "Song",
                    Artist = "Artist", ArtistCredits = ["Artist"], DurationSeconds = 180
                }
            ]), CancellationToken.None);

        Assert.Equal("spotify1", id);
        Assert.Empty(await db.ProviderCatalogItems.ToListAsync());
    }

    [Fact]
    public async Task ResolveAsync_DistinctRecordingIdentifiersAreNotSavedWithoutDisambiguation()
    {
        await using var db = CreateDb();
        var entry = await SeedUnresolvedAsync(db);

        var id = await PlaylistDestinationIdentityResolver.ResolveAsync(db, new TrackMatchingOptions(),
            (_, _, _) => throw new InvalidOperationException("Must not materialize a weak match."),
            (_, _, _) => throw new InvalidOperationException("Must not reconcile."),
            new PlatformAccountContext(42, 7), "spotify", entry,
            (_, _) => Task.FromResult<IReadOnlyList<TrackMatchSearchCandidate>>(
            [
                new TrackMatchSearchCandidate { CandidateSource = "spotify", ExternalId = "one",
                    Title = "Song", Artist = "Artist", ArtistCredits = ["Artist"], DurationSeconds = 180, Isrc = "USABC2400001" },
                new TrackMatchSearchCandidate { CandidateSource = "spotify", ExternalId = "two",
                    Title = "Song", Artist = "Artist", ArtistCredits = ["Artist"], DurationSeconds = 180, Isrc = "USABC2400002" }
            ]), CancellationToken.None);

        Assert.Null(id);
        Assert.Empty(await db.ProviderCatalogItems.ToListAsync());
    }

    [Theory]
    [InlineData("spotify", "youtube")]
    [InlineData("youtube", "spotify")]
    public async Task ResolveAsync_KnownCanonicalDestinationSearchDoesNotAssertGlobalIdentity(string destination, string source)
    {
        await using var db = CreateDb();
        var entry = await SeedCanonicalAsync(db);
        entry.TrackObservation!.SourceType = source;
        await db.SaveChangesAsync();
        var searches = 0;
        Task<IReadOnlyList<TrackMatchSearchCandidate>> Search(ObservationInput _, CancellationToken ct)
        {
            searches++;
            return Task.FromResult<IReadOnlyList<TrackMatchSearchCandidate>>([
                Candidate("found", destination)
            ]);
        }

        Assert.Equal("found", await ResolveCanonicalAsync(db, entry, destination, Search));
        Assert.Equal("found", await ResolveCanonicalAsync(db, entry, destination, Search));
        Assert.Equal(2, searches);
        Assert.Empty(await db.ProviderCatalogItems.ToListAsync());
    }

    [Fact]
    public async Task ResolveAsync_ReusesRequesterOwnedProviderObservationWithoutSearching()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.Users.Add(TestUserFactory.Create(42, "resolver-owner@example.com"));
        await db.SaveChangesAsync();
        var entry = await SeedCanonicalAsync(db);
        var ownedPlaylist = new Playlist { Id = Guid.NewGuid(), UserId = 42, Name = "Imported" };
        var ownedObservation = new TrackObservation {  InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), OwnerUserId = 42, TrackId = entry.TrackId, SourceType = "spotify", ExternalId = "owned-spotify",
            Title = "Song", Artist = "Artist", DurationSeconds = 180, MatchStatus = TrackMatchingStatuses.Matched
         };
        db.PlaylistEntries.Add(new PlaylistEntry { OwnerUserId = ownedPlaylist.UserId,
            Id = Guid.NewGuid(), Playlist = ownedPlaylist, PlaylistId = ownedPlaylist.Id,
            TrackId = entry.TrackId, TrackObservation = ownedObservation,
            TrackObservationId = ownedObservation.Id
        });
        db.ProviderCatalogItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = entry.TrackId!.Value, SourceType = "spotify", ExternalId = "other-users-private-id", FactsJson = "{}" });
        await db.SaveChangesAsync();

        var result = await ResolveCanonicalAsync(db, entry, "spotify",
            (_, _) => throw new InvalidOperationException("Owned observation should avoid search."));

        Assert.Equal("owned-spotify", result);
        Assert.NotEqual("other-users-private-id", result);
    }

    [Theory]
    [InlineData("USABC2400001", "us-abc-24-00001", "one")]
    [InlineData("USABC2400001", "USABC2400002", null)]
    [InlineData(null, null, "one")]
    public async Task ResolveAsync_EquivalentReleasesDoNotCompeteButDistinctRecordingsDo(
        string? firstIsrc, string? secondIsrc, string? expected)
    {
        await using var db = CreateDb();
        var entry = await SeedCanonicalAsync(db);
        var first = Candidate("one", "spotify", firstIsrc);
        var second = Candidate("two", "spotify", secondIsrc);

        var actual = await ResolveCanonicalAsync(db, entry, "spotify",
            (_, _) => Task.FromResult<IReadOnlyList<TrackMatchSearchCandidate>>([first, second]));

        Assert.Equal(expected, actual);
        Assert.Empty(await db.ProviderCatalogItems.ToListAsync());
    }

    [Fact]
    public async Task ResolveAsync_KnownIsrcSelectsRecordingWithoutChangingSourceEvidence()
    {
        await using var db = CreateDb();
        var entry = await SeedCanonicalAsync(db);
        var sourceMetadata = JsonSerializer.Serialize(new TrackObservationMetadata { Isrc = "us-abc-24-00002" });
        entry.TrackObservation!.PrivateInputJson = sourceMetadata;
        await db.SaveChangesAsync();
        var other = Candidate("other-recording", "spotify", "USABC2400001");
        var correct = Candidate("correct-recording", "spotify", "USABC2400002");

        var id = await ResolveCanonicalAsync(db, entry, "spotify", (evidence, _) =>
        {
            Assert.Equal("USABC2400002", TrackIdentityResolver.NormalizeIsrc(TrackObservationParser.ReadMetadata(evidence)?.Isrc));
            Assert.Equal("Song", evidence.Title);
            Assert.Equal(180, evidence.DurationSeconds);
            return Task.FromResult<IReadOnlyList<TrackMatchSearchCandidate>>([other, correct]);
        });

        Assert.Equal("correct-recording", id);
        Assert.Equal(sourceMetadata, (await db.TrackObservations.AsNoTracking().SingleAsync()).PrivateInputJson);
    }

    [Theory]
    [InlineData("verified", "correct-recording")]
    [InlineData("expired", null)]
    [InlineData("ambiguous", null)]
    [InlineData("disagrees-with-owned", null)]
    [InlineData("different-version", null)]
    [InlineData("different-artist", null)]
    [InlineData("withdrawn-during-search", null)]
    public async Task ResolveAsync_BorrowsOnlyUnambiguousCurrentCanonicalIsrc(string evidenceState, string? expected)
    {
        await using var db = CreateDb();
        var entry = await SeedCanonicalAsync(db);
        const string isrc = "USABC2400002";
        const string differentIsrc = "USABC2400001";
        var source = entry.TrackObservation!;
        source.PrivateInputJson = JsonSerializer.Serialize(new TrackObservationMetadata
        {
            OriginalTitle = "Artist - Song",
            Isrc = evidenceState == "disagrees-with-owned" ? differentIsrc : null
        });
        var originalInput = source.PrivateInputJson;
        var now = DateTimeOffset.UtcNow;
        ProviderCatalogItem AddCanonicalEvidence(string externalId, string code, DateTimeOffset expiry)
        {
            var item = new ProviderCatalogItem
            {
                Id = Guid.NewGuid(), SourceType = "musicbrainz", ExternalId = externalId,
                FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts
                    { Title = "Catalog title", Artist = "Catalog artist", Isrc = code }),
                VerificationMethod = CatalogVerificationMethods.MusicBrainz, VisibilityState = CatalogVisibility.Public,
                VerifiedAt = now.AddHours(-2), RevalidateAfter = expiry, Revision = 1
            };
            db.ProviderCatalogItems.Add(CatalogFixture.Associate(item, entry.TrackId,
                RecordingAssociationState.Verified, item.Revision));
            return item;
        }
        var catalog = AddCanonicalEvidence("recording", "us-abc-24-00002",
            evidenceState == "expired" ? now.AddMinutes(-1) : now.AddHours(1));
        if (evidenceState == "ambiguous") AddCanonicalEvidence("other-recording", differentIsrc, now.AddHours(1));
        await db.SaveChangesAsync();

        var searches = 0;
        var result = await ResolveCanonicalAsync(db, entry, "spotify", async (evidence, ct) =>
        {
            searches++;
            Assert.Equal(evidenceState == "expired" ? null : isrc, evidence.Metadata.Isrc);
            Assert.Equal("Song", evidence.Title);
            Assert.Equal("Artist", evidence.Artist);
            Assert.Equal("Artist - Song", evidence.Metadata.OriginalTitle);
            Assert.Equal(180, evidence.DurationSeconds);
            if (evidenceState == "withdrawn-during-search")
            {
                catalog.VisibilityState = CatalogVisibility.Withdrawn;
                await db.SaveChangesAsync(ct);
            }
            if (evidenceState == "different-version")
                return [Candidate("different-version", "spotify", isrc, "Song (Live)")];
            if (evidenceState == "different-artist")
                return [new TrackMatchSearchCandidate
                {
                    CandidateSource = "spotify", ExternalId = "different-artist", Title = "Song", Isrc = isrc,
                    Artist = "Other artist", ArtistCredits = ["Other artist"], DurationSeconds = 180
                }];
            return [Candidate("other-recording", "spotify", differentIsrc), Candidate("correct-recording", "spotify", isrc)];
        });

        Assert.Equal(expected, result);
        Assert.Equal(evidenceState is "ambiguous" or "disagrees-with-owned" ? 0 : 1, searches);
        Assert.Equal(originalInput, (await db.TrackObservations.AsNoTracking().SingleAsync()).PrivateInputJson);
    }

    [Theory]
    [InlineData("Song (Live)", 180)]
    [InlineData("Song (Slowed)", 240)]
    public async Task ResolveAsync_KnownIsrcDoesNotOverrideVersionConflict(string title, int duration)
    {
        await using var db = CreateDb();
        var entry = await SeedCanonicalAsync(db);
        entry.TrackObservation!.PrivateInputJson = JsonSerializer.Serialize(
            new TrackObservationMetadata { Isrc = "USABC2400001" });
        await db.SaveChangesAsync();
        var candidate = Candidate("conflicting", "spotify", "USABC2400001", title, duration);

        Assert.Null(await ResolveCanonicalAsync(db, entry, "spotify",
            (_, _) => Task.FromResult<IReadOnlyList<TrackMatchSearchCandidate>>([candidate])));
        Assert.Empty(await db.ProviderCatalogItems.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveAsync_ExistingCanonicalTrackDoesNotPromoteSearchArtistDataAndReusesScopedDestinationAfterRestart(bool mappingAppearsDuringSearch)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        Guid entryId;
        Guid trackId;
        Guid artistId;
        await using (var db = new ApplicationDbContext(options))
        {
            var entry = await SeedCanonicalAsync(db);
            entryId = entry.Id;
            trackId = entry.TrackId!.Value;
            entry.Track!.Isrc = "us-abc-24-00001";
            await new ArtistReconciliationService(db).ReconcileAsync(entry.Track!,
                [new ArtistCreditMetadata { Name = "Artist" }], "observation", DateTimeOffset.UtcNow, default);
            await db.SaveChangesAsync();
            artistId = (await db.Artists.SingleAsync()).Id;
            var candidate = new TrackMatchSearchCandidate {
                CandidateSource = "spotify", ExternalId = "accepted", Title = "Song", Artist = "Artist", Isrc = "USABC2400001",
                ArtistCredits = ["Artist"], DurationSeconds = 180,
                ArtistIdentities = [new ArtistCreditMetadata { Name = "Artist", Provider = "spotify", ExternalId = "artist-id",
                    ProfileUrl = "https://open.spotify.com/artist/artist-id", ArtworkUrl = "https://images/artist",
                    RawMetadata = "{\"provider\":true}" }] };

            Assert.Equal("accepted", await ResolveCanonicalAsync(db, entry, "spotify",
                async (_, ct) =>
                {
                    if (mappingAppearsDuringSearch)
                    {
                        db.ProviderCatalogItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = trackId, SourceType = "spotify", ExternalId = "accepted", FactsJson = "{}" });
                        await db.SaveChangesAsync(ct);
                    }
                    return [candidate];
                }));
            Assert.Equal(artistId, (await db.Artists.SingleAsync()).Id);
            Assert.Empty(await db.ArtistProviderLinks.ToListAsync());
            Assert.Equal(artistId, (await db.TrackArtistCredits.SingleAsync()).ArtistId);
            Assert.Equal(mappingAppearsDuringSearch ? 1 : 0, await db.ProviderCatalogItems.CountAsync());
            var account = new ConnectedServiceAccount { Id = 7, UserId = 42, Service = "spotify",
                ExternalAccountId = "account", ConnectionState = "connected" };
            var mapping = new ServicePlaylistMapping { Id = Guid.NewGuid(), PlaylistId = entry.PlaylistId,
                UserId = 42, ConnectedServiceAccountId = account.Id, ConnectedServiceAccount = account,
                ExternalAccountId = account.ExternalAccountId, Service = "spotify", ServicePlaylistId = "playlist",
                State = "active", SyncMode = "bidirectional" };
            var savedEntry = await db.PlaylistEntries.AsNoTracking()
                .Include(item => item.Track).ThenInclude(track => track!.ProviderItems)
                .Include(item => item.TrackObservation).SingleAsync(item => item.Id == entryId);
            mapping.MatchingProgressJson = PlaylistMatchingProgress.Serialize(new()
                { [entryId] = PlaylistMatchingProgress.Create(mapping, savedEntry, "accepted") });
            db.ServicePlaylistMappings.Add(mapping);
            await db.SaveChangesAsync();
        }
        await using var restarted = new ApplicationDbContext(options);
        var storedEntry = await restarted.PlaylistEntries.SingleAsync(e => e.Id == entryId);
        Assert.Equal("accepted", await ResolveCanonicalAsync(restarted, storedEntry, "spotify",
            (_, _) => throw new InvalidOperationException("The scoped destination must not search again.")));
        Assert.Single(await restarted.Tracks.Include(track => track.ProviderItems).ToArrayAsync());
        Assert.Equal(mappingAppearsDuringSearch ? 1 : 0, await restarted.ProviderCatalogItems.CountAsync());
        Assert.All(await restarted.ProviderCatalogItems.ToArrayAsync(), source => Assert.Equal(trackId, source.TrackId));
        Assert.Empty(await restarted.ArtistProviderLinks.ToListAsync());
        var credit = await restarted.TrackArtistCredits.SingleAsync();
        Assert.Equal(artistId, credit.ArtistId);
    }

    [Theory]
    [InlineData("empty", true)]
    [InlineData("anonymous", true)]
    [InlineData("stable", true)]
    [InlineData("empty", false)]
    [InlineData("anonymous", false)]
    [InlineData("stable", false)]
    public async Task ResolveAsync_DestinationOnlyChoicePreservesSharedArtistEvidence(
        string credits, bool canonicalHasRecordingId)
    {
        await using var db = CreateDb();
        var entry = await SeedCanonicalAsync(db);
        entry.Track!.Isrc = canonicalHasRecordingId ? "USABC2400002" : null;
        if (credits != "empty")
            await new ArtistReconciliationService(db).ReconcileAsync(entry.Track,
                [new ArtistCreditMetadata { Name = "Artist", Provider = credits == "stable" ? "spotify" : null,
                    ExternalId = credits == "stable" ? "canonical-artist" : null }],
                "observation", DateTimeOffset.UtcNow, default);
        await db.SaveChangesAsync();
        var before = await ArtistEvidenceSnapshot.ReadAsync(db);
        var candidate = new TrackMatchSearchCandidate {
            CandidateSource = "spotify", ExternalId = "destination-B", Title = "Song", Artist = "Artist",
            ArtistCredits = ["Artist"], DurationSeconds = 180, Isrc = "USABC2400001",
            ArtistIdentities = [new ArtistCreditMetadata { Name = "Artist", Provider = "spotify",
                ExternalId = "different-artist", ArtworkUrl = "https://images/other-artist" }] };

        Assert.Equal("destination-B", await ResolveCanonicalAsync(db, entry, "spotify",
            (_, _) => Task.FromResult<IReadOnlyList<TrackMatchSearchCandidate>>([candidate])));

        Assert.Equal(before, await ArtistEvidenceSnapshot.ReadAsync(db));
    }

    [Fact]
    public async Task ResolveAsync_MappingInsertedDuringSearchDoesNotCorroborateItsOwnArtistEvidence()
    {
        await using var db = CreateDb();
        var entry = await SeedCanonicalAsync(db);
        var before = await ArtistEvidenceSnapshot.ReadAsync(db);
        var candidate = new TrackMatchSearchCandidate {
            CandidateSource = "spotify", ExternalId = "destination-B", Title = "Song", Artist = "Artist",
            ArtistCredits = ["Artist"], DurationSeconds = 180,
            ArtistIdentities = [new ArtistCreditMetadata { Name = "Artist", Provider = "spotify", ExternalId = "artist-B" }] };

        Assert.Equal("destination-B", await ResolveCanonicalAsync(db, entry, "spotify", async (_, ct) =>
        {
            db.ProviderCatalogItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = entry.TrackId!.Value, SourceType = "spotify", ExternalId = candidate.ExternalId, FactsJson = "{}" });
            await db.SaveChangesAsync(ct);
            return [candidate];
        }));

        Assert.Equal(before, await ArtistEvidenceSnapshot.ReadAsync(db));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveAsync_UnresolvedSourceDoesNotPromoteSearchArtistOrReuseUnknownAssociation(bool established)
    {
        await using var db = CreateDb();
        var entry = await SeedUnresolvedAsync(db);
        var track = new Track {  Id = Guid.NewGuid()  };
        if (established)
        {
            db.Tracks.Add(track);
            db.ProviderCatalogItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = track.Id, SourceType = "spotify", ExternalId = "accepted", FactsJson = "{}" });
            await db.SaveChangesAsync();
        }
        var candidate = new TrackMatchSearchCandidate {
            CandidateSource = "spotify", ExternalId = "accepted", Title = "Song", Artist = "Artist",
            ArtistCredits = ["Artist"], DurationSeconds = 180,
            ArtistIdentities = [new ArtistCreditMetadata { Name = "Artist", Provider = "spotify", ExternalId = "artist-id" }] };
        var reconciler = new PlaylistCanonicalReconciliationService(db);

        Assert.Equal("accepted", await PlaylistDestinationIdentityResolver.ResolveAsync(db, new TrackMatchingOptions(),
            async (observationId, _, ct) =>
            {
                var selectedTrack = new Track {  Id = Guid.NewGuid()  };
                db.Tracks.Add(selectedTrack);
                (await db.TrackObservations.SingleAsync(x => x.Id == observationId, ct)).TrackId = selectedTrack.Id;
                await db.SaveChangesAsync(ct);
                return selectedTrack.Id;
            },
            (observation, id, ct) => reconciler.ReconcileObservationAsync(observation, id, ct),
            new PlatformAccountContext(42, 7), "spotify", entry,
            (_, _) => Task.FromResult<IReadOnlyList<TrackMatchSearchCandidate>>([candidate]), default));

        Assert.Empty(await db.ArtistProviderLinks.ToListAsync());
        Assert.Empty(await db.TrackArtistCredits.ToListAsync());
        if (established)
            Assert.Equal(RecordingAssociationState.Unknown, (await db.ProviderCatalogItems.SingleAsync()).AssociationState);
    }

    [Theory]
    [InlineData("empty", false, "mapping")]
    [InlineData("empty", true, "mapping")]
    [InlineData("anonymous", false, "mapping")]
    [InlineData("anonymous", true, "mapping")]
    [InlineData("stable", false, "mapping")]
    [InlineData("stable", true, "mapping")]
    [InlineData("anonymous", false, "isrc")]
    [InlineData("anonymous", false, "musicbrainz")]
    public async Task ResolveAsync_LocalTrackedFallbackDoesNotUseRecordingEvidenceAddedDuringSearch(
        string credits, bool separateContext, string lateEvidence)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        Guid entryId;
        Guid trackId;
        await using (var setup = new ApplicationDbContext(options))
        {
            var entry = await SeedUnresolvedAsync(setup);
            entryId = entry.Id;
            var track = new Track {  Id = Guid.NewGuid() };
            trackId = track.Id;
            setup.Tracks.Add(track);
            var youtubeCatalog = new ProviderCatalogItem
            {
                Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "video1",
                FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts
                    { Title = "Song", Artist = "Artist", DurationSeconds = 180 }),
                VerificationMethod = CatalogVerificationMethods.YouTubePublicVideo, VerifiedAt = DateTimeOffset.UtcNow,
                RevalidateAfter = DateTimeOffset.UtcNow.AddHours(1), VisibilityState = CatalogVisibility.Public,
                Revision = 1
            };
            setup.ProviderCatalogItems.Add(youtubeCatalog);
            setup.ProviderCatalogItems.Add(CatalogFixture.Associate(youtubeCatalog, trackId, RecordingAssociationState.Verified, youtubeCatalog.Revision));
            if (credits != "empty")
                await new ArtistReconciliationService(setup).ReconcileAsync(track,
                    [new ArtistCreditMetadata { Name = "Artist", Provider = credits == "stable" ? "spotify" : null,
                        ExternalId = credits == "stable" ? "canonical-artist" : null,
                        Role = TrackArtistRole.Featured, JoinPhrase = " feat. ",
                        ArtworkUrl = "https://images/canonical-artist" }],
                    "observation", DateTimeOffset.UtcNow, default);
            setup.ArtistReconciliationConflicts.Add(new ArtistReconciliationConflict {
                Id = Guid.NewGuid(), TrackId = trackId, EvidenceKey = "retained-conflict",
                IdentityConflictJson = "{\"retained\":true}", Reason = "Retained import conflict", CreatedAt = DateTimeOffset.UtcNow });
            await setup.SaveChangesAsync();
        }

        await using var db = new ApplicationDbContext(options);
        var storedEntry = await db.PlaylistEntries.SingleAsync(e => e.Id == entryId);
        Assert.Null(storedEntry.TrackId);
        Assert.Empty(db.Tracks.Local);
        var candidate = new TrackMatchSearchCandidate {
            CandidateSource = "spotify", ExternalId = "destination-B", Title = "Song", Artist = "Artist",
            ArtistCredits = ["Artist"], DurationSeconds = 180,
            Isrc = lateEvidence == "isrc" ? "USABC2400001" : null,
            MbidRecording = lateEvidence == "musicbrainz" ? "recording-b" : null,
            ArtistIdentities = [new ArtistCreditMetadata { Name = "Artist", Provider = "spotify", ExternalId = "artist-B",
                ArtworkUrl = "https://images/artist-B", RawMetadata = "{\"destination\":true}" }] };
        var before = await ArtistEvidenceSnapshot.ReadAsync(db);
        var reconciler = new PlaylistCanonicalReconciliationService(db);
        var searches = 0;

        var result = await PlaylistDestinationIdentityResolver.ResolveAsync(db, new TrackMatchingOptions(),
            (_, _, _) => throw new InvalidOperationException("Must reuse the locally resolved Track."),
            (observation, id, ct) => reconciler.ReconcileObservationAsync(observation, id, ct),
            new PlatformAccountContext(42, 7), "spotify", storedEntry,
            async (_, ct) =>
            {
                searches++;
                var trackedTrack = Assert.Single(db.Tracks.Local);
                Assert.Equal(trackId, trackedTrack.Id);
                Assert.Equal(EntityState.Unchanged, db.Entry(trackedTrack).State);
                Assert.Null(trackedTrack.Isrc);
                Assert.Null(trackedTrack.MbidRecording);
                Assert.DoesNotContain(trackedTrack.ProviderItems, s => s.SourceType == "spotify");
                if (separateContext)
                {
                    await using var writer = new ApplicationDbContext(options);
                    writer.ProviderCatalogItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = trackId, SourceType = "spotify", ExternalId = candidate.ExternalId, FactsJson = "{}" });
                    await writer.SaveChangesAsync(ct);
                    // Fixup happens later, when the production post-search lookup reads it.
                    Assert.DoesNotContain(trackedTrack.ProviderItems, s => s.SourceType == "spotify");
                }
                else
                {
                    if (lateEvidence == "mapping")
                        db.ProviderCatalogItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = trackId, SourceType = "spotify", ExternalId = candidate.ExternalId, FactsJson = "{}" });
                    else if (lateEvidence == "isrc") trackedTrack.Isrc = candidate.Isrc;
                    else trackedTrack.MbidRecording = candidate.MbidRecording;
                    await db.SaveChangesAsync(ct);
                }
                // Include deliberate scalar changes in the baseline, but no artist mutation.
                if (lateEvidence == "mapping")
                    Assert.Equal(before, await ArtistEvidenceSnapshot.ReadAsync(db));
                before = await ArtistEvidenceSnapshot.ReadAsync(db);
                return [candidate];
            }, default);

        Assert.Equal("destination-B", result);
        Assert.Equal(1, searches);
        Assert.Equal(trackId, (await db.PlaylistEntries.AsNoTracking().SingleAsync(e => e.Id == entryId)).TrackId);
        Assert.Equal(lateEvidence == "mapping", Assert.Single(db.Tracks.Local).ProviderItems.Any(
            s => s.SourceType == "spotify" && s.ExternalId == candidate.ExternalId));
        Assert.Equal("artist-B", Assert.Single(candidate.ArtistIdentities).ExternalId);
        Assert.Equal(before, await ArtistEvidenceSnapshot.ReadAsync(db));
    }

    private static TrackMatchSearchCandidate Candidate(string id, string service,
        string? isrc = null, string title = "Song", int duration = 180) => new()
    {
        CandidateSource = service, ExternalId = id, Title = title, Artist = "Artist",
        ArtistCredits = ["Artist"], DurationSeconds = duration, Isrc = isrc
    };

    private static Task<string?> ResolveCanonicalAsync(ApplicationDbContext db, PlaylistEntry entry, string service,
        Func<ObservationInput, CancellationToken, Task<IReadOnlyList<TrackMatchSearchCandidate>>> search) =>
        PlaylistDestinationIdentityResolver.ResolveAsync(db, new TrackMatchingOptions(),
            (_, _, _) => throw new InvalidOperationException("Already canonical."),
            (_, _, _) => throw new InvalidOperationException("Already canonical."),
            new PlatformAccountContext(42, 7), service, entry, search, CancellationToken.None);

    private static async Task<PlaylistEntry> SeedCanonicalAsync(ApplicationDbContext db)
    {
        var entry = await SeedUnresolvedAsync(db);
        entry.Track = new Track {  Id = Guid.NewGuid() };
        db.Tracks.Add(entry.Track);
        entry.TrackId = entry.Track.Id;
        entry.TrackObservation!.TrackId = entry.Track.Id;
        await db.SaveChangesAsync();
        return entry;
    }

    private static ApplicationDbContext CreateDb() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<PlaylistEntry> SeedUnresolvedAsync(ApplicationDbContext db)
    {
        if (!await db.Users.AnyAsync(user => user.Id == 42))
        {
            db.Users.Add(TestUserFactory.Create(42, "destination-owner@example.test"));
            await db.SaveChangesAsync();
        }
        var playlist = new Playlist { Id = Guid.NewGuid(), UserId = 42, Name = "Road songs" };
        var observation = new TrackObservation {  InputKind = ObservationInputKind.Private,
            OwnerUserId = 42,
            Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "video1",
            Title = "Song", Artist = "Artist", DurationSeconds = 180,
            MatchStatus = TrackMatchingStatuses.Pending
         };
        var entry = new PlaylistEntry { OwnerUserId = playlist.UserId,
            Id = Guid.NewGuid(), PlaylistId = playlist.Id, Playlist = playlist,
            TrackObservationId = observation.Id, TrackObservation = observation
        };
        db.PlaylistEntries.Add(entry);
        await db.SaveChangesAsync();
        return entry;
    }
}
