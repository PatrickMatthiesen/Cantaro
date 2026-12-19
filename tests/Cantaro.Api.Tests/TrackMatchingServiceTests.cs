using System.Text.Json;
using System.Globalization;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public class TrackMatchingServiceTests
{
    [Fact]
    public async Task CreateTrackFromMatchAsync_UsesCandidateTextWithoutPromotingUnverifiedFacts()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var rawMetadata = JsonSerializer.Serialize(new TrackObservationMetadata
        {
            OriginalTitle = "Everything Goes On - Porter Robinson (Official Music Video) | Star Guardian 2022",
            OriginalArtist = "Riot Games"
        });
        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "everything-goes-on-video",
            Title = "Porter Robinson | Star Guardian 2022",
            Artist = "Everything Goes On",
            DurationSeconds = 230,
            PrivateInputJson = rawMetadata,
            MatchStatus = TrackMatchingStatuses.Pending
        };
        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();

        var candidate = new TrackMatchSearchCandidate
        {
            CandidateSource = "spotify",
            ExternalId = "spotify-everything-goes-on",
            Title = "Everything Goes On",
            Artist = "Porter Robinson",
            ArtistCredits = ["Porter Robinson"],
            Isrc = "USUG12204601",
            DurationSeconds = 221
        };
        var service = new TrackMatchingService(dbContext, [], NullLogger<TrackMatchingService>.Instance);

        var result = await service.CreateTrackFromMatchAsync(observation.Id, candidate, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        Assert.Equal("Automatically created canonical track from matched catalog result.", result.ResolutionNotes);
        Assert.Equal(rawMetadata, result.PrivateInputJson);
        var storedCandidate = await dbContext.TrackResolutionCandidates.SingleAsync();
        Assert.Equal(storedCandidate.Id, result.AcceptedCandidateId);
        Assert.True(storedCandidate.IsAccepted);
        Assert.False(ObservationInput.HasReviewedResult(result));
        Assert.True(await new ProviderRecordingAssociations(dbContext)
            .CanReuseObservationResultAsync(result, result.OwnerUserId, CancellationToken.None));
        var track = await dbContext.Tracks.SingleAsync();
        Assert.Equal(track.Id, result.TrackId);
        Assert.Null(track.Isrc);
        Assert.Equal("Porter Robinson | Star Guardian 2022", result.Title);
        Assert.Equal("Everything Goes On", result.Artist);
        Assert.Equal(rawMetadata, result.PrivateInputJson);
        Assert.Empty(track.ArtistCredits);
        var sources = await dbContext.ProviderCatalogItems.ToListAsync();
        Assert.Empty(sources);
    }

    [Fact]
    public async Task CreateTrackFromMatchAsync_ReusesOwnedObservationWithoutCreatingGlobalMappings()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        await using (var setup = new ApplicationDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
        if (!await setup.Users.AnyAsync(user => user.Id == 900001)) { setup.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await setup.SaveChangesAsync(); }
            setup.TrackObservations.AddRange(
                new TrackObservation
                {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
                    Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "first-video",
                    Title = "Catalog song", Artist = "Artist", MatchStatus = TrackMatchingStatuses.Pending
                },
                new TrackObservation
                {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
                    Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "second-video",
                    Title = "Catalog song", Artist = "Artist", MatchStatus = TrackMatchingStatuses.Pending
                });
            await setup.SaveChangesAsync();
        }

        var candidate = new TrackMatchSearchCandidate
        {
            CandidateSource = "spotify", ExternalId = "catalog-song-id",
            Title = "Catalog song", Artist = "Artist", ArtistCredits = ["Artist"],
            MbidRecording = "recording-id", Isrc = "USABC1234567", DurationSeconds = 200
        };
        Guid firstTrackId;
        Guid firstObservationId;
        await using (var firstRun = new ApplicationDbContext(options))
        {
            var firstObservation = await firstRun.TrackObservations.SingleAsync(item => item.ExternalId == "first-video");
            firstObservationId = firstObservation.Id;
            var service = new TrackMatchingService(firstRun, [], NullLogger<TrackMatchingService>.Instance);
            var accepted = await service.CreateTrackFromMatchAsync(firstObservationId, candidate, CancellationToken.None);
            firstTrackId = accepted.TrackId!.Value;
            Assert.Empty(await firstRun.ProviderCatalogItems.ToListAsync());
        }

        await using (var restarted = new ApplicationDbContext(options))
        {
            var secondObservation = await restarted.TrackObservations.SingleAsync(item => item.ExternalId == "second-video");
            var service = new TrackMatchingService(restarted, [], NullLogger<TrackMatchingService>.Instance);
            var accepted = await service.CreateTrackFromMatchAsync(secondObservation.Id, candidate, CancellationToken.None);
            Assert.Equal(firstTrackId, accepted.TrackId);
            Assert.Equal(1, await restarted.Tracks.CountAsync());
            Assert.Empty(await restarted.ProviderCatalogItems.ToListAsync());

            var acceptedAgain = await service.CreateTrackFromMatchAsync(secondObservation.Id, candidate, CancellationToken.None);
            Assert.Equal(firstTrackId, acceptedAgain.TrackId);
            Assert.Equal(1, await restarted.Tracks.CountAsync());
            Assert.Empty(await restarted.ProviderCatalogItems.ToListAsync());
        }
    }

    [Fact]
    public async Task CreateTrackFromMatchAsync_DoesNotDuplicateMappingWhenObservationIsCatalogSource()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }
        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(), SourceType = "spotify", ExternalId = "same-song",
            Title = "Same song", Artist = "Artist", MatchStatus = TrackMatchingStatuses.Pending
        };
        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();
        var candidate = new TrackMatchSearchCandidate
        {
            CandidateSource = "spotify", ExternalId = "same-song",
            Title = "Same song", Artist = "Artist", ArtistCredits = ["Artist"]
        };

        var result = await new TrackMatchingService(dbContext, [], NullLogger<TrackMatchingService>.Instance)
            .CreateTrackFromMatchAsync(observation.Id, candidate, CancellationToken.None);

        Assert.Empty(await dbContext.ProviderCatalogItems.ToListAsync());
    }

    [Fact]
    public async Task CreateTrackFromMatchAsync_AlreadyResolvedObservationPersistsNewCatalogIdentity()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        Guid trackId;
        Guid observationId;
        await using (var setup = new ApplicationDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
        if (!await setup.Users.AnyAsync(user => user.Id == 900001)) { setup.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await setup.SaveChangesAsync(); }
            trackId = Guid.NewGuid();
            observationId = Guid.NewGuid();
            setup.Tracks.Add(new Track { Id = trackId });
            setup.TrackObservations.Add(new TrackObservation
            {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
                Id = observationId, SourceType = "youtube", ExternalId = "resolved-video",
                Title = "Resolved song", Artist = "Artist", TrackId = trackId,
                MatchStatus = TrackMatchingStatuses.Matched
            });
            await setup.SaveChangesAsync();
        }

        var candidate = new TrackMatchSearchCandidate
        {
            CandidateSource = "spotify", ExternalId = "new-catalog-id",
            Title = "Resolved song", Artist = "Artist", ArtistCredits = ["Artist"],
            MbidRecording = "new-recording-id"
        };
        await using (var dbContext = new ApplicationDbContext(options))
        {
            var service = new TrackMatchingService(dbContext, [], NullLogger<TrackMatchingService>.Instance);
            var result = await service.CreateTrackFromMatchAsync(observationId, candidate, CancellationToken.None);
            Assert.Equal(trackId, result.TrackId);
            Assert.Empty(await dbContext.ProviderCatalogItems.ToListAsync());
            await service.CreateTrackFromMatchAsync(observationId, candidate, CancellationToken.None);
            Assert.Empty(await dbContext.ProviderCatalogItems.ToListAsync());
        }
        await using (var restarted = new ApplicationDbContext(options))
        {
            Assert.Equal(1, await restarted.Tracks.CountAsync());
            Assert.Empty(await restarted.ProviderCatalogItems.ToListAsync());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateTrackFromMatchAsync_AlreadyResolvedObservationRejectsConflictingVerifiedAssociation(
        bool conflictIsCandidate)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }
        var trackId = Guid.NewGuid();
        var conflictingTrackId = Guid.NewGuid();
        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "resolved-video",
            Title = "Resolved song", Artist = "Artist", TrackId = trackId,
            MatchStatus = TrackMatchingStatuses.Matched
        };
        dbContext.Tracks.AddRange(new Track { Id = trackId }, new Track { Id = conflictingTrackId });
        dbContext.TrackObservations.Add(observation);
        var sourceType = conflictIsCandidate ? "spotify" : "youtube";
        var externalId = conflictIsCandidate ? "conflicting-catalog-id" : observation.ExternalId;
        var now = DateTimeOffset.UtcNow;
        var item = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = sourceType, ExternalId = externalId,
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts { Title = "Resolved song", Artist = "Artist" }),
            VerificationMethod = sourceType == "spotify" ? "spotify_application_catalog" : "youtube_public_video_response",
            VerifiedAt = now.AddMinutes(-1), RevalidateAfter = now.AddHours(1),
            VisibilityState = CatalogVisibility.Public, Revision = 1
        };
        dbContext.ProviderCatalogItems.Add(item);
        dbContext.ProviderCatalogItems.Add(TrackMatchFixtures.Associate(item, conflictingTrackId, RecordingAssociationState.Verified));
        await dbContext.SaveChangesAsync();
        var candidate = new TrackMatchSearchCandidate
        {
            CandidateSource = "spotify", ExternalId = "conflicting-catalog-id",
            Title = "Resolved song", Artist = "Artist", ArtistCredits = ["Artist"]
        };

        var service = new TrackMatchingService(dbContext, [], NullLogger<TrackMatchingService>.Instance);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateTrackFromMatchAsync(observation.Id, candidate, CancellationToken.None));

        Assert.Equal(trackId, observation.TrackId);
        Assert.Equal(conflictingTrackId, (await dbContext.ProviderCatalogItems.SingleAsync()).TrackId);
        Assert.Equal(2, await dbContext.Tracks.CountAsync());
    }

    [Fact]
    public async Task AcceptCandidateAsync_RemovesDuplicatePlaylistEntryWhenTrackAlreadyExists()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var now = DateTimeOffset.UtcNow;
        var user = TestUserFactory.Create(1001, "matching-duplicate@example.com");
        var playlist = new Playlist
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Name = "Jon Bellion",
            CreatedAt = now,
            UpdatedAt = now
        };
        var track = new Track
        {
            Id = Guid.NewGuid(),
            MbidRecording = "why-recording",

            CreatedAt = now,
            UpdatedAt = now
        };
        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = user.Id,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "why-video",
            Title = "WHY",
            Artist = "Jon Bellion",
            DurationSeconds = 178,
            MatchStatus = TrackMatchingStatuses.Ambiguous,
            CreatedAt = now,
            UpdatedAt = now
        };
        var candidate = new TrackResolutionCandidate
        {
            Id = Guid.NewGuid(),
            TrackObservationId = observation.Id,
            CandidateSource = "musicbrainz",
            ExternalId = "why-recording",
            Title = "WHY",
            Artist = "Jon Bellion, Luke Combs",
            MbidRecording = "why-recording",
            DurationSeconds = 177,
            Score = 0.97m,
            CreatedAt = now
        };
        var catalogItem = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(),
            SourceType = "musicbrainz",
            ExternalId = "why-recording",
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts
            {
                Title = "WHY",
                Artist = "Jon Bellion, Luke Combs",
                DurationSeconds = 177,
                MusicBrainzRecordingId = "why-recording"
            }),
            VerificationMethod = CatalogVerificationMethods.MusicBrainz,
            VerifiedAt = now,
            RevalidateAfter = now.AddDays(30),
            VisibilityState = CatalogVisibility.Public,
            Revision = 1
        };
        var publicMapping = TrackMatchFixtures.Associate(catalogItem, track.Id, RecordingAssociationState.Verified);
        var existingEntry = new PlaylistEntry
        { OwnerUserId = user.Id,
            Id = Guid.NewGuid(),
            PlaylistId = playlist.Id,
            TrackId = track.Id,
            Position = 0,
            AddedAt = now
        };
        var duplicateObservationEntry = new PlaylistEntry
        { OwnerUserId = user.Id,
            Id = Guid.NewGuid(),
            PlaylistId = playlist.Id,
            TrackObservationId = observation.Id,
            Position = 1,
            AddedAt = now
        };

        dbContext.AddRange(
            user,
            playlist,
            track,
            catalogItem,
            publicMapping,
            observation,
            candidate,
            existingEntry,
            duplicateObservationEntry);
        await dbContext.SaveChangesAsync();

        var service = new TrackMatchingService(
            dbContext,
            [],
            NullLogger<TrackMatchingService>.Instance);

        var result = await service.AcceptCandidateAsync(
            observation.Id,
            candidate.Id,
            CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        Assert.Equal(track.Id, result.TrackId);
        var storedEntry = Assert.Single(await dbContext.PlaylistEntries.ToListAsync());
        Assert.Equal(existingEntry.Id, storedEntry.Id);
        Assert.Equal(track.Id, storedEntry.TrackId);
    }

    [Fact]
    public async Task ProcessObservationAsync_ReusesUniqueTrustedSpotifyTrackBeforeMetadataSearch()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var now = DateTimeOffset.UtcNow;
        var trackId = Guid.NewGuid();
        var spotifyObservation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900002,
            Id = Guid.NewGuid(),
            SourceType = "spotify",
            ExternalId = "spotify-maybe-idk",
            Title = "Maybe IDK",
            Artist = "Jon Bellion",


            DurationSeconds = 233,
            MatchStatus = TrackMatchingStatuses.Matched,
            TrackId = trackId,
            CreatedAt = now,
            UpdatedAt = now
        };
        var youtubeObservation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "youtube-maybe-idk",
            Title = "Maybe IDK",
            Artist = "Jon Bellion",


            ThumbnailUrl = "https://i.ytimg.com/vi/youtube-maybe-idk/mqdefault.jpg",
            DurationSeconds = 234,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };
        var track = new Track
        {
            Id = trackId,

            CreatedAt = now,
            UpdatedAt = now
        };
        var song = new Song
        {
            Id = Guid.NewGuid(),
            CreatedAt = now,
            UpdatedAt = now
        };
        var membership = new SongTrack
        {
            SongId = song.Id,
            Song = song,
            TrackId = track.Id,
            Track = track
        };
        dbContext.Users.Add(TestUserFactory.Create(900002, "other-listener@example.test"));
        var catalogItem = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = "spotify", ExternalId = spotifyObservation.ExternalId,
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts
            {
                Title = "Maybe IDK", Artist = "Jon Bellion", DurationSeconds = 233
            }),
            VerificationMethod = "spotify_application_catalog", VerifiedAt = now.AddMinutes(-1),
            RevalidateAfter = now.AddHours(1), VisibilityState = CatalogVisibility.Public, Revision = 1
        };
        var spotifySource = TrackMatchFixtures.Associate(catalogItem, trackId, RecordingAssociationState.Verified);

        dbContext.AddRange(
            song,
            track,
            membership,
            catalogItem,
            spotifySource,
            spotifyObservation,
            youtubeObservation);
        await dbContext.SaveChangesAsync();

        var provider = new FakeTrackMetadataSearchProvider();
        var service = new TrackMatchingService(
            dbContext,
            [provider],
            NullLogger<TrackMatchingService>.Instance);

        var result = await service.ProcessObservationAsync(youtubeObservation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        Assert.Equal(trackId, result.TrackId);
        Assert.Contains("current verified public", result.ResolutionNotes, StringComparison.Ordinal);
        Assert.Equal(0, provider.SearchCount);
        var canonicalMetadata = ProviderCatalogPolicy.SharedFacts(track, DateTimeOffset.UtcNow);
        Assert.Null(canonicalMetadata?.ThumbnailUrl);
        Assert.Equal(1, await dbContext.Tracks.CountAsync());
        Assert.Equal(1, await dbContext.Songs.CountAsync());
        Assert.Equal(1, await dbContext.SongTracks.CountAsync());
        Assert.Equal(
            ["spotify"],
            await dbContext.ProviderCatalogItems
                .Where(source => source.TrackId == trackId)
                .OrderBy(source => source.SourceType)
                .Select(source => source.SourceType)
                .ToArrayAsync());
    }

    [Fact]
    public async Task ProcessObservationAsync_PersistsNewCandidatesAsInserts()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "video-1",
            Title = "Lil Nas X - STAR WALKIN' (League of Legends Worlds Anthem)",
            Artist = "League of Legends",
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();

        var provider = new FakeTrackMetadataSearchProvider(
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "candidate-1",
                Title = "STAR WALKIN' (League of Legends Worlds Anthem)",
                Artist = "Lil Nas X",
                ArtistMusicBrainzId = "151eeb9d-4e8c-4823-b2a0-4a9c9c0e2f2f",
                ArtistSortName = "Lil Nas X",
                MbidRecording = "candidate-1",
                Isrc = "USSM12208809",
                DurationSeconds = 211,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            },
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "candidate-2",
                Title = "STAR WALKIN' (League of Legends Worlds Anthem)",
                Artist = "Lil Nas X",
                MbidRecording = "candidate-2",
                Isrc = "USSM12208810",
                DurationSeconds = 210,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            });

        var service = new TrackMatchingService(
            dbContext,
            [provider],
            NullLogger<TrackMatchingService>.Instance);

        var result = await service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Ambiguous, result.MatchStatus);
        Assert.Single(await dbContext.TrackResolutionCandidates.ToListAsync());
    }

    [Fact]
    public async Task ProcessObservationAsync_AutoMatchUsesPersistedCandidate()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "video-2",
            Title = "STAR WALKIN' (League of Legends Worlds Anthem)",
            Artist = "Lil Nas X",
            DurationSeconds = 211,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();

        var provider = new FakeTrackMetadataSearchProvider(
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "candidate-1",
                Title = "STAR WALKIN' (League of Legends Worlds Anthem)",
                Artist = "Lil Nas X",
                ArtistMusicBrainzId = "151eeb9d-4e8c-4823-b2a0-4a9c9c0e2f2f",
                ArtistSortName = "Lil Nas X",
                MbidRecording = "candidate-1",
                Isrc = "USSM12208809",
                DurationSeconds = 211,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            });

        var service = new TrackMatchingService(
            dbContext,
            [provider],
            NullLogger<TrackMatchingService>.Instance);

        var result = await service.ProcessObservationAsync(observation.Id, CancellationToken.None);
        var acceptedCandidateId = result.AcceptedCandidateId;
        await service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var acceptedCandidate = await dbContext.TrackResolutionCandidates.SingleAsync();

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        Assert.Equal(acceptedCandidate.Id, acceptedCandidateId);
        Assert.True(acceptedCandidate.IsAccepted);
        Assert.NotNull(result.TrackId);
        Assert.Empty(await dbContext.TrackArtistCredits.ToListAsync());
        Assert.Empty(await dbContext.Artists.ToListAsync());
        Assert.Single(await dbContext.Songs.ToListAsync());
        var membership = await dbContext.SongTracks.SingleAsync();
        Assert.Equal(result.TrackId, membership.TrackId);
    }

    [Fact]
    public async Task ProcessObservationAsync_UsesVerifiedMappingWithoutPromotingObservationArtist()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var now = DateTimeOffset.UtcNow;
        var track = new Track
        {
            Id = Guid.NewGuid(),

            CreatedAt = now,
            UpdatedAt = now
        };
        var catalogItem = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "existing-video",
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts { Title = "Existing song", Artist = "Canonical Artist" }),
            VerificationMethod = "youtube_public_video_response", VerifiedAt = now.AddMinutes(-1),
            RevalidateAfter = now.AddHours(1), VisibilityState = CatalogVisibility.Public, Revision = 1
        };
        track.ProviderItems.Add(TrackMatchFixtures.Associate(catalogItem, track.Id, RecordingAssociationState.Verified));
        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "existing-video",
            Title = "Existing song",
            Artist = "Upload Channel",
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };
        dbContext.AddRange(catalogItem, track, observation);
        await dbContext.SaveChangesAsync();
        dbContext.ChangeTracker.Clear();

        var service = new TrackMatchingService(
            dbContext, [], NullLogger<TrackMatchingService>.Instance);
        await service.ProcessObservationAsync(observation.Id, CancellationToken.None);
        await service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Empty(await dbContext.TrackArtistCredits.ToListAsync());
        Assert.Empty(await dbContext.Artists.ToListAsync());
    }

    [Fact]
    public async Task ProcessObservationAsync_DuplicateClusterAutoMatches()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "video-escape",
            Title = "Kx5 - Escape (feat. Hayla)",
            Artist = "Kx5",
            DurationSeconds = 210,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();

        var provider = new FakeTrackMetadataSearchProvider(
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "mb-escape-1",
                Title = "Escape",
                Artist = "Kx5, Hayla",
                ArtistCredits = ["Kx5", "Hayla"],
                MbidRecording = "mb-escape-1",
                DurationSeconds = 210,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            },
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "mb-escape-2",
                Title = "Escape",
                Artist = "Kx5, Hayla",
                ArtistCredits = ["Hayla", "Kx5"],
                MbidRecording = "mb-escape-2",
                DurationSeconds = 215,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            },
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "mb-escape-3",
                Title = "Escape",
                Artist = "Kx5",
                MbidRecording = "mb-escape-3",
                DurationSeconds = 240,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            });

        var service = new TrackMatchingService(
            dbContext,
            [provider],
            NullLogger<TrackMatchingService>.Instance);

        var result = await service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        Assert.NotNull(result.AcceptedCandidateId);
        Assert.NotNull(result.TrackId);
        Assert.Equal(2, await dbContext.TrackResolutionCandidates.CountAsync());
    }

    [Fact]
    public async Task ProcessObservationAsync_GoodThingsFallApartPrefersExactRecordingOverVsSadSongsVariants()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "J9Zjgb03FMQ",
            Title = "Good Things Fall Apart",
            Artist = "ILLENIUM, Jon Bellion",
            DurationSeconds = 218,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();

        var provider = new FakeTrackMetadataSearchProvider(
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "wrong-1",
                Title = "Good Things Fall Apart vs. Sad Songs",
                Artist = "Illenium, Jon Bellion, Said the Sky, Annika Wells",
                MbidRecording = "4e72975f-2f1c-43c7-a72d-4c6711a6bb40",
                DurationSeconds = 366,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            },
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "wrong-2",
                Title = "Good Things Fall Apart vs. Sad Songs (mixed)",
                Artist = "ILLENIUM, Jon Bellion, Said the Sky, Annika Wells",
                MbidRecording = "b5fec021-7b4f-4fd1-8e78-cda370672d13",
                DurationSeconds = 358,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            },
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "right-1",
                Title = "Good Things Fall Apart",
                Artist = "ILLENIUM & Jon Bellion",
                MbidRecording = "f1fae705-115e-4515-a241-fef12775ac2e",
                Isrc = "USUG11901088",
                DurationSeconds = 220,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            },
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "wrong-3",
                Title = "Good Things Fall Apart",
                Artist = "Chance Milic",
                MbidRecording = "8d61c9b4-ae1a-4376-ad1d-6026a6cb2cbf",
                DurationSeconds = 225,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            });

        var service = new TrackMatchingService(
            dbContext,
            [provider],
            NullLogger<TrackMatchingService>.Instance);

        var result = await service.ProcessObservationAsync(observation.Id, CancellationToken.None);
        var acceptedCandidate = await dbContext.TrackResolutionCandidates.SingleAsync(candidate => candidate.IsAccepted);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        Assert.Equal("f1fae705-115e-4515-a241-fef12775ac2e", acceptedCandidate.MbidRecording);
        Assert.Equal(acceptedCandidate.Id, result.AcceptedCandidateId);
    }

    [Fact]
    public async Task ProcessObservationAsync_ExactPlainCandidateBeatsDirtyVariant()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "crop-circles-148",
            Title = "Crop Circles",
            Artist = "Jon Bellion",
            DurationSeconds = 148,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();

        var provider = new FakeTrackMetadataSearchProvider(
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "crop-circles-plain",
                Title = "Crop Circles",
                Artist = "Jon Bellion",
                MbidRecording = "crop-circles-plain",
                DurationSeconds = 148,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            },
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "crop-circles-dirty",
                Title = "Crop Circles (Dirty)",
                Artist = "Jon Bellion",
                MbidRecording = "crop-circles-dirty",
                DurationSeconds = 148,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            });

        var service = new TrackMatchingService(
            dbContext,
            [provider],
            NullLogger<TrackMatchingService>.Instance);

        var result = await service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var acceptedCandidate = await dbContext.TrackResolutionCandidates.SingleAsync(candidate => candidate.IsAccepted);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        Assert.Equal("Crop Circles", acceptedCandidate.Title);
        Assert.Equal(acceptedCandidate.Id, result.AcceptedCandidateId);
    }

    [Fact]
    public async Task ProcessObservationAsync_DifferentIsrcsRemainAmbiguousDespiteCloserDuration()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "video-boundary",
            Title = "STAR WALKIN' (League of Legends Worlds Anthem)",
            Artist = "Lil Nas X",
            DurationSeconds = 211,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();

        var provider = new FakeTrackMetadataSearchProvider(
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "candidate-boundary-1",
                Title = "STAR WALKIN' (League of Legends Worlds Anthem)",
                Artist = "Lil Nas X",
                MbidRecording = "candidate-boundary-1",
                Isrc = "USSM12208809",
                DurationSeconds = 211,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            },
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "candidate-boundary-2",
                Title = "STAR WALKIN' (League of Legends Worlds Anthem)",
                Artist = "Lil Nas X",
                MbidRecording = "candidate-boundary-2",
                Isrc = "USSM12208810",
                DurationSeconds = 220,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            });

        var service = new TrackMatchingService(
            dbContext,
            [provider],
            NullLogger<TrackMatchingService>.Instance);

        var result = await service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Ambiguous, result.MatchStatus);
        Assert.Null(result.AcceptedCandidateId);
    }

    [Fact]
    public async Task ProcessObservationAsync_UnknownDurationAcceptsEquivalentIdentityFamily()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "unknown-duration",
            Title = "Crop Circles",
            Artist = "Jon Bellion",
            DurationSeconds = null,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();

        var provider = new FakeTrackMetadataSearchProvider(
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "unknown-duration-1",
                Title = "Crop Circles",
                Artist = "Jon Bellion",
                MbidRecording = "unknown-duration-1",
                DurationSeconds = 148,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            },
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "unknown-duration-2",
                Title = "Crop Circles",
                Artist = "Jon Bellion",
                MbidRecording = "unknown-duration-2",
                DurationSeconds = 161,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            });

        var service = new TrackMatchingService(
            dbContext,
            [provider],
            NullLogger<TrackMatchingService>.Instance);

        var result = await service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        Assert.NotNull(result.AcceptedCandidateId);
    }

    [Fact]
    public async Task ProcessObservationAsync_YouTubePaddingAndMissingDurationDuplicatesPreferPlainRecording()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "rescue-me-video",
            Title = "Rescue Me",
            Artist = "OneRepublic",
            DurationSeconds = 209,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();

        var provider = new FakeTrackMetadataSearchProvider(
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "malibu-version",
                Title = "Rescue Me (from One Night in Malibu)",
                Artist = "OneRepublic",
                ArtistCredits = ["OneRepublic"],
                DurationSeconds = 178
            },
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "plain-unknown-duration",
                Title = "Rescue Me",
                Artist = "OneRepublic",
                ArtistCredits = ["OneRepublic"],
                DurationSeconds = null
            },
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "studio-recording",
                Title = "Rescue Me",
                Artist = "OneRepublic",
                ArtistCredits = ["OneRepublic"],
                DurationSeconds = 160
            },
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "remix",
                Title = "Rescue Me (BUNT. remix)",
                Artist = "OneRepublic",
                ArtistCredits = ["OneRepublic"],
                DurationSeconds = 175
            });

        var service = new TrackMatchingService(
            dbContext,
            [provider],
            NullLogger<TrackMatchingService>.Instance);

        var result = await service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        var accepted = await dbContext.TrackResolutionCandidates.SingleAsync(candidate => candidate.IsAccepted);
        Assert.Equal("studio-recording", accepted.ExternalId);

        var storedObservation = await dbContext.TrackObservations.SingleAsync(item => item.Id == observation.Id);
        Assert.Equal(3, await dbContext.TrackResolutionCandidates.CountAsync());
        Assert.Null(storedObservation.PrivateInputJson);
    }

    [Fact]
    public async Task ProcessObservationAsync_AcousticCandidateBeatsPlainVariant()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "all-time-low-acoustic",
            Title = "All Time Low (Acoustic)",
            Artist = "Jon Bellion",
            DurationSeconds = 230,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();

        var provider = new FakeTrackMetadataSearchProvider(
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "all-time-low-acoustic-candidate",
                Title = "All Time Low (Acoustic)",
                Artist = "Jon Bellion",
                MbidRecording = "all-time-low-acoustic-candidate",
                DurationSeconds = 224,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            },
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "all-time-low-plain-candidate",
                Title = "All Time Low",
                Artist = "Jon Bellion",
                MbidRecording = "all-time-low-plain-candidate",
                DurationSeconds = 230,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            });

        var service = new TrackMatchingService(
            dbContext,
            [provider],
            NullLogger<TrackMatchingService>.Instance);

        var result = await service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var acceptedCandidate = await dbContext.TrackResolutionCandidates.SingleAsync(candidate => candidate.IsAccepted);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        Assert.Equal("All Time Low (Acoustic)", acceptedCandidate.Title);
        Assert.Equal(acceptedCandidate.Id, result.AcceptedCandidateId);
    }

    [Fact]
    public async Task ProcessObservationAsync_NoiseOnlyMarkersDoNotBlockPlainSongMatch()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "crop-circles-official-video",
            Title = "Crop Circles (Official Video)",
            Artist = "Jon Bellion",
            DurationSeconds = 148,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();

        var provider = new FakeTrackMetadataSearchProvider(
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "crop-circles-plain-noise-test",
                Title = "Crop Circles",
                Artist = "Jon Bellion",
                MbidRecording = "crop-circles-plain-noise-test",
                DurationSeconds = 148,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            });

        var service = new TrackMatchingService(
            dbContext,
            [provider],
            NullLogger<TrackMatchingService>.Instance);

        var result = await service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        Assert.NotNull(result.AcceptedCandidateId);
    }

    [Fact]
    public async Task ProcessObservationAsync_ExtraArtistCandidateDoesNotBlockExactCredits()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "video-pressure",
            Title = "Under Pressure",
            Artist = "Queen",
            DurationSeconds = 240,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();

        var provider = new FakeTrackMetadataSearchProvider(
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "mb-pressure-1",
                Title = "Under Pressure",
                Artist = "Queen",
                MbidRecording = "mb-pressure-1",
                DurationSeconds = 240,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            },
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "mb-pressure-2",
                Title = "Under Pressure",
                Artist = "Queen & David Bowie",
                MbidRecording = "mb-pressure-2",
                DurationSeconds = 242,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            });

        var service = new TrackMatchingService(
            dbContext,
            [provider],
            NullLogger<TrackMatchingService>.Instance);

        var result = await service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        Assert.NotNull(result.AcceptedCandidateId);
    }

    [Fact]
    public async Task ProcessObservationAsync_UsesCustomPolicyOverridesWhenProvided()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "spotify",
            ExternalId = "custom-policy-threshold",
            Title = "All Time Low",
            Artist = "Jon Bellion",
            DurationSeconds = 230,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();

        var provider = new FakeTrackMetadataSearchProvider(
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "custom-policy-candidate",
                Title = "All Time Lows",
                Artist = "Jon Bellion",
                MbidRecording = "custom-policy-candidate",
                DurationSeconds = 230,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            });

        var service = new TrackMatchingService(
            dbContext,
            [provider],
            NullLogger<TrackMatchingService>.Instance,
            Options.Create(new TrackMatchingOptions
            {
                AutoMatchThreshold = 0.99m,
                AmbiguousThreshold = 0.60m,
                AutoMatchMargin = 0.10m,
                MinimumCandidateScore = 0.35m,
                ClusterDurationToleranceSeconds = 5,
                PlaybackModifierMismatchPenalty = -0.20m,
                VersionMismatchPenalty = -0.15m,
                VersionMarkerMatchBonus = 0.05m
            }));

        var result = await service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Ambiguous, result.MatchStatus);
        Assert.Null(result.AcceptedCandidateId);

        var storedCandidate = await dbContext.TrackResolutionCandidates.SingleAsync();
        var formattedScore = $"{(storedCandidate.Score * 100m).ToString("0", CultureInfo.InvariantCulture)}%";
        Assert.Contains($"top cluster score {formattedScore} is below the required 99%", result.ResolutionNotes, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"margin {formattedScore} is below the required 10%", result.ResolutionNotes, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProcessObservationAsync_RequiresManualReviewWhenEvidenceGateBlocksAnOtherwiseAutomaticMatch()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "evidence-gate",
            Title = "A Perfect Match",
            Artist = "Source Artist",
            DurationSeconds = 240,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();

        var service = new TrackMatchingService(
            dbContext,
            [new FakeTrackMetadataSearchProvider(new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "evidence-gate-candidate",
                Title = "A Perfect Match",
                Artist = "Different Artist",
                MbidRecording = "evidence-gate-candidate",
                DurationSeconds = 240,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            })],
            NullLogger<TrackMatchingService>.Instance,
            Options.Create(new TrackMatchingOptions
            {
                AutoMatchThreshold = 0.70m,
                AmbiguousThreshold = 0.60m,
                AutoMatchMargin = 0.10m,
                MinimumCandidateScore = 0.35m
            }));

        var result = await service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Ambiguous, result.MatchStatus);
        Assert.Null(result.AcceptedCandidateId);
        Assert.Contains("meets the required 70% score", result.ResolutionNotes, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("eligibility requirements are not met", result.ResolutionNotes, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProcessObservationAsync_KeepsDiagnosticsOnCandidatesWithoutExpandingPrivateInput()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "observation-diagnostics",
            Title = "All Time Low (Acoustic)",
            Artist = "Jon Bellion",
            DurationSeconds = 230,
            PrivateInputJson = JsonSerializer.Serialize(new TrackObservationMetadata
            {
                OriginalTitle = "All Time Low (Acoustic)"
            }),
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();

        var provider = new FakeTrackMetadataSearchProvider(
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "observation-diagnostics-candidate",
                Title = "All Time Low (Acoustic)",
                Artist = "Jon Bellion",
                MbidRecording = "observation-diagnostics-candidate",
                DurationSeconds = 224,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            },
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "observation-diagnostics-plain",
                Title = "All Time Low",
                Artist = "Jon Bellion",
                MbidRecording = "observation-diagnostics-plain",
                DurationSeconds = 230,
                Explanation = "Suggested by test fixture.",
                RawMetadata = "{}"
            });

        var service = new TrackMatchingService(
            dbContext,
            [provider],
            NullLogger<TrackMatchingService>.Instance);

        await service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var storedObservation = await dbContext.TrackObservations.SingleAsync(item => item.Id == observation.Id);
        Assert.Null(JsonSerializer.Deserialize<TrackObservationMetadata>(storedObservation.PrivateInputJson!)?.Matching);
        Assert.Contains("acoustic", TrackObservationParser.Parse(ObservationInput.Read(storedObservation, storedObservation.OwnerUserId, DateTimeOffset.UtcNow)!).VersionMarkers);
        Assert.Equal(2, await dbContext.TrackResolutionCandidates.CountAsync());
        Assert.All(await dbContext.TrackResolutionCandidates.ToListAsync(), c => Assert.NotNull(c.EvaluationJson));
    }

    [Fact]
    public async Task ProcessObservationAsync_QueueDerivedOfficialVideoPaddingAutoMatchesExactCredits()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }

        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "logic-video",
            Title = "1-800-273-8255 ft. Alessia Cara, Khalid (Official Video)",
            Artist = "Logic",
            DurationSeconds = 420,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();

        var provider = new FakeTrackMetadataSearchProvider(
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "logic-recording",
                MbidRecording = "logic-recording",
                Title = "1-800-273-8255",
                Artist = "Logic, Alessia Cara, Khalid",
                ArtistCredits = ["Khalid", "Logic", "Alessia Cara"],
                DurationSeconds = 250
            },
            new TrackMatchSearchCandidate
            {
                CandidateSource = "musicbrainz",
                ExternalId = "cover",
                MbidRecording = "cover",
                Title = "1-800-273-8255",
                Artist = "Our Last Night",
                ArtistCredits = ["Our Last Night"],
                DurationSeconds = 235
            });

        var service = new TrackMatchingService(dbContext, [provider], NullLogger<TrackMatchingService>.Instance);
        var result = await service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        var accepted = await dbContext.TrackResolutionCandidates.SingleAsync(candidate => candidate.IsAccepted);
        Assert.Equal("logic-recording", accepted.ExternalId);
    }

    [Fact]
    public async Task ProcessObservationAsync_ExactIdentityIgnoresLargeDurationMismatchWithoutVideoMarker()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }
        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "logic-audio",
            Title = "1-800-273-8255 ft. Alessia Cara, Khalid",
            Artist = "Logic",
            DurationSeconds = 420,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();
        var provider = new FakeTrackMetadataSearchProvider(new TrackMatchSearchCandidate
        {
            CandidateSource = "musicbrainz",
            ExternalId = "logic-recording",
            MbidRecording = "logic-recording",
            Title = "1-800-273-8255",
            Artist = "Logic, Alessia Cara, Khalid",
            ArtistCredits = ["Logic", "Alessia Cara", "Khalid"],
            DurationSeconds = 250
        });

        var result = await new TrackMatchingService(dbContext, [provider], NullLogger<TrackMatchingService>.Instance)
            .ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        Assert.NotNull(result.AcceptedCandidateId);
    }

    [Theory]
    [InlineData(
        "Something Just Like This (Official Lyric Video)",
        "The Chainsmokers & Coldplay",
        "Something Just Like This",
        "The Chainsmokers & Coldplay",
        "The Chainsmokers|Coldplay")]
    [InlineData(
        "Lucid Eyes (ft. Jay Mason)",
        "Rival x Sabai",
        "Lucid Eyes",
        "SABAI, Rival & Jay Mason",
        "SABAI|Rival|Jay Mason")]
    [InlineData(
        "Boohoo",
        "Neoni & RIELL",
        "BOO HOO",
        "Neoni & RIELL",
        "Neoni|RIELL")]
    public async Task ProcessObservationAsync_AutoMatchesEquivalentCollaborationCreditFormats(
        string observationTitle,
        string observationArtist,
        string candidateTitle,
        string candidateArtist,
        string candidateCredits)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }
        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = Guid.NewGuid().ToString(),
            Title = observationTitle,
            Artist = observationArtist,
            DurationSeconds = 230,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();
        var provider = new FakeTrackMetadataSearchProvider(new TrackMatchSearchCandidate
        {
            CandidateSource = "musicbrainz",
            ExternalId = Guid.NewGuid().ToString(),
            Title = candidateTitle,
            Artist = candidateArtist,
            ArtistCredits = candidateCredits.Split('|'),
            DurationSeconds = 229
        });

        var result = await new TrackMatchingService(dbContext, [provider], NullLogger<TrackMatchingService>.Instance)
            .ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        Assert.NotNull(result.AcceptedCandidateId);
    }

    [Fact]
    public async Task ProcessObservationAsync_DoesNotAutoMatchMissingXCollaborator()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }
        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "missing-x-collaborator",
            Title = "Shared Song",
            Artist = "Artist x Guest",
            DurationSeconds = 200,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();
        var provider = new FakeTrackMetadataSearchProvider(new TrackMatchSearchCandidate
        {
            CandidateSource = "musicbrainz",
            ExternalId = "missing-guest",
            Title = "Shared Song",
            Artist = "Artist",
            ArtistCredits = ["Artist"],
            DurationSeconds = 200
        });

        var result = await new TrackMatchingService(dbContext, [provider], NullLogger<TrackMatchingService>.Instance)
            .ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Ambiguous, result.MatchStatus);
        Assert.Null(result.AcceptedCandidateId);
        Assert.Contains("all observed artist credits", result.ResolutionNotes, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProcessObservationAsync_AutoMatchesUnopposedStrongCreditExpansionAndStoresOneClusterRepresentative()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }
        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "so-far-away",
            Title = "So Far Away", Artist = "Seven Lions", DurationSeconds = 249,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();
        var candidates = Enumerable.Range(1, 3).Select(index => new TrackMatchSearchCandidate
        {
            CandidateSource = "spotify",
            ExternalId = $"spotify-{index}",
            Title = "So Far Away",
            Artist = "Seven Lions, Lilly Ahlberg",
            ArtistCredits = ["Seven Lions", "Lilly Ahlberg"],
            Isrc = "CA5KR2593426",
            DurationSeconds = 248
        }).ToArray();

        var result = await new TrackMatchingService(
                dbContext,
                [new FakeTrackMetadataSearchProvider(candidates)],
                NullLogger<TrackMatchingService>.Instance)
            .ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        Assert.NotNull(result.AcceptedCandidateId);
        Assert.Single(await dbContext.TrackResolutionCandidates.ToListAsync());
    }

    [Fact]
    public async Task ProcessObservationAsync_IneligibleRunnerUpBeyondFiveDuplicatesDoesNotBlock()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }
        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "beyond-five",
            Title = "Same Song",
            Artist = "Artist",
            DurationSeconds = 200,
            MatchStatus = TrackMatchingStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();
        var candidates = Enumerable.Range(1, 5).Select(index => new TrackMatchSearchCandidate
        {
            CandidateSource = "musicbrainz",
            ExternalId = $"duplicate-{index}",
            MbidRecording = "shared-recording",
            Title = "Same Song",
            Artist = "Artist",
            ArtistCredits = ["Artist"],
            DurationSeconds = 200
        }).Append(new TrackMatchSearchCandidate
        {
            CandidateSource = "musicbrainz",
            ExternalId = "distinct-runner-up",
            MbidRecording = "different-recording",
            Title = "Same Song",
            Artist = "Artist feat. Guest",
            ArtistCredits = ["Artist", "Guest"],
            DurationSeconds = 200
        }).ToArray();

        var result = await new TrackMatchingService(dbContext, [new FakeTrackMetadataSearchProvider(candidates)], NullLogger<TrackMatchingService>.Instance)
            .ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        Assert.NotNull(result.AcceptedCandidateId);
        Assert.Contains(await dbContext.TrackResolutionCandidates.ToListAsync(), candidate => candidate.ExternalId == "distinct-runner-up");
    }

    [Fact]
    public async Task ProcessObservationAsync_UsesSuccessfulProviderWhenAnotherProviderFails()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        if (!await dbContext.Users.AnyAsync(user => user.Id == 900001)) { dbContext.Users.Add(TestUserFactory.Create(900001, "matching-owner@example.test")); await dbContext.SaveChangesAsync(); }
        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = 900001,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "provider-fallback",
            Title = "Youngblood",
            Artist = "5 Seconds of Summer",
            DurationSeconds = 230,
            MatchStatus = TrackMatchingStatuses.Pending
        };
        dbContext.TrackObservations.Add(observation);
        await dbContext.SaveChangesAsync();
        var successfulProvider = new FakeTrackMetadataSearchProvider(new TrackMatchSearchCandidate
        {
            CandidateSource = "spotify",
            ExternalId = "spotify-youngblood",
            Title = "Youngblood",
            Artist = "5 Seconds of Summer",
            ArtistCredits = ["5 Seconds of Summer"],
            Isrc = "GBCAD1801407",
            DurationSeconds = 230
        });
        var service = new TrackMatchingService(
            dbContext,
            [new ThrowingTrackMetadataSearchProvider(), successfulProvider],
            NullLogger<TrackMatchingService>.Instance);

        var result = await service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(TrackMatchingStatuses.Matched, result.MatchStatus);
        Assert.Empty(await dbContext.ProviderCatalogItems.ToListAsync());
    }

    [Fact]
    public async Task ProcessObservationAsync_PropagatesDatabaseWriteFailureForFreshScopeRetry()
    {
        var interceptor = new FailNextSaveInterceptor();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(interceptor)
            .Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        var user = TestUserFactory.Create(900001, "matching-owner@example.test");
        var observation = new TrackObservation
        {
            InputKind = ObservationInputKind.Private,
            OwnerUserId = user.Id,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "write-failure-video",
            Title = "Song",
            Artist = "Artist",
            DurationSeconds = 180,
            MatchStatus = TrackMatchingStatuses.Pending
        };
        dbContext.AddRange(user, observation);
        await dbContext.SaveChangesAsync();

        var provider = new FakeTrackMetadataSearchProvider(new TrackMatchSearchCandidate
        {
            CandidateSource = "spotify", ExternalId = "write-failure-track",
            Title = "Song", Artist = "Artist", ArtistCredits = ["Artist"], DurationSeconds = 180
        });
        var service = new TrackMatchingService(dbContext, [provider], NullLogger<TrackMatchingService>.Instance);
        interceptor.FailNextSave();

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            service.ProcessObservationAsync(observation.Id, CancellationToken.None));
        Assert.Equal(1, provider.SearchCount);
    }

    private sealed class FakeTrackMetadataSearchProvider : ITrackMetadataSearchProvider
    {
        private readonly IReadOnlyList<TrackMatchSearchCandidate> _candidates;

        public int SearchCount { get; private set; }

        public FakeTrackMetadataSearchProvider(params TrackMatchSearchCandidate[] candidates)
        {
            _candidates = candidates;
        }

        public Task<IReadOnlyList<TrackMatchSearchCandidate>> SearchAsync(ObservationInput observation, CancellationToken cancellationToken)
        {
            SearchCount++;
            return Task.FromResult(_candidates);
        }
    }

    private sealed class ThrowingTrackMetadataSearchProvider : ITrackMetadataSearchProvider
    {
        public Task<IReadOnlyList<TrackMatchSearchCandidate>> SearchAsync(
            ObservationInput observation,
            CancellationToken cancellationToken) => throw new HttpRequestException("Provider unavailable.");
    }

    private sealed class FailNextSaveInterceptor : SaveChangesInterceptor
    {
        private int _failNext;

        public void FailNextSave() => Interlocked.Exchange(ref _failNext, 1);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _failNext, 0) == 1)
                throw new DbUpdateException("Injected database write failure.");
            return ValueTask.FromResult(result);
        }
    }
}
