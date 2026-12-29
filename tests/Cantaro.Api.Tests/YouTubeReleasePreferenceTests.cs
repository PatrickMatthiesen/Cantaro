using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class YouTubeReleasePreferenceTests
{
    private static readonly ObservationInput Song = new()
    {
        SourceType = "spotify", ExternalId = "source", Title = "FATHER FIGURE", Artist = "Jon Bellion", DurationSeconds = 231
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EquivalentUploads_PreferTheArtistVideoToCloserLyricUploads(bool reverse)
    {
        TrackMatchSearchCandidate[] results =
        [
            Upload("trailer", "Jon Bellion - FATHER FIGURE (Stadium Trailer)", "Jon Bellion", 107),
            Upload("lyrics", "FATHER FIGURE - Jon Bellion (Lyrics)", "Jon Bellion Lyrics", 230),
            Upload("fan", "FATHER FIGURE music lyrics - Jon Bellion", "Lyrical knight", 231),
            Upload("video", "Jon Bellion - FATHER FIGURE (Official Music Video)", "JonBellionVEVO", 257),
            Upload("live", "Jon Bellion - FATHER FIGURE (Live from Forest Hills)", "JonBellionVEVO", 333),
            Upload("instrumental", "JON BELLION - FATHER FIGURE (instrumental)", "Unvoiced", 258)
        ];
        if (reverse) Array.Reverse(results);

        var result = PlaylistDestinationIdentityResolver.Assess(Song, results, new TrackMatchingOptions());

        Assert.Equal("video", result.Accepted?.Candidate.ExternalId);
        Assert.Equal("video", result.Ranked.First().Candidate.ExternalId);
        Assert.Equal(3, Assert.Single(TrackMatchIdentityFamilyResolver.BuildFamilies(result.Ranked)).Members.Count);
    }

    [Theory]
    [InlineData("JonBellionVEVO", "Official Music Video", "release")]
    [InlineData("Jon Bellion", "Official Audio", "release")]
    [InlineData("Jon Bellion - Topic", "Audio", "release")]
    [InlineData("Jon Bellion Lyrics", "Official Music Video", "closer")]
    [InlineData("Best of JonBellionVEVO", "Official Music Video", "closer")]
    [InlineData("Fan channel", "Official Audio", "closer")]
    [InlineData("Jon Bellion", "Live", "closer")]
    [InlineData("JonBellionVEVO", "Sped Up", "closer")]
    public void PreferenceRequiresArtistChannelEvidenceAndTheRightVersion(string channel, string label, string expected)
    {
        var closer = Upload("closer", "Jon Bellion - FATHER FIGURE (Lyrics)", "Lyric videos", 230);
        var other = Upload("release", $"Jon Bellion - FATHER FIGURE ({label})", channel, 257);
        Assert.Equal(expected, Assess(closer, other)?.Candidate.ExternalId);
    }

    [Fact]
    public void ClosestDurationStillBreaksTiesBetweenArtistReleases()
    {
        var audio = Upload("audio", "Jon Bellion - FATHER FIGURE (Official Audio)", "Jon Bellion", 231);
        var video = Upload("video", "Jon Bellion - FATHER FIGURE (Official Music Video)", "JonBellionVEVO", 257);
        Assert.Equal("audio", Assess(video, audio)?.Candidate.ExternalId);
    }

    [Fact]
    public void ConflictingRecordingIdsStillRequireReview()
    {
        var audio = Upload("audio", "Jon Bellion - FATHER FIGURE (Lyrics)", "Lyrics", 231, "USABC2400001");
        var video = Upload("video", "Jon Bellion - FATHER FIGURE (Official Video)", "JonBellionVEVO", 257, "USABC2400002");
        Assert.Null(Assess(audio, video));
    }

    [Fact]
    public void ARealTitleEndingInMusicIsStillDistinct()
    {
        var video = Upload("video", "Jon Bellion - FATHER FIGURE (Official Video)", "JonBellionVEVO", 257);
        var different = Upload("different", "Jon Bellion - FATHER FIGURE MUSIC", "JonBellionVEVO", 231);
        Assert.Null(Assess(video, different));
    }

    private static TrackMatchScoredCandidate? Assess(params TrackMatchSearchCandidate[] results)
        => PlaylistDestinationIdentityResolver.Assess(Song, results, new TrackMatchingOptions()).Accepted;

    private static TrackMatchSearchCandidate Upload(string id, string title, string channel, int duration, string? isrc = null)
    {
        var parsed = TrackMetadataParser.Parse(title, channel);
        return new TrackMatchSearchCandidate
        {
            CandidateSource = "youtube", ExternalId = id, Title = parsed.DisplayTitle, Artist = parsed.DisplayArtist ?? channel,
            ArtistCredits = parsed.ArtistCredits, DurationSeconds = duration, Isrc = isrc,
            RawMetadata = JsonSerializer.Serialize(new TrackObservationMetadata
            {
                SourceType = "youtube", ExternalId = id, OriginalTitle = title, OriginalArtist = channel, ChannelTitle = channel,
                Title = parsed.DisplayTitle, Artist = parsed.DisplayArtist ?? channel, DurationSeconds = duration
            })
        };
    }
}
