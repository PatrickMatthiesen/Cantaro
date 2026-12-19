using System.Reflection;
using System.Net;
using System.Text;
using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Cantaro.Api.Services.Spotify;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class PlaylistUnmatchedReviewTests : PlaylistUnmatchedReviewTestBase
{
    [Fact]
    public void AcceptedExpandedCatalogCreditsDoNotShowAConflictWarning()
    {
        var source = new TrackObservation { OwnerUserId = 1,  InputKind = ObservationInputKind.Private,
            SourceType = "youtube", ExternalId = "video", Title = "Mortals Funk Remix",
            Artist = "LXNGVX, Warriyo", DurationSeconds = 147, MatchStatus = TrackMatchingStatuses.Pending
         };
        var candidate = new TrackMatchSearchCandidate
        {
            CandidateSource = "spotify", ExternalId = "normal", Title = "Mortals Funk Remix",
            Artist = "Warriyo, LXNGVX, Laura Brehm", ArtistCredits = ["Warriyo", "LXNGVX", "Laura Brehm"],
            Isrc = "USABC2400001", DurationSeconds = 146
        };
        var options = new TrackMatchingOptions();
        var assessment = PlaylistDestinationIdentityResolver.Assess(ObservationInput.Read(source, source.OwnerUserId, DateTimeOffset.UtcNow)!, [candidate], options);
        Assert.NotNull(assessment.Accepted);
        Assert.Null(PlaylistDestinationIdentityResolver.DescribeCandidate(assessment.Accepted, options));
    }

    [Fact]
    public async Task RefreshSourceEvidence_LoadsMissingDescriptionAndMakesItAvailableToSharedMatcher()
    {
        await using var scope = await Scope.CreateAsync("spotify");
        var source = scope.Entry.TrackObservation!;
        source.Title = "MORTALS FUNK REMIX // Victory Royale B**ch!";
        source.Artist = "MrMoMMusic";
        source.PrivateInputJson = "{}";
        await scope.Db.SaveChangesAsync();
        var reads = 0;
        Task<YouTubeVideoMetadataDto?> Read(string videoId, CancellationToken ct)
        {
            reads++;
            Assert.Equal(source.ExternalId, videoId);
            return Task.FromResult<YouTubeVideoMetadataDto?>(new()
            {
                VideoId = videoId, Title = source.Title, ChannelTitle = "MrMoMMusic",
                Description = "LXNGVX, Warriyo - Mortals Funk Remix"
            });
        }
        await scope.Review.RefreshSourceEvidenceAsync(scope.Entry, Read, CancellationToken.None);
        await scope.Review.RefreshSourceEvidenceAsync(scope.Entry, Read, CancellationToken.None);
        Assert.Equal(1, reads);
        var saved = await scope.Db.TrackObservations.AsNoTracking().SingleAsync(item => item.Id == source.Id);
        var hypothesis = TrackObservationParser.ParseSearchHypotheses(ObservationInput.Read(saved, saved.OwnerUserId, DateTimeOffset.UtcNow)!)[0];
        Assert.Equal("Mortals Funk Remix", hypothesis.SearchTitle);
        Assert.Equal("LXNGVX, Warriyo", hypothesis.SearchArtist);
        Assert.Equal("MrMoMMusic", saved.Artist);
        Assert.Equal(TrackMatchingStatuses.Matched, saved.MatchStatus);
        Assert.Empty(await scope.Db.ProviderCatalogItems.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshSourceEvidence_UnavailableVideoDoesNotReplaceSavedEvidence(bool wrongVideo)
    {
        await using var scope = await Scope.CreateAsync("spotify");
        var source = scope.Entry.TrackObservation!;
        var before = source.PrivateInputJson;
        await scope.Review.RefreshSourceEvidenceAsync(scope.Entry, (_, _) =>
            Task.FromResult(wrongVideo ? new YouTubeVideoMetadataDto
            { VideoId = "other-video", Title = "Other", Description = "Wrong credits" } : null), CancellationToken.None);
        Assert.Equal(before, source.PrivateInputJson);
    }

    [Fact]
    public async Task RefreshSourceEvidence_EmptyDescriptionIsNotRepeatedlyFetched()
    {
        await using var scope = await Scope.CreateAsync("spotify");
        var reads = 0;
        Task<YouTubeVideoMetadataDto?> Read(string id, CancellationToken ct)
        {
            reads++;
            return Task.FromResult<YouTubeVideoMetadataDto?>(new() { VideoId = id, Title = "Song" });
        }
        await scope.Review.RefreshSourceEvidenceAsync(scope.Entry, Read, CancellationToken.None);
        await scope.Review.RefreshSourceEvidenceAsync(scope.Entry, Read, CancellationToken.None);
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public async Task ListAsync_ReturnsOnlyMissingDestinationIdentitiesForOwner(string service)
    {
        await using var scope = await Scope.CreateAsync(service);
        var second = scope.AddEntry("Other", "video-other");
        second.TrackObservation!.SourceType = service;
        second.TrackObservation.ExternalId = "known-destination";
        await scope.Db.SaveChangesAsync();

        var unmatched = await scope.Review.ListAsync(scope.UserId,
            scope.Playlist.Id, scope.Link.Id, CancellationToken.None);

        var item = Assert.Single(unmatched);
        Assert.Equal(scope.Entry.Id, item.EntryId);
        Assert.Equal("Original source video title", item.Title);
        Assert.Equal(service == "spotify"
            ? "https://www.youtube.com/watch?v=source-video"
            : "https://open.spotify.com/track/source-video", item.SourceUrl);
        Assert.Empty(await scope.Db.ProviderCatalogItems.Where(source => source.SourceType == service
            && source.ExternalId == "new-destination").ToListAsync());
        await Assert.ThrowsAsync<PlatformApiException>(() => scope.Review.ListAsync(
            scope.UserId + 1, scope.Playlist.Id, scope.Link.Id, CancellationToken.None));
    }

    [Fact]
    public async Task ConfirmAsync_RejectsTamperedTokenAndConflictingProviderIdentity()
    {
        await using var scope = await Scope.CreateAsync("spotify");
        var token = scope.Token(Candidate("new-destination"));
        var middle = token.Length / 2;
        var tampered = token[..middle] + (token[middle] == 'a' ? 'b' : 'a') + token[(middle + 1)..];
        await Assert.ThrowsAsync<PlatformApiException>(() => scope.Review.ConfirmAsync(
            scope.UserId, scope.Playlist.Id, scope.Link.Id, scope.Entry.Id, tampered, CancellationToken.None));

        var other = new Track {  Id = Guid.NewGuid() };
        scope.Db.Tracks.Add(other);
        await scope.Db.SaveChangesAsync();
        var conflict = new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = other.Id, SourceType = "spotify", ExternalId = "new-destination", FactsJson = "{}" };
        scope.VerifyMapping(conflict);
        scope.Db.ProviderCatalogItems.Add(conflict);
        await scope.Db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => scope.Review.ConfirmAsync(
            scope.UserId, scope.Playlist.Id, scope.Link.Id, scope.Entry.Id, token, CancellationToken.None));
        Assert.Equal("recording_already_linked", error.Code);
        Assert.Equal(other.Id, (await scope.Db.ProviderCatalogItems.SingleAsync()).TrackId);
    }

    [Fact]
    public async Task ConfirmAsync_RejectsExpiredCrossEntryAndChangedEvidence()
    {
        await using var scope = await Scope.CreateAsync("spotify");
        var candidate = Candidate("new-destination");
        var expired = scope.Token(candidate, DateTimeOffset.UtcNow.AddMinutes(-11));
        await Assert.ThrowsAsync<PlatformApiException>(() => scope.Review.ConfirmAsync(
            scope.UserId, scope.Playlist.Id, scope.Link.Id, scope.Entry.Id,
            expired, CancellationToken.None));

        var original = scope.Token(candidate);
        var another = scope.AddEntry("Another", "another-source");
        await scope.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<PlatformApiException>(() => scope.Review.ConfirmAsync(
            scope.UserId, scope.Playlist.Id, scope.Link.Id, another.Id,
            original, CancellationToken.None));

        var observation = await scope.Db.TrackObservations.SingleAsync(item =>
            item.Id == scope.Entry.TrackObservationId);
        observation.DurationSeconds = 203;
        observation.UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(2);
        await scope.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<PlatformApiException>(() => scope.Review.ConfirmAsync(
            scope.UserId, scope.Playlist.Id, scope.Link.Id, scope.Entry.Id,
            original, CancellationToken.None));
        Assert.Empty(await scope.Db.ProviderCatalogItems.ToListAsync());
    }

    [Fact]
    public async Task ConfirmAsync_SavesScopedChoiceWithoutChangingGlobalIdentity()
    {
        await using var scope = await Scope.CreateAsync("spotify");
        var token = scope.Token(Candidate("new-destination"));

        await scope.Review.ConfirmAsync(scope.UserId, scope.Playlist.Id,
            scope.Link.Id, scope.Entry.Id, token, CancellationToken.None);

        Assert.Empty(await scope.Db.ProviderCatalogItems.ToListAsync());
        var saved = Assert.Single(PlaylistMatchingProgress.Read(scope.Link.MatchingProgressJson)).Value;
        Assert.Equal("new-destination", saved.ExternalId);
        Assert.True(saved.ManualConfirmation);
        Assert.True(PlaylistMatchingProgress.CanReuse(saved, scope.Entry, scope.Link));
        Assert.Empty(await scope.Review.ListAsync(scope.UserId,
            scope.Playlist.Id, scope.Link.Id, CancellationToken.None));
    }

    [Fact]
    public async Task ConfirmAsync_ReusesVerifiedRecordingWithoutPromotingOriginalSource()
    {
        await using var scope = await Scope.CreateAsync("spotify");
        var canonicalId = scope.Entry.TrackId!.Value;
        scope.Entry.TrackId = null;
        var observation = await scope.Db.TrackObservations.SingleAsync();
        observation.TrackId = null;
        observation.MatchStatus = TrackMatchingStatuses.Pending;
        var mapping = new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = canonicalId, SourceType = "spotify", ExternalId = "new-destination", FactsJson = "{}" };
        scope.VerifyMapping(mapping);
        scope.Db.ProviderCatalogItems.Add(mapping);
        await scope.Db.SaveChangesAsync();
        var token = scope.Token(Candidate("new-destination"));

        await scope.Review.ConfirmAsync(scope.UserId, scope.Playlist.Id,
            scope.Link.Id, scope.Entry.Id, token, CancellationToken.None);

        Assert.Equal(canonicalId, observation.TrackId);
        Assert.Equal(canonicalId, (await scope.Db.PlaylistEntries.SingleAsync()).TrackId);
        Assert.Single(await scope.Db.ProviderCatalogItems.ToListAsync());
        Assert.False(await scope.Db.ProviderCatalogItems.AnyAsync(source => source.SourceType == "youtube"));
    }

    [Fact]
    public async Task ConfirmAsync_CreatesCanonicalFromSelectedRecordingWithManualOrigin()
    {
        await using var scope = await Scope.CreateAsync("spotify", relational: true);
        scope.Entry.TrackId = null;
        var observation = await scope.Db.TrackObservations.SingleAsync();
        observation.TrackId = null;
        observation.MatchStatus = TrackMatchingStatuses.Pending;
        await scope.Db.SaveChangesAsync();
        var token = scope.Token(Candidate("new-destination"));

        await scope.Review.ConfirmAsync(scope.UserId, scope.Playlist.Id,
            scope.Link.Id, scope.Entry.Id, token, CancellationToken.None);

        Assert.Equal("Confirmed recording during playlist review.", observation.ResolutionNotes);
        Assert.NotNull(observation.TrackId);
        Assert.Equal(observation.TrackId, (await scope.Db.PlaylistEntries.SingleAsync()).TrackId);
        var sources = await scope.Db.ProviderCatalogItems.ToListAsync();
        Assert.Empty(sources);
        var created = await scope.Db.Tracks.Include(track => track.ProviderItems).SingleAsync(track => track.Id == observation.TrackId);
        Assert.Contains("playlist-manual-review", created.VersionEvidence);
    }

    [Theory]
    [InlineData("existing")]
    [InlineData("provider-reuse")]
    [InlineData("isrc-reuse")]
    [InlineData("new")]
    public async Task CustomSpotifySearchAndConfirmation_StaysPrivateAndReusesTheOwnedChoice(string path)
    {
        await using var scope = await Scope.CreateAsync("spotify", relational: true);
        using var http = new HttpClient(new ReviewSpotifyHandler(collaboration: true));
        var review = await scope.WithSpotifyAsync(http);
        var originalTrackId = scope.Entry.TrackId!.Value;
        await PrepareManualPathAsync(scope, path);
        await scope.Db.SaveChangesAsync();
        var before = await ArtistEvidenceSnapshot.ReadAsync(scope.Db, includeTracks: false);
        var sourceCount = await scope.Db.ProviderCatalogItems.CountAsync();

        await SearchAndConfirmAsync(scope, review, scope.Entry);
        var trackId = (await scope.Db.PlaylistEntries.SingleAsync()).TrackId!.Value;
        if (path == "existing") Assert.Equal(originalTrackId, trackId);
        else Assert.NotEqual(originalTrackId, trackId);
        Assert.Equal(before, await ArtistEvidenceSnapshot.ReadAsync(scope.Db, includeTracks: false));
        Assert.Equal(sourceCount, await scope.Db.ProviderCatalogItems.CountAsync());

        var trackCount = await scope.Db.Tracks.CountAsync();
        var repeated = AddUnresolvedReviewEntry(scope);
        await scope.Db.SaveChangesAsync();
        await SearchAndConfirmAsync(scope, review, repeated);
        Assert.Equal(trackId, (await scope.Db.TrackObservations.SingleAsync(item => item.Id == repeated.TrackObservationId)).TrackId);
        Assert.Equal(trackCount, await scope.Db.Tracks.CountAsync());
        Assert.Equal(before, await ArtistEvidenceSnapshot.ReadAsync(scope.Db, includeTracks: false));
        Assert.Equal(sourceCount, await scope.Db.ProviderCatalogItems.CountAsync());
    }

    [Theory]
    [InlineData("existing")]
    [InlineData("provider-reuse")]
    [InlineData("isrc-reuse")]
    public async Task CustomSpotifyConfirmation_DoesNotPromoteSelectedArtistIdentity(string path)
    {
        await using var scope = await Scope.CreateAsync("spotify", relational: true);
        using var http = new HttpClient(new ReviewSpotifyHandler(collaboration: false));
        var review = await scope.WithSpotifyAsync(http);
        var originalTrackId = scope.Entry.TrackId!.Value;
        await PrepareManualPathAsync(scope, path);
        var artist = new Artist { Id = Guid.NewGuid(), Name = "Porter Robinson" };
        scope.Db.AddRange(artist, new ArtistProviderLink
        {
            Id = Guid.NewGuid(), ArtistId = artist.Id, Provider = "spotify", ExternalId = "different-stable-artist"
        }, new TrackArtistCredit
        {
            Id = Guid.NewGuid(), TrackId = originalTrackId, ArtistId = artist.Id,
            CreditedName = artist.Name, Position = 0, Role = TrackArtistRole.Primary
        });
        await scope.Db.SaveChangesAsync();
        var before = await ArtistEvidenceSnapshot.ReadAsync(scope.Db, includeTracks: false);
        await SearchAndConfirmAsync(scope, review, scope.Entry);
        Assert.Equal(before, await ArtistEvidenceSnapshot.ReadAsync(scope.Db, includeTracks: false));
        Assert.Empty(await scope.Db.ArtistReconciliationConflicts.ToArrayAsync());
    }

    [Theory]
    [InlineData("empty", true)]
    [InlineData("anonymous", true)]
    [InlineData("stable", true)]
    [InlineData("empty", false)]
    [InlineData("anonymous", false)]
    [InlineData("stable", false)]
    public async Task CustomSpotifyConfirmation_DestinationOnlyChoicePreservesSharedArtistEvidence(
        string credits, bool canonicalHasRecordingId)
    {
        await using var scope = await Scope.CreateAsync("spotify", relational: true);
        using var http = new HttpClient(new ReviewSpotifyHandler(collaboration: false));
        var review = await scope.WithSpotifyAsync(http);
        var track = scope.Entry.Track!;
        track.Isrc = canonicalHasRecordingId ? "USABC2400002" : null;
        if (credits != "empty")
            await new ArtistReconciliationService(scope.Db).ReconcileAsync(track,
                [new ArtistCreditMetadata { Name = "Porter Robinson", Provider = credits == "stable" ? "spotify" : null,
                    ExternalId = credits == "stable" ? "canonical-artist" : null }],
                "observation", DateTimeOffset.UtcNow, default);
        await scope.Db.SaveChangesAsync();
        var before = await ArtistEvidenceSnapshot.ReadAsync(scope.Db);

        // The real search pipeline signs the candidate's artist identities. A user
        // can select this credible recording even though its ISRC identifies B.
        var search = await review.SearchAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id,
            scope.Entry.Id, "Everything Goes On Porter Robinson", default);
        var choice = Assert.Single(search.Candidates);
        await review.ConfirmAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id,
            scope.Entry.Id, choice.CandidateToken, default);

        Assert.Equal(before, await ArtistEvidenceSnapshot.ReadAsync(scope.Db));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmAsync_LegacyStableIdDoesNotAuthorizeArtistPromotion(bool musicBrainz)
    {
        await using var scope = await Scope.CreateAsync("spotify", relational: true);
        var recordingId = Guid.NewGuid().ToString();
        scope.Entry.Track!.Isrc = musicBrainz ? null : "us-abc-24-00001";
        scope.Entry.Track.MbidRecording = musicBrainz ? recordingId : null;
        await scope.Db.SaveChangesAsync();
        var candidate = new TrackMatchSearchCandidate
        {
            CandidateSource = "spotify", ExternalId = "corroborated", Title = "Everything Goes On",
            Artist = "Porter Robinson", Isrc = musicBrainz ? null : "USABC2400001",
            MbidRecording = musicBrainz ? recordingId : null,
            ArtistIdentities = [new ArtistCreditMetadata { Name = "Porter Robinson", Provider = "spotify",
                ExternalId = "artist-one", ArtworkUrl = "https://images/artist-one" }]
        };
        await scope.Review.ConfirmAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id,
            scope.Entry.Id, scope.Token(candidate), default);
        Assert.Empty(await scope.Db.ArtistProviderLinks.ToListAsync());
        Assert.Empty(await scope.Db.TrackArtistCredits.ToListAsync());
        Assert.Empty(await scope.Db.ProviderCatalogItems.ToListAsync());
        Assert.Equal(candidate.ExternalId, Assert.Single(PlaylistMatchingProgress.Read(
            (await scope.Db.ServicePlaylistMappings.SingleAsync()).MatchingProgressJson)).Value.ExternalId);
    }

    private static async Task PrepareManualPathAsync(Scope scope, string path)
    {
        if (path != "existing")
        {
            scope.Entry.TrackId = null;
            scope.Entry.Track = null;
            scope.Entry.TrackObservation!.TrackId = null;
            scope.Entry.TrackObservation.Track = null;
            scope.Entry.TrackObservation.MatchStatus = TrackMatchingStatuses.Pending;
        }
        var track = await scope.Db.Tracks.Include(track => track.ProviderItems).SingleAsync();
        if (path == "provider-reuse")
            scope.Db.ProviderCatalogItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = track.Id, SourceType = "spotify", ExternalId = "new-destination", FactsJson = "{}" });
        if (path is "isrc-reuse" or "existing") track.Isrc = "USABC2400001";
    }

    private static PlaylistEntry AddUnresolvedReviewEntry(Scope scope)
    {
        var observation = new TrackObservation {  InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), OwnerUserId = scope.UserId, SourceType = "youtube", ExternalId = "second-source-video",
            Title = "Everything Goes On", Artist = "Porter Robinson", DurationSeconds = 160,
            MatchStatus = TrackMatchingStatuses.Pending,
            PrivateInputJson = JsonSerializer.Serialize(new TrackObservationMetadata { Description = "" })
         };
        var entry = new PlaylistEntry { OwnerUserId = scope.Playlist.UserId,
            Id = Guid.NewGuid(), PlaylistId = scope.Playlist.Id, TrackObservation = observation,
            TrackObservationId = observation.Id, Position = 1
        };
        scope.Db.PlaylistEntries.Add(entry);
        return entry;
    }

    private static async Task SearchAndConfirmAsync(Scope scope, PlaylistUnmatchedReviewService review, PlaylistEntry entry)
    {
        var search = await review.SearchAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id,
            entry.Id, "Everything Goes On Porter Robinson", CancellationToken.None);
        var choice = Assert.Single(search.Candidates);
        await review.ConfirmAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id,
            entry.Id, choice.CandidateToken, CancellationToken.None);
        // The retained entry can retry its scoped confirmation. If reconciliation
        // merged this entry away, its old token must not authorize the survivor.
        var artists = await ArtistEvidenceSnapshot.ReadAsync(scope.Db);
        var mappings = await scope.Db.ProviderCatalogItems.AsNoTracking().OrderBy(source => source.Id)
            .Select(source => new { source.Id, source.TrackId, source.SourceType, source.ExternalId }).ToArrayAsync();
        var progress = (await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync()).MatchingProgressJson;
        if (await scope.Db.PlaylistEntries.AnyAsync(item => item.Id == entry.Id))
            await review.ConfirmAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id,
                entry.Id, choice.CandidateToken, CancellationToken.None);
        else
        {
            var replay = await Assert.ThrowsAsync<PlatformApiException>(() => review.ConfirmAsync(
                scope.UserId, scope.Playlist.Id, scope.Link.Id, entry.Id, choice.CandidateToken, CancellationToken.None));
            Assert.Equal("unmatched_entry_not_found", replay.Code);
        }
        Assert.Equal(artists, await ArtistEvidenceSnapshot.ReadAsync(scope.Db));
        Assert.Equal(mappings, await scope.Db.ProviderCatalogItems.AsNoTracking().OrderBy(source => source.Id)
            .Select(source => new { source.Id, source.TrackId, source.SourceType, source.ExternalId }).ToArrayAsync());
        Assert.Equal(progress, (await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync()).MatchingProgressJson);
    }

    private sealed class ReviewSpotifyHandler(bool collaboration) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var path = request.RequestUri!.AbsolutePath;
            Assert.Contains(path, new[] { "/v1/me", "/v1/search", "/v1/artists/artist-one", "/v1/artists/artist-two" });
            var body = path == "/v1/me" ? "{\"id\":\"account\"}"
                : path.StartsWith("/v1/artists/", StringComparison.Ordinal) ? JsonSerializer.Serialize(new
                {
                    id = path.Split('/').Last(),
                    name = path.EndsWith("artist-one", StringComparison.Ordinal) ? "Porter Robinson" : "Guest",
                    images = new[] { new { url = $"https://images.example/{path.Split('/').Last()}.jpg" } }
                })
                : JsonSerializer.Serialize(new
            {
                tracks = new { items = new[] { new
                {
                    id = "new-destination", type = "track", name = "Everything Goes On", duration_ms = 160000,
                    external_ids = new { isrc = "USABC2400001" },
                    artists = (collaboration ? new[] { "Porter Robinson", "Guest" } : ["Porter Robinson"])
                        .Select((name, index) => new
                        {
                            id = index == 0 ? "artist-one" : "artist-two", name,
                            external_urls = new { spotify = $"https://open.spotify.com/artist/artist-{(index == 0 ? "one" : "two")}" }
                        })
                } } }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public void Assessment_AcceptsDurationDifferenceButReportsVersionConflict()
    {
        var evidence = new TrackObservation { OwnerUserId = 1,  InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "video",
            Title = "Everything Goes On", Artist = "Porter Robinson",
            DurationSeconds = 160, MatchStatus = TrackMatchingStatuses.Pending
         };
        var duration = PlaylistDestinationIdentityResolver.Assess(ObservationInput.Read(evidence, evidence.OwnerUserId, DateTimeOffset.UtcNow)!,
            [Candidate("spotify", duration: 202)], new TrackMatchingOptions());
        Assert.NotNull(duration.Accepted);
        Assert.Equal(42, duration.Accepted.DurationDifferenceSeconds);
        var empty = PlaylistDestinationIdentityResolver.Assess(ObservationInput.Read(evidence, evidence.OwnerUserId, DateTimeOffset.UtcNow)!, [], new TrackMatchingOptions());
        Assert.Contains("No results", empty.Reason);
        var version = PlaylistDestinationIdentityResolver.Assess(ObservationInput.Read(evidence, evidence.OwnerUserId, DateTimeOffset.UtcNow)!,
            [Candidate("spotify", "Everything Goes On (Live)", 160)], new TrackMatchingOptions());
        Assert.Contains("different version", version.Reason);
    }

    [Fact]
    public void ReviewCandidates_CollapseEquivalentCatalogReleasesButKeepDifferentVersions()
    {
        var evidence = new TrackObservation { OwnerUserId = 1,  InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "video",
            Title = "Song", Artist = "Artist", DurationSeconds = 180,
            MatchStatus = TrackMatchingStatuses.Pending
         };
        var options = new TrackMatchingOptions();
        var candidates = new[]
        {
            new TrackMatchSearchCandidate { CandidateSource = "spotify", ExternalId = "album",
                Title = "Song", Artist = "Artist", ArtistCredits = ["Artist"],
                DurationSeconds = 180, Isrc = "USABC2400001" },
            new TrackMatchSearchCandidate { CandidateSource = "spotify", ExternalId = "single",
                Title = "Song", Artist = "Artist", ArtistCredits = ["Artist"],
                DurationSeconds = 181, Isrc = "USABC2400001" },
            new TrackMatchSearchCandidate { CandidateSource = "spotify", ExternalId = "live",
                Title = "Song (Live)", Artist = "Artist", ArtistCredits = ["Artist"],
                DurationSeconds = 181, Isrc = "USABC2400001" }
        };
        var assessment = PlaylistDestinationIdentityResolver.Assess(ObservationInput.Read(evidence, evidence.OwnerUserId, DateTimeOffset.UtcNow)!, candidates, options);

        var review = PlaylistDestinationIdentityResolver.DistinctReviewCandidates(assessment.Ranked, options);

        Assert.Equal(2, review.Count);
        Assert.Contains(review, candidate => candidate.Candidate.ExternalId == "live");
    }

    [Fact]
    public void Assessment_NamesMissingFeaturedArtistInCreditConflict()
    {
        var source = new TrackObservation { OwnerUserId = 1,  InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "video",
            Title = "Together Forever ft. Rythm", Artist = "Exyl",
            DurationSeconds = 195, MatchStatus = TrackMatchingStatuses.Pending
         };
        var result = new TrackMatchSearchCandidate
        {
            CandidateSource = "spotify", ExternalId = "spotify-track",
            Title = "Together Forever", Artist = "Exyl", ArtistCredits = ["Exyl"],
            DurationSeconds = 195
        };

        var assessment = PlaylistDestinationIdentityResolver.Assess(ObservationInput.Read(source, source.OwnerUserId, DateTimeOffset.UtcNow)!,
            [result], new TrackMatchingOptions());

        Assert.Equal("Source credits Exyl, Rythm; this result credits Exyl.", assessment.Reason);
    }
}

public abstract partial class PlaylistUnmatchedReviewTestBase
{
    protected static TrackMatchSearchCandidate Candidate(string externalId,
        string title = "Everything Goes On", int duration = 160) => new()
    {
        CandidateSource = "spotify", ExternalId = externalId,
        Title = title, Artist = "Porter Robinson", ArtistCredits = ["Porter Robinson"],
        DurationSeconds = duration
    };

    protected sealed class SqliteReviewDbContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            // SQLite cannot compare DateTimeOffset columns. This test-only UTC
            // tick mapping lets the unmodified production lease query execute.
            builder.Entity<Playlist>().Property(item => item.SyncLeaseExpiresAt)
                .HasConversion(value => value.HasValue ? (long?)value.Value.UtcTicks : null,
                    value => value.HasValue ? new DateTimeOffset(value.Value, TimeSpan.Zero) : null);
        }
    }

    protected sealed partial class Scope : IAsyncDisposable
    {
        public void VerifyMapping(ProviderCatalogItem mapping, string title = "Everything Goes On", string artist = "Porter Robinson")
        {
            CatalogFixture.Verify(mapping, new ProviderCatalogFacts { Title = title, Artist = artist, DurationSeconds = 160 });
        }
        private readonly IDataProtectionProvider _protector = new EphemeralDataProtectionProvider();
        private readonly SqliteConnection? _connection;
        private readonly PostgresTestSchema? _schema;
        private Scope(ApplicationDbContext db, Playlist playlist,
            ServicePlaylistMapping link, PlaylistEntry entry, int userId, SqliteConnection? connection, PostgresTestSchema? schema)
        {
            Db = db; Playlist = playlist; Link = link; Entry = entry; UserId = userId;
            _connection = connection;
            _schema = schema;
            Review = CreateReview(db);
        }

        public ApplicationDbContext Db { get; }
        public Playlist Playlist { get; }
        public ServicePlaylistMapping Link { get; }
        public PlaylistEntry Entry { get; }
        public int UserId { get; }
        public PlaylistUnmatchedReviewService Review { get; }

        public async Task<PlaylistUnmatchedReviewService> WithSpotifyAsync(HttpClient http)
        {
            http.BaseAddress = new Uri("https://api.spotify.com");
            var encryption = new TokenEncryptionService(_protector);
            var account = await Db.ConnectedServiceAccounts.SingleAsync();
            account.EncryptedAccessToken = encryption.Encrypt("test-access-token");
            account.TokenExpiresAt = DateTime.UtcNow.AddHours(1);
            var metadata = TrackObservationParser.ReadMetadata(ObservationInput.Read(Entry.TrackObservation, UserId, DateTimeOffset.UtcNow)!)!;
            metadata.Description = "";
            Entry.TrackObservation!.PrivateInputJson = JsonSerializer.Serialize(metadata);
            await Db.SaveChangesAsync();
            var api = new SpotifyApiClient(http, Options.Create(new SpotifyOptions()), new SpotifyRetryDelay());
            var tokens = new SpotifyTokenManager(Db, api, encryption, TimeProvider.System, null!);
            return new PlaylistUnmatchedReviewService(Db, api, tokens, [], null!,
                new TrackMatchingService(Db, [], NullLogger<TrackMatchingService>.Instance),
                new PlaylistCanonicalReconciliationService(Db), Options.Create(new TrackMatchingOptions()), _protector,
                new PlaylistSyncCoordinator(Db, [], [], TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance));
        }

        public static async Task<Scope> CreateAsync(string service, bool relational = false, bool postgres = false,
            bool reusableSchema = true)
        {
            const int userId = 5801;
            SqliteConnection? connection = null;
            var builder = new DbContextOptionsBuilder<ApplicationDbContext>();
            if (relational)
            {
                connection = new SqliteConnection($"Data Source=review-{Guid.NewGuid():N};Mode=Memory;Cache=Shared");
                await connection.OpenAsync();
                builder.UseSqlite(connection.ConnectionString);
            }
            else builder.UseInMemoryDatabase(Guid.NewGuid().ToString());
            var schema = postgres ? await PostgresTestSchema.CreateAsync(reusable: reusableSchema) : null;
            var db = schema?.Db ?? (relational
                ? new SqliteReviewDbContext(builder.Options) : new ApplicationDbContext(builder.Options));
            if (relational) await db.Database.EnsureCreatedAsync();
            var now = DateTimeOffset.UtcNow;
            var playlist = new Playlist
            {
                Id = Guid.NewGuid(), UserId = userId, Name = "Løb",
                CreatedAt = now, UpdatedAt = now
            };
            var account = new ConnectedServiceAccount
            {
                Id = 51, UserId = userId, Service = service,
                ExternalAccountId = "account", ConnectionState = "connected",
                TokenExpiresAt = DateTime.UtcNow.AddHours(1)
            };
            var link = new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = userId,
                Service = service, ServicePlaylistId = "playlist",
                ConnectedServiceAccountId = account.Id,
                ExternalAccountId = account.ExternalAccountId,
                SyncMode = "bidirectional", State = "active"
            };
            var track = new Track {
                Id = Guid.NewGuid() };
            var observation = new TrackObservation {  InputKind = ObservationInputKind.Private,
                Id = Guid.NewGuid(), OwnerUserId = userId, SourceType = service == "youtube" ? "spotify" : "youtube",
                ExternalId = "source-video",
                Title = "Everything Goes On", Artist = "Porter Robinson", DurationSeconds = 160,
                MatchStatus = TrackMatchingStatuses.Matched, TrackId = track.Id,
                PrivateInputJson = JsonSerializer.Serialize(new TrackObservationMetadata
                { OriginalTitle = "Original source video title", OriginalArtist = "Porter Robinson" }),
                UpdatedAt = now
             };
            var entry = new PlaylistEntry { OwnerUserId = playlist.UserId,
                Id = Guid.NewGuid(), PlaylistId = playlist.Id, TrackId = track.Id,
                TrackObservationId = observation.Id, Position = 0, AddedAt = now
            };
            var user = TestUserFactory.Create(userId, "playlist-review@example.com");
            db.AddRange(user, playlist, account, link, track, observation, entry);
            await db.SaveChangesAsync();
            return new Scope(db, playlist, link, entry, userId, connection, schema);
        }

        public PlaylistUnmatchedReviewService CreateReview(ApplicationDbContext db)
            => new(db, null!, null!, [], null!,
                new TrackMatchingService(db, [], NullLogger<TrackMatchingService>.Instance),
                new PlaylistCanonicalReconciliationService(db), Options.Create(new TrackMatchingOptions()), _protector,
                new PlaylistSyncCoordinator(db, [], [], TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance));

        public ApplicationDbContext NewContext(params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors)
        {
            if (_schema is not null)
                return new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                    .UseNpgsql(Db.Database.GetConnectionString(), options => options.EnableRetryOnFailure(maxRetryCount: 1))
                    .AddInterceptors(interceptors).Options);
            if (_connection is not null)
                return new SqliteReviewDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                    .UseSqlite(_connection.ConnectionString).AddInterceptors(interceptors).Options);
            throw new InvalidOperationException("Separate contexts in these tests require a relational database.");
        }

        public PlaylistEntry AddEntry(string name, string sourceId)
        {
            var track = new Track {  Id = Guid.NewGuid() };
            var observation = new TrackObservation {  InputKind = ObservationInputKind.Private,
                Id = Guid.NewGuid(), OwnerUserId = UserId, SourceType = "youtube", ExternalId = sourceId,
                Title = name, TrackId = track.Id, MatchStatus = TrackMatchingStatuses.Matched
             };
            var entry = new PlaylistEntry { OwnerUserId = Playlist.UserId,
                Id = Guid.NewGuid(), PlaylistId = Playlist.Id, TrackId = track.Id,
                TrackObservationId = observation.Id, Position = 1
            };
            Db.AddRange(track, observation, entry);
            return entry;
        }

        public async Task<PlaylistUnmatchedReviewService> SearchReviewAsync(HttpClient http, YouTubeService? youtube = null)
        {
            var encryption = new TokenEncryptionService(_protector);
            var account = await Db.ConnectedServiceAccounts.SingleAsync();
            account.EncryptedAccessToken = encryption.Encrypt("test-token");
            var source = Entry.TrackObservation;
            if (source is not null)
            {
                var metadata = TrackObservationParser.ReadMetadata(ObservationInput.Read(source, source.OwnerUserId, DateTimeOffset.UtcNow)!)!;
                metadata.Description = "";
                source.PrivateInputJson = JsonSerializer.Serialize(metadata);
            }
            await Db.SaveChangesAsync();
            var options = Options.Create(new Cantaro.Api.Configuration.SpotifyOptions
                { ClientId = "client", ClientSecret = "secret" });
            var api = new Cantaro.Api.Services.Spotify.SpotifyApiClient(http, options, new NoDelay());
            var tokens = new Cantaro.Api.Services.Spotify.SpotifyTokenManager(
                Db, api, encryption, TimeProvider.System, null!);
            var search = new Cantaro.Api.Services.Spotify.SpotifySearchProvider(api,
                new Cantaro.Api.Services.Spotify.SpotifyCatalogTokenProvider(api, options,
                    TimeProvider.System, new Cantaro.Api.Services.Spotify.SpotifyCatalogTokenCache()));
            return new PlaylistUnmatchedReviewService(Db, api, tokens, [search], youtube!,
                new TrackMatchingService(Db, [], NullLogger<TrackMatchingService>.Instance),
                new PlaylistCanonicalReconciliationService(Db), Options.Create(new TrackMatchingOptions()), _protector,
                new PlaylistSyncCoordinator(Db, [], [], TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance));
        }

        public string Token(TrackMatchSearchCandidate candidate, DateTimeOffset? issuedAt = null, Guid? entryId = null)
        {
            var targetId = entryId ?? Entry.Id;
            var entry = Db.PlaylistEntries.AsNoTracking().Include(item => item.TrackObservation).ThenInclude(observation => observation!.ProviderCatalogItem)
                .Include(item => item.Track).ThenInclude(track => track!.ProviderItems).Single(item => item.Id == targetId);
            var fingerprint = (string)typeof(PlaylistUnmatchedReviewService)
                .GetMethod("Fingerprint", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [entry])!;
            var proof = new
            {
                UserId, PlaylistId = Playlist.Id, MappingId = Link.Id,
                EntryId = targetId, ConnectedServiceAccountId = Link.ConnectedServiceAccountId,
                ExternalAccountId = Link.ExternalAccountId, Service = Link.Service,
                ServicePlaylistId = Link.ServicePlaylistId,
                TokenVersion = Db.ConnectedServiceAccounts.Single(account => account.Id == Link.ConnectedServiceAccountId).TokenVersion,
                Fingerprint = fingerprint, Candidate = candidate,
                IssuedAt = issuedAt ?? DateTimeOffset.UtcNow
            };
            return _protector.CreateProtector("Cantaro.PlaylistSync.MatchReview.v1")
                .Protect(JsonSerializer.Serialize(proof));
        }

        public async ValueTask DisposeAsync()
        {
            if (_schema is not null) await _schema.DisposeAsync();
            else await Db.DisposeAsync();
            if (_connection is not null) await _connection.DisposeAsync();
        }
    }
}
