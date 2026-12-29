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
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public partial class MusicLibraryQueryServiceTests
{
    private static async Task<(ApplicationDbContext Db, SqliteConnection Connection)> CreateDbAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();
        return (db, connection);
    }

    [Fact]
    public async Task PlaylistArtwork_IsPrivateVersionedAndIndependentOfSync()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var owner = TestUserFactory.Create(701, "owner@example.com");
        var other = TestUserFactory.Create(702, "other@example.com");
        db.Users.AddRange(owner, other);
        var playlist = MakePlaylist(owner.Id, "Local", DateTimeOffset.UtcNow);
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();

        PlaylistArtworkController Controller(int id) => new(db)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString())]))
                }
            }
        };
        var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        FormFile Image(string type = "image/png") => new(new MemoryStream(bytes), 0, bytes.Length, "image", "test.png")
        {
            Headers = new HeaderDictionary(), ContentType = type
        };
        var api = Controller(owner.Id);
        var stranger = Controller(other.Id);
        var library = new MusicLibraryQueryService(db);
        async Task<Guid?> Version() => Assert.Single((await library.GetLibraryAsync(owner.Id, default)).Playlists).CustomArtworkVersion;

        Assert.Null(await Version());
        Assert.IsType<BadRequestObjectResult>(await api.Upload(playlist.Id, Image("image/jpeg"), default));
        Assert.IsType<NotFoundResult>(await stranger.Upload(playlist.Id, Image(), default));
        Assert.IsType<NoContentResult>(await api.Upload(playlist.Id, Image(), default));
        var version = Assert.IsType<Guid>(await Version());
        Assert.Empty((await library.GetLibraryAsync(other.Id, default)).Playlists);
        Assert.IsType<NotFoundResult>(await stranger.Get(playlist.Id, version, default));
        Assert.IsType<NotFoundResult>(await stranger.Remove(playlist.Id, default));
        var result = Assert.IsType<FileContentResult>(await api.Get(playlist.Id, version, default));
        Assert.Equal(bytes, result.FileContents);
        Assert.Equal("image/png", result.ContentType);
        Assert.Equal("private, no-store", api.Response.Headers.CacheControl.ToString());

        Assert.IsType<NoContentResult>(await api.Upload(playlist.Id, Image(), default));
        Assert.NotEqual(version, await Version());
        Assert.IsType<NotFoundResult>(await api.Get(playlist.Id, version, default));
        Assert.IsType<NoContentResult>(await api.Remove(playlist.Id, default));
        Assert.Null(await Version());
        Assert.Equal(0, (await db.Playlists.AsNoTracking().SingleAsync()).SyncRevision);
    }

    [Fact]
    public async Task GetLibraryAsync_IsolatesUserAndDedupesResolvedTracks()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;

        var now = DateTimeOffset.UtcNow;
        var userA = TestUserFactory.Create(701, "music-a@example.com");
        var userB = TestUserFactory.Create(702, "music-b@example.com");
        db.Users.AddRange(userA, userB);
        var account = new ConnectedServiceAccount
        {
            UserId = userA.Id,
            Service = "youtube",
            ExternalAccountId = "youtube-music-a",
            CreatedAt = now.UtcDateTime,
            UpdatedAt = now.UtcDateTime
        };
        db.ConnectedServiceAccounts.Add(account);
        var track = new Track {
            Id = Guid.NewGuid(),
            Isrc = "US-ABC-12-34567",
            MbidRecording = "recording-1",
            CreatedAt = now,
            UpdatedAt = now
         };
        var publicCatalogItem = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = "musicbrainz", ExternalId = "recording-1", Revision = 1,
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts
            {
                Title = "Canonical Song", Artist = "Canonical Artist", Albums = ["Studio Album", "Anniversary Edition"],
                ThumbnailUrl = "https://img.example/song.jpg", DurationSeconds = 214, Isrc = "US-ABC-12-34567",
                MusicBrainzRecordingId = "recording-1",
                ArtistCredits =
                [
                    new ArtistCreditMetadata { Name = "Canonical Artist", MusicBrainzArtistId = "0d5f4b04-3be8-427a-8c24-23b1454b2f31", Role = TrackArtistRole.Primary },
                    new ArtistCreditMetadata { Name = "feat. Guest Artist", Role = TrackArtistRole.Featured }
                ]
            }),
            VisibilityState = CatalogVisibility.Public, VerificationMethod = CatalogVerificationMethods.MusicBrainz,
            VerifiedAt = now, RevalidateAfter = now.AddDays(1)
        };
        track.ProviderItems.Add(CatalogFixture.Associate(publicCatalogItem, track.Id, RecordingAssociationState.Verified, publicCatalogItem.Revision));
        track.ProviderItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = track.Id, SourceType = " MusicBrainz ", ExternalId = " recording-1 ", FactsJson = "{}" });
        track.ProviderItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = track.Id, SourceType = "youtube", ExternalId = "video-1", FactsJson = "{}" });
        var primaryArtist = new Artist
        {
            Id = Guid.NewGuid(), Name = "Canonical Artist", SortName = "Artist, Canonical",
            ProviderLinks = [new ArtistProviderLink { Id = Guid.NewGuid(), Provider = "musicbrainz", ExternalId = "0d5f4b04-3be8-427a-8c24-23b1454b2f31" }], CreatedAt = now, UpdatedAt = now
        };
        var featuredArtist = new Artist
        {
            Id = Guid.NewGuid(), Name = "Guest Artist", CreatedAt = now, UpdatedAt = now
        };
        track.ArtistCredits.Add(new TrackArtistCredit
        {
            Id = Guid.NewGuid(), TrackId = track.Id, ArtistId = featuredArtist.Id, Artist = featuredArtist,
            Role = TrackArtistRole.Featured, Position = 1, CreditedName = "feat. Guest Artist"
        });
        track.ArtistCredits.Add(new TrackArtistCredit
        {
            Id = Guid.NewGuid(), TrackId = track.Id, ArtistId = primaryArtist.Id, Artist = primaryArtist,
            Role = TrackArtistRole.Primary, Position = 0, CreditedName = "Canonical Artist"
        });

        var firstPlaylist = MakePlaylist(userA.Id, "Road songs", now);
        var secondPlaylist = MakePlaylist(userA.Id, "Favorites", now);
        var otherUserPlaylist = MakePlaylist(userB.Id, "Other library", now);

        firstPlaylist.ServiceMappings.Add(MakeMapping(firstPlaylist.Id, account, "youtube", "yt-road", now));
        secondPlaylist.ServiceMappings.Add(MakeMapping(secondPlaylist.Id, account, "youtube", "yt-faves", now));
        var observation = new TrackObservation {  InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), TrackId = track.Id, SourceType = " YouTube ", ExternalId = " video-1 ",
            OwnerUserId = userA.Id, Title = "Imported song", MatchStatus = TrackMatchingStatuses.Matched, CreatedAt = now, UpdatedAt = now
         };
        db.TrackObservations.Add(observation);
        db.Tracks.Add(track);
        db.Playlists.AddRange(firstPlaylist, secondPlaylist, otherUserPlaylist);
        await db.SaveChangesAsync();

        db.PlaylistEntries.AddRange(
            MakeEntry(firstPlaylist, track.Id, observation.Id, 0, "youtube", now),
            MakeEntry(secondPlaylist, track.Id, observation.Id, 3, "youtube", now),
            MakeEntry(otherUserPlaylist, track.Id, null, 0, "youtube", now));
        await db.SaveChangesAsync();

        var result = await new MusicLibraryQueryService(db).GetLibraryAsync(userA.Id, CancellationToken.None);

        Assert.Equal(1, result.Summary.SongCount);
        Assert.Equal(2, result.Summary.PlaylistCount);

        var song = Assert.Single(result.Songs);
        Assert.Equal($"track:{track.Id}", song.Id);
        Assert.Equal("Canonical Song", song.Title);
        Assert.Equal("Canonical Artist", song.Artist);
        Assert.Collection(
            song.ArtistCredits,
            credit =>
            {
                Assert.Equal("primary", credit.Role);
                Assert.Equal("Canonical Artist", credit.CreditedName);
                Assert.Equal(primaryArtist.ProviderLinks.Single(link => link.Provider == "musicbrainz").ExternalId, credit.MusicBrainzArtistId);
            },
            credit =>
            {
                Assert.Equal("featured", credit.Role);
                Assert.Equal("feat. Guest Artist", credit.CreditedName);
            });
        Assert.Equal(["Studio Album", "Anniversary Edition"], song.Albums);
        Assert.Null(song.MatchStatus);
        Assert.Equal(["isrc", "musicbrainz", "youtube"], song.SourcePlatforms);
        Assert.Equal(3, song.SourceIdentities.Count);
        Assert.Contains(song.SourceIdentities, identity => identity.Source == "isrc" && identity.ExternalId == "US-ABC-12-34567");
        Assert.Single(song.SourceIdentities, identity => identity.Source == "musicbrainz" && identity.ExternalId == "recording-1");
        Assert.Equal(3, song.PlatformLinks.Count);
        Assert.Contains(song.PlatformLinks, link => link.Url == "https://musicbrainz.org/recording/recording-1");
        Assert.Contains(song.PlatformLinks, link => link.Url == "https://www.youtube.com/watch?v=video-1");
        Assert.Contains(song.PlatformLinks, link => link.Url == "https://music.youtube.com/watch?v=video-1");
        Assert.Equal(2, song.Playlists.Count);
    }

    [Fact]
    public async Task GetLibraryAsync_FallsBackToObservationMetadataForUnresolvedSongs()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;

        var now = DateTimeOffset.UtcNow;
        var user = TestUserFactory.Create(703, "music-fallback@example.com");
        db.Users.Add(user);

        var playlist = MakePlaylist(user.Id, "Needs review", now);
        db.Playlists.Add(playlist);

        var observation = new TrackObservation {  InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(),
            OwnerUserId = user.Id,
            SourceType = "youtube",
            ExternalId = "video-1",
            Title = "Channel - Raw Video Title", ThumbnailUrl = "https://img.example/video.jpg", DurationSeconds = 189,
            Artist = "Channel",
            PrivateInputJson = JsonSerializer.Serialize(new TrackObservationMetadata
            {
                OriginalTitle = "Channel - Better Title"
            }),
            MatchStatus = TrackMatchingStatuses.Ambiguous,
            CreatedAt = now,
            UpdatedAt = now
         };
        db.TrackObservations.Add(observation);
        await db.SaveChangesAsync();

        db.PlaylistEntries.Add(MakeEntry(playlist, null, observation.Id, 0, null, now));
        await db.SaveChangesAsync();

        var service = new MusicLibraryQueryService(db);
        var result = await service.GetLibraryAsync(user.Id, default);

        var song = Assert.Single(result.Songs);
        Assert.Equal($"observation:{observation.Id}", song.Id);
        Assert.Equal("Better Title", song.Title);
        Assert.Equal("Channel", song.Artist);
        Assert.Equal("https://img.example/video.jpg", song.ThumbnailUrl);
        Assert.Equal(189, song.DurationSeconds);
        Assert.Equal(TrackMatchingStatuses.Ambiguous, song.MatchStatus);
        Assert.Empty(song.Albums);
        Assert.Equal(["youtube"], song.SourcePlatforms);
        var identity = Assert.Single(song.SourceIdentities);
        Assert.Equal("youtube", identity.Source);
        Assert.Equal("video-1", identity.ExternalId);
        Assert.Equal(2, song.PlatformLinks.Count);
        var lookup = await service.LookupSongAsync(user.Id, "YouTube", "video-1", default);
        Assert.Equal(JsonSerializer.Serialize(song), JsonSerializer.Serialize(lookup));
        Assert.Null(await service.LookupSongAsync(user.Id, "youtube", "Video-1", default));
    }

    [Fact]
    public async Task GetLibraryAsync_ShowsVerifiedPublicFactsToOtherUsersAndHidesUnknownLegacyFacts()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var alice = TestUserFactory.Create(741, "catalog-alice@example.com");
        var bob = TestUserFactory.Create(742, "catalog-bob@example.com");
        var alicePlaylist = MakePlaylist(alice.Id, "Alice", now);
        var bobPlaylist = MakePlaylist(bob.Id, "Bob", now);
        var publicTrack = new Track {
            Id = Guid.NewGuid(), Isrc = "PRIVATE-ISRC", CreatedAt = now, UpdatedAt = now
         };
        var catalogItem = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = "spotify", ExternalId = "public-spotify-id", Revision = 7,
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts
            {
                Title = "Public title", Artist = "Public artist", Albums = ["Public album"],
                ThumbnailUrl = "https://img.example/public.jpg", DurationSeconds = 210,
                Isrc = "PUBLIC-ISRC", ArtistCredits = [new ArtistCreditMetadata { Name = "Public artist", Role = TrackArtistRole.Primary }]
            }),
            VisibilityState = CatalogVisibility.Public, VerificationMethod = CatalogVerificationMethods.SpotifyApplication,
            VerifiedAt = now, RevalidateAfter = now.AddDays(1)
        };
        publicTrack.ProviderItems.Add(CatalogFixture.Associate(catalogItem, publicTrack.Id, RecordingAssociationState.Verified, catalogItem.Revision));
        var unknownTrack = new Track {
            Id = Guid.NewGuid(), Isrc = "SECRET-ISRC", CreatedAt = now, UpdatedAt = now
         };
        var expiredItem = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = "spotify", ExternalId = "expired-spotify-id", Revision = 2,
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts
            {
                Title = "Secret stale title", Artist = "Secret stale artist", ThumbnailUrl = "https://img.example/stale.jpg", Isrc = "STALE-ISRC"
            }),
            VisibilityState = CatalogVisibility.Public, VerificationMethod = CatalogVerificationMethods.SpotifyApplication,
            VerifiedAt = now.AddDays(-2), RevalidateAfter = now.AddDays(-1)
        };

        unknownTrack.ProviderItems.Add(CatalogFixture.Associate(expiredItem, unknownTrack.Id, RecordingAssociationState.Verified, expiredItem.Revision));
        db.AddRange(alice, bob, alicePlaylist, bobPlaylist, publicTrack, unknownTrack);
        await db.SaveChangesAsync();
        db.PlaylistEntries.AddRange(
            MakeEntry(alicePlaylist, publicTrack.Id, null, 0, "spotify", now),
            MakeEntry(bobPlaylist, publicTrack.Id, null, 0, "cantaro", now),
            MakeEntry(bobPlaylist, unknownTrack.Id, null, 1, "cantaro", now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var bobLibrary = await new MusicLibraryQueryService(db).GetLibraryAsync(bob.Id, default);
        var publicSong = Assert.Single(bobLibrary.Songs, song => song.Id == $"track:{publicTrack.Id}");
        Assert.Equal("Public title", publicSong.Title);
        Assert.Equal("Public artist", publicSong.Artist);
        Assert.Equal(["Public album"], publicSong.Albums);
        Assert.Equal("https://img.example/public.jpg", publicSong.ThumbnailUrl);
        Assert.Contains(publicSong.SourceIdentities, identity => identity.Source == "spotify" && identity.ExternalId == "public-spotify-id");
        Assert.Contains(publicSong.SourceIdentities, identity => identity.Source == "isrc" && identity.ExternalId == "PUBLIC-ISRC");
        var unknownSong = Assert.Single(bobLibrary.Songs, song => song.Id == $"track:{unknownTrack.Id}");
        Assert.Equal("Unknown song", unknownSong.Title);
        Assert.Null(unknownSong.Artist);
        Assert.Null(unknownSong.ThumbnailUrl);
        Assert.Empty(unknownSong.SourceIdentities);
    }

    [PostgresFact]
    public async Task LookupSong_ReturnsOnlyAnUnambiguousUserLibrarySong()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(751, "lookup-owner@example.test");
        var other = TestUserFactory.Create(752, "lookup-other@example.test");
        var ownerPlaylist = MakePlaylist(owner.Id, "Owner playlist", now);
        var otherPlaylist = MakePlaylist(other.Id, "Other playlist", now);
        var track = new Track { Id = Guid.NewGuid() };
        var source = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "Video-1", Revision = 1,
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts { Title = "Public song", Artist = "Artist" }),
            VisibilityState = CatalogVisibility.Public, VerificationMethod = CatalogVerificationMethods.YouTubePublicVideo,
            VerifiedAt = now, RevalidateAfter = now.AddDays(1)
        };
        track.ProviderItems.Add(CatalogFixture.Associate(source, track.Id, RecordingAssociationState.Verified, source.Revision));
        var observation = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = owner.Id, SourceType = "youtube", ExternalId = "Video-1",
            InputKind = ObservationInputKind.Private, MatchStatus = TrackMatchingStatuses.Pending,
            Title = "Unmatched song", PrivateInputJson = "{}"
        };
        db.AddRange(owner, other, ownerPlaylist, otherPlaylist, track, observation);
        db.PlaylistEntries.Add(MakeEntry(ownerPlaylist, track.Id, null, 0, "cantaro", now));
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
            [new Claim(ClaimTypes.NameIdentifier, other.Id.ToString())], "test"));
        Assert.IsType<NotFoundResult>((await controller.LookupSong("youtube", "Video-1", default)).Result);

        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, owner.Id.ToString())], "test"));
        Assert.IsType<NotFoundResult>((await controller.LookupSong("youtube", "video-1", default)).Result);
        var expected = Assert.Single((await service.GetLibraryAsync(owner.Id, default)).Songs);
        var result = Assert.IsType<OkObjectResult>((await controller.LookupSong("youtube", "Video-1", default)).Result);
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(result.Value));

        db.PlaylistEntries.Add(MakeEntry(ownerPlaylist, null, observation.Id, 1, "youtube", now));
        await db.SaveChangesAsync();
        Assert.IsType<NotFoundResult>((await controller.LookupSong("youtube", "Video-1", default)).Result);
    }

    [Fact]
    public async Task LookupSong_OfflineValidatesParametersScopesToUserAndMatchesLibraryShape()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(753, "lookup-offline-owner@example.test");
        var other = TestUserFactory.Create(754, "lookup-offline-other@example.test");
        var ownerPlaylist = MakePlaylist(owner.Id, "Owner playlist", now);
        var otherPlaylist = MakePlaylist(other.Id, "Other playlist", now);
        var track = new Track { Id = Guid.NewGuid() };
        var source = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "AbCdEf12345", Revision = 1,
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts { Title = "Matched Song", Artist = "Artist" }),
            VisibilityState = CatalogVisibility.Public, VerificationMethod = CatalogVerificationMethods.YouTubePublicVideo,
            VerifiedAt = now, RevalidateAfter = now.AddDays(1)
        };
        track.ProviderItems.Add(CatalogFixture.Associate(source, track.Id, RecordingAssociationState.Verified, source.Revision));
        var notMusicObservation = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = owner.Id, SourceType = "youtube", ExternalId = "NotMusic123",
            InputKind = ObservationInputKind.Private, MatchStatus = TrackMatchingStatuses.NotMusic,
            Title = "Podcast", PrivateInputJson = "{}"
        };
        db.AddRange(owner, other, ownerPlaylist, otherPlaylist, track, notMusicObservation);
        db.PlaylistEntries.AddRange(
            MakeEntry(ownerPlaylist, track.Id, null, 0, "cantaro", now),
            MakeEntry(ownerPlaylist, null, notMusicObservation.Id, 1, "youtube", now));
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

        Assert.IsType<BadRequestObjectResult>((await controller.LookupSong(" ", "AbCdEf12345", default)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.LookupSong("youtube", "", default)).Result);
        Assert.IsType<NotFoundResult>((await controller.LookupSong("spotify", "AbCdEf12345", default)).Result);
        Assert.IsType<NotFoundResult>((await controller.LookupSong("youtube", "abcdef12345", default)).Result);
        Assert.IsType<NotFoundResult>((await controller.LookupSong("youtube", "NotMusic123", default)).Result);

        var expected = Assert.Single((await service.GetLibraryAsync(owner.Id, default)).Songs);
        var ok = Assert.IsType<OkObjectResult>((await controller.LookupSong("YouTube", "AbCdEf12345", default)).Result);
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(ok.Value));

        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, other.Id.ToString())], "test"));
        Assert.IsType<NotFoundResult>((await controller.LookupSong("youtube", "AbCdEf12345", default)).Result);
    }

    [Fact]
    public async Task GetLibraryAsync_ExcludesEntriesMarkedAsNotMusic()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var user = TestUserFactory.Create(707, "not-music-library@example.com");
        var playlist = MakePlaylist(user.Id, "Coding", now);
        var observation = new TrackObservation {  InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(),
            SourceType = "youtube",
            ExternalId = "coding-talk",
            OwnerUserId = user.Id,
            Title = "Deep dive on LINQ",
            MatchStatus = TrackMatchingStatuses.NotMusic,
            CreatedAt = now,
            UpdatedAt = now
         };
        db.AddRange(user, playlist, observation);
        await db.SaveChangesAsync();
        db.PlaylistEntries.Add(MakeEntry(playlist, null, observation.Id, 0, "youtube", now));
        await db.SaveChangesAsync();

        var result = await new MusicLibraryQueryService(db).GetLibraryAsync(user.Id, CancellationToken.None);

        Assert.Empty(result.Songs);
        Assert.Equal(0, Assert.Single(result.Playlists).EntryCount);
    }

    [Fact]
    public async Task AddCanonicalSongToPlaylistAsync_IsUserScopedAndIdempotent()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(704, "owner@example.com");
        var other = TestUserFactory.Create(705, "other@example.com");
        var playlist = MakePlaylist(owner.Id, "Owner playlist", now);
        var track = new Track {  Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now  };
        AttachPublicFacts(track, new ProviderCatalogFacts { Title = "Public recording" }, now);
        var privateTrack = new Track { Id = Guid.NewGuid() };
        var privatePlaylist = MakePlaylist(other.Id, "Private playlist", now);
        var staleTrack = new Track { Id = Guid.NewGuid() };
        AttachPublicFacts(staleTrack, new ProviderCatalogFacts { Title = "Stale recording" }, now.AddDays(-2));
        db.AddRange(owner, other, playlist, track, privateTrack, privatePlaylist, staleTrack,
            MakeEntry(privatePlaylist, privateTrack.Id, null, 0, "cantaro", now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new MusicLibraryQueryService(db);

        Assert.False(await service.AddCanonicalSongToPlaylistAsync(track.Id, playlist.Id, other.Id, default));
        Assert.False(await service.AddCanonicalSongToPlaylistAsync(privateTrack.Id, playlist.Id, owner.Id, default));
        Assert.False(await service.AddCanonicalSongToPlaylistAsync(staleTrack.Id, playlist.Id, owner.Id, default));
        Assert.True(await service.AddCanonicalSongToPlaylistAsync(track.Id, playlist.Id, owner.Id, default));
        Assert.True(await service.AddCanonicalSongToPlaylistAsync(track.Id, playlist.Id, owner.Id, default));

        Assert.Equal(1, await db.PlaylistEntries.CountAsync(x => x.PlaylistId == playlist.Id && x.TrackId == track.Id));
    }

    [Fact]
    public async Task RemoveCanonicalSongFromPlaylistAsync_ReindexesRemainingEntriesAndIsIdempotent()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(706, "remove@example.com");
        var playlist = MakePlaylist(owner.Id, "Playlist", now);
        var first = new Track {  Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now  };
        var removed = new Track {  Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now  };
        var last = new Track {  Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now  };
        db.AddRange(owner, playlist, first, removed, last);
        await db.SaveChangesAsync();
        db.PlaylistEntries.AddRange(
            MakeEntry(playlist, first.Id, null, 2, "cantaro", now),
            MakeEntry(playlist, removed.Id, null, 5, "cantaro", now),
            MakeEntry(playlist, last.Id, null, 9, "cantaro", now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new MusicLibraryQueryService(db);

        Assert.True(await service.RemoveCanonicalSongFromPlaylistAsync(removed.Id, playlist.Id, owner.Id, default));
        Assert.True(await service.RemoveCanonicalSongFromPlaylistAsync(removed.Id, playlist.Id, owner.Id, default));

        var entries = await db.PlaylistEntries.Where(x => x.PlaylistId == playlist.Id).OrderBy(x => x.Position).ToListAsync();
        Assert.Equal([0, 1], entries.Select(x => x.Position));
        Assert.DoesNotContain(entries, x => x.TrackId == removed.Id);
    }

    [Fact]
    public async Task LocalEdits_AllowDuplicatesAndRemoveOnlySelectedOccurrence()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(709, "duplicate-owner@example.com");
        var playlist = MakePlaylist(owner.Id, "Duplicates", now);
        playlist.AllowDuplicateTracks = true;
        playlist.SyncEnabled = true;
        playlist.NextSyncAt = now.AddDays(1);
        var track = new Track {  Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now  };
        AttachPublicFacts(track, new ProviderCatalogFacts { Title = "Public recording" }, now);
        db.AddRange(owner, playlist, track);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new MusicLibraryQueryService(db);

        Assert.True(await service.AddCanonicalSongToPlaylistAsync(track.Id, playlist.Id, owner.Id, default));
        var firstDue = (await db.Playlists.SingleAsync(item => item.Id == playlist.Id)).NextSyncAt;
        Assert.True(await service.AddCanonicalSongToPlaylistAsync(track.Id, playlist.Id, owner.Id, default));
        var entries = await db.PlaylistEntries.Where(item => item.PlaylistId == playlist.Id)
            .OrderBy(item => item.Position).ToListAsync();
        Assert.Equal(2, entries.Count);
        Assert.Equal([0, 1], entries.Select(item => item.Position));
        Assert.True(await service.RemoveEntryFromPlaylistAsync(entries[0].Id, playlist.Id, owner.Id, default));

        var remaining = Assert.Single(await db.PlaylistEntries.Where(item => item.PlaylistId == playlist.Id).ToListAsync());
        Assert.Equal(entries[1].Id, remaining.Id);
        Assert.Equal(0, remaining.Position);
        var updated = await db.Playlists.SingleAsync(item => item.Id == playlist.Id);
        Assert.Equal(3, updated.SyncRevision);
        Assert.Equal(firstDue, updated.NextSyncAt);
        Assert.InRange(updated.NextSyncAt!.Value, now.AddSeconds(30), DateTimeOffset.UtcNow.AddSeconds(30));
    }

    [PostgresFact]
    public async Task Postgres_RemoveUnmatchedMiddleEntryCompactsPositionsAndRespectsCooldown()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(710, "postgres-remove-owner@example.test");
        var other = TestUserFactory.Create(711, "postgres-remove-other@example.test");
        var playlist = MakePlaylist(owner.Id, "Synced playlist", now);
        playlist.SyncEnabled = true;
        playlist.NextSyncAt = now.AddDays(1);
        playlist.AllowDuplicateTracks = true;
        var otherPlaylist = MakePlaylist(owner.Id, "Other playlist", now);
        var track = new Track { Id = Guid.NewGuid() };
        var unmatched = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = owner.Id, SourceType = "youtube", ExternalId = "pending",
            MatchStatus = TrackMatchingStatuses.Pending
        };
        var first = MakeEntry(playlist, track.Id, null, 0, "cantaro", now);
        var middle = MakeEntry(playlist, null, unmatched.Id, 1, "youtube", now);
        var third = MakeEntry(playlist, track.Id, null, 2, "cantaro", now);
        var fourth = MakeEntry(playlist, track.Id, null, 3, "cantaro", now);
        var cooldown = now.AddHours(1);
        var account = new ConnectedServiceAccount
        {
            Id = 71, UserId = owner.Id, Service = "spotify", ExternalAccountId = "test-account",
            ConnectionState = "connected"
        };
        db.AddRange(owner, other, playlist, otherPlaylist, track, unmatched, first, middle, third, fourth, account,
            new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = owner.Id, ConnectedServiceAccountId = account.Id,
                Service = account.Service, ExternalAccountId = account.ExternalAccountId, ServicePlaylistId = "synced",
                State = "active", SyncMode = "bidirectional", LastSyncStatus = "rate_limited", NextAttemptAt = cooldown
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new MusicLibraryQueryService(db);

        Assert.False(await service.RemoveEntryFromPlaylistAsync(middle.Id, playlist.Id, other.Id, default));
        Assert.False(await service.RemoveEntryFromPlaylistAsync(middle.Id, otherPlaylist.Id, owner.Id, default));
        Assert.True(await service.RemoveEntryFromPlaylistAsync(middle.Id, playlist.Id, owner.Id, default));
        Assert.False(await service.RemoveEntryFromPlaylistAsync(middle.Id, playlist.Id, owner.Id, default));

        var entries = await db.PlaylistEntries.AsNoTracking().Where(entry => entry.PlaylistId == playlist.Id)
            .OrderBy(entry => entry.Position).ToListAsync();
        Assert.Equal([first.Id, third.Id, fourth.Id], entries.Select(entry => entry.Id));
        Assert.Equal([0, 1, 2], entries.Select(entry => entry.Position));
        var updated = await db.Playlists.AsNoTracking().SingleAsync(item => item.Id == playlist.Id);
        Assert.Equal(1, updated.SyncRevision);
        var retry = await db.ServicePlaylistMappings.Select(link => link.NextAttemptAt).SingleAsync();
        Assert.Equal(cooldown.ToUnixTimeMilliseconds(), retry!.Value.ToUnixTimeMilliseconds());
        Assert.InRange(updated.NextSyncAt!.Value, now.AddSeconds(29), DateTimeOffset.UtcNow.AddSeconds(31));
        var available = PlaylistSyncScheduler.AvailableLinks(db.ServicePlaylistMappings);
        var target = db.Playlists.Where(item => item.Id == playlist.Id);
        Assert.False(await PlaylistSyncScheduler.DueAutomaticPlaylists(target, available, now.AddMinutes(1)).AnyAsync());
        Assert.True(await PlaylistSyncScheduler.DueAutomaticPlaylists(target, available, cooldown).AnyAsync());
    }

    [Fact]
    public async Task RemoveEntry_ReturnsConflictWhileSyncHoldsThePlaylistLease()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(712, "leased-playlist@example.test");
        var playlist = MakePlaylist(owner.Id, "Currently syncing", now);
        playlist.SyncLeaseExpiresAt = now.AddMinutes(5);
        playlist.SyncLeaseId = Guid.NewGuid();
        var entry = MakeEntry(playlist, null, null, 0, "cantaro", now);
        db.AddRange(owner, playlist, entry);
        await db.SaveChangesAsync();

        using var store = new UserStore<User, IdentityRole<int>, ApplicationDbContext, int>(db);
        using var manager = new UserManager<User>(store, Options.Create(new IdentityOptions()), new PasswordHasher<User>(),
            [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), null!, NullLogger<UserManager<User>>.Instance);
        var controller = new MusicLibraryController(new MusicLibraryQueryService(db), manager)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, owner.Id.ToString())], "test"))
                }
            }
        };
        Assert.IsType<ConflictObjectResult>(await controller.RemoveEntry(playlist.Id, entry.Id, default));
        Assert.True(await db.PlaylistEntries.AnyAsync(item => item.Id == entry.Id));
    }

    [Fact]
    public async Task GetCanonicalSongAsync_DoesNotExposeTrackOutsideUsersLibrary()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(707, "song-owner@example.com");
        var other = TestUserFactory.Create(708, "song-other@example.com");
        var ownerPlaylist = MakePlaylist(owner.Id, "Private", now);
        var track = new Track {
            Id = Guid.NewGuid(),
            CreatedAt = now,
            UpdatedAt = now
         };
        db.AddRange(owner, other, ownerPlaylist, track);
        await db.SaveChangesAsync();
        db.PlaylistEntries.Add(MakeEntry(ownerPlaylist, track.Id, null, 0, "cantaro", now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new MusicLibraryQueryService(db);

        Assert.Null(await service.GetCanonicalSongAsync(track.Id, other.Id, default));
        Assert.NotNull(await service.GetCanonicalSongAsync(track.Id, owner.Id, default));
    }

    [Fact]
    public async Task GetCanonicalSongAsync_PreservesUserScopedObservationMetadataFallbacks()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var firstUser = TestUserFactory.Create(722, "first-observation@example.com");
        var secondUser = TestUserFactory.Create(723, "second-observation@example.com");
        var firstPlaylist = MakePlaylist(firstUser.Id, "First library", now);
        var secondPlaylist = MakePlaylist(secondUser.Id, "Second library", now);
        var track = new Track {
            Id = Guid.NewGuid(),
            CreatedAt = now,
            UpdatedAt = now
         };
        TrackObservation MakeObservation(int ownerId, string externalId, string artwork, int duration) => new()
        {
            Id = Guid.NewGuid(), OwnerUserId = ownerId, SourceType = "youtube", ExternalId = externalId,
            InputKind = ObservationInputKind.Private, Title = "Observed song", ThumbnailUrl = artwork, DurationSeconds = duration, MatchStatus = TrackMatchingStatuses.Matched, TrackId = track.Id,
            CreatedAt = now, UpdatedAt = now
        };
        var firstObservation = MakeObservation(firstUser.Id, "first-video", "https://img.example/first.jpg", 189);
        var secondObservation = MakeObservation(secondUser.Id, "second-video", "https://img.example/second.jpg", 205);
        db.AddRange(firstUser, secondUser, firstPlaylist, secondPlaylist, track, firstObservation, secondObservation);
        await db.SaveChangesAsync();
        db.PlaylistEntries.AddRange(
            MakeEntry(firstPlaylist, track.Id, firstObservation.Id, 0, "youtube", now),
            MakeEntry(secondPlaylist, track.Id, secondObservation.Id, 0, "youtube", now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = new MusicLibraryQueryService(db);
        var firstLibrarySong = Assert.Single((await service.GetLibraryAsync(firstUser.Id, default)).Songs);
        var firstDetail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(track.Id, firstUser.Id, default));
        var secondDetail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(track.Id, secondUser.Id, default));

        Assert.Equal(189, firstLibrarySong.DurationSeconds);
        Assert.Equal(firstLibrarySong.DurationSeconds, firstDetail.DurationSeconds);
        Assert.Equal(firstLibrarySong.ThumbnailUrl, firstDetail.ThumbnailUrl);
        Assert.Equal("https://img.example/first.jpg", firstDetail.ThumbnailUrl);
        Assert.Equal(205, secondDetail.DurationSeconds);
        Assert.Equal("https://img.example/second.jpg", secondDetail.ThumbnailUrl);
    }

    [Fact]
    public async Task GetCanonicalSongAsync_PreservesAllOwnedObservationIdentitiesAndPlatformLinks()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(724, "identity-owner@example.com");
        var other = TestUserFactory.Create(725, "identity-other@example.com");
        var firstPlaylist = MakePlaylist(owner.Id, "First", now);
        var secondPlaylist = MakePlaylist(owner.Id, "Second", now);
        var privatePlaylist = MakePlaylist(other.Id, "Private", now);
        var track = new Track {
            Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now,
            Isrc = "USABC1234567", MbidRecording = "recording-id" };
        track.ProviderItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = track.Id, SourceType = "youtube", ExternalId = "video-one", FactsJson = "{}" });
        TrackObservation Observation(string source, string externalId) => new()
        { InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), SourceType = source, ExternalId = externalId, Title = "Observed song",
            TrackId = track.Id, MatchStatus = TrackMatchingStatuses.Matched, CreatedAt = now, UpdatedAt = now
        };
        var duplicate = Observation(" YouTube ", " video-one ");
        duplicate.OwnerUserId = owner.Id;
        var alternate = Observation("youtube", "video-two");
        alternate.OwnerUserId = owner.Id;
        var spotify = Observation("spotify", "spotify-id");
        spotify.OwnerUserId = owner.Id;
        var privateObservation = Observation("youtube", "private-video");
        privateObservation.OwnerUserId = other.Id;
        track.ProviderItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = track.Id, SourceType = "youtube", ExternalId = privateObservation.ExternalId, FactsJson = "{}" });
        track.ProviderItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = track.Id, SourceType = "unclassified", ExternalId = "unowned-global-id", FactsJson = "{}" });
        db.AddRange(owner, other, firstPlaylist, secondPlaylist, privatePlaylist, track,
            duplicate, alternate, spotify, privateObservation);
        await db.SaveChangesAsync();
        db.PlaylistEntries.AddRange(
            MakeEntry(firstPlaylist, track.Id, duplicate.Id, 0, "youtube", now),
            MakeEntry(secondPlaylist, track.Id, alternate.Id, 0, "youtube", now),
            MakeEntry(secondPlaylist, track.Id, alternate.Id, 1, "youtube", now),
            MakeEntry(secondPlaylist, track.Id, spotify.Id, 2, "spotify", now),
            MakeEntry(privatePlaylist, track.Id, privateObservation.Id, 0, "youtube", now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = new MusicLibraryQueryService(db);
        var librarySong = Assert.Single((await service.GetLibraryAsync(owner.Id, default)).Songs);
        var detail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(track.Id, owner.Id, default));

        Assert.Equal(librarySong.SourceIdentities.Select(item => (item.Source, item.ExternalId)),
            detail.SourceIdentities.Select(item => (item.Source, item.ExternalId)));
        Assert.Equal(3, librarySong.SourceIdentities.Count);
        Assert.Equal(["spotify", "youtube"], librarySong.SourcePlatforms);
        Assert.Equal(librarySong.SourcePlatforms, detail.SourcePlatforms);
        Assert.Equal(3, detail.SourceIdentities.Count);
        Assert.DoesNotContain(detail.SourceIdentities, item => item.Source is "isrc" or "musicbrainz");
        Assert.Equal(new[] { "video-one", "video-two" },
            detail.SourceIdentities.Where(item => item.Source == "youtube").Select(item => item.ExternalId));
        Assert.Equal(new[] { "https://www.youtube.com/watch?v=video-one", "https://www.youtube.com/watch?v=video-two" },
            detail.PlatformLinks.Where(item => item.Platform == "youtube").Select(item => item.Url));
        Assert.Equal(new[] { "video-one", "video-two" },
            detail.PlatformLinks.Where(item => item.Platform == "youtube-music").Select(item => item.ExternalId));
        Assert.Contains(detail.PlatformLinks, item => item.Platform == "spotify"
            && item.Source == "spotify" && item.ExternalId == "spotify-id"
            && item.Url == "https://open.spotify.com/track/spotify-id");
        Assert.DoesNotContain(detail.SourceIdentities, item => item.ExternalId == "private-video");
        Assert.DoesNotContain(detail.PlatformLinks, item => item.ExternalId == "private-video");
        Assert.Equal(4, detail.Playlists.Count);

        var privateDetail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(track.Id, other.Id, default));
        Assert.Contains(privateDetail.SourceIdentities, item => item.ExternalId == "private-video");
        Assert.DoesNotContain(privateDetail.SourceIdentities, item => item.ExternalId is "video-one" or "video-two" or "spotify-id" or "unowned-global-id");
        var privateLibrarySong = Assert.Single((await service.GetLibraryAsync(other.Id, default)).Songs);
        Assert.Equal(privateDetail.SourceIdentities.Select(item => (item.Source, item.ExternalId)),
            privateLibrarySong.SourceIdentities.Select(item => (item.Source, item.ExternalId)));

        // Removing all owned occurrences of one variant revokes it even while global mappings and membership remain.
        var entriesToRemove = await db.PlaylistEntries.Where(entry => entry.PlaylistId == secondPlaylist.Id
            && entry.TrackObservationId == alternate.Id).ToListAsync();
        foreach (var entry in entriesToRemove)
            Assert.True(await service.RemoveCanonicalSongFromPlaylistAsync(track.Id, secondPlaylist.Id, owner.Id, default, entry.Id));
        Assert.True(await service.RemoveCanonicalSongFromPlaylistAsync(track.Id, firstPlaylist.Id, owner.Id, default));
        db.ChangeTracker.Clear();
        var afterRemoval = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(track.Id, owner.Id, default));
        var libraryAfterRemoval = Assert.Single((await service.GetLibraryAsync(owner.Id, default)).Songs);
        var expected = new[] { ("spotify", spotify.ExternalId) };
        Assert.Equal(expected, afterRemoval.SourceIdentities.Select(item => (item.Source, item.ExternalId)));
        Assert.Equal(expected, libraryAfterRemoval.SourceIdentities.Select(item => (item.Source, item.ExternalId)));
        Assert.Equal(["spotify"], afterRemoval.SourcePlatforms);
        Assert.Equal(afterRemoval.SourcePlatforms, libraryAfterRemoval.SourcePlatforms);
        Assert.DoesNotContain(afterRemoval.PlatformLinks, item => item.Platform is "youtube" or "youtube-music");
        Assert.DoesNotContain(libraryAfterRemoval.PlatformLinks, item => item.Platform is "youtube" or "youtube-music");
        Assert.Equal(3, await db.ProviderCatalogItems.CountAsync());
        Assert.True(await db.TrackObservations.AnyAsync(item => item.Id == alternate.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetCanonicalSongAsync_FillsEachMissingFieldFromOrderedOwnedObservations(bool hasCanonicalMetadata)
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(726, "fallback-owner@example.com");
        var other = TestUserFactory.Create(727, "fallback-other@example.com");
        var canonicalOnlyPlaylist = MakePlaylist(owner.Id, "A canonical only", now);
        var observedPlaylist = MakePlaylist(owner.Id, "B observations", now);
        var privatePlaylist = MakePlaylist(other.Id, "A private", now);
        var track = new Track {
            Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
        if (hasCanonicalMetadata)
            AttachPublicFacts(track, new ProviderCatalogFacts
            {
                Title = "Canonical song", Albums = [], DurationSeconds = 250,
                ThumbnailUrl = "https://img.example/canonical.jpg"
            }, now);
        TrackObservation Observation(string externalId) => new()
        { InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), OwnerUserId = owner.Id, SourceType = "youtube", ExternalId = externalId, Title = "Observed song",
            TrackId = track.Id, MatchStatus = TrackMatchingStatuses.Matched, CreatedAt = now, UpdatedAt = now
        };
        var empty = Observation("empty");
        var duration = Observation("duration");
        duration.DurationSeconds = 189;
        var artwork = Observation("artwork");
        artwork.ThumbnailUrl = "https://img.example/owned.jpg";
        var later = Observation("later");
        later.DurationSeconds = 300;
        later.ThumbnailUrl = "https://img.example/later.jpg";
        // A trusted public artwork fact is visible regardless of account-owned observation provenance.
        later.ThumbnailUrl = hasCanonicalMetadata ? "https://img.example/canonical.jpg" : later.ThumbnailUrl;
        var privateObservation = Observation("private");
        privateObservation.OwnerUserId = other.Id;
        privateObservation.DurationSeconds = 400;
        privateObservation.ThumbnailUrl = "https://img.example/private.jpg";
        db.AddRange(owner, other, canonicalOnlyPlaylist, observedPlaylist, privatePlaylist,
            track, empty, duration, artwork, later, privateObservation);
        await db.SaveChangesAsync();
        // Insert in reverse display order to check deterministic fallback selection.
        db.PlaylistEntries.AddRange(
            MakeEntry(observedPlaylist, track.Id, later.Id, 4, "youtube", now),
            MakeEntry(observedPlaylist, track.Id, artwork.Id, 3, "youtube", now),
            MakeEntry(observedPlaylist, track.Id, duration.Id, 2, "youtube", now),
            MakeEntry(observedPlaylist, track.Id, empty.Id, 1, "youtube", now),
            MakeEntry(canonicalOnlyPlaylist, track.Id, null, 0, "cantaro", now),
            MakeEntry(privatePlaylist, track.Id, privateObservation.Id, 0, "youtube", now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = new MusicLibraryQueryService(db);
        var detail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(track.Id, owner.Id, default));
        var librarySong = Assert.Single((await service.GetLibraryAsync(owner.Id, default)).Songs);
        Assert.Equal(detail.ThumbnailUrl, librarySong.ThumbnailUrl);
        Assert.Equal(detail.DurationSeconds, librarySong.DurationSeconds);

        Assert.Equal(hasCanonicalMetadata ? 250 : 189, detail.DurationSeconds);
        Assert.Equal(hasCanonicalMetadata ? "https://img.example/canonical.jpg" : "https://img.example/owned.jpg", detail.ThumbnailUrl);
        var stored = await db.Tracks.Include(track => track.ProviderItems).AsNoTracking().SingleAsync(item => item.Id == track.Id);
        Assert.Equal(CatalogFixture.FactsJson(track), CatalogFixture.FactsJson(stored));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task GetCanonicalSongAsync_RelatedRecordingsFillEachFieldFromOrderedOwnedObservations(
        bool hasCanonicalDuration, bool hasCanonicalArtwork)
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(728, "related-fallback-owner@example.com");
        var other = TestUserFactory.Create(729, "related-fallback-other@example.com");
        var firstPlaylist = MakePlaylist(owner.Id, "A canonical only", now);
        var observedPlaylist = MakePlaylist(owner.Id, "B observations", now);
        observedPlaylist.Id = Guid.Parse("00000000-0000-0000-0000-000000000100");
        var sameNamePlaylist = MakePlaylist(owner.Id, observedPlaylist.Name, now);
        sameNamePlaylist.Id = Guid.Parse("00000000-0000-0000-0000-000000000200");
        var laterSameNamePlaylist = MakePlaylist(owner.Id, observedPlaylist.Name, now);
        laterSameNamePlaylist.Id = Guid.Parse("00000000-0000-0000-0000-000000000300");
        var lastPlaylist = MakePlaylist(owner.Id, "C observations", now);
        lastPlaylist.Id = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var privatePlaylist = MakePlaylist(other.Id, "A private", now);
        var original = new Track {  Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now  };
        var related = new Track {
            Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
        if (hasCanonicalDuration || hasCanonicalArtwork)
            AttachPublicFacts(related, new ProviderCatalogFacts
            {
                Title = "Related song",
                DurationSeconds = hasCanonicalDuration ? 250 : null,
                ThumbnailUrl = hasCanonicalArtwork ? "https://img.example/canonical.jpg" : null
            }, now);
        TrackObservation Observation(string externalId) => new()
        { InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), OwnerUserId = owner.Id, SourceType = "youtube", ExternalId = externalId, Title = "Observed song",
            TrackId = related.Id, MatchStatus = TrackMatchingStatuses.Matched, CreatedAt = now, UpdatedAt = now
        };
        var empty = Observation("empty");
        var duration = Observation("duration");
        duration.DurationSeconds = 189;
        var artwork = Observation("artwork");
        artwork.ThumbnailUrl = "https://img.example/owned.jpg";
        var later = Observation("later");
        later.DurationSeconds = 300;
        later.ThumbnailUrl = hasCanonicalArtwork ? "https://img.example/canonical.jpg" : "https://img.example/later.jpg";
        var privateObservation = Observation("private");
        privateObservation.OwnerUserId = other.Id;
        privateObservation.DurationSeconds = 400;
        privateObservation.ThumbnailUrl = "https://img.example/private.jpg";
        db.AddRange(owner, other, firstPlaylist, observedPlaylist, sameNamePlaylist, laterSameNamePlaylist, lastPlaylist,
            privatePlaylist, original, related, empty, duration, artwork, later, privateObservation);
        db.TrackRelations.Add(new TrackRelation
        {
            FromTrackId = related.Id, ToTrackId = original.Id, RelationType = TrackRelationType.RemixOf
        });
        await db.SaveChangesAsync();
        // Competing values test position, playlist name and playlist ID ordering.
        db.PlaylistEntries.AddRange(
            MakeEntry(laterSameNamePlaylist, related.Id, later.Id, 2, "youtube", now),
            MakeEntry(lastPlaylist, related.Id, later.Id, 2, "youtube", now),
            MakeEntry(firstPlaylist, related.Id, later.Id, 3, "youtube", now),
            MakeEntry(sameNamePlaylist, related.Id, artwork.Id, 2, "youtube", now),
            MakeEntry(observedPlaylist, related.Id, duration.Id, 2, "youtube", now),
            MakeEntry(observedPlaylist, related.Id, empty.Id, 1, "youtube", now),
            MakeEntry(firstPlaylist, related.Id, null, 0, "cantaro", now),
            MakeEntry(privatePlaylist, related.Id, privateObservation.Id, 0, "youtube", now),
            MakeEntry(firstPlaylist, original.Id, null, 1, "cantaro", now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = new MusicLibraryQueryService(db);
        var originalDetail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(original.Id, owner.Id, default));
        var card = Assert.Single(originalDetail.RelatedRecordings);
        Assert.True(card.InLibrary);
        Assert.Equal(hasCanonicalDuration ? 250 : 189, card.DurationSeconds);
        Assert.Equal(hasCanonicalArtwork ? "https://img.example/canonical.jpg" : "https://img.example/owned.jpg", card.ThumbnailUrl);
        var relatedDetail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(related.Id, owner.Id, default));
        Assert.Equal(relatedDetail.DurationSeconds, card.DurationSeconds);
        Assert.Equal(relatedDetail.ThumbnailUrl, card.ThumbnailUrl);
        var librarySong = Assert.Single((await service.GetLibraryAsync(owner.Id, default)).Songs, song => song.Id == relatedDetail.Id);
        Assert.Equal(relatedDetail.ThumbnailUrl, librarySong.ThumbnailUrl);
        Assert.Equal(relatedDetail.DurationSeconds, librarySong.DurationSeconds);
        var originalCard = Assert.Single(relatedDetail.RelatedRecordings);
        Assert.True(originalCard.InLibrary);
        Assert.Null(originalCard.DurationSeconds);
        Assert.Null(originalCard.ThumbnailUrl);
        Assert.Equal(CatalogFixture.FactsJson(related), CatalogFixture.FactsJson(await db.Tracks.Include(track => track.ProviderItems).AsNoTracking().Include(track => track.ProviderItems).SingleAsync(track => track.Id == related.Id)));
    }

    [Theory]
    [InlineData(null, null, null, "plain", false, true)]
    [InlineData("", "", "", "plain", true, false)]
    [InlineData("{}", " ", " \t ", "formatted", false, true)]
    [InlineData("{\"Title\":\" \",\"Artist\":\"\"}", "", null, "formatted", true, false)]
    [InlineData(null, "", "", "blank-formatted", false, true)]
    [InlineData("{}", null, " \t ", "blank-formatted", true, false)]
    public async Task ReadSongs_MissingProjectionsUseOnlyOrderedOwnedSnapshots(
        string? canonicalMetadata, string? searchValue, string? emptyValue, string format,
        bool sameComposition, bool titleFirst)
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var firstUser = TestUserFactory.Create(740, "display-first@example.com");
        var secondUser = TestUserFactory.Create(741, "display-second@example.com");
        var firstPlaylist = MakePlaylist(firstUser.Id, "A canonical only", now);
        var observedPlaylist = MakePlaylist(firstUser.Id, "B observations", now);
        var secondPlaylist = MakePlaylist(secondUser.Id, "Private observations", now);
        var anchor = new Track {  Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now  };
        var related = new Track {
            Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now
         };
        TrackObservation Observation(string name) => new()
        { InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), OwnerUserId = name == "Private" ? secondUser.Id : firstUser.Id,
            TrackId = related.Id, SourceType = "youtube", ExternalId = name,
            Title = format != "plain" ? "Unformatted upload" : $"{name} song",
            Artist = $"{name} artist",
            PrivateInputJson = format != "plain" ? JsonSerializer.Serialize(new TrackObservationMetadata
            {
                OriginalTitle = $"{name} artist - {name} song"
            }) : null,
            MatchStatus = TrackMatchingStatuses.Matched, CreatedAt = now, UpdatedAt = now
        };
        var emptyObservation = Observation("Empty");
        // Title is required in SQLite; missing nullable artist/raw metadata use null.
        emptyObservation.InputKind = ObservationInputKind.Reference;
        emptyObservation.Title = null;
        emptyObservation.Artist = null;
        emptyObservation.PrivateInputJson = null;
        emptyObservation.MatchStatus = TrackMatchingStatuses.Pending;
        var titleObservation = Observation("Title");
        titleObservation.Title = format == "formatted" ? "Unformatted upload" : "  First song  ";
        titleObservation.Artist = null;
        titleObservation.PrivateInputJson = format == "plain" ? null : JsonSerializer.Serialize(new TrackObservationMetadata
        {
            OriginalTitle = format == "blank-formatted" ? "(OST)" : "  First song - OST  "
        });
        var artistObservation = Observation("Artist");
        artistObservation.Title = "First song";
        artistObservation.Artist = "  First artist  ";
        artistObservation.PrivateInputJson = null;
        var laterObservation = Observation("Later");
        var privateObservation = Observation("Private");
        db.AddRange(firstUser, secondUser, firstPlaylist, observedPlaylist, secondPlaylist, anchor, related,
            emptyObservation, titleObservation, artistObservation, laterObservation, privateObservation);
        if (sameComposition)
        {
            var composition = new Song { Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
            db.Songs.Add(composition);
            db.SongTracks.AddRange(
                new SongTrack { SongId = composition.Id, TrackId = anchor.Id },
                new SongTrack { SongId = composition.Id, TrackId = related.Id });
        }
        else
        {
            db.TrackRelations.Add(new TrackRelation
            {
                FromTrackId = related.Id, ToTrackId = anchor.Id, RelationType = TrackRelationType.RemixOf
            });
        }
        await db.SaveChangesAsync();
        // A canonical-only entry and an empty observation precede independent title/artist
        // evidence. Insert conflicting evidence first to catch dependence on insertion order.
        db.PlaylistEntries.AddRange(
            MakeEntry(observedPlaylist, related.Id, laterObservation.Id, 4, "youtube", now),
            MakeEntry(observedPlaylist, related.Id, artistObservation.Id, titleFirst ? 3 : 2, "youtube", now),
            MakeEntry(observedPlaylist, related.Id, titleObservation.Id, titleFirst ? 2 : 3, "youtube", now),
            MakeEntry(observedPlaylist, related.Id, emptyObservation.Id, 1, "youtube", now),
            MakeEntry(firstPlaylist, related.Id, null, 0, "cantaro", now),
            MakeEntry(firstPlaylist, anchor.Id, null, 3, "cantaro", now),
            MakeEntry(secondPlaylist, related.Id, privateObservation.Id, 0, "youtube", now),
            MakeEntry(secondPlaylist, anchor.Id, null, 1, "cantaro", now));
        await db.SaveChangesAsync();
        // Seed legacy projection gaps without SaveChanges rebuilding search fields from JSON.
        await db.ProviderCatalogItems.Where(item => item.TrackId == related.Id).ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.NormalizedTitle, searchValue)
            .SetProperty(item => item.NormalizedArtist, searchValue));
        db.ChangeTracker.Clear();

        var service = new MusicLibraryQueryService(db);
        foreach (var (userId, name) in new[] { (firstUser.Id, "First"), (secondUser.Id, "Private") })
        {
            var anchorDetail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(anchor.Id, userId, default));
            var card = Assert.Single(anchorDetail.RelatedRecordings);
            var detail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(related.Id, userId, default));
            var librarySong = Assert.Single((await service.GetLibraryAsync(userId, default)).Songs, song => song.Id == detail.Id);
            Assert.Equal($"{name} song", card.Title);
            Assert.Equal($"{name} artist", card.Artist);
            Assert.Equal(card.Title, detail.Title);
            Assert.Equal(card.Artist, detail.Artist);
            Assert.Equal(detail.Title, librarySong.Title);
            Assert.Equal(detail.Artist, librarySong.Artist);
            Assert.True(card.InLibrary);
            Assert.Equal(userId == firstUser.Id ? TrackMatchingStatuses.Pending : null, librarySong.MatchStatus);
            Assert.Equal([sameComposition ? "Another recording of this composition" : "Remix of this recording"], card.RelationshipLabels);
        }
        var stored = await db.Tracks.Include(track => track.ProviderItems).AsNoTracking().SingleAsync(track => track.Id == related.Id);
        Assert.Null(CatalogFixture.FactsJson(stored));
        Assert.True(string.IsNullOrWhiteSpace(canonicalMetadata) || JsonDocument.Parse(canonicalMetadata).RootElement.ValueKind == JsonValueKind.Object);
        Assert.True(string.IsNullOrWhiteSpace(emptyValue));
        Assert.Null(CatalogFixture.Facts(stored)?.Title);
        Assert.Null(CatalogFixture.Facts(stored)?.Artist);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    public async Task ReadSongs_UsesPublicFactsAndOwnedObservationsInsteadOfLegacyCreditsOrProjections(
        bool hasCanonicalValues, bool hasArtistCredit, bool hasSearchValues)
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var user = TestUserFactory.Create(742, "display-precedence@example.com");
        var playlist = MakePlaylist(user.Id, "Saved", now);
        var anchor = new Track {  Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now  };
        var related = new Track {
            Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
        if (hasCanonicalValues)
            AttachPublicFacts(related, new ProviderCatalogFacts
            {
                Title = "Canonical song", Artist = "Canonical artist",
                ArtistCredits = [new ArtistCreditMetadata { Name = "Canonical artist", Role = TrackArtistRole.Primary }]
            }, now);
        if (hasArtistCredit)
        {
            var artist = new Artist { Id = Guid.NewGuid(), Name = "Credit artist", CreatedAt = now, UpdatedAt = now };
            related.ArtistCredits.Add(new TrackArtistCredit
            {
                Id = Guid.NewGuid(), TrackId = related.Id, ArtistId = artist.Id, Artist = artist,
                Role = TrackArtistRole.Primary, Position = 0, CreditedName = "Credit artist"
            });
        }
        var observation = new TrackObservation {  InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), OwnerUserId = user.Id, TrackId = related.Id, SourceType = "youtube", ExternalId = "owned-precedence",
            Title = "Observed song", Artist = "Observed artist", MatchStatus = TrackMatchingStatuses.Matched,
            CreatedAt = now, UpdatedAt = now
         };
        var emptyObservation = new TrackObservation {  InputKind = ObservationInputKind.Reference,
            Id = Guid.NewGuid(), OwnerUserId = user.Id, TrackId = related.Id, SourceType = "youtube", ExternalId = "empty-precedence",
            Title = null, Artist = null, MatchStatus = TrackMatchingStatuses.Matched, CreatedAt = now, UpdatedAt = now
         };
        var laterObservation = new TrackObservation {  InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), OwnerUserId = user.Id, TrackId = related.Id, SourceType = "youtube", ExternalId = "later-precedence",
            Title = "Conflicting later song", Artist = "Conflicting later artist",
            MatchStatus = TrackMatchingStatuses.Matched, CreatedAt = now, UpdatedAt = now
         };
        db.AddRange(user, playlist, anchor, related, observation, emptyObservation, laterObservation);
        db.TrackRelations.Add(new TrackRelation
        {
            FromTrackId = related.Id, ToTrackId = anchor.Id, RelationType = TrackRelationType.RemixOf
        });
        await db.SaveChangesAsync();
        db.PlaylistEntries.AddRange(
            MakeEntry(playlist, anchor.Id, null, 0, "cantaro", now),
            MakeEntry(playlist, related.Id, laterObservation.Id, 3, "youtube", now),
            MakeEntry(playlist, related.Id, observation.Id, 2, "youtube", now),
            MakeEntry(playlist, related.Id, emptyObservation.Id, 1, "youtube", now));
        await db.SaveChangesAsync();
        // Model independently persisted search projections, bypassing write-time rebuilding.
        await db.ProviderCatalogItems.Where(item => item.TrackId == related.Id).ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.NormalizedTitle, hasSearchValues ? "Search song" : null)
            .SetProperty(item => item.NormalizedArtist, hasSearchValues ? "Search artist" : null));
        db.ChangeTracker.Clear();

        var service = new MusicLibraryQueryService(db);
        var card = Assert.Single((await service.GetCanonicalSongAsync(anchor.Id, user.Id, default))!.RelatedRecordings);
        var detail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(related.Id, user.Id, default));
        var librarySong = Assert.Single((await service.GetLibraryAsync(user.Id, default)).Songs, song => song.Id == detail.Id);
        Assert.Equal(hasCanonicalValues ? "Canonical song" : "Observed song", card.Title);
        Assert.Equal(hasCanonicalValues ? "Canonical artist" : "Observed artist", card.Artist);
        Assert.Equal(card.Title, detail.Title);
        Assert.Equal(card.Artist, detail.Artist);
        Assert.Equal(hasCanonicalValues ? "Canonical artist" : null, detail.ArtistCredits.SingleOrDefault()?.CreditedName);
        // The library uses trusted public facts and this user's observations, not legacy projections.
        Assert.Equal(hasCanonicalValues ? "Canonical song" : "Observed song", librarySong.Title);
        Assert.Equal(hasCanonicalValues ? "Canonical artist" : "Observed artist", librarySong.Artist);
    }

    [Fact]
    public async Task GetCanonicalSongAsync_NonownedRelatedRecordingsNeverUseOtherUsersObservations()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(730, "related-privacy-owner@example.com");
        var other = TestUserFactory.Create(731, "related-privacy-other@example.com");
        var playlist = MakePlaylist(owner.Id, "Saved", now);
        var privatePlaylist = MakePlaylist(other.Id, "Private", now);
        var original = new Track {  Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now  };
        var related = new Track {  Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now  };
        var canonicalRelated = new Track {
            Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
        var searchRelated = new Track {
            Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
        var privateObservation = new TrackObservation {  InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), OwnerUserId = other.Id, SourceType = "youtube", ExternalId = "private-related", Title = "Private related", Artist = "Private artist", DurationSeconds = 400, ThumbnailUrl = "https://img.example/private.jpg",
            TrackId = related.Id, MatchStatus = TrackMatchingStatuses.Matched, CreatedAt = now, UpdatedAt = now,
            PrivateInputJson = null
         };
        var emptyPrivateObservation = new TrackObservation {  InputKind = ObservationInputKind.Reference,
            Id = Guid.NewGuid(), OwnerUserId = other.Id, TrackId = related.Id, SourceType = "youtube", ExternalId = "empty-private-related",
            Title = null, Artist = null, MatchStatus = TrackMatchingStatuses.Matched, CreatedAt = now, UpdatedAt = now
         };
        var composition = new Song { Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
        db.AddRange(owner, other, playlist, privatePlaylist, original, related, canonicalRelated, searchRelated,
            emptyPrivateObservation, privateObservation, composition);
        db.SongTracks.AddRange(
            new SongTrack { SongId = composition.Id, TrackId = original.Id },
            new SongTrack { SongId = composition.Id, TrackId = canonicalRelated.Id },
            new SongTrack { SongId = composition.Id, TrackId = searchRelated.Id });
        db.TrackRelations.Add(new TrackRelation
        {
            FromTrackId = related.Id, ToTrackId = original.Id, RelationType = TrackRelationType.RemixOf
        });
        await db.SaveChangesAsync();
        db.PlaylistEntries.AddRange(
            MakeEntry(playlist, original.Id, null, 0, "cantaro", now),
            MakeEntry(privatePlaylist, related.Id, emptyPrivateObservation.Id, 0, "youtube", now),
            MakeEntry(privatePlaylist, related.Id, privateObservation.Id, 1, "youtube", now));
        await db.SaveChangesAsync();
        await db.ProviderCatalogItems.Where(item => item.TrackId == searchRelated.Id).ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.NormalizedTitle, "Search related")
            .SetProperty(item => item.NormalizedArtist, "Search artist"));
        db.ChangeTracker.Clear();

        var service = new MusicLibraryQueryService(db);
        var detail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(original.Id, owner.Id, default));
        Assert.Equal(3, detail.RelatedRecordings.Count);
        var privateCard = Assert.Single(detail.RelatedRecordings, card => card.Id == $"track:{related.Id}");
        Assert.False(privateCard.InLibrary);
        Assert.Equal("Unknown song", privateCard.Title);
        Assert.Null(privateCard.Artist);
        Assert.Null(privateCard.DurationSeconds);
        Assert.Null(privateCard.ThumbnailUrl);
        var canonicalCard = Assert.Single(detail.RelatedRecordings, card => card.Id == $"track:{canonicalRelated.Id}");
        Assert.False(canonicalCard.InLibrary);
        Assert.Equal("Unknown song", canonicalCard.Title);
        Assert.Null(canonicalCard.DurationSeconds);
        Assert.Null(canonicalCard.ThumbnailUrl);
        var searchCard = Assert.Single(detail.RelatedRecordings, card => card.Id == $"track:{searchRelated.Id}");
        Assert.False(searchCard.InLibrary);
        Assert.Equal("Unknown song", searchCard.Title);
        Assert.Null(searchCard.Artist);
        var searchDetail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(searchRelated.Id, owner.Id, default));
        Assert.Equal("Unknown song", searchDetail.Title);
        Assert.Null(searchDetail.Artist);
        var relatedDetail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(related.Id, owner.Id, default));
        Assert.Empty(relatedDetail.Playlists);
        Assert.Equal(privateCard.Title, relatedDetail.Title);
        Assert.Null(relatedDetail.Artist);
        Assert.Equal(privateCard.DurationSeconds, relatedDetail.DurationSeconds);
        Assert.Equal(privateCard.ThumbnailUrl, relatedDetail.ThumbnailUrl);
        var otherDetail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(related.Id, other.Id, default));
        Assert.Equal("Private related", otherDetail.Title);
        Assert.Equal("Private artist", otherDetail.Artist);
        Assert.Equal(400, otherDetail.DurationSeconds);
        Assert.Equal("https://img.example/private.jpg", otherDetail.ThumbnailUrl);
    }

    [Theory]
    [InlineData("incoming", false)]
    [InlineData("incoming", true)]
    [InlineData("outgoing", false)]
    [InlineData("outgoing", true)]
    [InlineData("composition", false)]
    [InlineData("composition", true)]
    public async Task GetCanonicalSongAsync_RelatedMappingsStayHiddenAcrossCanonicalOnlyAddAndRemove(
        string accessKind, bool hasPublicIdentifiers)
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var requester = TestUserFactory.Create(732, "relation-requester@example.com");
        var owner = TestUserFactory.Create(733, "relation-owner@example.com");
        var saved = MakePlaylist(requester.Id, "Saved", now);
        var privatePlaylist = MakePlaylist(owner.Id, "Private", now);
        Track MakeTrack(string title) => new()
        {
            Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now,

        };
        var original = MakeTrack("Original");
        var related = MakeTrack("Related canonical title");
        if (hasPublicIdentifiers)
            AttachPublicFacts(related, new ProviderCatalogFacts
            {
                Title = "Related canonical title", Artist = "Artist", Isrc = "USABC1234567",
                MusicBrainzRecordingId = "public-recording"
            }, now, "musicbrainz", "public-recording");
        var secondHop = MakeTrack("Second hop");
        var unrelated = MakeTrack("Unrelated");
        // Matching persists observation identities globally, without a visibility classification.
        var observations = new[] { "youtube", "spotify", "musicbrainz", "isrc", "unclassified" }
            .Select(source => new TrackObservation {  InputKind = ObservationInputKind.Private,
                Id = Guid.NewGuid(), OwnerUserId = owner.Id, TrackId = related.Id, SourceType = source, ExternalId = $"private-{source}",
                Title = "Private observed title", MatchStatus = TrackMatchingStatuses.Matched,
                CreatedAt = now, UpdatedAt = now
             }).ToList();
        related.ProviderItems = related.ProviderItems.Concat(observations.Select(observation => new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = related.Id, SourceType = observation.SourceType, ExternalId = observation.ExternalId, FactsJson = "{}" })).ToList();
        var alternate = new TrackObservation {  InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), OwnerUserId = owner.Id, TrackId = related.Id, SourceType = "youtube", ExternalId = "private-youtube-variant",
            Title = "Private variant", MatchStatus = TrackMatchingStatuses.Matched, CreatedAt = now, UpdatedAt = now
         };
        db.AddRange(requester, owner, saved, privatePlaylist, original, related, secondHop, unrelated, alternate);
        db.AddRange(observations);
        if (accessKind == "composition")
        {
            var composition = new Song { Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
            db.Add(composition);
            db.SongTracks.AddRange(
                new SongTrack { SongId = composition.Id, TrackId = original.Id },
                new SongTrack { SongId = composition.Id, TrackId = related.Id });
        }
        else
        {
            db.TrackRelations.Add(new TrackRelation
            {
                FromTrackId = accessKind == "incoming" ? related.Id : original.Id,
                ToTrackId = accessKind == "incoming" ? original.Id : related.Id,
                RelationType = TrackRelationType.RemixOf
            });
        }
        db.TrackRelations.Add(new TrackRelation
        {
            FromTrackId = secondHop.Id, ToTrackId = related.Id, RelationType = TrackRelationType.RemixOf
        });
        db.PlaylistEntries.Add(MakeEntry(saved, original.Id, null, 0, "cantaro", now));
        db.PlaylistEntries.AddRange(observations.Append(alternate).Select((observation, index) =>
            MakeEntry(privatePlaylist, related.Id, observation.Id, index, observation.SourceType, now)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = new MusicLibraryQueryService(db);
        var originalDetail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(original.Id, requester.Id, default));
        var card = Assert.Single(originalDetail.RelatedRecordings);
        Assert.Equal($"track:{related.Id}", card.Id);
        Assert.False(card.InLibrary);
        var detail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(related.Id, requester.Id, default));
        Assert.Equal(card.Id, detail.Id);
        Assert.Equal(hasPublicIdentifiers ? "Related canonical title" : "Unknown song", detail.Title);
        Assert.Equal(card.Title, detail.Title);
        Assert.Equal(hasPublicIdentifiers ? "Artist" : null, detail.Artist);
        Assert.Empty(detail.Playlists);
        Assert.Equal(hasPublicIdentifiers ? new[] { ("isrc", related.Isrc!), ("musicbrainz", related.MbidRecording!) } : [],
            detail.SourceIdentities.Select(identity => (identity.Source, identity.ExternalId)));
        Assert.Equal(hasPublicIdentifiers ? new[] { "isrc", "musicbrainz" } : [], detail.SourcePlatforms);
        if (hasPublicIdentifiers)
        {
            var link = Assert.Single(detail.PlatformLinks);
            Assert.Equal("musicbrainz", link.Platform);
            Assert.Equal("public-recording", link.ExternalId);
            Assert.Equal("https://musicbrainz.org/recording/public-recording", link.Url);
        }
        else Assert.Empty(detail.PlatformLinks);
        Assert.Equal($"track:{original.Id}", Assert.Single(detail.RelatedRecordings).Id);
        Assert.Null(await service.GetCanonicalSongAsync(secondHop.Id, requester.Id, default));
        Assert.Null(await service.GetCanonicalSongAsync(unrelated.Id, requester.Id, default));

        // The card's disclosed canonical ID can be added, but the new entry provides no observation provenance.
        Assert.True(await service.AddCanonicalSongToPlaylistAsync(related.Id, saved.Id, requester.Id, default));
        db.ChangeTracker.Clear();
        var addedEntry = await db.PlaylistEntries.AsNoTracking()
            .SingleAsync(entry => entry.PlaylistId == saved.Id && entry.TrackId == related.Id);
        Assert.Null(addedEntry.TrackObservationId);
        var afterAdd = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(related.Id, requester.Id, default));
        Assert.Single(afterAdd.Playlists);
        AssertSameIdentitiesAndLinks(detail, afterAdd);
        var libraryAfterAdd = Assert.Single((await service.GetLibraryAsync(requester.Id, default)).Songs,
            song => song.Id == detail.Id);
        AssertSameIdentitiesAndLinks(detail, libraryAfterAdd);
        Assert.True(Assert.Single((await service.GetCanonicalSongAsync(original.Id, requester.Id, default))!.RelatedRecordings).InLibrary);

        Assert.True(await service.RemoveCanonicalSongFromPlaylistAsync(related.Id, saved.Id, requester.Id, default));
        db.ChangeTracker.Clear();
        var afterRemove = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(related.Id, requester.Id, default));
        Assert.Empty(afterRemove.Playlists);
        AssertSameIdentitiesAndLinks(detail, afterRemove);
        Assert.DoesNotContain((await service.GetLibraryAsync(requester.Id, default)).Songs, song => song.Id == detail.Id);
        Assert.Null(await service.GetCanonicalSongAsync(secondHop.Id, requester.Id, default));
        Assert.Equal(observations.Count + (hasPublicIdentifiers ? 1 : 0), await db.ProviderCatalogItems.CountAsync());

        var ownedDetail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(related.Id, owner.Id, default));
        var ownedLibrarySong = Assert.Single((await service.GetLibraryAsync(owner.Id, default)).Songs);
        Assert.Equal(ownedLibrarySong.SourceIdentities.Select(identity => (identity.Source, identity.ExternalId)),
            ownedDetail.SourceIdentities.Select(identity => (identity.Source, identity.ExternalId)));
        foreach (var observation in observations.Append(alternate))
            Assert.Contains(ownedDetail.SourceIdentities, identity => identity.Source == observation.SourceType
                && identity.ExternalId == observation.ExternalId);
        Assert.Equal(new[] { "private-youtube", "private-youtube-variant" },
            ownedDetail.PlatformLinks.Where(link => link.Platform == "youtube").Select(link => link.ExternalId));
        Assert.Equal(new[] { "private-youtube", "private-youtube-variant" },
            ownedDetail.PlatformLinks.Where(link => link.Platform == "youtube-music").Select(link => link.ExternalId));
    }

    [Fact]
    public async Task GetCanonicalSongAsync_UsesStoredRecordingRelationshipsAndKeepsRelatedPagesReachable()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(720, "versions-owner@example.com");
        var other = TestUserFactory.Create(721, "versions-other@example.com");
        var playlist = MakePlaylist(owner.Id, "Saved", now);
        Track MakeTrack(string title, TrackVersionFlags flags = TrackVersionFlags.None) => new()
        {
            Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now, VersionFlags = flags,

        };
        var original = MakeTrack("Original");
        var originalFacts = new ProviderCatalogFacts
        {
            Title = "Original", Artist = "Shared artist", Isrc = "USABC1234567",
            MusicBrainzRecordingId = "musicbrainz-original"
        };
        AttachPublicFacts(original, originalFacts, now, "musicbrainz", "musicbrainz-original");
        AttachPublicFacts(original, originalFacts, now, "spotify", "spotify-original");
        var acoustic = MakeTrack("Acoustic take", TrackVersionFlags.Acoustic);
        AttachPublicFacts(acoustic, new ProviderCatalogFacts
        {
            Title = "Acoustic take", Artist = "Shared artist", VersionFlags = TrackVersionFlags.Acoustic
        }, now);
        var remix = MakeTrack("Remix", TrackVersionFlags.Remix);
        AttachPublicFacts(remix, new ProviderCatalogFacts
        {
            Title = "Remix", Artist = "Shared artist", VersionFlags = TrackVersionFlags.Remix
        }, now);
        var unrelated = MakeTrack("Another song by the artist");
        var composition = new Song { Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
        db.AddRange(owner, other, playlist, original, acoustic, remix, unrelated, composition);
        db.SongTracks.AddRange(
            new SongTrack { SongId = composition.Id, TrackId = original.Id },
            new SongTrack { SongId = composition.Id, TrackId = acoustic.Id });
        db.TrackRelations.Add(new TrackRelation
        {
            FromTrackId = remix.Id, ToTrackId = original.Id, RelationType = TrackRelationType.RemixOf
        });
        await db.SaveChangesAsync();
        db.PlaylistEntries.Add(MakeEntry(playlist, original.Id, null, 0, "spotify", now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = new MusicLibraryQueryService(db);
        var detail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(original.Id, owner.Id, default));
        Assert.Equal(2, detail.RelatedRecordings.Count);
        var acousticVersion = Assert.Single(detail.RelatedRecordings, item => item.Id == $"track:{acoustic.Id}");
        Assert.Equal(["Another recording of this composition"], acousticVersion.RelationshipLabels);
        Assert.Equal(["Acoustic"], acousticVersion.VersionLabels);
        Assert.False(acousticVersion.InLibrary);
        var remixVersion = Assert.Single(detail.RelatedRecordings, item => item.Id == $"track:{remix.Id}");
        Assert.Equal(["Remix of this recording"], remixVersion.RelationshipLabels);
        Assert.Equal(["Remix"], remixVersion.VersionLabels);
        Assert.DoesNotContain(detail.RelatedRecordings, item => item.Id == $"track:{unrelated.Id}");
        Assert.Contains(detail.SourceIdentities, identity => identity.Source == "musicbrainz" && identity.ExternalId == "musicbrainz-original");
        Assert.Contains(detail.SourceIdentities, identity => identity.Source == "isrc" && identity.ExternalId == "USABC1234567");
        Assert.Equal(["isrc", "musicbrainz", "spotify"], detail.SourcePlatforms);
        Assert.Equal(3, detail.SourceIdentities.Count);
        Assert.Contains(detail.PlatformLinks, link => link.Platform == "musicbrainz" && link.ExternalId == "musicbrainz-original");
        Assert.Contains(detail.PlatformLinks, link => link.Platform == "spotify" && link.ExternalId == "spotify-original");

        var remixDetail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(remix.Id, owner.Id, default));
        Assert.Empty(remixDetail.Playlists);
        Assert.Equal(["Source of this remix"], Assert.Single(remixDetail.RelatedRecordings).RelationshipLabels);
        Assert.Null(await service.GetCanonicalSongAsync(unrelated.Id, owner.Id, default));
        Assert.Null(await service.GetCanonicalSongAsync(original.Id, other.Id, default));
        Assert.Null(await service.GetCanonicalSongAsync(remix.Id, other.Id, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadSongs_CanonicalMembershipAndSourceServiceDoNotAuthorizeMappings(bool readLibrary)
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var user = TestUserFactory.Create(734, "canonical-only@example.com");
        var playlist = MakePlaylist(user.Id, "Canonical only", now);
        var track = new Track {  Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now  };
        var unattachedObservation = new TrackObservation {  InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), OwnerUserId = user.Id, TrackId = track.Id, SourceType = "youtube", ExternalId = "unattached-video",
            Title = "Unattached", MatchStatus = TrackMatchingStatuses.Matched, CreatedAt = now, UpdatedAt = now
         };
        track.ProviderItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = track.Id, SourceType = "youtube", ExternalId = unattachedObservation.ExternalId, FactsJson = "{}" });
        db.AddRange(user, playlist, track, unattachedObservation);
        db.PlaylistEntries.AddRange(
            MakeEntry(playlist, track.Id, null, 0, "youtube", now),
            MakeEntry(playlist, track.Id, null, 1, "spotify", now),
            MakeEntry(playlist, track.Id, null, 2, "cantaro", now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new MusicLibraryQueryService(db);

        var song = readLibrary ? Assert.Single((await service.GetLibraryAsync(user.Id, default)).Songs)
            : Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(track.Id, user.Id, default));

        Assert.Equal(3, song.Playlists.Count);
        Assert.Empty(song.SourceIdentities);
        Assert.Empty(song.PlatformLinks);
        Assert.Empty(song.SourcePlatforms);
    }

    [Theory]
    [InlineData("incoming", "before")]
    [InlineData("outgoing", "before")]
    [InlineData("composition", "before")]
    [InlineData("incoming", "canonical")]
    [InlineData("outgoing", "canonical")]
    [InlineData("composition", "canonical")]
    [InlineData("incoming", "owned")]
    [InlineData("outgoing", "owned")]
    [InlineData("composition", "owned")]
    [InlineData("incoming", "removed")]
    [InlineData("outgoing", "removed")]
    [InlineData("composition", "removed")]
    public async Task ReadSongs_ArtworkRequiresOwnedObservationProvenance(string accessKind, string phase)
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var requester = TestUserFactory.Create(737, "artwork-requester@example.com");
        var originalOwner = TestUserFactory.Create(738, "artwork-owner@example.com");
        var playlist = MakePlaylist(requester.Id, "Saved", now);
        var privatePlaylist = MakePlaylist(originalOwner.Id, "Private", now);
        var importedPlaylist = MakePlaylist(requester.Id, "Imported", now);
        var anchor = new Track {  Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now  };
        const string privateArtwork = "https://i.ytimg.com/vi/privateVid1/mqdefault.jpg";
        const string ownedArtwork = "https://i.ytimg.com/vi/ownedVideo1/mqdefault.jpg";
        var privateObservation = new TrackObservation {  InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), OwnerUserId = originalOwner.Id, SourceType = "youtube", ExternalId = "privateVid1",
            Title = "Song", Artist = "Artist", ThumbnailUrl = privateArtwork, DurationSeconds = 200,
            MatchStatus = TrackMatchingStatuses.Pending, CreatedAt = now, UpdatedAt = now
         };
        db.AddRange(requester, originalOwner, playlist, importedPlaylist, privatePlaylist, anchor, privateObservation);
        db.PlaylistEntries.Add(MakeEntry(privatePlaylist, null, privateObservation.Id, 0, "youtube", now));
        db.PlaylistEntries.Add(MakeEntry(playlist, anchor.Id, null, 0, "cantaro", now));
        await db.SaveChangesAsync();
        var catalogItem = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = "spotify", ExternalId = "catalog-song", Revision = 1,
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts
            {
                Title = "Song", Artist = "Artist", DurationSeconds = 210
            }),
            VisibilityState = CatalogVisibility.Public,
            VerificationMethod = CatalogVerificationMethods.SpotifyApplication,
            VerifiedAt = now, RevalidateAfter = now.AddDays(1)
        };
        db.ProviderCatalogItems.Add(catalogItem);
        await db.SaveChangesAsync();
        var matching = new TrackMatchingService(db, [], NullLogger<TrackMatchingService>.Instance);
        var matched = await matching.CreateTrackFromMatchAsync(privateObservation.Id, new TrackMatchSearchCandidate
        {
            CandidateSource = "spotify", ExternalId = "catalog-song", Title = "Song", Artist = "Artist",
            ArtistCredits = ["Artist"], Isrc = "USABC2400001", DurationSeconds = 210,
            ProviderCatalogItemId = catalogItem.Id, ProviderCatalogRevision = catalogItem.Revision
        }, default);
        var trackId = Assert.IsType<Guid>(matched.TrackId);
        var stored = await db.Tracks.Include(track => track.ProviderItems).AsNoTracking().SingleAsync(track => track.Id == trackId);
        Assert.Equal(catalogItem.FactsJson, CatalogFixture.FactsJson(stored));
        Assert.Equal(catalogItem.Id, ProviderCatalogPolicy.SharedSource(stored, DateTimeOffset.UtcNow)?.Id);
        Assert.Equal("Song", JsonSerializer.Deserialize<ProviderCatalogFacts>(catalogItem.FactsJson)!.Title);
        if (accessKind == "composition")
        {
            var composition = new Song { Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
            db.Songs.Add(composition);
            db.SongTracks.AddRange(new SongTrack { SongId = composition.Id, TrackId = anchor.Id },
                new SongTrack { SongId = composition.Id, TrackId = trackId });
        }
        else db.TrackRelations.Add(new TrackRelation
        {
            FromTrackId = accessKind == "incoming" ? trackId : anchor.Id,
            ToTrackId = accessKind == "incoming" ? anchor.Id : trackId,
            RelationType = TrackRelationType.RemixOf
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = new MusicLibraryQueryService(db);
        if (phase != "before")
            Assert.True(await service.AddCanonicalSongToPlaylistAsync(trackId, playlist.Id, requester.Id, default));
        if (phase is "owned" or "removed")
        {
            // A different imported observation resolves to the same canonical track, with its own artwork.
            var ownObservation = new TrackObservation {  InputKind = ObservationInputKind.Private,
                Id = Guid.NewGuid(), OwnerUserId = requester.Id, SourceType = "youtube", ExternalId = "ownedVideo1", Title = "Song", Artist = "Artist", ThumbnailUrl = ownedArtwork,
                DurationSeconds = 210,
                PrivateInputJson = JsonSerializer.Serialize(new TrackObservationMetadata { Isrc = "USABC2400001" }),
                MatchStatus = TrackMatchingStatuses.Pending, CreatedAt = now, UpdatedAt = now
             };
            db.TrackObservations.Add(ownObservation);
            var ownEntry = MakeEntry(importedPlaylist, null, ownObservation.Id, 2, "youtube", now);
            db.PlaylistEntries.Add(ownEntry);
            await db.SaveChangesAsync();
            var ownMatch = await matching.CreateTrackFromMatchAsync(ownObservation.Id, new TrackMatchSearchCandidate
            {
                CandidateSource = "spotify", ExternalId = "catalog-song", Title = "Song", Artist = "Artist",
                ArtistCredits = ["Artist"], Isrc = "USABC2400001", DurationSeconds = 210
            }, default);
            Assert.Equal(trackId, ownMatch.TrackId);
            if (phase == "removed")
                Assert.True(await service.RemoveCanonicalSongFromPlaylistAsync(trackId, importedPlaylist.Id, requester.Id, default, ownEntry.Id));
        }
        db.ChangeTracker.Clear();
        var expectedArtwork = phase is "owned" or "removed" ? ownedArtwork : null;
        var detail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(trackId, requester.Id, default));
        Assert.Equal(expectedArtwork, detail.ThumbnailUrl);
        Assert.Equal("Song", detail.Title);
        Assert.Equal(210, detail.DurationSeconds);
        if (phase == "owned")
            Assert.Contains(detail.SourceIdentities, identity => identity.Source == "isrc" && identity.ExternalId == "USABC2400001");
        else
            Assert.DoesNotContain(detail.SourceIdentities, identity => identity.Source == "isrc");
        Assert.DoesNotContain("privateVid1", JsonSerializer.Serialize(detail));
        var anchorDetail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(anchor.Id, requester.Id, default));
        var card = Assert.Single(anchorDetail.RelatedRecordings);
        Assert.Equal(expectedArtwork, card.ThumbnailUrl);
        Assert.Equal(phase != "before", card.InLibrary);
        Assert.DoesNotContain("privateVid1", JsonSerializer.Serialize(anchorDetail));
        var library = await service.GetLibraryAsync(requester.Id, default);
        Assert.DoesNotContain("privateVid1", JsonSerializer.Serialize(library));
        if (phase != "before")
        {
            var librarySong = Assert.Single(library.Songs, song => song.Id == detail.Id);
            Assert.Equal(expectedArtwork, librarySong.ThumbnailUrl);
            AssertSameIdentitiesAndLinks(detail, librarySong);
        }
        if (phase == "removed")
        {
            // Removing the remaining canonical-only membership still allows related detail access,
            // but neither the detached observation nor the persisted canonical URL authorizes artwork.
            Assert.True(await service.RemoveCanonicalSongFromPlaylistAsync(trackId, playlist.Id, requester.Id, default));
            db.ChangeTracker.Clear();
            var afterCanonicalRemoval = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(trackId, requester.Id, default));
            Assert.Empty(afterCanonicalRemoval.Playlists);
            Assert.Null(afterCanonicalRemoval.ThumbnailUrl);
            Assert.DoesNotContain("privateVid1", JsonSerializer.Serialize(afterCanonicalRemoval));
            var afterRemovalAnchor = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(anchor.Id, requester.Id, default));
            var afterRemovalCard = Assert.Single(afterRemovalAnchor.RelatedRecordings);
            Assert.False(afterRemovalCard.InLibrary);
            Assert.Null(afterRemovalCard.ThumbnailUrl);
            Assert.DoesNotContain((await service.GetLibraryAsync(requester.Id, default)).Songs, song => song.Id == detail.Id);
            Assert.Equal(2, await db.TrackObservations.CountAsync());
        }
        var ownerDetail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(trackId, originalOwner.Id, default));
        Assert.Equal(privateArtwork, ownerDetail.ThumbnailUrl);
        Assert.Equal(privateArtwork, Assert.Single((await service.GetLibraryAsync(originalOwner.Id, default)).Songs).ThumbnailUrl);
        Assert.Equal(CatalogFixture.FactsJson(stored), CatalogFixture.FactsJson(await db.Tracks.Include(track => track.ProviderItems).AsNoTracking().Include(track => track.ProviderItems).SingleAsync(track => track.Id == trackId)));
    }

    private static void AssertSameIdentitiesAndLinks(MusicLibrarySongDto expected, MusicLibrarySongDto actual)
    {
        Assert.Equal(expected.SourceIdentities.Select(identity => (identity.Source, identity.ExternalId)),
            actual.SourceIdentities.Select(identity => (identity.Source, identity.ExternalId)));
        Assert.Equal(expected.SourcePlatforms, actual.SourcePlatforms);
        Assert.Equal(expected.PlatformLinks.Select(link => (link.Platform, link.Source, link.ExternalId, link.Url)),
            actual.PlatformLinks.Select(link => (link.Platform, link.Source, link.ExternalId, link.Url)));
    }

    private static ProviderCatalogItem AttachPublicFacts(Track track, ProviderCatalogFacts facts,
        DateTimeOffset now, string source = "spotify", string? externalId = null)
    {
        var item = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = source, ExternalId = externalId ?? $"{source}-{Guid.NewGuid():N}",
            Revision = 1, FactsJson = JsonSerializer.Serialize(facts), VisibilityState = CatalogVisibility.Public,
            VerificationMethod = source switch
            {
                "spotify" => CatalogVerificationMethods.SpotifyApplication,
                "youtube" => CatalogVerificationMethods.YouTubePublicVideo,
                _ => CatalogVerificationMethods.MusicBrainz
            },
            VerifiedAt = now, RevalidateAfter = now.AddDays(1)
        };


        track.Isrc = facts.Isrc;
        track.MbidRecording = facts.MusicBrainzRecordingId;
        track.VersionFlags = facts.VersionFlags;
        var previous = track.ProviderItems.FirstOrDefault(source => source.SourceType == item.SourceType && source.ExternalId == item.ExternalId);
        if (previous is not null) track.ProviderItems.Remove(previous);
        track.ProviderItems.Add(CatalogFixture.Associate(item, track.Id));
        return item;
    }

    [Theory]
    [InlineData(TrackVersionFlags.Live, "Live")]
    [InlineData(TrackVersionFlags.Remix, "Remix")]
    [InlineData(TrackVersionFlags.Acoustic, "Acoustic")]
    public async Task ReviewedVersionWithoutSharedAssociationKeepsDetailAndRelatedLabels(TrackVersionFlags flags, string label)
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var owner = TestUserFactory.Create(720, "reviewed-version@example.test");
        var playlist = MakePlaylist(owner.Id, "Versions", now);
        var original = new Track { Id = Guid.NewGuid() };
        var version = new Track { Id = Guid.NewGuid(), VersionFlags = flags };
        var composition = new Song { Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
        var item = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "reviewed-version", Revision = 1,
            VerificationMethod = CatalogVerificationMethods.YouTubePublicVideo,
            VisibilityState = CatalogVisibility.Public, VerifiedAt = now, RevalidateAfter = now.AddHours(1),
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts { Title = "User-selected version", Artist = "Performer" })
        };
        var input = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = owner.Id, SourceType = item.SourceType, ExternalId = item.ExternalId,
            TrackId = version.Id, MatchStatus = TrackMatchingStatuses.Matched
        };
        ObservationInput.SetPublic(input, item);
        db.AddRange(owner, playlist, original, version, composition, item, input,
            new SongTrack { SongId = composition.Id, TrackId = original.Id },
            new SongTrack { SongId = composition.Id, TrackId = version.Id },
            MakeEntry(playlist, original.Id, null, 0, null, now),
            MakeEntry(playlist, version.Id, input.Id, 1, "youtube", now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = new MusicLibraryQueryService(db);
        var detail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(version.Id, owner.Id, default));
        Assert.Equal(new[] { label }, detail.VersionLabels);
        var originalDetail = Assert.IsType<MusicLibrarySongDto>(await service.GetCanonicalSongAsync(original.Id, owner.Id, default));
        var related = Assert.Single(originalDetail.RelatedRecordings, row => row.Id == $"track:{version.Id}");
        Assert.Equal(new[] { label }, related.VersionLabels);
        Assert.Null((await db.ProviderCatalogItems.SingleAsync()).TrackId);
        Assert.Null((await db.TrackObservations.SingleAsync()).Title);
    }

    private static Playlist MakePlaylist(int userId, string name, DateTimeOffset now)
    {
        return new Playlist
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Name = name,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private static ServicePlaylistMapping MakeMapping(
        Guid playlistId,
        ConnectedServiceAccount account,
        string service,
        string servicePlaylistId,
        DateTimeOffset now)
    {
        return new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(),
            PlaylistId = playlistId,
            ConnectedServiceAccount = account,
            Service = service,
            ServicePlaylistId = servicePlaylistId,
            SyncMode = "import_only",
            LastSyncedAt = now,
            LastSyncStatus = "success"
        };
    }

    private static PlaylistEntry MakeEntry(
        Playlist playlist,
        Guid? trackId,
        Guid? observationId,
        int position,
        string? sourceService,
        DateTimeOffset now)
    {
        return new PlaylistEntry
        {
            Id = Guid.NewGuid(),
            PlaylistId = playlist.Id, OwnerUserId = playlist.UserId,
            TrackId = trackId,
            TrackObservationId = observationId,
            Position = position,
            SourceService = sourceService,
            AddedAt = now
        };
    }
}
