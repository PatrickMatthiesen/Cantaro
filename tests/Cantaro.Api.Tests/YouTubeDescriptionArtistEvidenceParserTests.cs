using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public class YouTubeDescriptionArtistEvidenceParserTests
{
    [Fact]
    public void Extract_RecoversMortalsArtistsFromDescriptionAndKeepsUploaderSeparate()
    {
        const string title = "MORTALS FUNK REMIX // Victory Royale B**ch!";
        const string description = "LXNGVX, Warriyo - Mortals Funk Remix\n\nAvailable here: https://open.spotify.com/album/example\n\nFollow Lxngvx\nInstagram - /lxngvx\n\n🎧Previous YouTube video: • FLARE! (PHONK)";

        var evidence = YouTubeDescriptionArtistEvidenceParser.Extract(title, description);
        var credit = Assert.Single(evidence.Credits);

        Assert.False(evidence.HasConflictingAttributions);
        Assert.Equal("Mortals Funk Remix", credit.Title);
        Assert.Equal("LXNGVX, Warriyo", credit.Artist);
        Assert.Equal(1, credit.LineNumber);
        Assert.Equal("LXNGVX, Warriyo - Mortals Funk Remix", credit.EvidenceLine);
    }

    [Theory]
    [InlineData("Mortals Funk Remix by LXNGVX, Warriyo")]
    [InlineData("• LXNGVX, Warriyo – MORTALS FUNK REMIX")]
    public void Extract_RecognizesSupportedDescriptionAttributions(string line)
    {
        var evidence = YouTubeDescriptionArtistEvidenceParser.Extract(
            "MORTALS FUNK REMIX (Slowed)",
            line);

        var credit = Assert.Single(evidence.Credits);
        Assert.Equal("LXNGVX, Warriyo", credit.Artist);
    }

    [Theory]
    [InlineData("Artist - Song")]
    [InlineData("Artist - I")]
    [InlineData("Audien feat. Ruby Prophet - Circles")]
    public void Extract_TreatsExactTitleEchoAsRedundant(string title)
    {
        var evidence = YouTubeDescriptionArtistEvidenceParser.Extract(title, title);

        Assert.Empty(evidence.Credits);
        Assert.False(evidence.HasConflictingAttributions);
    }

    [Theory]
    [InlineData("Artist - Song (Official Audio)")]
    [InlineData("Artist - Song (Live)")]
    [InlineData("Artist - Song (Slowed)")]
    [InlineData("Song - Artist")]
    public void Extract_DoesNotInferAnOrientationWhenBothDashHalvesMatch(string description)
    {
        var evidence = YouTubeDescriptionArtistEvidenceParser.Extract("Artist - Song", description);

        Assert.Empty(evidence.Credits);
        Assert.False(evidence.HasConflictingAttributions);
    }

    [Fact]
    public void Extract_OmitsInlineCreditsWhenDashAndByAttributionsDisagree()
    {
        var evidence = YouTubeDescriptionArtistEvidenceParser.Extract("Song", "Song by Some Performer - Song");

        Assert.Empty(evidence.Credits);
        Assert.False(evidence.HasConflictingAttributions);
    }

    [Fact]
    public void Extract_KeepsReverseAttributionWhenOnlyTheFirstHalfMatchesTheTitle()
    {
        var evidence = YouTubeDescriptionArtistEvidenceParser.Extract(
            "Everything Goes On (Official Music Video) | Star Guardian 2022",
            "Everything Goes On - Porter Robinson");

        var credit = Assert.Single(evidence.Credits);
        Assert.Equal("Everything Goes On", credit.Title);
        Assert.Equal("Porter Robinson", credit.Artist);
        Assert.False(evidence.HasConflictingAttributions);
    }

    [Fact]
    public void Extract_RecognizesTitleHeadingAndPerformerCredits()
    {
        var evidence = YouTubeDescriptionArtistEvidenceParser.Extract(
            "Everything Goes On - Porter Robinson (Official Music Video) | Star Guardian 2022",
            "Track: Everything Goes On\nArtist: Porter Robinson");

        var credit = Assert.Single(evidence.Credits);
        Assert.Equal("Everything Goes On", credit.Title);
        Assert.Equal("Porter Robinson", credit.Artist);
    }

    [Fact]
    public void Extract_UsesCoverArtistAndIgnoresComposerAsPerformer()
    {
        const string title = "Zoltraak | Epic Orchestral Cover - Frieren: Beyond Journey's End 葬送のフリーレン";
        const string description = "I decided to cover this iconic track! Evan Call's music inspired the cover.\n\nComposer: Evan Call\n\nCover Artist: Luke Chu";

        var evidence = YouTubeDescriptionArtistEvidenceParser.Extract(title, description);
        var credit = Assert.Single(evidence.Credits);

        Assert.Equal("Luke Chu", credit.Artist);
        Assert.Equal("Cover Artist: Luke Chu", credit.EvidenceLine);
    }

    [Fact]
    public void ParseSearchHypotheses_UsesCoverArtistWithoutTreatingFranchiseAsArtist()
    {
        const string title = "Zoltraak | Epic Orchestral Cover - Frieren: Beyond Journey's End 葬送のフリーレン";
        const string description = "Composer: Evan Call\n\nCover Artist: Luke Chu";
        var observation = YouTubeObservation(title, title, "Luke Chu", description);

        var hypotheses = TrackObservationParser.ParseSearchHypotheses(ObservationInput.Read(observation, observation.OwnerUserId, DateTimeOffset.UtcNow)!);
        var coverArtist = Assert.Single(hypotheses, hypothesis => hypothesis.IsDescriptionArtistEvidence);

        Assert.Equal("Zoltraak - Epic Orchestral Cover", coverArtist.SearchTitle);
        Assert.Equal("Luke Chu", coverArtist.SearchArtist);
        Assert.Equal(["luke chu"], coverArtist.ArtistCredits);
        Assert.DoesNotContain(hypotheses, hypothesis => hypothesis.SearchArtist?.Contains("Frieren", StringComparison.OrdinalIgnoreCase) == true);
        Assert.DoesNotContain(hypotheses, hypothesis => hypothesis.SearchArtist?.Contains("Evan Call", StringComparison.OrdinalIgnoreCase) == true);
        Assert.DoesNotContain(hypotheses, hypothesis => hypothesis.HasConflictingArtistEvidence);
    }

    [Fact]
    public void ParseSearchHypotheses_AddsNamedMashupCatalogQueryButKeepsMashupSemantics()
    {
        const string title = "Story of My Life x Clarity (Kronus Mashup)";
        var observation = YouTubeObservation(title, title, "Kronus", null);

        var mashup = Assert.Single(TrackObservationParser.ParseSearchHypotheses(ObservationInput.Read(observation, observation.OwnerUserId, DateTimeOffset.UtcNow)!),
            hypothesis => hypothesis.SearchTitle == "Story of My Life - Clarity Edit");

        Assert.Equal("Kronus", mashup.SearchArtist);
        Assert.Contains("mashup", mashup.VersionMarkers);
        Assert.DoesNotContain("edit", mashup.VersionMarkers);
    }

    [Fact]
    public void Parse_SpotifyObservationKeepsStructuredDashTitleAndArtist()
    {
        var observation = YouTubeObservation("Zoltraak - Epic Orchestral Cover", "Zoltraak - Epic Orchestral Cover", "Luke Chu", null);
        observation.SourceType = "spotify";

        var parsed = TrackObservationParser.Parse(ObservationInput.Read(observation, observation.OwnerUserId, DateTimeOffset.UtcNow)!);

        Assert.Equal("Zoltraak - Epic Orchestral Cover", parsed.SearchTitle);
        Assert.Equal("Luke Chu", parsed.SearchArtist);
        Assert.Equal(["luke chu"], parsed.ArtistCredits);
    }

    [Theory]
    [InlineData("Lyrics:\nLXNGVX, Warriyo - Mortals Funk Remix")]
    [InlineData("Artwork: Mortals Funk Remix - Mizah")]
    [InlineData("Previous YouTube video:\nWrong Artist - Mortals Funk Remix")]
    [InlineData("Check out Wrong Artist - Mortals Funk Remix")]
    [InlineData("Official Audio - Mortals Funk Remix")]
    [InlineData("Original Mix - Mortals Funk Remix")]
    public void Extract_IgnoresNonPerformerAndPromotionalSections(string description)
    {
        var evidence = YouTubeDescriptionArtistEvidenceParser.Extract(
            "MORTALS FUNK REMIX // Victory Royale B**ch!",
            description);

        Assert.Empty(evidence.Credits);
    }

    [Theory]
    [InlineData("Cash Cash & ROZES - Up So High (Lyrics)", "Up So High", "⏬ Download Cash Cash & ROZES - Up So High")]
    [InlineData("Cash Cash & ROZES - Up So High (Lyrics)", "Up So High", "👩‍💻 Share Cash Cash & ROZES - Up So High")]
    [InlineData("Cash Cash & ROZES - Up So High (Lyrics)", "Up So High", "👩‍💻 Share Cash Cash & ROZES - Up So High with your friends!")]
    [InlineData("Cash Cash & ROZES - Up So High (Lyrics)", "Up So High", "🎤 Lyrics: Cash Cash & ROZES - Up So High")]
    [InlineData("Vice Ft. Jon Bellion - Obsession [Official Audio]", "Obsession", "Vice - Obsession Ft Jon Bellion OUT NOW!")]
    public void ParseSearchHypotheses_IgnoresPromotionalLinesForExplicitTitles(string title, string track, string description)
    {
        var observation = YouTubeObservation(title, track, "Uploader", description);
        var hypotheses = TrackObservationParser.ParseSearchHypotheses(ObservationInput.Read(observation, observation.OwnerUserId, DateTimeOffset.UtcNow)!);

        Assert.NotEmpty(hypotheses);
        Assert.DoesNotContain(hypotheses, hypothesis => hypothesis.IsDescriptionArtistEvidence || hypothesis.HasConflictingArtistEvidence);
    }

    [Theory]
    [InlineData("Download Festival", "Up So High")]
    [InlineData("Share", "Up So High")]
    [InlineData("Other Artist", "Lights Out Now!")]
    public void Extract_PreservesArtistsAndExactTitlesWithPromotionalWords(string artist, string title)
    {
        var evidence = YouTubeDescriptionArtistEvidenceParser.Extract(
            $"Explicit Artist - {title} (Lyrics)",
            $"{artist} - {title}");

        var credit = Assert.Single(evidence.Credits);
        Assert.Equal(artist, credit.Artist);
        Assert.Equal(title, credit.Title);
    }

    [Fact]
    public void Extract_PreservesFeaturedArtistCreditsWithoutAPromotionalEnding()
    {
        var evidence = YouTubeDescriptionArtistEvidenceParser.Extract(
            "Vice Ft. Jon Bellion - Obsession [Official Audio]",
            "Vice - Obsession Ft Jon Bellion");

        var credit = Assert.Single(evidence.Credits);
        Assert.Equal("Vice", credit.Artist);
        Assert.Equal("Obsession Ft Jon Bellion", credit.Title);
    }

    [Fact]
    public void ParseSearchHypotheses_PromotionalLinesDoNotHideAContradictoryPerformerCredit()
    {
        const string title = "Cash Cash & ROZES - Up So High (Lyrics)";
        const string description = "⏬ Download Cash Cash & ROZES - Up So High\nOther Artist - Up So High";
        var observation = YouTubeObservation(title, "Up So High", "Uploader", description);

        var hypotheses = TrackObservationParser.ParseSearchHypotheses(ObservationInput.Read(observation, observation.OwnerUserId, DateTimeOffset.UtcNow)!);

        var credit = Assert.Single(hypotheses, hypothesis => hypothesis.IsDescriptionArtistEvidence);
        Assert.Equal("Other Artist", credit.SearchArtist);
        Assert.All(hypotheses, hypothesis => Assert.True(hypothesis.HasConflictingArtistEvidence));
    }

    [Fact]
    public void Extract_FlagsDistinctArtistFamiliesAsConflictingEvidence()
    {
        var evidence = YouTubeDescriptionArtistEvidenceParser.Extract(
            "MORTALS FUNK REMIX // Victory Royale B**ch!",
            "LXNGVX, Warriyo - Mortals Funk Remix\nOther Artist - Mortals Funk Remix");

        Assert.Equal(2, evidence.Credits.Count);
        Assert.True(evidence.HasConflictingAttributions);
    }

    [Fact]
    public void ParseSearchHypotheses_PrioritizesDescriptionCreditsAndPreservesPlaybackMarkers()
    {
        var observation = YouTubeObservation(
            "MORTALS FUNK REMIX // Victory Royale B**ch! (Slowed)",
            "MORTALS FUNK REMIX",
            "MrMoMMusic",
            "LXNGVX, Warriyo - Mortals Funk Remix");

        var hypotheses = TrackObservationParser.ParseSearchHypotheses(ObservationInput.Read(observation, observation.OwnerUserId, DateTimeOffset.UtcNow)!);
        var descriptionHypothesis = hypotheses[0];

        Assert.True(descriptionHypothesis.IsDescriptionArtistEvidence);
        Assert.Equal("Mortals Funk Remix", descriptionHypothesis.SearchTitle);
        Assert.Equal("LXNGVX, Warriyo", descriptionHypothesis.SearchArtist);
        Assert.Contains("slowed", descriptionHypothesis.PlaybackModifiers);
        Assert.Equal("LXNGVX, Warriyo - Mortals Funk Remix", descriptionHypothesis.ArtistEvidenceLine);
        Assert.Contains(hypotheses, hypothesis => hypothesis.SearchArtist == "MrMoMMusic");
    }

    [Theory]
    [InlineData("Other Artist - Mortals Funk Remix")]
    [InlineData("Explicit Artist - Mortals Funk Remix\nOther Artist - Mortals Funk Remix")]
    public void ParseSearchHypotheses_FlagsDescriptionConflictWithArtistNamedInTitleOnAllHypotheses(string description)
    {
        var observation = YouTubeObservation(
            "Explicit Artist - Mortals Funk Remix",
            "Mortals Funk Remix",
            "Uploader",
            description);

        var hypotheses = TrackObservationParser.ParseSearchHypotheses(ObservationInput.Read(observation, observation.OwnerUserId, DateTimeOffset.UtcNow)!);

        var credit = Assert.Single(hypotheses, hypothesis => hypothesis.IsDescriptionArtistEvidence);
        Assert.Equal("Other Artist", credit.SearchArtist);
        Assert.All(hypotheses, hypothesis => Assert.True(hypothesis.HasConflictingArtistEvidence));
    }

    [Fact]
    public void ParseSearchHypotheses_EchoPreservesFeaturedCreditsAndAutomaticMatchEligibility()
    {
        const string title = "Audien feat. Ruby Prophet - Circles";
        var observation = YouTubeObservation(title, "Circles", "Uploader", title);
        var input = ObservationInput.Read(observation, observation.OwnerUserId, DateTimeOffset.UtcNow)!;

        var hypotheses = TrackObservationParser.ParseSearchHypotheses(input);
        Assert.DoesNotContain(hypotheses, hypothesis => hypothesis.IsDescriptionArtistEvidence || hypothesis.HasConflictingArtistEvidence);
        Assert.Equal(["audien", "ruby prophet"], hypotheses[0].ArtistCredits);

        var candidate = new TrackMatchSearchCandidate
        {
            CandidateSource = "spotify",
            ExternalId = "circles",
            Title = "Circles",
            Artist = "Audien feat. Ruby Prophet",
            ArtistCredits = ["Audien", "Ruby Prophet"]
        };
        Assert.True(TrackMatchScorer.Score(input, candidate, new TrackMatchingOptions()).IsAutoMatchEligible);
    }

    [Fact]
    public void ParseSearchHypotheses_FlagsConflictingDescriptionCreditsOnEveryHypothesis()
    {
        var observation = YouTubeObservation(
            "Mortals Funk Remix",
            "Mortals Funk Remix",
            "Uploader",
            "LXNGVX, Warriyo - Mortals Funk Remix\nOther Artist - Mortals Funk Remix");

        var hypotheses = TrackObservationParser.ParseSearchHypotheses(ObservationInput.Read(observation, observation.OwnerUserId, DateTimeOffset.UtcNow)!);

        Assert.Equal(2, hypotheses.Count(hypothesis => hypothesis.IsDescriptionArtistEvidence));
        Assert.All(hypotheses, hypothesis => Assert.True(hypothesis.HasConflictingArtistEvidence));
    }

    [Fact]
    public void ParseSearchHypotheses_DoesNotTreatUploaderAsExplicitTitleArtist()
    {
        var observation = YouTubeObservation(
            "MORTALS FUNK REMIX // Victory Royale B**ch!",
            "MORTALS FUNK REMIX",
            "MrMoMMusic",
            "LXNGVX, Warriyo - Mortals Funk Remix");

        var hypotheses = TrackObservationParser.ParseSearchHypotheses(ObservationInput.Read(observation, observation.OwnerUserId, DateTimeOffset.UtcNow)!);

        Assert.DoesNotContain(hypotheses, hypothesis => hypothesis.HasConflictingArtistEvidence);
    }

    private static TrackObservation YouTubeObservation(
        string originalTitle,
        string title,
        string artist,
        string? description) => new()
    { InputKind = ObservationInputKind.Private,
        Id = Guid.NewGuid(), OwnerUserId = 1,
        SourceType = "youtube",
        ExternalId = Guid.NewGuid().ToString("N"),
        Title = title,
        Artist = artist,
        PrivateInputJson = JsonSerializer.Serialize(new TrackObservationMetadata
        {
            OriginalTitle = originalTitle,
            OriginalArtist = artist,
            ChannelTitle = artist,


            Description = description
        }),
        MatchStatus = TrackMatchingStatuses.Pending
    };
}
