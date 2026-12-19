using Cantaro.Api.Models;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cantaro.Api.Services;

/// <summary>Allowlisted provider facts. Account responses and search queries are not catalog evidence.</summary>
public sealed class ProviderCatalogFacts
{
    public required string Title { get; init; }
    public string? Artist { get; init; }
    public IReadOnlyList<string> Albums { get; init; } = [];
    public string? ThumbnailUrl { get; init; }
    public string? ProviderUrl { get; init; }
    public int? DurationSeconds { get; init; }
    public string? Isrc { get; init; }
    public string? MusicBrainzRecordingId { get; init; }
    public IReadOnlyList<ArtistCreditMetadata> ArtistCredits { get; init; } = [];
    public TrackVersionFlags VersionFlags { get; init; }
    public string? OriginalTitle { get; init; }
    public string? ChannelTitle { get; init; }
    public string? ChannelId { get; init; }
    public string? Description { get; init; }
    public string? CategoryId { get; init; }
    public IReadOnlyList<string> TopicCategories { get; init; } = [];

    // Used only when a provider response is verified. It is not part of FactsJson.
    internal DateTimeOffset? ProviderDate { get; init; }

    internal static bool HaveSameSpotifyRecordingEvidence(string previousJson, string currentJson)
    {
        try
        {
            // Validate legacy values using the same types as catalog reads before comparing JSON.
            if (JsonSerializer.Deserialize<ProviderCatalogFacts>(previousJson) is not { } previous
                || string.IsNullOrWhiteSpace(previous.Title)
                || previous.Albums is null || previous.TopicCategories is null
                || previous.ArtistCredits is null || previous.ArtistCredits.Any(credit => credit is null))
                return false;

            var oldEvidence = ReadRecordingEvidence(previousJson);
            var newEvidence = ReadRecordingEvidence(currentJson);
            // Omitted legacy properties have the same meaning as their declared defaults.
            foreach (var (name, value) in DefaultFacts)
                if (!oldEvidence.ContainsKey(name) && newEvidence.ContainsKey(name))
                    oldEvidence.Add(name, value?.DeepClone());
            return JsonNode.DeepEquals(oldEvidence, newEvidence);
        }
        catch (JsonException) { return false; }
        catch (ArgumentException) { return false; } // Duplicate JSON property.
    }

    private static readonly JsonObject DefaultFacts = JsonSerializer.SerializeToNode(new ProviderCatalogFacts
    {
        Title = ""
    })!.AsObject();

    private static JsonObject ReadRecordingEvidence(string json)
    {
        var facts = JsonNode.Parse(json)!.AsObject();
        facts.Remove(nameof(ThumbnailUrl));
        facts.Remove(nameof(ProviderUrl));
        facts.Remove(nameof(ProviderDate));
        foreach (var credit in facts[nameof(ArtistCredits)]?.AsArray() ?? [])
        {
            var artist = credit!.AsObject();
            // Older payloads can omit fields whose effective value is null.
            foreach (var (name, value) in DefaultCredit)
                if (!artist.ContainsKey(name)) artist.Add(name, value?.DeepClone());
            artist.Remove(nameof(ArtistCreditMetadata.ArtworkUrl));
            artist.Remove(nameof(ArtistCreditMetadata.ProfileUrl));
        }
        return facts;
    }

    private static readonly JsonObject DefaultCredit =
        JsonSerializer.SerializeToNode(new ArtistCreditMetadata { Name = "" })!.AsObject();
}

internal static class CatalogVerificationMethods
{
    public const string SpotifyApplication = "spotify_application_catalog";
    public const string YouTubePublicVideo = "youtube_public_video_response";
    public const string MusicBrainz = "musicbrainz_recording_response";

    public static bool Matches(string source, string? method) => (source, method) is
        ("spotify", SpotifyApplication) or ("youtube", YouTubePublicVideo) or ("musicbrainz", MusicBrainz);
}

internal readonly record struct ProviderCatalogNormalizedFacts(
    string? Title,
    string? Artist,
    string? Isrc,
    string? MusicBrainzRecordingId)
{
    public static ProviderCatalogNormalizedFacts FromFacts(ProviderCatalogFacts facts) => new(
        NormalizeText(facts.Title),
        NormalizeText(facts.Artist),
        TrackIdentityResolver.NormalizeIsrc(facts.Isrc),
        NormalizeText(facts.MusicBrainzRecordingId));

    public static ProviderCatalogNormalizedFacts FromJson(string? factsJson)
    {
        if (string.IsNullOrWhiteSpace(factsJson)) return default;
        try
        {
            var facts = JsonSerializer.Deserialize<ProviderCatalogFacts>(factsJson);
            return facts is null ? default : FromFacts(facts);
        }
        catch (JsonException) { return default; }
    }

    private static string? NormalizeText(string? value)
    {
        var normalized = TrackTextNormalizer.Normalize(value);
        return normalized.Length == 0 ? null : normalized;
    }
}
