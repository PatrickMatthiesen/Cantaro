using System.Text.Json;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public class TrackObservationSearchHypothesesTests
{
    [Fact]
    public void ParseSearchHypotheses_RecoversReversedSongAndArtistWithoutChangingPrimary()
    {
        var observation = YouTubeObservation(
            "Everything Goes On - Porter Robinson (Official Music Video) | Star Guardian 2022",
            "Porter Robinson | Star Guardian 2022",
            "Everything Goes On");

        var hypotheses = TrackObservationParser.ParseSearchHypotheses(observation);

        Assert.Equal(TrackObservationParser.Parse(observation).SearchTitle, hypotheses[0].SearchTitle);
        var reversed = Assert.Single(hypotheses.Skip(1));
        Assert.Equal("Everything Goes On", reversed.SearchTitle);
        Assert.Equal("Porter Robinson", reversed.SearchArtist);
        Assert.Equal(["porter robinson"], reversed.ArtistCredits);
        Assert.Contains("official-video", reversed.PresentationMarkers);
        Assert.Equal("Porter Robinson | Star Guardian 2022", observation.Title);
        Assert.Equal("Everything Goes On", observation.Artist);
    }

    [Fact]
    public void ParseSearchHypotheses_RetainsReversedTitleWithFeaturedCreditWhenUploaderIsOnRight()
    {
        var observation = YouTubeObservation(
            "Signal (feat. Guest) - Main Artist", "Main Artist", "Main Artist");

        var reversed = Assert.Single(TrackObservationParser.ParseSearchHypotheses(observation).Skip(1));

        Assert.Equal("Signal", reversed.SearchTitle);
        Assert.Equal(["guest", "main artist"], reversed.ArtistCredits);
    }

    [Fact]
    public void ParseSearchHypotheses_RecoversSlashAttribution()
    {
        var observation = YouTubeObservation(
            "ADDICTED //// Zerb, The Chainsmokers & Ink",
            "ADDICTED //// Zerb, The Chainsmokers & Ink",
            "MrMoMMusic");

        var slash = Assert.Single(TrackObservationParser.ParseSearchHypotheses(observation).Skip(1));

        Assert.Equal("ADDICTED", slash.SearchTitle);
        Assert.Equal("Zerb, The Chainsmokers & Ink", slash.SearchArtist);
        Assert.Equal(["ink", "the chainsmokers", "zerb"], slash.ArtistCredits);
    }

    [Fact]
    public void ParseSearchHypotheses_RecoversJapaneseDecoratedAttribution()
    {
        var observation = YouTubeObservation(
            "【Jax Jones × Ado】Stay Gold〈『BEYBLADE X』アニメMV 〉",
            "【Jax Jones × Ado】Stay Gold〈『BEYBLADE X』アニメMV 〉",
            "UNIVERSAL MUSIC JAPAN");

        var decorated = Assert.Single(TrackObservationParser.ParseSearchHypotheses(observation).Skip(1));

        Assert.Equal("Stay Gold", decorated.SearchTitle);
        Assert.Equal("Jax Jones × Ado", decorated.SearchArtist);
        Assert.Equal(["ado", "jax jones"], decorated.ArtistCredits);
    }

    [Fact]
    public void ParseSearchHypotheses_PreservesVersionAndPlaybackEvidence()
    {
        var observation = YouTubeObservation(
            "Signal (Live) speed up - The Artist",
            "The Artist",
            "Signal");

        var reversed = Assert.Single(TrackObservationParser.ParseSearchHypotheses(observation).Skip(1));

        Assert.Contains("live", reversed.VersionMarkers);
        Assert.Contains("speed up", reversed.PlaybackModifiers);
    }

    [Fact]
    public void ParseSearchHypotheses_OnlyAddsVariantsForYouTube()
    {
        var observation = YouTubeObservation("Song - Artist", "Song", "Artist");
        observation = observation with { SourceType = "spotify" };

        Assert.Single(TrackObservationParser.ParseSearchHypotheses(observation));
    }

    [Theory]
    [InlineData("The Chainsmokers & Tritonal ft. Emily Warren - Until You Were Gone [Exclusive]", "Proximity",
        "Until You Were Gone", "The Chainsmokers & Tritonal ft. Emily Warren", "emily warren|the chainsmokers|tritonal")]
    [InlineData("Jason Ross & MitiS feat. Dia Frampton - Take You Home", "Ophelia Records",
        "Take You Home", "Jason Ross & MitiS feat. Dia Frampton", "dia frampton|jason ross|mitis")]
    [InlineData("Said The Sky & CVBZ, Terry Zhong - Glass House (Official Lyric Video)", "Proximity",
        "Glass House", "Said The Sky & CVBZ, Terry Zhong", "cvbz|said the sky|terry zhong")]
    [InlineData("SHY Martin- Lose You Too (Official Video)", "shy martin",
        "Lose You Too", "SHY Martin", "shy martin")]
    [InlineData("ILLENIUM and Emma Grace- Brave Soul (Official Audio)", "ILLENIUM",
        "Brave Soul", "ILLENIUM and Emma Grace", "emma grace|illenium")]
    [InlineData("MitiS - Bloom | Ophelia Records", "Ophelia Records",
        "Bloom", "MitiS", "mitis")]
    [InlineData("Last Heroes & Mark Klaver - Always Like This | Ophelia Records", "Ophelia Records",
        "Always Like This", "Last Heroes & Mark Klaver", "last heroes|mark klaver")]
    [InlineData("[Trance] - Au5 - Crossroad (feat. Danyka Nadeau) [Monstercat Release]", "Monstercat Uncaged",
        "Crossroad", "Au5, Danyka Nadeau", "au5|danyka nadeau")]
    [InlineData("[Drumstep] - Rootkit - Against the Sun (feat. Anna Yvette) [Monstercat Release]", "Monstercat Uncaged",
        "Against the Sun", "Rootkit, Anna Yvette", "anna yvette|rootkit")]
    [InlineData("[Drumstep] - Tristam & Braken - Flight [Monstercat Release]", "Monstercat Uncaged",
        "Flight", "Tristam & Braken", "braken|tristam")]
    [InlineData("Rival x Blanke - Heaven (w/ KC) [Official Visualizer]", "Rival",
        "Heaven (w/ KC)", "Rival x Blanke, KC", "blanke|kc|rival")]
    [InlineData("ILLENIUM, Norma Jean Martine - Refuge (with Norma Jean Martine) (Official Visualizer)", "IlleniumVEVO",
        "Refuge (with Norma Jean Martine)", "ILLENIUM, Norma Jean Martine", "illenium|norma jean martine")]
    [InlineData("Last Heroes - Change It (with Liel Kolet) | Ophelia Records", "Ophelia Records",
        "Change It (with Liel Kolet)", "Last Heroes, Liel Kolet", "last heroes|liel kolet")]
    [InlineData("ILLENIUM - Other Side (with Said The Sky & Vera Blue) [Official Visualizer]", "ILLENIUM",
        "Other Side (with Said The Sky & Vera Blue)", "ILLENIUM, Said The Sky, Vera Blue", "illenium|said the sky|vera blue")]
    public void ParseSearchHypotheses_PreservesArtistFirstCreditsAcrossCatalogAndQueue(
        string originalTitle,
        string uploader,
        string expectedTitle,
        string expectedArtist,
        string expectedCredits)
    {
        var catalog = TrackMetadataParser.Parse(originalTitle, uploader);
        Assert.Equal(expectedTitle, catalog.SearchTitle);
        Assert.Equal(expectedArtist, catalog.DisplayArtist);
        Assert.Equal(expectedCredits.Split('|'), catalog.ArtistCredits);

        var catalogObservation = YouTubeObservation(originalTitle, catalog.DisplayTitle, catalog.DisplayArtist!) with
        {
            Metadata = new TrackObservationMetadata
            {
                OriginalTitle = originalTitle,
                ChannelTitle = uploader,
                SearchTitle = catalog.SearchTitle,
                SearchArtist = catalog.SearchArtist
            }
        };
        var olderObservation = YouTubeObservation(originalTitle, "Old parsed title", "Old parsed artist") with
        {
            Metadata = new TrackObservationMetadata
            {
                OriginalTitle = originalTitle,
                OriginalArtist = uploader,
                SearchArtist = "Old parsed artist"
            }
        };

        foreach (var observation in new[] { catalogObservation, olderObservation })
        {
            var hypothesis = Assert.Single(TrackObservationParser.ParseSearchHypotheses(observation));
            Assert.Equal(catalog.DisplayTitle, TrackObservationParser.Parse(observation).DisplayTitle);
            Assert.Equal(catalog.DisplayTitle,
                TrackObservationDisplayFormatter.GetQueueTitle(observation, observation.Metadata));
            Assert.Equal(expectedArtist,
                TrackObservationDisplayFormatter.GetQueueArtist(observation, observation.Metadata));
            Assert.Equal(expectedTitle, hypothesis.SearchTitle);
            Assert.Equal(expectedArtist, hypothesis.SearchArtist);
            Assert.Equal(expectedCredits.Split('|'), hypothesis.ArtistCredits);
        }
    }

    [Theory]
    [InlineData("Signal (With Or Without You)", "Artist")]
    [InlineData("Signal (With Love)", "Artist")]
    [InlineData("Signal (with Guest Artist)", "Unrelated Channel")]
    public void Parse_PreservesAmbiguousBracketedTitleTextWithoutInventingAnArtist(string title, string uploader)
    {
        var parsed = TrackMetadataParser.Parse($"Artist - {title}", uploader);

        Assert.Equal(title, parsed.SearchTitle);
        Assert.Equal(["artist"], parsed.ArtistCredits);
    }

    [Fact]
    public void ParseSearchHypotheses_RequiresBracketedCoArtistForAutomaticMatch()
    {
        var observation = YouTubeObservation(
            "Rival x Blanke - Heaven (w/ KC) [Official Visualizer]",
            "Heaven (w/ KC)",
            "Rival");
        var candidate = new TrackMatchSearchCandidate
        {
            CandidateSource = "spotify",
            ExternalId = "synthetic-track",
            Title = "Heaven (w/ KC)",
            Artist = "Rival, Blanke",
            ArtistCredits = ["Rival", "Blanke"],
            Isrc = "USABC2400001"
        };
        var withCoArtist = new TrackMatchSearchCandidate
        {
            CandidateSource = candidate.CandidateSource,
            ExternalId = candidate.ExternalId,
            Title = candidate.Title,
            Artist = "Rival, Blanke, KC",
            ArtistCredits = ["Rival", "Blanke", "KC"],
            Isrc = candidate.Isrc
        };

        Assert.False(TrackMatchScorer.Score(observation, candidate, new()).IsAutoMatchEligible);
        Assert.True(TrackMatchScorer.Score(observation, withCoArtist, new()).IsAutoMatchEligible);
    }

    private static ObservationInput YouTubeObservation(string originalTitle, string title, string artist) => new()
    {
        SourceType = "youtube",
        ExternalId = Guid.NewGuid().ToString("N"),
        Title = title,
        Artist = artist,
        Metadata = new TrackObservationMetadata
        {
            OriginalTitle = originalTitle,
            OriginalArtist = artist
        },
        };
}
