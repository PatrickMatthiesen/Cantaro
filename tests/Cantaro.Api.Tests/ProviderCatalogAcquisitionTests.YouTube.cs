using System.Net;
using System.Text;
using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Google.Apis.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class ProviderCatalogAcquisitionTests
{
    [Theory]
    [InlineData("2007-03-20T14:00:00Z", 30)]
    [InlineData("2007", 7)]
    [InlineData(null, 7)]
    public async Task YouTubePlaylistVerificationUsesVideoPublicationRatherThanPlaylistAddition(
        string? publishedAt, int intervalDays)
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddYouTubeAccountAsync();
        using var scope = fixture.OpenScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        using var handler = new YouTubeCatalogHandler
        {
            VideoPublishedAt = publishedAt,
            PlaylistAddedAt = DateTimeOffset.UtcNow.AddDays(-2).ToString("O")
        };

        var snapshot = await fixture.YouTubeService(db, handler).GetSyncReadSnapshotAsync(account, "playlist", default);
        Assert.Equal("https://images.example/private-playlist", snapshot.ArtworkUrl);

        var item = await fixture.Store.FindAsync("youtube", "video", default);
        Assert.NotNull(item);
        Assert.Equal(TimeSpan.FromDays(intervalDays), item.RevalidateAfter - item.VerifiedAt);
        Assert.DoesNotContain("PublishedAt", item.FactsJson);
    }

    [Theory]
    [InlineData("spotify", "current")]
    [InlineData("musicbrainz", "current")]
    [InlineData("spotify", "source-changed")]
    [InlineData("spotify", "candidate-expired")]
    [InlineData("spotify", "candidate-reassigned")]
    public async Task YouTubeReadRetainsOnlyCurrentlySupportedAutomaticCrossProviderMatches(string provider, string state)
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddYouTubeAccountAsync();
        using var scope = fixture.OpenScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        using var handler = new YouTubeCatalogHandler();
        await ReadYouTubeAsync(fixture, db, handler, account, viaImporter: false);
        var observation = await db.TrackObservations.Include(row => row.ProviderCatalogItem).SingleAsync();
        var now = DateTimeOffset.UtcNow;
        var track = new Track { Id = Guid.NewGuid() };
        var catalog = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = provider, ExternalId = "matched-recording", Revision = 1,
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts
            { Title = "Song", Artist = "Artist", DurationSeconds = 180 }),
            VisibilityState = CatalogVisibility.Public, VerifiedAt = now.AddMinutes(-1), RevalidateAfter = now.AddDays(1),
            VerificationMethod = provider == "spotify" ? CatalogVerificationMethods.SpotifyApplication
                : CatalogVerificationMethods.MusicBrainz
        };
        var candidate = new TrackResolutionCandidate
        {
            Id = Guid.NewGuid(), TrackObservationId = observation.Id, CandidateSource = provider,
            ExternalId = catalog.ExternalId, ProviderCatalogItemId = catalog.Id, ProviderCatalogRevision = catalog.Revision
        };
        db.AddRange(track, CatalogFixture.Associate(catalog, track.Id), candidate);
        await db.SaveChangesAsync();
        var matching = new TrackMatchingService(db, [], NullLogger<TrackMatchingService>.Instance);
        var matched = await matching.ReevaluateStoredCandidatesAsync(observation.Id, default);
        Assert.NotNull(matched);
        Assert.Equal(track.Id, matched.TrackId);
        Assert.Equal(candidate.Id, matched.AcceptedCandidateId);
        Assert.False(ObservationInput.HasReviewedResult(matched));
        db.TrackMatchQueueItems.RemoveRange(await db.TrackMatchQueueItems.ToListAsync());
        if (state == "source-changed") { handler.Title = "Other Artist - Other Song"; handler.Channel = "Other Artist"; }
        if (state == "candidate-expired") catalog.RevalidateAfter = now.AddMinutes(-1);
        if (state == "candidate-reassigned")
        {
            var other = new Track { Id = Guid.NewGuid() };
            db.Tracks.Add(other); catalog.TrackId = other.Id; catalog.Track = other;
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await ReadYouTubeAsync(fixture, db, handler, account, viaImporter: false);
        db.ChangeTracker.Clear();

        var retained = await db.TrackObservations.SingleAsync();
        Assert.Equal(state == "current" ? track.Id : (Guid?)null, retained.TrackId);
        Assert.Equal(state == "current" ? TrackMatchingStatuses.Matched : TrackMatchingStatuses.Pending, retained.MatchStatus);
        Assert.Equal(state == "current" ? 0 : 1, await db.TrackMatchQueueItems.CountAsync());
        Assert.Null((await db.ProviderCatalogItems.SingleAsync(row => row.SourceType == "youtube")).TrackId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task YouTubeReadPreservesExplicitlyCreatedRecordingWithoutAcceptedCandidate(bool playlistReview)
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddYouTubeAccountAsync();
        using var scope = fixture.OpenScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        using var handler = new YouTubeCatalogHandler();
        await ReadYouTubeAsync(fixture, db, handler, account, viaImporter: false);
        var observation = await db.TrackObservations.Include(row => row.ProviderCatalogItem).SingleAsync();
        var service = new TrackMatchingService(db, [], NullLogger<TrackMatchingService>.Instance);
        var created = playlistReview
            ? await service.CreateTrackFromMatchAsync(observation.Id, new TrackMatchSearchCandidate
                { CandidateSource = "spotify", ExternalId = "chosen", Title = "Song", Artist = "Artist", DurationSeconds = 180 },
                default, manualReview: true)
            : await service.CreateTrackFromObservationAsync(observation.Id, default);
        var trackId = created.TrackId;
        Assert.NotNull(trackId);
        Assert.Null(created.AcceptedCandidateId);
        // Remove the original pending job so the refresh must not queue it again.
        db.TrackMatchQueueItems.RemoveRange(await db.TrackMatchQueueItems.ToListAsync());
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await ReadYouTubeAsync(fixture, db, handler, account, viaImporter: false);
        db.ChangeTracker.Clear();

        var retained = await db.TrackObservations.SingleAsync();
        Assert.Equal(trackId, retained.TrackId);
        Assert.Equal(TrackMatchingStatuses.Matched, retained.MatchStatus);
        Assert.Null(retained.AcceptedCandidateId);
        Assert.Empty(await db.TrackMatchQueueItems.ToListAsync());
        Assert.Null((await db.ProviderCatalogItems.SingleAsync()).TrackId);
    }

    [Fact]
    public async Task YouTubeRead_StaleLocalMetadataMatchIsInvalidatedOnlyOnce()
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddYouTubeAccountAsync();
        using var scope = fixture.OpenScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        using var handler = new YouTubeCatalogHandler();
        await ReadYouTubeAsync(fixture, db, handler, account, viaImporter: false);
        var observationId = await db.TrackObservations.Select(item => item.Id).SingleAsync();
        var track = new Track { Id = Guid.NewGuid() };
        var now = DateTimeOffset.UtcNow;
        var catalog = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = "spotify", ExternalId = "local-metadata",
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts
            { Title = "Song", Artist = "Artist", DurationSeconds = 180 }),
            NormalizedTitle = "song", NormalizedArtist = "artist", Revision = 1,
            VisibilityState = CatalogVisibility.Public, VerificationMethod = CatalogVerificationMethods.SpotifyApplication,
            VerifiedAt = now.AddMinutes(-1), RevalidateAfter = now.AddHours(1)
        };
        db.AddRange(track, CatalogFixture.Associate(catalog, track.Id));
        await db.SaveChangesAsync();
        var matching = new TrackMatchingService(db, [], NullLogger<TrackMatchingService>.Instance);
        var result = await matching.ProcessObservationAsync(observationId, default);
        Assert.Equal(track.Id, result.TrackId);
        Assert.Null(result.AcceptedCandidateId);
        Assert.Equal(ObservationMatchKind.LocalMetadata, ObservationInput.ReadMatchProvenance(result)!.Kind);
        await db.TrackMatchQueueItems.ExecuteDeleteAsync();

        await ReadYouTubeAsync(fixture, db, handler, account, viaImporter: false);
        db.ChangeTracker.Clear();
        Assert.Equal(track.Id, (await db.TrackObservations.SingleAsync()).TrackId);
        Assert.Empty(await db.TrackMatchQueueItems.ToListAsync());
        (await db.ProviderCatalogItems.SingleAsync(item => item.Id == catalog.Id)).RevalidateAfter = now.AddMinutes(-1);
        await db.SaveChangesAsync();

        await ReadYouTubeAsync(fixture, db, handler, account, viaImporter: false);
        db.ChangeTracker.Clear();
        var invalidated = await db.TrackObservations.SingleAsync();
        Assert.Null(invalidated.TrackId);
        Assert.Equal(TrackMatchingStatuses.Pending, invalidated.MatchStatus);
        Assert.Null(await matching.ReevaluateStoredCandidatesAsync(observationId, default));
        Assert.Single(await db.TrackMatchQueueItems.ToListAsync());
        await matching.ProcessObservationAsync(observationId, default);
        await db.TrackMatchQueueItems.ExecuteDeleteAsync();

        await ReadYouTubeAsync(fixture, db, handler, account, viaImporter: false);
        db.ChangeTracker.Clear();
        Assert.Equal(TrackMatchingStatuses.NoMatch, (await db.TrackObservations.SingleAsync()).MatchStatus);
        Assert.Empty(await db.TrackMatchQueueItems.ToListAsync());
    }

    [Fact]
    public async Task YouTubeRead_DoesNotReplaceNotMusicWithVerifiedProviderRecording()
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddYouTubeAccountAsync();
        using var scope = fixture.OpenScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        using var handler = new YouTubeCatalogHandler();
        await ReadYouTubeAsync(fixture, db, handler, account, viaImporter: false);
        var observation = await db.TrackObservations.Include(item => item.ProviderCatalogItem).SingleAsync();
        var matching = new TrackMatchingService(db, [], NullLogger<TrackMatchingService>.Instance);
        await matching.MarkNotMusicAsync(observation.Id, default);
        var track = new Track { Id = Guid.NewGuid() };
        db.Add(track);
        CatalogFixture.Associate(observation.ProviderCatalogItem!, track.Id);
        await db.SaveChangesAsync();

        await ReadYouTubeAsync(fixture, db, handler, account, viaImporter: false);
        db.ChangeTracker.Clear();

        var retained = await db.TrackObservations.SingleAsync();
        Assert.Equal(TrackMatchingStatuses.NotMusic, retained.MatchStatus);
        Assert.Null(retained.TrackId);
        Assert.Empty(await db.TrackMatchQueueItems.ToListAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task YouTubeReadPopulatesOwnedReferenceWithoutInventingDescription(bool viaImporter, bool referenceOnly)
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddYouTubeAccountAsync();
        using var scope = fixture.OpenScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.TrackObservations.Add(new TrackObservation
        {
            InputKind = referenceOnly ? ObservationInputKind.Reference : ObservationInputKind.Private,
            Id = Guid.NewGuid(), OwnerUserId = account.UserId, SourceType = "youtube", ExternalId = "video",
            Title = referenceOnly ? null : "Old title", MatchStatus = TrackMatchingStatuses.Pending,
            PrivateInputJson = referenceOnly ? null : JsonSerializer.Serialize(new TrackObservationMetadata { Description = "Other Artist - Song" })
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        using var handler = new YouTubeCatalogHandler();

        await ReadYouTubeAsync(fixture, db, handler, account, viaImporter);

        db.ChangeTracker.Clear();
        var refreshed = await db.TrackObservations.Include(o => o.ProviderCatalogItem).SingleAsync();
        Assert.Null(refreshed.Title);
        Assert.Null(refreshed.PrivateInputJson);
        Assert.Equal(ObservationInputKind.Public, refreshed.InputKind);
        Assert.Equal("Song", ObservationInput.Read(refreshed, account.UserId, DateTimeOffset.UtcNow)!.Title);
        Assert.Null(ObservationInput.Read(refreshed, account.UserId, DateTimeOffset.UtcNow)!.Metadata.Description);
        Assert.Single(await db.ProviderCatalogItems.ToListAsync());
        Assert.Empty(await db.TrackArtistCredits.ToListAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task YouTubeRefreshRevalidatesArtworkButRejectsChangedRecording(bool viaImporter, bool changedRecording)
    {
        await using var fixture = await Fixture.CreateAsync();
        var alice = await fixture.AddYouTubeAccountAsync();
        var bob = await fixture.AddYouTubeAccountAsync(8902, 90);
        using var handler = new YouTubeCatalogHandler { Artwork = "https://public.example/old.jpg" };
        Guid trackId;
        long originalRevision;
        using (var scope = fixture.OpenScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var acquired = await fixture.YouTubeService(db, handler).GetPublicCatalogItemAsync(alice, "video", default);
            var catalog = await db.ProviderCatalogItems.SingleAsync(item => item.Id == acquired!.Id);
            originalRevision = catalog.Revision;
            var track = new Track { Id = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
            db.Tracks.Add(track);
            Assert.True(await new ProviderRecordingAssociations(db).TryAssociateAsync(track, catalog, null, true, default));
            db.TrackObservations.Add(new TrackObservation
            {
            InputKind = ObservationInputKind.Private,
                Id = Guid.NewGuid(), OwnerUserId = alice.UserId, SourceType = "youtube", ExternalId = "video",
                Title = "Song", Artist = "Artist", TrackId = track.Id, MatchStatus = TrackMatchingStatuses.Matched
            });
            await db.SaveChangesAsync();
            trackId = track.Id;
        }
        handler.Artwork = "https://public.example/new.jpg";
        if (changedRecording) handler.Title = "Artist - Song (Live)";
        using (var scope = fixture.OpenScope())
            await ReadYouTubeAsync(fixture, scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), handler, alice, viaImporter);
        using (var scope = fixture.OpenScope())
            await ReadYouTubeAsync(fixture, scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), handler, bob, viaImporter);

        using var verificationScope = fixture.OpenScope();
        var verify = verificationScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var mapping = await verify.ProviderCatalogItems.SingleAsync();
        Assert.True(mapping.Revision > originalRevision);
        Assert.Equal(!changedRecording, ProviderCatalogPolicy.IsVerified(mapping, DateTimeOffset.UtcNow));
        var bobObservation = await verify.TrackObservations.SingleAsync(item => item.OwnerUserId == bob.UserId);
        Assert.Equal(changedRecording ? (Guid?)null : trackId, bobObservation.TrackId);
        Assert.Equal(changedRecording ? (Guid?)null : trackId, (await verify.TrackObservations.SingleAsync(item => item.OwnerUserId == alice.UserId)).TrackId);
        Assert.Single(await verify.Tracks.ToListAsync());
        if (!changedRecording)
        {
            Assert.Equal(mapping.Revision, mapping.AssociationFactsRevision);
            var current = await verify.Tracks.Include(item => item.ProviderItems).SingleAsync();
            Assert.Equal(handler.Artwork, ProviderCatalogPolicy.SharedFacts(current, DateTimeOffset.UtcNow)!.ThumbnailUrl);
            Assert.Empty(await verify.TrackMatchQueueItems.ToListAsync());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task YouTubeSearchAdapterRetainsDescriptionForPerformerAndConflictMatching(bool conflicting)
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddYouTubeAccountAsync();
        using var scope = fixture.OpenScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        using var handler = new YouTubeCatalogHandler
        {
            Title = "MORTALS FUNK REMIX // Victory Royale B**ch!", Channel = "MrMoMMusic", Duration = "PT2M27S",
            Description = "LXNGVX, Warriyo - Mortals Funk Remix" + (conflicting ? "\nOther Artist - Mortals Funk Remix" : "")
        };
        var source = new ObservationInput
        {
            SourceType = "spotify", ExternalId = "source", Title = "Mortals Funk Remix",
            Artist = "LXNGVX, Warriyo", DurationSeconds = 146
        };

        var candidate = Assert.Single(await fixture.YouTubeService(db, handler).SearchVideoCandidatesAsync(account, source, default));

        var metadata = JsonSerializer.Deserialize<TrackObservationMetadata>(candidate.RawMetadata!);
        Assert.Equal(handler.Title, metadata!.OriginalTitle);
        Assert.Equal(handler.Channel, metadata.OriginalArtist);
        Assert.Equal(handler.Channel, metadata.ChannelTitle);
        Assert.Equal(handler.Description, metadata.Description);
        var decision = TrackMatchDecisionEngine.Evaluate(source, [candidate], new TrackMatchingOptions()).Decision;
        Assert.Equal(!conflicting, decision.AcceptedCandidate is not null);
        Assert.Equal(!conflicting, PlaylistDestinationIdentityResolver.Assess(source, [candidate], new TrackMatchingOptions()).Accepted is not null);
        var catalog = (await fixture.Store.FindAsync("youtube", "video", default))!;
        Assert.Equal(handler.Description, JsonSerializer.Deserialize<ProviderCatalogFacts>(catalog.FactsJson)!.Description);
        Assert.All(await fixture.ReadSourcesAsync(), item => Assert.Null(item.TrackId));
    }

    [Fact]
    public async Task CompletePublicVideoResponseClearsAnEmptyDescription()
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddYouTubeAccountAsync();
        using var scope = fixture.OpenScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        using var handler = new YouTubeCatalogHandler { Description = "Artist - Song" };
        var service = fixture.YouTubeService(db, handler);
        var first = (await service.GetPublicCatalogItemAsync(account, "video", default))!;
        var firstRevision = first.Revision;
        Assert.Equal("Artist - Song", JsonSerializer.Deserialize<ProviderCatalogFacts>(first.FactsJson)!.Description);
        handler.Description = "";
        var refreshed = (await service.GetPublicCatalogItemAsync(account, "video", default))!;
        Assert.True(refreshed.Revision > firstRevision);
        Assert.True(string.IsNullOrEmpty(JsonSerializer.Deserialize<ProviderCatalogFacts>(refreshed.FactsJson)!.Description));
    }

    private static async Task ReadYouTubeAsync(Fixture fixture, ApplicationDbContext db, YouTubeCatalogHandler handler,
        PlatformAccountContext account, bool viaImporter)
    {
        var service = fixture.YouTubeService(db, handler);
        var queue = new TrackMatchQueue(db, TimeProvider.System);
        var reconciliation = new PlaylistCanonicalReconciliationService(db);
        var provider = new YouTubePlaylistSyncProvider(db, service, queue,
            new TrackMatchingService(db, [], NullLogger<TrackMatchingService>.Instance), reconciliation,
            Options.Create(new TrackMatchingOptions()));
        if (viaImporter)
        {
            await new YouTubePlaylistSyncService(new PlaylistSyncCoordinator(db, [provider], [], TimeProvider.System,
                NullLogger<PlaylistSyncCoordinator>.Instance))
                .SyncYouTubePlaylistAsync(account, "playlist", default);
        }
        else
        {
            await provider.ReadAsync(account, "playlist", default);
        }
    }

    private sealed class YouTubeCatalogHandler : HttpMessageHandler, Google.Apis.Http.IHttpClientFactory
    {
        public string Title { get; set; } = "Artist - Song";
        public string Channel { get; set; } = "Artist";
        public string? Description { get; set; }
        public string? Artwork { get; set; }
        public string Duration { get; set; } = "PT2M";
        public string? VideoPublishedAt { get; init; }
        public string? PlaylistAddedAt { get; init; }
        public ConfigurableHttpClient CreateHttpClient(CreateHttpClientArgs args) => new(new ConfigurableMessageHandler(this));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            object response;
            if (path.EndsWith("/playlists", StringComparison.Ordinal))
                response = new { items = new[] { new { id = "playlist", etag = "revision", snippet = new { title = "Playlist",
                    thumbnails = new { medium = new { url = "https://images.example/private-playlist" } } },
                    contentDetails = new { itemCount = 1 } } } };
            else if (path.EndsWith("/playlistItems", StringComparison.Ordinal))
                response = new { items = new[] { new { id = "playlist-item", snippet = new { title = Title, position = 0,
                    publishedAt = PlaylistAddedAt, videoOwnerChannelTitle = Channel, resourceId = new { videoId = "video" } },
                    contentDetails = new { videoId = "video" }, status = new { privacyStatus = "public" } } } };
            else if (path.EndsWith("/search", StringComparison.Ordinal))
                response = new { items = new[] { new { id = new { videoId = "video" } } } };
            else if (path.EndsWith("/videos", StringComparison.Ordinal))
                response = new { items = new[] { new { id = "video", snippet = new { title = Title, channelTitle = Channel,
                    publishedAt = VideoPublishedAt, description = Description, thumbnails = new { high = new { url = Artwork } } },
                    contentDetails = new { duration = Duration }, status = new { privacyStatus = "public" } } } };
            else throw new InvalidOperationException($"Unexpected YouTube request: {request.RequestUri}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(response), Encoding.UTF8, "application/json") });
        }
    }
}
