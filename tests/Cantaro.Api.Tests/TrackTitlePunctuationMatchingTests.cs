using System.Text.Json;
using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public class TrackTitlePunctuationMatchingTests
{
    private const string BellionVideoTitle = "Jon Bellion - Simple and Sweet";
    private const string BellionCatalogTitle = "Simple & Sweet";
    private const string AdoVideoTitle = "【Ado】私は最強 (ウタ from ONE PIECE FILM RED)";
    private const string AdoCatalogTitle = "私は最強 - ウタ from ONE PIECE FILM RED";

    [Theory]
    [InlineData(BellionVideoTitle, BellionCatalogTitle, "Jon Bellion", 191, 171, false)]
    [InlineData(BellionVideoTitle, BellionCatalogTitle, "Jon Bellion", 191, 171, true)]
    [InlineData(AdoVideoTitle, AdoCatalogTitle, "Ado", 270, 257, false)]
    [InlineData(AdoVideoTitle, AdoCatalogTitle, "Ado", 270, 257, true)]
    public void Evaluate_MatchesEquivalentTitlePunctuationAndKeepsActualDurations(
        string videoTitle, string catalogTitle, string artist, int videoSeconds, int catalogSeconds, bool reverse)
    {
        var video = YouTube(videoTitle, artist, videoSeconds);
        var catalog = Spotify(catalogTitle, artist, catalogSeconds);
        var (observation, destination) = reverse ? (catalog, video) : (video, catalog);

        var decision = TrackMatchDecisionEngine.Evaluate(observation, [Candidate(destination)], new()).Decision;

        Assert.Equal(TrackMatchingStatuses.Matched, decision.MatchStatus);
        var accepted = Assert.IsType<TrackMatchScoredCandidate>(decision.AcceptedCandidate);
        Assert.Equal(destination.ExternalId, accepted.Candidate.ExternalId);
        Assert.Equal(observation.DurationSeconds, accepted.ObservationDurationSeconds);
        Assert.Equal(destination.DurationSeconds, accepted.Candidate.DurationSeconds);
        Assert.Equal(videoSeconds - catalogSeconds, accepted.DurationDifferenceSeconds);
    }

    [Theory]
    [InlineData("私は最強 - ウタ from ONE PIECE FILM GOLD", "Ado", null, null)]
    [InlineData(AdoCatalogTitle, "Other Artist", null, null)]
    [InlineData(AdoCatalogTitle + " (Live)", "Ado", null, null)]
    [InlineData(AdoCatalogTitle, "Ado", "JPABC2400001", "JPABC2400002")]
    public void Score_RejectsConflictingEvidenceAcrossTitleFormats(
        string catalogTitle, string artist, string? videoIsrc, string? catalogIsrc)
    {
        var observation = YouTube(AdoVideoTitle, "Ado", 270, videoIsrc);
        var candidate = Candidate(Spotify(catalogTitle, artist, 257, catalogIsrc));

        Assert.False(TrackMatchScorer.Score(observation, candidate, new()).IsAutoMatchEligible);
    }

    [Fact]
    public void Evaluate_KeepsCompetingRecordingsAmbiguousDespiteEquivalentTitlePunctuation()
    {
        var observation = YouTube(BellionVideoTitle, "Jon Bellion", 191);
        var first = Spotify(BellionCatalogTitle, "Jon Bellion", 171, "USABC2400001");
        var second = Spotify(BellionCatalogTitle, "Jon Bellion", 175, "USABC2400002") with
        {
            ExternalId = "second-recording"
        };

        var assessment = TrackMatchDecisionEngine.Evaluate(observation, [Candidate(first), Candidate(second)], new());

        Assert.Equal(TrackMatchingStatuses.Ambiguous, assessment.Decision.MatchStatus);
        Assert.Null(assessment.Decision.AcceptedCandidate);
        Assert.Equal(2, assessment.Ranked.Count);
        Assert.All(assessment.Ranked, candidate => Assert.True(candidate.IsAutoMatchEligible));
    }

    private static ObservationInput YouTube(string title, string artist, int seconds, string? isrc = null) => new()
    {
        SourceType = "youtube",
        ExternalId = "video",
        Title = title,
        Artist = artist,
        DurationSeconds = seconds,
        Metadata = new TrackObservationMetadata { OriginalTitle = title, ChannelTitle = artist, Isrc = isrc }
    };

    private static ObservationInput Spotify(string title, string artist, int seconds, string? isrc = null) => new()
    {
        SourceType = "spotify",
        ExternalId = "recording",
        Title = title,
        Artist = artist,
        DurationSeconds = seconds,
        Metadata = new TrackObservationMetadata { Isrc = isrc }
    };

    private static TrackMatchSearchCandidate Candidate(ObservationInput track) => new()
    {
        CandidateSource = track.SourceType,
        ExternalId = track.ExternalId,
        Title = track.Title,
        Artist = track.Artist,
        ArtistCredits = [track.Artist!],
        DurationSeconds = track.DurationSeconds,
        Isrc = track.Metadata.Isrc,
        RawMetadata = JsonSerializer.Serialize(track.Metadata)
    };
}
