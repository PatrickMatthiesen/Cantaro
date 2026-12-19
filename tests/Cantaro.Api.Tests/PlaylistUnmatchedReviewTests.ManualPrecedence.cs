using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class PlaylistUnmatchedReviewManualPrecedenceTests : PlaylistUnmatchedReviewTestBase
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Confirmation_PrecedesLaterOwnedObservationAndCurrentProviderOccurrence(
        bool currentOccurrence, bool sourceObservation)
    {
        await using var scope = await Scope.CreateAsync("spotify");
        if (!sourceObservation)
        {
            scope.Entry.TrackObservationId = null;
            scope.Entry.TrackObservation = null;
        }
        await scope.Db.SaveChangesAsync();
        await scope.Review.ConfirmAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id,
            scope.Entry.Id, scope.Token(Candidate("chosen-id")), default);
        var proof = PlaylistMatchingProgress.Read(scope.Link.MatchingProgressJson)[scope.Entry.Id];
        await AddOwnedAlternativeAsync(scope, "alternative-a");
        var provider = new ReviewResolverProvider(scope.Db, scope.Playlist.Name)
        {
            RemoteIds = currentOccurrence ? ["alternative-a"] : []
        };
        var writer = new ReviewWriter(provider);
        scope.Db.ChangeTracker.Clear();

        Assert.Empty(await scope.Review.ListAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id, default));
        Assert.Equal("chosen-id", await provider.ResolveAsync(
            new PlatformAccountContext(scope.UserId, 51, "account"), scope.Entry, default));
        await RunReviewSyncAsync(scope, provider, writer);
        await AssertManualChoiceAsync(scope, proof);
        Assert.Equal(["chosen-id"], Assert.Single(writer.Writes));

        scope.Db.ChangeTracker.Clear();
        await RunReviewSyncAsync(scope, provider, writer);
        await AssertManualChoiceAsync(scope, proof);
        Assert.Equal(["chosen-id"], provider.RemoteIds);
        Assert.Single(writer.Writes); // the next pass must retain B without rewriting A
        Assert.Equal(0, provider.Searches);
        Assert.Equal(5, provider.Reads); // initial, pre-write, verification; then two unchanged reads
    }

    [Fact]
    public async Task Confirmation_PreservesAnotherDuplicateEntriesOwnedObservation()
    {
        await using var scope = await Scope.CreateAsync("spotify");
        scope.Playlist.AllowDuplicateTracks = true;
        scope.Entry.TrackObservationId = null;
        scope.Entry.TrackObservation = null;
        await scope.Db.SaveChangesAsync();
        await scope.Review.ConfirmAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id,
            scope.Entry.Id, scope.Token(Candidate("chosen-id")), default);
        var proof = PlaylistMatchingProgress.Read(scope.Link.MatchingProgressJson)[scope.Entry.Id];
        var observation = new TrackObservation {  InputKind = ObservationInputKind.Private, Id = Guid.NewGuid(), OwnerUserId = scope.UserId, TrackId = scope.Entry.TrackId,
            SourceType = "spotify", ExternalId = "alternative-a", Title = "Everything Goes On",
            Artist = "Porter Robinson", DurationSeconds = 160, MatchStatus = TrackMatchingStatuses.Matched  };
        var duplicate = new PlaylistEntry { OwnerUserId = scope.Playlist.UserId, Id = Guid.NewGuid(), PlaylistId = scope.Playlist.Id,
            TrackId = scope.Entry.TrackId, TrackObservation = observation, TrackObservationId = observation.Id, Position = 1 };
        scope.Db.AddRange(duplicate, new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = scope.Entry.TrackId!.Value, SourceType = "spotify", ExternalId = observation.ExternalId, FactsJson = "{}" });
        await scope.Db.SaveChangesAsync();
        var provider = new ReviewResolverProvider(scope.Db, scope.Playlist.Name) { RemoteIds = ["alternative-a"] };
        var writer = new ReviewWriter(provider);
        scope.Db.ChangeTracker.Clear();

        await RunReviewSyncAsync(scope, provider, writer);
        await AssertManualChoiceAsync(scope, proof);
        Assert.Equal(observation.Id, (await scope.Db.PlaylistEntries.SingleAsync(item => item.Id == duplicate.Id)).TrackObservationId);
        Assert.Equal(scope.Entry.TrackId, (await scope.Db.TrackObservations.SingleAsync(item => item.Id == observation.Id)).TrackId);
        Assert.Equal(2, Assert.Single(writer.Writes).Length);
        Assert.Contains("chosen-id", provider.RemoteIds);
        Assert.Contains("alternative-a", provider.RemoteIds);
        Assert.False(await scope.Db.ProviderCatalogItems.AnyAsync(item => item.ExternalId == "chosen-id"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Confirmation_DoesNotConsumeAnotherIdNeededByLaterCanonicalOccurrences(bool staleMetadata)
    {
        await using var scope = await Scope.CreateAsync("spotify");
        scope.Playlist.AllowDuplicateTracks = true;
        scope.Link.SyncMode = "from_cantaro";
        scope.Entry.TrackObservationId = null;
        scope.Entry.TrackObservation = null;
        await scope.Db.SaveChangesAsync();
        await scope.Review.ConfirmAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id,
            scope.Entry.Id, scope.Token(Candidate("chosen-id")), default);
        var proof = PlaylistMatchingProgress.Read(scope.Link.MatchingProgressJson)[scope.Entry.Id];
        await AddOwnedAlternativeAsync(scope, "alternative-a");
        scope.Db.ProviderCatalogItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = scope.Entry.TrackId!.Value, SourceType = "spotify", ExternalId = "alternative-c", FactsJson = "{}" });
        var repeats = Enumerable.Range(1, 2).Select(position => new PlaylistEntry { OwnerUserId = scope.Playlist.UserId,
            Id = Guid.NewGuid(), PlaylistId = scope.Playlist.Id, TrackId = scope.Entry.TrackId, Position = position
        }).ToArray();
        scope.Db.PlaylistEntries.AddRange(repeats);
        await scope.Db.SaveChangesAsync();
        var expectedEntries = new[] { scope.Entry.Id }.Concat(repeats.Select(entry => entry.Id)).ToArray();
        var provider = new ReviewResolverProvider(scope.Db, scope.Playlist.Name)
        {
            RemoteIds = ["alternative-a", "alternative-c"]
        };
        var writer = new ReviewWriter(provider);
        scope.Db.ChangeTracker.Clear();

        await RunReviewSyncAsync(scope, provider, writer);
        Assert.Equal(["chosen-id", "alternative-a", "alternative-c"], Assert.Single(writer.Writes));
        await AssertManualChoiceAsync(scope, proof);
        if (staleMetadata)
        {
            var track = await scope.Db.Tracks.Include(track => track.ProviderItems).SingleAsync(item => item.Id == scope.Entry.TrackId);
            Assert.True(CatalogFixture.SetArtwork(track, "https://example.invalid/art.jpg"));
            await CatalogFixture.AddNewItemsAsync(scope.Db);
            await scope.Db.SaveChangesAsync();
        }
        scope.Db.ChangeTracker.Clear();
        await RunReviewSyncAsync(scope, provider, writer);
        Assert.Single(writer.Writes);
        Assert.Equal(["chosen-id", "alternative-a", "alternative-c"], provider.RemoteIds);
        Assert.Equal(expectedEntries, await scope.Db.PlaylistEntries.Where(entry => entry.PlaylistId == scope.Playlist.Id)
            .OrderBy(entry => entry.Position).Select(entry => entry.Id).ToArrayAsync());
        Assert.Equal(0, provider.Searches);
        await AssertManualChoiceAsync(scope, proof);
        if (staleMetadata)
        {
            provider.RemoteIds = ["alternative-a", "alternative-c"];
            var resolutions = provider.Resolutions;
            scope.Db.ChangeTracker.Clear();
            await RunReviewSyncAsync(scope, provider, writer);
            // A fresh resolver lookup can choose the owned A observation. It must
            // leave the later entries' acknowledged A/C occurrences in place.
            Assert.Equal(2, writer.Writes.Count);
            Assert.Equal(["alternative-a", "alternative-a", "alternative-c"], provider.RemoteIds);
            Assert.Equal(resolutions + 1, provider.Resolutions);
            Assert.Equal(0, provider.Searches);
            var link = await scope.Db.ServicePlaylistMappings.SingleAsync();
            Assert.Equal("success", link.LastSyncStatus);
            Assert.Equal(0, link.UnresolvedCount);
            Assert.Equal(expectedEntries, await scope.Db.PlaylistEntries.Where(entry => entry.PlaylistId == scope.Playlist.Id)
                .OrderBy(entry => entry.Position).Select(entry => entry.Id).ToArrayAsync());
        }
    }

    [Fact]
    public async Task ManualProof_PrecedesAttachedDestinationObservation()
    {
        await using var scope = await Scope.CreateAsync("spotify");
        scope.Link.SyncMode = "from_cantaro";
        scope.Entry.TrackObservation!.SourceType = "spotify";
        scope.Entry.TrackObservation.ExternalId = "alternative-a";
        scope.Db.ProviderCatalogItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = scope.Entry.TrackId!.Value, SourceType = "spotify", ExternalId = "chosen-id", FactsJson = "{}" });
        var proof = PlaylistMatchingProgress.Create(scope.Link, scope.Entry, "chosen-id", manualConfirmation: true);
        scope.Link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(new() { [scope.Entry.Id] = proof });
        await scope.Db.SaveChangesAsync();
        scope.Db.ChangeTracker.Clear();
        var provider = new ReviewResolverProvider(scope.Db, scope.Playlist.Name);
        var writer = new ReviewWriter(provider);

        Assert.Equal("chosen-id", await provider.ResolveAsync(
            new PlatformAccountContext(scope.UserId, 51, "account"), scope.Entry, default));
        await RunReviewSyncAsync(scope, provider, writer);
        Assert.Equal(["chosen-id"], Assert.Single(writer.Writes));
        Assert.Equal(0, provider.Searches);
        await AssertManualChoiceAsync(scope, proof);
    }

    [Theory]
    [InlineData("search-checkpoint")]
    [InlineData("metadata")]
    [InlineData("scope")]
    [InlineData("conflict")]
    [InlineData("legacy")]
    public async Task InvalidOrAutomaticProof_DoesNotOverrideOwnedObservationOrCurrentRead(string invalidation)
    {
        await using var scope = await Scope.CreateAsync("spotify");
        scope.Entry.TrackObservationId = null;
        scope.Entry.TrackObservation = null;
        await scope.Db.SaveChangesAsync();
        await scope.Review.ConfirmAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id,
            scope.Entry.Id, scope.Token(Candidate("chosen-id")), default);
        var proof = PlaylistMatchingProgress.Read(scope.Link.MatchingProgressJson)[scope.Entry.Id];
        switch (invalidation)
        {
            case "metadata": CatalogFixture.SetTitle(scope.Entry.Track!, "Changed title"); break;
            case "scope": proof = proof with { Scope = proof.Scope! with { EntryId = Guid.NewGuid() } }; break;
            case "legacy": proof = proof with { ProofVersion = 1 }; break;
            case "conflict":
                var other = new Track {  Id = Guid.NewGuid() };
                scope.Db.Tracks.Add(other);
                var conflict = new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = other.Id, SourceType = "spotify", ExternalId = "chosen-id", FactsJson = "{}" };
                scope.VerifyMapping(conflict);
                scope.Db.ProviderCatalogItems.Add(conflict);
                break;
        }
        await CatalogFixture.AddNewItemsAsync(scope.Db);
        await AddOwnedAlternativeAsync(scope, "alternative-a");
        // A shared private mapping is never a fallback authorization.
        scope.Db.ProviderCatalogItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = scope.Entry.TrackId!.Value, SourceType = "spotify", ExternalId = "global-private-id", FactsJson = "{}" });
        await CatalogFixture.AddNewItemsAsync(scope.Db);
        await scope.Db.SaveChangesAsync();
        if (invalidation == "search-checkpoint")
            proof = PlaylistMatchingProgress.Create(scope.Link, scope.Entry, "chosen-id");
        scope.Link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(new() { [scope.Entry.Id] = proof });
        await scope.Db.SaveChangesAsync();
        scope.Db.ChangeTracker.Clear();
        if (invalidation == "search-checkpoint")
        {
            var entry = await scope.Db.PlaylistEntries.AsNoTracking().Include(item => item.Track)
                .ThenInclude(track => track!.ProviderItems).SingleAsync(item => item.Id == scope.Entry.Id);
            Assert.True(PlaylistMatchingProgress.CanReuse(proof, entry, scope.Link));
            Assert.False(proof.ManualConfirmation);
        }
        var provider = new ReviewResolverProvider(scope.Db, scope.Playlist.Name) { RemoteIds = ["alternative-a"] };
        var writer = new ReviewWriter(provider);
        Assert.Empty(await scope.Review.ListAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id, default));
        Assert.Equal("alternative-a", await provider.ResolveAsync(
            new PlatformAccountContext(scope.UserId, 51, "account"), scope.Entry, default));

        await RunReviewSyncAsync(scope, provider, writer);

        Assert.Equal(["alternative-a"], provider.RemoteIds);
        Assert.Empty(writer.Writes);
        var replacement = Assert.Single(PlaylistMatchingProgress.Read((await scope.Db.ServicePlaylistMappings.SingleAsync()).MatchingProgressJson)).Value;
        Assert.Equal("alternative-a", replacement.ExternalId);
        Assert.False(replacement.ManualConfirmation);
        Assert.Equal(0, provider.Searches);
    }

    private static async Task AddOwnedAlternativeAsync(Scope scope, string externalId)
    {
        var playlist = new Playlist { Id = Guid.NewGuid(), UserId = scope.UserId, Name = "Another owned playlist" };
        var observation = new TrackObservation {  InputKind = ObservationInputKind.Private, Id = Guid.NewGuid(), OwnerUserId = scope.UserId, SourceType = "spotify", ExternalId = externalId,
            TrackId = scope.Entry.TrackId, Title = "Everything Goes On", Artist = "Porter Robinson",
            MatchStatus = TrackMatchingStatuses.Matched  };
        scope.Db.AddRange(new PlaylistEntry { OwnerUserId = playlist.UserId, Id = Guid.NewGuid(), Playlist = playlist, PlaylistId = playlist.Id,
            TrackId = scope.Entry.TrackId, TrackObservation = observation, TrackObservationId = observation.Id },
            new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = scope.Entry.TrackId!.Value, SourceType = "spotify", ExternalId = externalId, FactsJson = "{}" });
        await scope.Db.SaveChangesAsync();
    }

    private static async Task AssertManualChoiceAsync(Scope scope, PlaylistMatchingResult expected)
    {
        var link = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal("success", link.LastSyncStatus);
        Assert.Equal(expected, Assert.Single(PlaylistMatchingProgress.Read(link.MatchingProgressJson),
            item => item.Value.ManualConfirmation).Value);
        Assert.True(expected.ManualConfirmation);
    }
}
