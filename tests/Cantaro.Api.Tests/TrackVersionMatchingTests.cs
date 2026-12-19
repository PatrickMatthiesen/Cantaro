using Cantaro.Api.Configuration;
using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public class TrackVersionMatchingTests
{
    [Theory]
    [InlineData("Where I Belong", "Where I Belong (VIP)", "Where I Belong (VIP)")]
    [InlineData("CLOSER", "CLOSER (Royal Ver.)", "CLOSER (Royal Ver.)")]
    [InlineData("CLOSER", "CLOSER -English Ver.-", "CLOSER (English Version)")]
    [InlineData("CLOSER (Royal Ver.)", "CLOSER -English Ver.-", "CLOSER (English Version)")]
    [InlineData("星の消えた夜に -rit. ver.", "星の消えた夜に -rit. ver. (\"Walpurgisnacht\" Live at TOKYO GARDEN THEATER)", "星の消えた夜に -rit. ver. (\"Walpurgisnacht\" Live at TOKYO GARDEN THEATER)")]
    [InlineData("LUXURY", "LUXURY (Live from Forest Hills)", "LUXURY - Live from Forest Hills")]
    [InlineData("ninelie", "ninelie [TV-size]", "ninelie - TV Size")]
    [InlineData("ninelie", "ninelie - TV-size", "ninelie (TV Size)")]
    public void Evaluate_SelectsTheRecordingWithCompatibleVersionMarkers(
        string otherVersion, string markedYouTubeTitle, string markedSpotifyTitle)
    {
        var candidates = new[]
        {
            Candidate("other", otherVersion),
            Candidate("marked", markedSpotifyTitle)
        };

        AssertSelection(otherVersion, "other");
        AssertSelection(markedYouTubeTitle, "marked");

        void AssertSelection(string title, string expectedId)
        {
            var assessment = TrackMatchDecisionEngine.Evaluate(
                new ObservationInput
                {
                    SourceType = "youtube",
                    ExternalId = "video",
                    Title = $"Example Artist - {title}",
                    Artist = "Example Artist",
                    DurationSeconds = 200
                },
                candidates,
                new TrackMatchingOptions());

            Assert.Equal(TrackMatchingStatuses.Matched, assessment.Decision.MatchStatus);
            Assert.Equal(expectedId, assessment.Decision.AcceptedCandidate?.Candidate.ExternalId);
            var rejected = Assert.Single(assessment.Ranked, candidate => candidate.Candidate.ExternalId != expectedId);
            Assert.False(rejected.HasCompatibleSemantics);
            Assert.False(rejected.IsAutoMatchEligible);
        }
    }

    [Fact]
    public void Evaluate_SelectsFullNinelieOverTheTvCutWithTheSameCredits()
    {
        var observation = new ObservationInput
        {
            SourceType = "youtube",
            ExternalId = "video",
            Title = "Aimer - Ninelie",
            Artist = "Aimer",
            DurationSeconds = 275,
            Metadata = new TrackObservationMetadata
            {
                OriginalTitle = "Aimer - Ninelie",
                SearchArtist = "Aimer, Chelly"
            }
        };
        var assessment = TrackMatchDecisionEngine.Evaluate(
            observation,
            [NinelieCandidate("full", "ninelie", 261), NinelieCandidate("tv", "ninelie (TV size)", 92)],
            new TrackMatchingOptions());

        Assert.Equal(TrackMatchingStatuses.Matched, assessment.Decision.MatchStatus);
        Assert.Equal("full", assessment.Decision.AcceptedCandidate?.Candidate.ExternalId);
        var shorterCut = Assert.Single(assessment.Ranked, candidate => candidate.Candidate.ExternalId == "tv");
        Assert.True(shorterCut.HasEquivalentArtistCredits);
        Assert.False(shorterCut.HasCompatibleSemantics);
        Assert.False(shorterCut.IsAutoMatchEligible);

        static TrackMatchSearchCandidate NinelieCandidate(string id, string title, int duration) => new()
        {
            CandidateSource = "spotify",
            ExternalId = id,
            Title = title,
            Artist = "Aimer, Chelly",
            ArtistCredits = ["Aimer", "Chelly"],
            DurationSeconds = duration
        };
    }

    [Fact]
    public void Evaluate_RejectsSimpleAndSweetFromADifferentVenue()
    {
        var observation = YouTubeObservation(
            "Simple & Sweet (Live From Cove City)",
            "Jon Bellion",
            "Jon Bellion - Simple & Sweet (Live From Cove City)",
            "Jon Bellion",
            773);
        var assessment = TrackMatchDecisionEngine.Evaluate(
            observation,
            [Candidate("forest-hills", "SIMPLE & SWEET - Live from Forest Hills", "Jon Bellion", 391)],
            new TrackMatchingOptions());

        Assert.Null(assessment.Decision.AcceptedCandidate);
        var rejected = Assert.Single(assessment.Ranked);
        Assert.False(rejected.HasCompatibleSemantics);
        Assert.False(rejected.IsAutoMatchEligible);
        Assert.Equal(["live", "live-venue:cove city"], rejected.ObservationMetadata.VersionMarkers);
        Assert.Equal(["live", "live-venue:forest hills"], rejected.CandidateMetadata.VersionMarkers);
    }

    [Fact]
    public void Evaluate_MatchesLuxuryAtTheSameVenueAcrossTitleFormats()
    {
        var observation = YouTubeObservation(
            "LUXURY (Live from Forest Hills)",
            "Jon Bellion",
            "Jon Bellion - LUXURY (Live from Forest Hills)",
            "Jon Bellion",
            200);
        var assessment = TrackMatchDecisionEngine.Evaluate(
            observation,
            [
                Candidate("studio", "LUXURY", "Jon Bellion", 200),
                Candidate("forest-hills", "LUXURY - Live from Forest Hills", "Jon Bellion", 200)
            ],
            new TrackMatchingOptions());

        Assert.Equal(TrackMatchingStatuses.Matched, assessment.Decision.MatchStatus);
        Assert.Equal("forest-hills", assessment.Decision.AcceptedCandidate?.Candidate.ExternalId);
    }

    [Fact]
    public void Evaluate_MatchesAimerQuotedVersionToItsStudioRecording()
    {
        var observation = YouTubeObservation(
            "星の消えた夜に -rit. ver.",
            "Aimer",
            "Aimer「星の消えた夜に -rit. ver.-」MUSIC VIDEO(new album『星の消えた夜に』now on sale）",
            "Aimer Official YouTube Channel",
            365);
        var assessment = TrackMatchDecisionEngine.Evaluate(
            observation,
            [
                Candidate("studio", "星の消えた夜に -rit. ver.-", "Aimer", 362),
                Candidate("walpurgisnacht",
                    "星の消えた夜に -rit. ver.- (\"Walpurgisnacht\" Live at TOKYO GARDEN THEATER)", "Aimer", 371)
            ],
            new TrackMatchingOptions());

        Assert.Equal(TrackMatchingStatuses.Matched, assessment.Decision.MatchStatus);
        Assert.Equal("studio", assessment.Decision.AcceptedCandidate?.Candidate.ExternalId);
        Assert.Equal(["version:rit"], assessment.Decision.AcceptedCandidate?.ObservationMetadata.VersionMarkers);
        var live = Assert.Single(assessment.Ranked, candidate => candidate.Candidate.ExternalId == "walpurgisnacht");
        Assert.False(live.HasCompatibleSemantics);
        Assert.Equal(
            ["live", "live-event:walpurgisnacht", "live-venue:tokyo garden theater", "version:rit"],
            live.CandidateMetadata.VersionMarkers);
    }

    [Fact]
    public void Evaluate_RequiresCompatibleQuotedEventsAtTheSameVenue()
    {
        var observation = YouTubeObservation(
            "Signal (“First Night” Live in Grand-Hall)",
            "Example Artist",
            "Example Artist - Signal (“First Night” Live in Grand-Hall)",
            "Example Artist",
            200);
        var assessment = TrackMatchDecisionEngine.Evaluate(
            observation,
            [
                Candidate("first", "Signal - \"First Night\" Live at GRAND HALL"),
                Candidate("second", "Signal - \"Second Night\" Live from Grand Hall"),
                Candidate("unspecified", "Signal - Live at Grand Hall"),
                Candidate("generic", "Signal - Live")
            ],
            new TrackMatchingOptions());

        Assert.Equal(TrackMatchingStatuses.Matched, assessment.Decision.MatchStatus);
        Assert.Equal("first", assessment.Decision.AcceptedCandidate?.Candidate.ExternalId);
        Assert.All(assessment.Ranked.Where(candidate => candidate.Candidate.ExternalId != "first"),
            rejected => Assert.False(rejected.HasCompatibleSemantics));
    }

    [Theory]
    [InlineData("VIP")]
    [InlineData("Example Artist - VIP")]
    [InlineData("Live and Let Die")]
    [InlineData("Example Artist - Live and Let Die")]
    [InlineData("Signal (Live and Let Die)")]
    [InlineData("Signal (VIP Guest)")]
    [InlineData("Signal (After the Rain)")]
    [InlineData("Signal (Official Audio Version)")]
    public void Parse_RequiresAnExplicitVersionDescriptor(string title)
    {
        Assert.Empty(TrackMetadataParser.Parse(title, "Example Artist").VersionMarkers);
    }

    [Theory]
    [InlineData("TV Size (Quartet) - Signal (About TV Size)", "TV Size (Quartet)", "Signal (About TV Size)")]
    [InlineData("Example Artist (TV Size) - Signal", "Example Artist (TV Size)", "Signal")]
    [InlineData("Example Artist - TV Size", "Example Artist", "TV Size")]
    public void Parse_PreservesOrdinaryTvSizeTitleAndArtistText(string rawTitle, string artist, string title)
    {
        var parsed = TrackMetadataParser.Parse(rawTitle, artist);

        Assert.Equal(title, parsed.DisplayTitle);
        Assert.Equal(artist, parsed.DisplayArtist);
        Assert.Empty(parsed.VersionMarkers);
    }

    [Fact]
    public void Parse_KeepsFeaturedCreditsSeparateFromVersionMarkers()
    {
        var parsed = TrackMetadataParser.Parse("Signal (VIP) (feat. Royal Version)", "Example Artist");

        Assert.Equal(["example artist", "royal version"], parsed.ArtistCredits);
        Assert.Equal(["vip-mix"], parsed.VersionMarkers);
    }

    [Theory]
    [InlineData("Clean Quartet - Signal (feat. Guest Singer) [Official Video]", "Different Uploader", "Clean Quartet", "Signal (feat. Guest Singer)")]
    [InlineData("Clean Quartet - Signal (Clean) (feat. Guest Singer)", "Clean Quartet", "Clean Quartet", "Signal (Clean) (feat. Guest Singer)")]
    [InlineData("Signal (Clean) - Example Quartet", "Different Uploader", "Example Quartet", "Signal (Clean)")]
    public void Evaluate_ScopesVersionMarkersToTheTitleInEitherAttributionOrder(
        string videoTitle, string uploader, string catalogArtist, string catalogTitle)
    {
        var assessment = TrackMatchDecisionEngine.Evaluate(
            new ObservationInput
            {
                SourceType = "youtube",
                ExternalId = "video",
                Title = videoTitle,
                Artist = uploader,
                DurationSeconds = 200
            },
            [
                new TrackMatchSearchCandidate
                {
                    CandidateSource = "spotify",
                    ExternalId = "catalog",
                    Title = catalogTitle,
                    Artist = catalogArtist,
                    DurationSeconds = 200
                }
            ],
            new TrackMatchingOptions());

        Assert.Equal(TrackMatchingStatuses.Matched, assessment.Decision.MatchStatus);
        Assert.Equal("catalog", assessment.Decision.AcceptedCandidate?.Candidate.ExternalId);
    }

    [Theory]
    [InlineData("Signal (VIP)", "Signal [VIP Mix]")]
    [InlineData("Signal (Acoustic Version)", "Signal (Acoustic)")]
    [InlineData("Signal (Radio Version)", "Signal (Radio Edit)")]
    public void Parse_PreservesEstablishedVersionFamilies(string first, string second)
    {
        var firstMarkers = TrackMetadataParser.Parse(first, "Example Artist").VersionMarkers;
        var secondMarkers = TrackMetadataParser.Parse(second, "Example Artist").VersionMarkers;

        Assert.Single(firstMarkers);
        Assert.Equal(firstMarkers, secondMarkers);
    }

    private static ObservationInput YouTubeObservation(
        string title, string artist, string originalTitle, string channelTitle, int durationSeconds) => new()
    {
        SourceType = "youtube",
        ExternalId = "video",
        Title = title,
        Artist = artist,
        DurationSeconds = durationSeconds,
        Metadata = new TrackObservationMetadata
        {
            OriginalTitle = originalTitle,
            OriginalArtist = channelTitle,
            ChannelTitle = channelTitle
        }
    };

    private static TrackMatchSearchCandidate Candidate(
        string externalId, string title, string artist = "Example Artist", int durationSeconds = 200) => new()
    {
        CandidateSource = "spotify",
        ExternalId = externalId,
        Title = title,
        Artist = artist,
        ArtistCredits = [artist],
        DurationSeconds = durationSeconds
    };
}
