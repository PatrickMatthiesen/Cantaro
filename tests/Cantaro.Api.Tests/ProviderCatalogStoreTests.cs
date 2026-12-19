using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class ProviderCatalogStoreTests
{
    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 1)]
    [InlineData(6, 1)]
    [InlineData(7, 7)]
    [InlineData(29, 7)]
    [InlineData(30, 30)]
    [InlineData(89, 30)]
    [InlineData(90, 90)]
    [InlineData(364, 90)]
    [InlineData(365, 180)]
    [InlineData(729, 180)]
    [InlineData(730, 365)]
    public void AgeSetsTheMaximumIntervalWithProviderCaps(int ageDays, int intervalDays)
    {
        var now = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);
        var date = now.AddDays(-ageDays);

        Assert.Equal(intervalDays, ProviderCatalogFreshness.MaximumDays("musicbrainz", now, date));
        Assert.Equal(Math.Min(intervalDays, 30), ProviderCatalogFreshness.MaximumDays("spotify", now, date));
        Assert.Equal(Math.Min(intervalDays, 30), ProviderCatalogFreshness.MaximumDays("youtube", now, date));
    }

    [Fact]
    public async Task RechecksAdvanceOneTierWhenDueAndChangedFactsResetTheInterval()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var releaseDate = clock.GetUtcNow().AddDays(-1000);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();
        var store = new ProviderCatalogStore(services.GetRequiredService<IServiceScopeFactory>(), clock);
        Task<ProviderCatalogItem> VerifyAsync(string title) => store.RecordVerifiedAsync("musicbrainz", "recording",
            CatalogVerificationMethods.MusicBrainz, new ProviderCatalogFacts { Title = title, ProviderDate = releaseDate }, default);

        var first = await VerifyAsync("Song");
        Assert.Equal(TimeSpan.FromDays(365), first.RevalidateAfter - first.VerifiedAt);
        var changed = await VerifyAsync("Song (Live)");
        Assert.Equal(first.Revision + 1, changed.Revision);
        Assert.Equal(TimeSpan.FromDays(1), changed.RevalidateAfter - changed.VerifiedAt);

        clock.Advance(TimeSpan.FromHours(2));
        var previous = await VerifyAsync("Song (Live)");
        Assert.Equal(TimeSpan.FromDays(1), previous.RevalidateAfter - previous.VerifiedAt);
        foreach (var next in new[] { 7, 30, 90, 180, 365, 365 })
        {
            clock.SetUtcNow(previous.RevalidateAfter!.Value);
            Assert.False(ProviderCatalogPolicy.IsUsable(await store.FindAsync("musicbrainz", "recording", default),
                clock.GetUtcNow()));
            previous = await VerifyAsync("Song (Live)");
            Assert.Equal(changed.Revision, previous.Revision);
            Assert.Equal(TimeSpan.FromDays(next), previous.RevalidateAfter - previous.VerifiedAt);
        }
    }

    [Fact]
    public async Task BatchVerificationUsesEachItemsProviderDate()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();
        var store = new ProviderCatalogStore(services.GetRequiredService<IServiceScopeFactory>(), clock);

        var items = await store.RecordVerifiedBatchAsync("youtube", CatalogVerificationMethods.YouTubePublicVideo,
        [
            ("new", new ProviderCatalogFacts { Title = "New video", ProviderDate = now.AddDays(-2) }),
            ("old", new ProviderCatalogFacts { Title = "Old video", ProviderDate = now.AddDays(-1000) }),
            ("undated", new ProviderCatalogFacts { Title = "Undated video" })
        ], [], default);

        var intervals = items.ToDictionary(item => item.ExternalId, item => item.RevalidateAfter - item.VerifiedAt);
        Assert.Equal(TimeSpan.FromDays(1), intervals["new"]);
        Assert.Equal(TimeSpan.FromDays(30), intervals["old"]);
        Assert.Equal(TimeSpan.FromDays(7), intervals["undated"]);
    }

    [Fact]
    public async Task PublicFactsAreSharedWithoutTrackAssociationAndLeaseRefreshDoesNotChangeRevision()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection()
            .AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connection))
            .AddSingleton<TimeProvider>(TimeProvider.System)
            .BuildServiceProvider();
        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();
        var store = new ProviderCatalogStore(services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var facts = new ProviderCatalogFacts { Title = "Song", Artist = "Artist", Isrc = "USABC1234567" };

        var first = await store.RecordVerifiedAsync("spotify", "provider-id",
            CatalogVerificationMethods.SpotifyApplication, facts, default);
        var refreshed = await store.RecordVerifiedAsync("spotify", "provider-id",
            CatalogVerificationMethods.SpotifyApplication, facts, default);

        Assert.Equal(first.Id, refreshed.Id);
        Assert.Equal(first.Revision, refreshed.Revision);
        Assert.True(refreshed.VerifiedAt >= first.VerifiedAt);
        Assert.Equal(CatalogVisibility.Public, refreshed.VisibilityState);
        Assert.Empty(await ReadSourcesAsync(services));

        var changed = await store.RecordVerifiedAsync("spotify", "provider-id",
            CatalogVerificationMethods.SpotifyApplication,
            new ProviderCatalogFacts { Title = "Song (Live)", Artist = "Artist", Isrc = "USABC1234567" }, default);
        Assert.Equal(first.Revision + 1, changed.Revision);

        await store.MarkWithdrawnAsync("spotify", "provider-id", default);
        var withdrawn = await store.FindAsync("spotify", "provider-id", default);
        Assert.Equal(CatalogVisibility.Withdrawn, withdrawn!.VisibilityState);
        Assert.Equal(changed.Revision + 1, withdrawn.Revision);
    }

    [Fact]
    public async Task FactsUpsertRetainsAssociationStateAndMakesChangedFactsProofStale()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();
        var store = new ProviderCatalogStore(services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var facts = new ProviderCatalogFacts { Title = "Song", Artist = "Artist" };
        var item = await store.RecordVerifiedAsync("spotify", "association", CatalogVerificationMethods.SpotifyApplication, facts, default);
        Guid trackId;
        string? anchor;
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var track = new Track { Id = Guid.NewGuid() };
            trackId = track.Id;
            db.Tracks.Add(track);
            var tracked = await db.ProviderCatalogItems.SingleAsync();
            tracked.RevalidateAfter = tracked.VerifiedAt!.Value.AddDays(30);
            Assert.True(await new ProviderRecordingAssociations(db).TryAssociateAsync(track, tracked, null, true, default));
            await db.SaveChangesAsync();
            anchor = tracked.AssociationEvidenceJson;
        }
        var renewed = await store.RecordVerifiedAsync("spotify", "association", CatalogVerificationMethods.SpotifyApplication,
            new ProviderCatalogFacts { Title = "Song", Artist = "Artist", ProviderDate = DateTimeOffset.UtcNow }, default);
        Assert.Equal(trackId, renewed.TrackId);
        Assert.Equal(item.Revision, renewed.Revision);
        Assert.Equal(item.FactsJson, renewed.FactsJson);
        Assert.Equal(1, renewed.AssociationRevision);
        Assert.Equal(TimeSpan.FromDays(1), renewed.RevalidateAfter - renewed.VerifiedAt);
        Assert.True(ProviderCatalogPolicy.IsVerified(renewed, DateTimeOffset.UtcNow));
        var changed = await store.RecordVerifiedAsync("spotify", "association", CatalogVerificationMethods.SpotifyApplication,
            new ProviderCatalogFacts { Title = "Other", Artist = "Artist" }, default);
        Assert.Equal(trackId, changed.TrackId);
        Assert.Equal(1, changed.AssociationRevision);
        Assert.Equal(anchor, changed.AssociationEvidenceJson);
        Assert.Equal(item.Revision, changed.AssociationFactsRevision);
        Assert.False(ProviderCatalogPolicy.IsVerified(changed, DateTimeOffset.UtcNow));
    }

    private static async Task<ProviderCatalogItem[]> ReadSourcesAsync(ServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ProviderCatalogItems.Where(item => item.TrackId != null).ToArrayAsync();
    }
}
