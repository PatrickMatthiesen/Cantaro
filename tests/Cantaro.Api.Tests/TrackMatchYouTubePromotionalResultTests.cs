using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public class TrackMatchYouTubePromotionalResultTests
{
    private static readonly TrackMatchingOptions Options = new();

    [Fact]
    public void Assess_SelectsTheRecordingWhenTheSearchAlsoReturnsTheStadiumTrailer()
    {
        var source = SpotifyTrack("FATHER FIGURE");
        var trailer = YouTubeVideo("stadium-trailer", "FATHER FIGURE (Stadium Trailer)",
            "Jon Bellion - FATHER FIGURE (Stadium Trailer)", 107);
        var musicVideo = YouTubeVideo("music-video", "FATHER FIGURE",
            "Jon Bellion - FATHER FIGURE (Official Music Video)", 257);

        var trailerOnly = PlaylistDestinationIdentityResolver.Assess(source, [trailer], Options);
        var scoredTrailer = Assert.Single(trailerOnly.Ranked);
        Assert.Equal(1m, scoredTrailer.TitleSimilarity);
        Assert.Equal(1m, scoredTrailer.ArtistSimilarity);
        Assert.Equal(124, scoredTrailer.DurationDifferenceSeconds);
        Assert.False(scoredTrailer.IsAutoMatchEligible);
        Assert.Null(trailerOnly.Accepted);
        Assert.Equal("This YouTube result is labeled as a trailer, teaser, or promotional clip.", trailerOnly.Reason);

        var result = PlaylistDestinationIdentityResolver.Assess(source, [trailer, musicVideo], Options);

        Assert.Equal("music-video", result.Accepted?.Candidate.ExternalId);
        Assert.Equal(1m, result.Accepted?.Score);
    }

    [Theory]
    [InlineData("FATHER FIGURE", "Jon Bellion - FATHER FIGURE [Official Music Video Teaser #2]")]
    [InlineData("FATHER FIGURE", "Jon Bellion - FATHER FIGURE | Promotional Clip")]
    [InlineData("FATHER FIGURE", "Jon Bellion - FATHER FIGURE — Official Trailer")]
    [InlineData("FATHER FIGURE", "Jon Bellion - FATHER FIGURE Stadium Trailer")]
    [InlineData("FATHER FIGURE", "Jon Bellion - FATHER FIGURE (Official Teaser) [HD]")]
    [InlineData("FATHER FIGURE Announcement", "Jon Bellion - FATHER FIGURE Announcement (Official Promo)")]
    [InlineData("FATHER FIGURE Promo Clip", null)]
    [InlineData("FATHER FIGURE (Teaser)", null)]
    public void Score_BlocksPromotionalResultsEvenWhenDurationAndRecordingIdMatch(string title, string? originalTitle)
    {
        const string isrc = "USABC2400001";
        var source = SpotifyTrack("FATHER FIGURE") with { Metadata = new TrackObservationMetadata { Isrc = isrc } };
        var candidate = YouTubeVideo("promo", title, originalTitle, 231, isrc: isrc);

        var result = TrackMatchScorer.Score(source, candidate, Options);

        Assert.False(result.IsAutoMatchEligible);
        Assert.False(result.HasConfirmedRecordingIdentity);
        Assert.Equal(YouTubeCandidatePresentation.PromotionalReason, result.SemanticExplanation);
        Assert.Equal(YouTubeCandidatePresentation.PromotionalReason, PlaylistDestinationIdentityResolver.DescribeCandidate(result, Options));
    }

    [Theory]
    [InlineData("Trailer", "Trailer", "Jon Bellion - Trailer (Official Music Video)", 231)]
    [InlineData("Stadium Trailer", "Stadium Trailer", "Jon Bellion - Stadium Trailer (Official Audio)", 231)]
    [InlineData("Trailer Park", "Trailer Park", "Jon Bellion - Trailer Park (Official Music Video)", 231)]
    [InlineData("Video Games Preview", "Video Games Preview", "Jon Bellion - Video Games Preview (Official Music Video)", 231)]
    [InlineData("Goodbye (Teaser)", "Goodbye (Teaser)", "Jon Bellion - Goodbye (Teaser) (Official Audio)", 231)]
    [InlineData("FATHER FIGURE", "FATHER FIGURE", "Jon Bellion - FATHER FIGURE (Official Lyric Video)", 257)]
    [InlineData("FATHER FIGURE", "FATHER FIGURE", "Jon Bellion - FATHER FIGURE (Official Music Video)", 600)]
    [InlineData("Intro", "Intro", "Jon Bellion - Intro (Official Video)", 15)]
    public void Score_AllowsRealSongTitlesAndNeutralVideoFormats(
        string sourceTitle, string title, string originalTitle, int duration)
    {
        var result = TrackMatchScorer.Score(SpotifyTrack(sourceTitle),
            YouTubeVideo("recording", title, originalTitle, duration), Options);

        Assert.True(result.IsAutoMatchEligible, result.AutoMatchEligibilityReason);
        Assert.Equal(1m, result.Score);
    }

    [Theory]
    [InlineData("FATHER FIGURE (Live)", "Jon Bellion", "version or playback speed")]
    [InlineData("FATHER FIGURE (Sped Up)", "Jon Bellion", "version or playback speed")]
    [InlineData("FATHER FIGURE", "Other Artist", "credits")]
    public void Score_KeepsExistingVersionAndCreditChecks(string title, string artist, string reviewReason)
    {
        var result = TrackMatchScorer.Score(SpotifyTrack("FATHER FIGURE"),
            YouTubeVideo("other-recording", title, $"{artist} - {title}", 231, artist), Options);

        Assert.False(result.IsAutoMatchEligible);
        Assert.Contains(reviewReason, PlaylistDestinationIdentityResolver.DescribeCandidate(result, Options)!);
    }

    private static ObservationInput SpotifyTrack(string title) => new()
    {
        SourceType = "spotify", ExternalId = "source-track", Title = title, Artist = "Jon Bellion", DurationSeconds = 231
    };

    private static TrackMatchSearchCandidate YouTubeVideo(
        string id, string title, string? originalTitle, int duration, string artist = "Jon Bellion", string? isrc = null) => new()
    {
        CandidateSource = "youtube", ExternalId = id, Title = title, Artist = artist, DurationSeconds = duration, Isrc = isrc,
        RawMetadata = JsonSerializer.Serialize(new TrackObservationMetadata
        {
            SourceType = "youtube", ExternalId = id, Title = title, Artist = artist, DurationSeconds = duration,
            OriginalTitle = originalTitle, OriginalArtist = artist, ChannelTitle = artist
        })
    };
}
