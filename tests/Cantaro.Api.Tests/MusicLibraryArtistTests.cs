using System.Security.Claims;
using System.Text.Json;
using Cantaro.Api.Controllers;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public partial class MusicLibraryQueryServiceTests
{
    private static async Task<Track> AddRecordingAsync(ApplicationDbContext db, string title,
        params ArtistCreditMetadata[] credits)
    {
        var track = new Track { Id = Guid.NewGuid() };
        CatalogFixture.SetFacts(track, JsonSerializer.Serialize(new ProviderCatalogFacts { Title = title, ArtistCredits = credits }), credits.FirstOrDefault()?.Provider ?? "spotify");
        db.Tracks.Add(track);
        var source = track.ProviderItems.Single();
        await new ArtistReconciliationService(db).ReconcileAsync(track, credits, source.SourceType,
            DateTimeOffset.UtcNow, default, sourceItemId: source.Id, sourceRevision: source.Revision);
        await db.SaveChangesAsync();
        return track;
    }

    [Fact]
    public async Task ArtistLookup_KeepsStableLinksFromAnotherCurrentSourceOnTheSameRecording()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(716, "collaboration@example.com");
        var playlist = MakePlaylist(owner.Id, "My music", now);
        db.AddRange(owner, playlist);
        var mbid = Guid.NewGuid().ToString();
        var song = await AddRecordingAsync(db, "Duet", new ArtistCreditMetadata
            { Name = "Lead", Provider = "spotify", ExternalId = "lead", MusicBrainzArtistId = mbid },
            new ArtistCreditMetadata { Name = "Guest" });
        var id = song.ArtistCredits.Single(c => c.Position == 0).ArtistId;
        song.ProviderItems.Single().VisibilityState = CatalogVisibility.Withdrawn;
        CatalogFixture.SetFacts(song, JsonSerializer.Serialize(new ProviderCatalogFacts
        {
            Title = "Duet",
            ArtistCredits = [new() { Name = "Lead", Provider = "musicbrainz", ExternalId = mbid }, new() { Name = "Guest" }]
        }), "musicbrainz");
        await CatalogFixture.AddNewItemsAsync(db);
        db.PlaylistEntries.Add(MakeEntry(playlist, song.Id, null, 0, "cantaro", now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new MusicLibraryQueryService(db);
        var page = await service.GetArtistAsync(id, owner.Id, default);
        Assert.Equal(mbid, Assert.Single(page!.Providers).ExternalId);
        var credits = Assert.Single((await service.GetLibraryAsync(owner.Id, default)).Songs).ArtistCredits;
        Assert.Equal(id.ToString(), credits[0].ArtistId);
        Assert.Null(credits[1].ArtistId);
    }

    [Fact]
    public async Task ArtistLookup_RestoresYouTubeDisplayOrderWithoutReassigningMatchingKeys()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(717, "credits@example.com");
        var playlist = MakePlaylist(owner.Id, "My music", now);
        db.AddRange(owner, playlist);
        const string artist = "Rival x Sabai, Jay Mason, (G)I-DLE";
        var keys = TrackMetadataParser.Parse("Song", artist, false).ArtistCredits
            .Select(name => new ArtistCreditMetadata { Name = name }).ToArray();
        var song = new Track { Id = Guid.NewGuid() };
        CatalogFixture.SetFacts(song, JsonSerializer.Serialize(new ProviderCatalogFacts
            { Title = "Song", Artist = artist, ArtistCredits = keys }), "youtube");
        db.Tracks.Add(song);
        var source = song.ProviderItems.Single();
        await new ArtistReconciliationService(db).ReconcileAsync(song, keys, "youtube", now, default,
            sourceItemId: source.Id, sourceRevision: source.Revision);
        var jay = song.ArtistCredits.Single(c => c.CreditedName == "jay mason").ArtistId;
        db.PlaylistEntries.Add(MakeEntry(playlist, song.Id, null, 0, "cantaro", now));
        await db.SaveChangesAsync();
        var page = await new MusicLibraryQueryService(db).GetArtistAsync(jay, owner.Id, default);
        Assert.Equal("Jay Mason", page!.Name);
        var credits = Assert.Single(page.Songs).ArtistCredits;
        Assert.Equal(["Rival", "Sabai", "Jay Mason", "(G)I-DLE"], credits.Select(c => c.CreditedName));
        Assert.Equal(" x ", credits[0].JoinPhrase);
        Assert.Equal(jay.ToString(), credits[2].ArtistId);
    }

    [Fact]
    public async Task ArtistRoutes_ResolveReconciledIdentityAndScopeLibraryFilter()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(701, "owner@example.com");
        var other = TestUserFactory.Create(702, "other@example.com");
        var playlist = MakePlaylist(owner.Id, "My music", now);
        var privateList = MakePlaylist(other.Id, "Other playlist", now);
        db.AddRange(owner, other, playlist, privateList);
        var guest = new ArtistCreditMetadata { Name = "Guest", Role = TrackArtistRole.Featured };
        var stable = guest with { Provider = "spotify", ExternalId = "guest-id", CanonicalName = "Guest artist",
            ArtworkUrl = "https://images.example/guest.jpg" };
        var related = await AddRecordingAsync(db, "Related", stable);
        var id = related.ArtistCredits.Single().ArtistId;
        var lead = new ArtistCreditMetadata { Name = "Lead", JoinPhrase = " feat. " };
        var song = await AddRecordingAsync(db, "Duet", lead, guest);
        var previousId = song.ArtistCredits.Single(c => c.Position == 1).ArtistId;
        Assert.NotEqual(id, previousId);
        var item = song.ProviderItems.Single();
        item.Revision++;
        CatalogFixture.Verify(item, new ProviderCatalogFacts { Title = "Duet", ArtistCredits = [lead, stable] });
        await new ArtistReconciliationService(db).ReconcileAsync(song, [lead, stable], "spotify", now, default,
            sourceItemId: item.Id, sourceRevision: item.Revision);
        var link = await db.ArtistProviderLinks.SingleAsync();
        link.VerifiedAt = now;
        link.RevalidateAfter = now.AddHours(1);
        link.VerificationMethod = CatalogVerificationMethods.SpotifyApplication;
        link.ArtworkUrl = "https://images.example/stale.jpg";
        link.RawMetadata = "not for display";
        await db.SaveChangesAsync();
        var hidden = await AddRecordingAsync(db, "Someone else's song", stable);
        var namesake = await AddRecordingAsync(db, "Different artist", guest);
        db.TrackRelations.Add(new TrackRelation { FromTrackId = related.Id, ToTrackId = song.Id, RelationType = TrackRelationType.RemixOf });
        db.PlaylistEntries.AddRange(MakeEntry(playlist, song.Id, null, 0, "cantaro", now),
            MakeEntry(playlist, song.Id, null, 1, "cantaro", now),
            MakeEntry(playlist, namesake.Id, null, 2, "cantaro", now),
            MakeEntry(privateList, hidden.Id, null, 0, "cantaro", now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        using var store = new UserStore<User, IdentityRole<int>, ApplicationDbContext, int>(db);
        using var manager = new UserManager<User>(store, Options.Create(new IdentityOptions()), new PasswordHasher<User>(),
            [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!, NullLogger<UserManager<User>>.Instance);
        var service = new MusicLibraryQueryService(db);
        var controller = new MusicLibraryController(service, manager)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, owner.Id.ToString())], "test"));
        Assert.IsType<NotFoundResult>((await controller.GetArtist(Guid.NewGuid(), default)).Result);
        Assert.IsType<NotFoundResult>((await controller.GetSongsByArtist(Guid.NewGuid(), default)).Result);
        var response = Assert.IsType<OkObjectResult>((await controller.GetArtist(previousId, default)).Result);
        var artist = Assert.IsType<MusicLibraryArtistDto>(response.Value);
        Assert.Equal(id, artist.Id);
        Assert.Equal("Guest artist", artist.Name);
        Assert.Equal("https://images.example/guest.jpg", artist.ArtworkUrl);
        Assert.Equal("https://open.spotify.com/artist/guest-id", Assert.Single(artist.Providers).ProfileUrl);
        Assert.DoesNotContain("not for display", JsonSerializer.Serialize(artist));
        Assert.Equal(["Duet", "Related"], artist.Songs.Select(s => s.Title));
        Assert.Empty(artist.Songs[1].Playlists);
        var filtered = Assert.IsType<OkObjectResult>((await controller.GetSongsByArtist(previousId, default)).Result);
        var duet = Assert.Single(Assert.IsType<List<MusicLibrarySongDto>>(filtered.Value));
        Assert.Equal(2, duet.Playlists.Count);
        Assert.Equal(["Lead", "Guest"], duet.ArtistCredits.Select(c => c.CreditedName));
        Assert.Equal(" feat. ", duet.ArtistCredits[0].JoinPhrase);
        Assert.Equal("featured", duet.ArtistCredits[1].Role);
        Assert.Equal(id.ToString(), duet.ArtistCredits[1].ArtistId);
        var leadId = Guid.Parse(duet.ArtistCredits[0].ArtistId!);
        Assert.Null(await service.GetArtistAsync(leadId, other.Id, default));
        var leadPage = await service.GetArtistAsync(leadId, owner.Id, default);
        Assert.Empty(leadPage!.Providers);
        Assert.Null(leadPage.ArtworkUrl);
        Assert.Equal(id.ToString(), (await service.GetLibraryAsync(owner.Id, default)).Songs.Single(s => s.Title == "Duet").ArtistCredits[1].ArtistId);
        Assert.Equal(id.ToString(), (await service.GetCanonicalSongAsync(song.Id, owner.Id, default))!.RelatedRecordings.Single().ArtistCredits.Single().ArtistId);
    }

    [PostgresFact]
    public async Task ArtistLookup_UsesCurrentProviderFactsAndKeepsReconciledRoles()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(713, "artist-metadata@example.com");
        var playlist = MakePlaylist(owner.Id, "Saved", now);
        db.AddRange(owner, playlist);
        var mbid = Guid.NewGuid().ToString();
        var credit = new ArtistCreditMetadata { Name = "DJ", Role = TrackArtistRole.Remixer,
            JoinPhrase = " & ", Provider = "spotify", ExternalId = "dj", MusicBrainzArtistId = mbid,
            ArtworkUrl = "https://images.example/spotify.jpg" };
        var first = await AddRecordingAsync(db, "Mix", credit);
        var row = first.ArtistCredits.Single();
        var spotify = first.ProviderItems.Single();
        var link = await db.ArtistProviderLinks.SingleAsync(l => l.Provider == "spotify");
        link.VerifiedAt = now;
        link.RevalidateAfter = now.AddDays(1);
        link.VerificationMethod = CatalogVerificationMethods.SpotifyApplication;
        var mbCredit = credit with { Provider = "musicbrainz", ExternalId = mbid, ArtworkUrl = null };
        var second = await AddRecordingAsync(db, "Live", mbCredit);
        var mb = second.ProviderItems.Single();
        mb.Revision++;
        var next = mbCredit with { Role = null, JoinPhrase = null };
        CatalogFixture.Verify(mb, new ProviderCatalogFacts { Title = "Live", ArtistCredits = [next] });
        await new ArtistReconciliationService(db).ReconcileAsync(second, [next], mb.SourceType, now, default,
            sourceItemId: mb.Id, sourceRevision: mb.Revision);
        db.PlaylistEntries.AddRange(MakeEntry(playlist, first.Id, null, 0, "cantaro", now),
            MakeEntry(playlist, second.Id, null, 1, "cantaro", now));
        await db.SaveChangesAsync();

        var service = new MusicLibraryQueryService(db);
        var before = await service.GetArtistAsync(row.ArtistId, owner.Id, default);
        Assert.Equal(2, before!.Providers.Count);
        Assert.Equal(credit.ArtworkUrl, before.ArtworkUrl);
        spotify.VisibilityState = CatalogVisibility.Withdrawn;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var after = await service.GetArtistAsync(row.ArtistId, owner.Id, default);
        Assert.Null(after!.ArtworkUrl);
        Assert.Equal(mbid, Assert.Single(after.Providers).ExternalId);
        var remaining = Assert.Single(Assert.Single(after.Songs).ArtistCredits);
        Assert.Equal("remixer", remaining.Role);
        Assert.Equal(" & ", remaining.JoinPhrase);
    }

    [Theory]
    [InlineData("conflicting_identity")]
    [InlineData("expired")]
    [InlineData("withdrawn")]
    [InlineData("revision")]
    [InlineData("position")]
    [InlineData("not_music")]
    public async Task ArtistLookup_RequiresCurrentVisibleCredit(string condition)
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(711, "artist@example.com");
        var playlist = MakePlaylist(owner.Id, "Saved", now);
        db.AddRange(owner, playlist);
        var song = await AddRecordingAsync(db, "Song", new ArtistCreditMetadata { Name = "Guest" });
        var item = song.ProviderItems.Single();
        var credit = song.ArtistCredits.Single();
        var observation = new TrackObservation { Id = Guid.NewGuid(), OwnerUserId = owner.Id,
            SourceType = "youtube", ExternalId = "entry", TrackId = song.Id, InputKind = ObservationInputKind.Private,
            Title = "Private title", Artist = "Private artist", MatchStatus = TrackMatchingStatuses.Matched };
        switch (condition)
        {
            case "conflicting_identity":
                // Historical imports stamped the revision even for a rejected namesake.
                CatalogFixture.Verify(item, new ProviderCatalogFacts { Title = "Song",
                    ArtistCredits = [new ArtistCreditMetadata { Name = "Guest", Provider = "spotify", ExternalId = "different" }] });
                break;
            case "expired": item.RevalidateAfter = now; break;
            case "withdrawn": item.VisibilityState = CatalogVisibility.Withdrawn; break;
            case "revision": credit.ProviderCatalogRevision--; break;
            case "position": credit.SourceCreditPosition++; break;
            case "not_music": observation.MatchStatus = TrackMatchingStatuses.NotMusic; break;
        }
        db.AddRange(observation, MakeEntry(playlist, song.Id, observation.Id, 0, "youtube", now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new MusicLibraryQueryService(db);
        Assert.Null(await service.GetArtistAsync(credit.ArtistId, owner.Id, default));
        Assert.All((await service.GetLibraryAsync(owner.Id, default)).Songs.SelectMany(s => s.ArtistCredits),
            c => Assert.Null(c.ArtistId));
    }
}
