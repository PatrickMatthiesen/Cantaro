using Cantaro.Api.Services;
using Cantaro.Api.Models;
using System.Text.Json;
using Xunit;

namespace Cantaro.Api.Tests;

public class TrackMetadataParserTests
{
    [Theory]
    [InlineData("Kx5 - Escape (feat. Hayla) [Official Lyric Video]", "Kx5", "Escape (feat. Hayla)", "Kx5, Hayla", "Escape", "Kx5, Hayla")]
    [InlineData("Diamond Eyes - Flutter | Future Bass | NCS - Copyright Free Music", "NoCopyrightSounds", "Flutter", "Diamond Eyes", "Flutter", "Diamond Eyes")]
    [InlineData("NURKO feat. Valerie Broussard - The Longest Night", "Proximity", "The Longest Night", "NURKO feat. Valerie Broussard", "The Longest Night", "NURKO feat. Valerie Broussard")]
    [InlineData("Superfruit - Guy.exe speed up", "Iztuwa", "Guy.exe", "Superfruit", "Guy.exe", "Superfruit")]
    [InlineData("Riptide | South Arcade - Topic", "South Arcade - Topic", "Riptide", "South Arcade", "Riptide", "South Arcade")]
    [InlineData("Maybe IDK (Audio)", "Jon Bellion", "Maybe IDK", "Jon Bellion", "Maybe IDK", "Jon Bellion")]
    [InlineData("Taska Black \u2012 Losing Our Minds", "Channel", "Losing Our Minds", "Taska Black", "Losing Our Minds", "Taska Black")]
    [InlineData("Taska Black \u2011 Losing Our Minds", "Channel", "Losing Our Minds", "Taska Black", "Losing Our Minds", "Taska Black")]
    public void Parse_UsesRepresentativeQueueExamples(
        string rawTitle,
        string rawArtist,
        string expectedTitle,
        string expectedArtist,
        string expectedSearchTitle,
        string expectedSearchArtist)
    {
        var parsed = TrackMetadataParser.Parse(rawTitle, rawArtist);

        Assert.Equal(expectedTitle, parsed.DisplayTitle);
        Assert.Equal(expectedArtist, parsed.DisplayArtist);
        Assert.Equal(expectedSearchTitle, parsed.SearchTitle);
        Assert.Equal(expectedSearchArtist, parsed.SearchArtist);
    }

    [Fact]
    public void Parse_StripsFranchiseContextAfterPipeDelimitedCoverTitle()
    {
        const string rawTitle = "Zoltraak | Epic Orchestral Cover - Frieren: Beyond Journey's End 葬送のフリーレン";

        var parsed = TrackMetadataParser.Parse(rawTitle, "Luke Chu");

        Assert.Equal("Zoltraak | Epic Orchestral Cover", parsed.DisplayTitle);
        Assert.Equal("Zoltraak - Epic Orchestral Cover", parsed.SearchTitle);
        Assert.Equal("Luke Chu", parsed.SearchArtist);
        Assert.Equal(["luke chu"], parsed.ArtistCredits);
        Assert.Contains("cover", parsed.VersionMarkers);
    }

    [Fact]
    public void Parse_CatalogTitlePreservesDashAndStructuredArtist()
    {
        var parsed = TrackMetadataParser.Parse(
            "Zoltraak - Epic Orchestral Cover",
            "Luke Chu",
            parseArtistFromTitle: false);

        Assert.Equal("Zoltraak - Epic Orchestral Cover", parsed.SearchTitle);
        Assert.Equal("Luke Chu", parsed.SearchArtist);
        Assert.Equal(["luke chu"], parsed.ArtistCredits);
    }

    [Fact]
    public void Parse_DoesNotStripJapaneseTitleAndArtistAfterPipeAlone()
    {
        const string title = "Zoltraak | 葬送のフリーレン - Luke Chu";

        var parsed = TrackMetadataParser.Parse(title, "Luke Chu");

        Assert.Equal(title, parsed.DisplayTitle);
        Assert.Equal(title, parsed.SearchTitle);
    }

    [Fact]
    public void Parse_ExtractsVersionMarkersFromBracketedTitleContext()
    {
        var parsed = TrackMetadataParser.Parse("Crop Circles (Acoustic Vertical Video)", "Jon Bellion");

        Assert.Equal("Crop Circles (Acoustic Vertical Video)", parsed.DisplayTitle);
        Assert.Contains("acoustic", parsed.VersionMarkers);
        Assert.Empty(parsed.PlaybackModifiers);
    }

    [Fact]
    public void Parse_PreservesParentheticalSourceAsRecordingContext()
    {
        var parsed = TrackMetadataParser.Parse(
            "Rescue Me (from One Night in Malibu)",
            "OneRepublic");

        Assert.Contains("source-context", parsed.VersionMarkers);
    }

    [Fact]
    public void Parse_TreatsDashAndParentheticalSourceContextAsEquivalent()
    {
        var parenthetical = TrackMetadataParser.Parse("Nobody (from Kaiju No. 8)", "OneRepublic");
        var dash = TrackMetadataParser.Parse("Nobody - from Kaiju No. 8", "OneRepublic");

        Assert.Equal(parenthetical.VersionMarkers, dash.VersionMarkers);
        Assert.Contains("source-context", dash.VersionMarkers);
    }

    [Fact]
    public void Parse_TreatsTrailingDashVersionAsContextWhenArtistIsSupplied()
    {
        var parsed = TrackMetadataParser.Parse("Signal - Live", "The Artist");

        Assert.Equal("Signal", parsed.DisplayTitle);
        Assert.Equal("Signal", parsed.SearchTitle);
        Assert.Equal("The Artist", parsed.DisplayArtist);
        Assert.Contains("live", parsed.VersionMarkers);
    }

    [Theory]
    [InlineData("Meant To Live (Jon Bellion Version)")]
    [InlineData("How Do I Live")]
    [InlineData("Live Forever")]
    public void Parse_DoesNotTreatLiveInBaseTitleAsVersionMarker(string title)
    {
        var parsed = TrackMetadataParser.Parse(title, "The Artist");

        Assert.DoesNotContain("live", parsed.VersionMarkers);
    }

    [Theory]
    [InlineData("Signal (Live)", "Signal (Live)")]
    [InlineData("Signal (Live at Wembley)", "Signal (Live at Wembley)")]
    [InlineData("Signal - Live", "Signal")]
    [InlineData("Signal - Live Version", "Signal")]
    public void Parse_RecognizesLiveOnlyInVersionContext(string title, string expectedSearchTitle)
    {
        var parsed = TrackMetadataParser.Parse(title, "The Artist");

        Assert.Equal(expectedSearchTitle, parsed.SearchTitle);
        Assert.Contains("live", parsed.VersionMarkers);
    }

    [Theory]
    [InlineData("Signal （Official Audio）")]
    [InlineData("Signal （Official Video）")]
    [InlineData("Signal [Premiere]")]
    [InlineData("Signal [Exclusive Premiere]")]
    [InlineData("Signal 【Official MV】")]
    [InlineData("Signal Official Audio")]
    [InlineData("Signal Official Audio [Exclusive Premiere]")]
    public void Parse_StripsYouTubePresentationText(string rawTitle)
    {
        var parsed = TrackMetadataParser.Parse(rawTitle, "Artist");

        Assert.Equal("Signal", parsed.DisplayTitle);
        Assert.Equal("Signal", parsed.SearchTitle);
        Assert.Empty(parsed.VersionMarkers);
    }

    [Theory]
    [InlineData("Signal\u2011Fire")]
    [InlineData("Signal\u2012Fire")]
    [InlineData("Signal [Premiere Remix]")]
    [InlineData("Signal [Exclusive Premiere] Again")]
    [InlineData("Signal 【Official MV】 Again")]
    [InlineData("Signal Official Audio Version")]
    [InlineData("Official Audio")]
    [InlineData("[Premiere]")]
    [InlineData("【Official MV】")]
    public void Parse_PreservesTitleTextOutsideRecognizedPromotion(string title)
    {
        var parsed = TrackMetadataParser.Parse(title, "Artist");

        Assert.Equal(title, parsed.DisplayTitle);
        Assert.Equal(title, parsed.SearchTitle);
        Assert.False(parsed.ParsedArtistFromTitle);
    }

    [Theory]
    [InlineData("Signal （Club Remix Official Video）", "Signal （Club Remix Official Video）", "remix")]
    [InlineData("Signal （Cover Audio）", "Signal （Cover Audio）", "cover")]
    [InlineData("Signal （Live at Wembley） 【Official MV】", "Signal （Live at Wembley）", "live")]
    [InlineData("Signal （Live Audio）", "Signal （Live Audio）", null)]
    [InlineData("Signal （Alternate Version） Official Audio", "Signal （Alternate Version）", null)]
    [InlineData("Signal （Anniversary Version Video）", "Signal （Anniversary Version Video）", null)]
    public void Parse_PreservesRecordingDetails(string rawTitle, string expectedTitle, string? marker)
    {
        var parsed = TrackMetadataParser.Parse(rawTitle, "Artist");

        Assert.Equal(expectedTitle, parsed.DisplayTitle);
        Assert.Equal(expectedTitle, parsed.SearchTitle);
        if (marker is not null)
        {
            Assert.Contains(marker, parsed.VersionMarkers);
        }
    }

    [Fact]
    public void Parse_RetainsPlaybackEvidenceFromJapaneseParentheses()
    {
        var parsed = TrackMetadataParser.Parse("Signal （Official Audio Slowed）", "Artist");

        Assert.Contains("slowed", parsed.PlaybackModifiers);
    }

    [Theory]
    [InlineData("Signal （feat. Guest） Official Audio", "Signal （feat. Guest）")]
    [InlineData("Signal feat. Guest Official Audio", "Signal feat. Guest")]
    [InlineData("Signal feat. Guest 【Official MV】", "Signal feat. Guest")]
    public void Parse_RetainsFeaturedCreditsBeforeYouTubePresentationText(string rawTitle, string expectedTitle)
    {
        var parsed = TrackMetadataParser.Parse(rawTitle, "Artist");

        Assert.Equal(expectedTitle, parsed.DisplayTitle);
        Assert.Equal("Signal", parsed.SearchTitle);
        Assert.Equal(["artist", "guest"], parsed.ArtistCredits);
    }

    [Fact]
    public void Parse_PreservesOfficialAudioAsSongTitleAfterArtistSeparator()
    {
        var parsed = TrackMetadataParser.Parse("Artist - Official Audio", "Channel");

        Assert.Equal("Official Audio", parsed.DisplayTitle);
        Assert.Equal("Artist", parsed.DisplayArtist);
    }

    [Theory]
    [InlineData("Call and Response- Part Two", "Unrelated Channel", "Call and Response- Part Two")]
    [InlineData("MitiS - Bloom | Ophelia Records", "Ophelia Records Archive", "Bloom | Ophelia Records")]
    [InlineData("MitiS - Bloom | Ophelia Records (Remix)", "Ophelia Records", "Bloom | Ophelia Records (Remix)")]
    [InlineData("Bloom | Ophelia Records", "Ophelia Records", "Bloom | Ophelia Records")]
    [InlineData("[Trance] - Au5 - Crossroad [Monstercat Release]", "Unrelated Channel", "Au5 - Crossroad [Monstercat Release]")]
    [InlineData("[Trance] - Au5 - Crossroad [Monstercat Remix]", "Monstercat Uncaged", "Au5 - Crossroad [Monstercat Remix]")]
    public void Parse_RequiresEvidenceForYouTubeAttributionCleanup(string title, string uploader, string expectedTitle)
    {
        var parsed = TrackMetadataParser.Parse(title, uploader);

        Assert.Equal(expectedTitle, parsed.SearchTitle);
    }

    [Fact]
    public void Parse_RetainsSongPunctuationAndRecordingSemanticsBeforeUploaderLabel()
    {
        var parsed = TrackMetadataParser.Parse(
            "Artist - Signal - Part Two | Reprise (Club Remix) speed up | Label", "Label");

        Assert.Equal("Signal - Part Two | Reprise (Club Remix)", parsed.SearchTitle);
        Assert.Equal("Artist", parsed.SearchArtist);
        Assert.Equal(["remix"], parsed.VersionMarkers);
        Assert.Equal(["speed up"], parsed.PlaybackModifiers);
    }

    [Fact]
    public void Parse_ExtractsPlaybackModifiersEvenWhenTheyAreRemovedFromSearchTitle()
    {
        var parsed = TrackMetadataParser.Parse("Nightcore | Crop Circles", "Jon Bellion");

        Assert.Equal("Crop Circles", parsed.DisplayTitle);
        Assert.Equal("Crop Circles", parsed.SearchTitle);
        Assert.Contains("nightcore", parsed.PlaybackModifiers);
    }

    [Fact]
    public void ParseObservation_UsesOriginalProviderTitleForVersionSemantics()
    {
        var observation = new TrackObservation { OwnerUserId = 1,  InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "CH_oVqS6iss",
            Title = "Guy.exe",
            Artist = "Superfruit",
            PrivateInputJson = JsonSerializer.Serialize(new TrackObservationMetadata
            {
                OriginalTitle = "Superfruit - Guy.exe speed up",
                Artist = "Superfruit",

            }),
            MatchStatus = TrackMatchingStatuses.Ambiguous,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
         };

        var parsed = TrackObservationParser.Parse(ObservationInput.Read(observation, observation.OwnerUserId, DateTimeOffset.UtcNow)!);

        Assert.Equal("Guy.exe", parsed.DisplayTitle);
        Assert.Equal("Superfruit", parsed.DisplayArtist);
        Assert.Contains("speed up", parsed.PlaybackModifiers);
    }

    [Fact]
    public void ParseObservation_ExtractsNestedFeaturedArtistsFromOriginalProviderTitle()
    {
        var observation = new TrackObservation { OwnerUserId = 1,  InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "pop-stars-video",
            Title = "POP/STARS I-DLE, Jaira Burns)",
            Artist = "K/DA, Madison Beer",
            PrivateInputJson = JsonSerializer.Serialize(new TrackObservationMetadata
            {
                OriginalTitle = "K/DA - POP/STARS (ft. Madison Beer, (G)I-DLE, Jaira Burns) | Music Video - League of Legends",
                OriginalArtist = "League of Legends",


            }),
            MatchStatus = TrackMatchingStatuses.Pending
         };

        var parsed = TrackObservationParser.Parse(ObservationInput.Read(observation, observation.OwnerUserId, DateTimeOffset.UtcNow)!);

        Assert.Equal("POP/STARS", parsed.SearchTitle);
        Assert.Equal("K/DA, Madison Beer, (G)I-DLE, Jaira Burns", parsed.DisplayArtist);
        Assert.Equal(["g i dle", "jaira burns", "k da", "madison beer"], parsed.ArtistCredits);
    }

    [Fact]
    public void Parse_RemovesNoiseMarkersWithoutInventingVersionMarkers()
    {
        var parsed = TrackMetadataParser.Parse("Crop Circles (Official Video)", "Jon Bellion");

        Assert.Equal("Crop Circles", parsed.DisplayTitle);
        Assert.Empty(parsed.VersionMarkers);
        Assert.Empty(parsed.PlaybackModifiers);
    }

    [Fact]
    public void Parse_RetainsOfficialVideoAndFeaturedCreditsAsEvidence()
    {
        var parsed = TrackMetadataParser.Parse("1-800-273-8255 ft. Alessia Cara, Khalid (Official Video)", "Logic");

        Assert.Contains("official-video", parsed.PresentationMarkers);
        Assert.Equal(["alessia cara", "khalid", "logic"], parsed.ArtistCredits);
    }

    [Fact]
    public void Parse_AppendsParentheticalFeaturedArtistToDisplayAndSearchArtist()
    {
        var parsed = TrackMetadataParser.Parse("Love Me The Same (ft. GLNNA)", "Vaance, Deerock, Wyle");

        Assert.Equal("Vaance, Deerock, Wyle, GLNNA", parsed.DisplayArtist);
        Assert.Equal("Vaance, Deerock, Wyle, GLNNA", parsed.SearchArtist);
        Assert.Contains("glnna", parsed.ArtistCredits);
    }

    [Fact]
    public void Parse_SplitsSpacedXCollaboratorsIntoArtistCredits()
    {
        var parsed = TrackMetadataParser.Parse("Lucid Eyes (ft. Jay Mason)", "Rival x Sabai");

        Assert.Equal("Rival x Sabai, Jay Mason", parsed.SearchArtist);
        Assert.Equal(["jay mason", "rival", "sabai"], parsed.ArtistCredits);
    }

    [Theory]
    [InlineData("Kx5")]
    [InlineData("X Ambassadors")]
    [InlineData("The xx")]
    public void Parse_DoesNotSplitXInsideArtistNames(string artist)
    {
        var parsed = TrackMetadataParser.Parse("Song", artist);

        Assert.Single(parsed.ArtistCredits);
        Assert.Equal(TrackTextNormalizer.Normalize(artist), parsed.ArtistCredits[0]);
    }

    [Fact]
    public void Parse_StripsTrailingOstContextIdempotently()
    {
        var first = TrackMetadataParser.Parse(
            "Horizon Forbidden West - No Footfalls to Follow - OST",
            "HeXenkingTV");
        var second = TrackMetadataParser.Parse(first.DisplayTitle, first.DisplayArtist);

        Assert.Equal("No Footfalls to Follow", first.DisplayTitle);
        Assert.Equal("Horizon Forbidden West", first.DisplayArtist);
        Assert.Equal(first.DisplayTitle, second.DisplayTitle);
        Assert.Equal(first.DisplayArtist, second.DisplayArtist);
    }

    [Theory]
    [InlineData("Song - OST", "Song")]
    [InlineData("Song [OST]", "Song")]
    [InlineData("Song - Original Soundtrack", "Song")]
    [InlineData("Song | Video Game Soundtrack", "Song")]
    public void Parse_StripsExactTrailingSoundtrackContext(string rawTitle, string expectedTitle)
    {
        var parsed = TrackMetadataParser.Parse(rawTitle, "Artist");

        Assert.Equal(expectedTitle, parsed.DisplayTitle);
        Assert.Equal(expectedTitle, parsed.SearchTitle);
    }

    [Theory]
    [InlineData("OST - After Hours")]
    [InlineData("Dabin - Soundtrack to the End")]
    [InlineData("Ost")]
    public void Parse_PreservesLegitimateOstAndSoundtrackText(string rawTitle)
    {
        var parsed = TrackMetadataParser.Parse(rawTitle, "Channel");

        Assert.NotEqual(string.Empty, parsed.DisplayTitle);
        Assert.Contains(
            rawTitle.Contains(" - ", StringComparison.Ordinal) ? rawTitle.Split(" - ")[1] : rawTitle,
            parsed.DisplayTitle,
            StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Song (radio version)", "radio-edit")]
    [InlineData("Song (remastered)", "remaster")]
    [InlineData("Song (VIP mix)", "vip-mix")]
    [InlineData("Song (extended mix)", "extended-mix")]
    [InlineData("Song (cover)", "cover")]
    public void Parse_CanonicalizesRecordingVersionFamilies(string title, string expectedMarker)
    {
        var parsed = TrackMetadataParser.Parse(title, "Artist");

        Assert.Contains(expectedMarker, parsed.VersionMarkers);
    }
}
