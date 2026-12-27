using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class ProviderCatalogStorePresentationRefreshTests
{
    [Theory]
    [InlineData("""{"Title":"Song","Title":"Song"}""")]
    [InlineData("""{"Title":"Song","ExtraEvidence":"other-recording"}""")]
    [InlineData("""{"Title":"Song","ArtistCredits":null}""")]
    [InlineData("""{"Title":"Song","DurationSeconds":"invalid"}""")]
    [InlineData("""{"Title":"Song","Albums":["Different album"]}""")]
    [InlineData("""{"Title":"Song","VersionFlags":2}""")]
    public void AmbiguousOrDifferentLegacyFactsDoNotPreserveRecordingEvidence(string previousJson)
    {
        var currentJson = JsonSerializer.Serialize(new ProviderCatalogFacts { Title = "Song" });
        Assert.False(ProviderCatalogFacts.HaveSameSpotifyRecordingEvidence(previousJson, currentJson));
    }

    [Fact]
    public async Task PresentationRefreshOnSqlite()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await VerifyRefreshAsync(options => options.UseSqlite(connection));
    }

    [PostgresFact]
    public async Task PresentationRefreshOnPostgres()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        await VerifyRefreshAsync(options => options.UseNpgsql(schema.Db.Database.GetConnectionString()));
    }

    private static async Task VerifyRefreshAsync(Action<DbContextOptionsBuilder> configure)
    {
        const string externalId = "provider-id";
        const string method = CatalogVerificationMethods.SpotifyApplication;
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var beforeComparison = new BeforeComparedUpsert();
        await using var services = new ServiceCollection().AddDbContext<ApplicationDbContext>(options =>
        {
            configure(options);
            options.AddInterceptors(beforeComparison);
        }).BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync();
        var store = new ProviderCatalogStore(services.GetRequiredService<IServiceScopeFactory>(), clock);
        ProviderCatalogFacts Facts(string artwork, int duration = 180, string artistId = "artist-id", bool includeImage = true) => new()
        {
            Title = "Song", Artist = "Artist", DurationSeconds = duration, Albums = ["Album"],
            Isrc = "USABC1234567", ThumbnailUrl = $"https://example.com/{artwork}",
            ProviderUrl = $"https://example.com/track/{artwork}",
            ArtistCredits = [new ArtistCreditMetadata
            {
                Name = "Artist", Provider = "spotify", ExternalId = artistId,
                ProfileUrl = $"https://example.com/artist/{artwork}", ArtworkUrl = includeImage ? $"https://example.com/image/{artwork}" : null
            }],
            ProviderDate = clock.GetUtcNow().AddYears(-3)
        };
        Task<ProviderCatalogItem> VerifyAsync(ProviderCatalogFacts facts) =>
            store.RecordVerifiedAsync("spotify", externalId, method, facts, default);

        var original = await VerifyAsync(Facts("old"));
        var item = await db.ProviderCatalogItems.SingleAsync();
        var track = new Track { Id = Guid.NewGuid() };
        db.Tracks.Add(track);
        Assert.True(await new ProviderRecordingAssociations(db, clock: clock)
            .TryAssociateAsync(track, item, null, true, default));
        await db.SaveChangesAsync();
        var associationRevision = item.AssociationRevision;
        var associationEvidence = item.AssociationEvidenceJson;
        db.ChangeTracker.Clear();

        var receiptSource = new TrackObservation { SourceType = "spotify", ExternalId = externalId, MatchStatus = "matched" };
        ObservationInput.RecordMatch(receiptSource, new(ObservationMatchKind.OwnerSource, original.Id,
            CatalogRevision: original.Revision));

        var legacy = JsonNode.Parse(original.FactsJson)!.AsObject();
        legacy.Remove(nameof(ProviderCatalogFacts.VersionFlags));
        legacy.Remove(nameof(ProviderCatalogFacts.CategoryId));
        legacy[nameof(ProviderCatalogFacts.ProviderDate)] = "2021-01-01";
        legacy[nameof(ProviderCatalogFacts.ArtistCredits)]![0]!.AsObject().Remove(nameof(ArtistCreditMetadata.Role));
        var legacyJson = legacy.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        await db.ProviderCatalogItems.ExecuteUpdateAsync(update => update.SetProperty(row => row.FactsJson, legacyJson));
        clock.SetUtcNow(original.RevalidateAfter!.Value);

        var refreshed = await VerifyAsync(Facts("new"));
        Assert.Equal(original.Id, refreshed.Id);
        Assert.Equal(original.Revision, refreshed.Revision);
        Assert.Equal(associationRevision, refreshed.AssociationRevision);
        Assert.Equal(associationEvidence, refreshed.AssociationEvidenceJson);
        Assert.Equal(track.Id, refreshed.TrackId);
        Assert.True(ProviderCatalogPolicy.IsVerified(refreshed, clock.GetUtcNow()));
        Assert.False(ProviderRecordingAssociations.ConflictsWithCatalogRevision(receiptSource, refreshed));
        Assert.Equal("https://example.com/new",
            ProviderCatalogPolicy.ReadFacts(refreshed, clock.GetUtcNow())?.ThumbnailUrl);
        Assert.Equal(TimeSpan.FromDays(1), refreshed.RevalidateAfter - refreshed.VerifiedAt);

        clock.SetUtcNow(refreshed.RevalidateAfter!.Value);
        var simplified = await VerifyAsync(Facts("new", includeImage: false));
        Assert.Equal(refreshed.Revision, simplified.Revision);
        Assert.Equal(refreshed.FactsJson, simplified.FactsJson);
        Assert.Equal(TimeSpan.FromDays(7), simplified.RevalidateAfter - simplified.VerifiedAt);

        // Change identity after the refresh has read and compared the old payload.
        // The write must compare again and must not miss either identity change.
        beforeComparison.Run = async () => { await VerifyAsync(Facts("racing", duration: 181)); };
        var raced = await VerifyAsync(Facts("later"));
        Assert.Null(beforeComparison.Run);
        Assert.Equal(refreshed.Revision + 2, raced.Revision);
        Assert.Equal(original.Revision, raced.AssociationFactsRevision);
        Assert.False(ProviderCatalogPolicy.IsVerified(raced, clock.GetUtcNow()));
        Assert.True(ProviderRecordingAssociations.ConflictsWithCatalogRevision(receiptSource, raced));

        var changedCredit = await VerifyAsync(Facts("later", artistId: "different-artist", includeImage: false));
        Assert.Equal(raced.Revision + 1, changedCredit.Revision);
        Assert.Null(Assert.Single(ProviderCatalogPolicy.ReadFacts(changedCredit, clock.GetUtcNow())!.ArtistCredits).ArtworkUrl);
        Assert.Equal(associationRevision, changedCredit.AssociationRevision);

        await db.ProviderCatalogItems.ExecuteUpdateAsync(update => update
            .SetProperty(row => row.VerificationMethod, CatalogVerificationMethods.YouTubePublicVideo)
            .SetProperty(row => row.AssociationState, RecordingAssociationState.Conflicted));
        var changedProvenance = await VerifyAsync(Facts("later", artistId: "different-artist"));
        Assert.Equal(changedCredit.Revision + 1, changedProvenance.Revision);
        Assert.Equal(RecordingAssociationState.Conflicted, changedProvenance.AssociationState);

        await store.MarkWithdrawnAsync("spotify", externalId, default);
        Assert.Empty(await store.RecordSpotifySearchBatchAsync([(externalId, Facts("search"))], default));
        var withdrawn = await store.FindAsync("spotify", externalId, default);
        Assert.Equal(CatalogVisibility.Withdrawn, withdrawn!.VisibilityState);
        Assert.Equal(changedProvenance.Revision + 1, withdrawn.Revision);
        var restored = await VerifyAsync(Facts("later", artistId: "different-artist", includeImage: false));
        Assert.Equal(withdrawn.Revision + 1, restored.Revision);
        Assert.Null(Assert.Single(ProviderCatalogPolicy.ReadFacts(restored, clock.GetUtcNow())!.ArtistCredits).ArtworkUrl);
        Assert.False(ProviderCatalogPolicy.IsVerified(restored, clock.GetUtcNow()));
    }

    private sealed class BeforeComparedUpsert : DbCommandInterceptor
    {
        public Func<Task>? Run { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Run is { } run && command.CommandText.StartsWith("WITH compared", StringComparison.Ordinal))
            {
                Run = null;
                await run();
            }
            return result;
        }
    }
}
