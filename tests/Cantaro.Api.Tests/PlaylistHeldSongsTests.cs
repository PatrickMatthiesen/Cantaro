using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistHeldSongsTests
{
    private const int UserId = 700;
    private const int OtherUserId = 701;
    private const string SpotifyTrackId = "0123456789abcdefghijAB";
    private const string YouTubeVideoId = "AbCdEf_0-12";

    [Theory]
    [InlineData("spotify", SpotifyTrackId, PlaylistSyncIssue.RecordingConflict, "https://open.spotify.com/track/")]
    [InlineData("youtube", YouTubeVideoId, PlaylistSyncIssue.DuplicateMatch, "https://www.youtube.com/watch?v=")]
    public async Task ReportsExactHeldPositionsAndKeepsExistingMatchCounts(string service, string externalId,
        string issue, string urlPrefix)
    {
        await using var fixture = await Fixture.CreateAsync(service);
        var local = fixture.AddTrackWithPublicFacts("Saved version", "Saved artist");
        var candidate = fixture.AddTrackWithPublicFacts("Alternate version", "Alternate artist");
        var entry = fixture.AddEntry(fixture.Playlist, 1, track: service == "spotify" ? local : null,
            privateTitle: "Video version", privateArtist: "Video artist");
        var other = fixture.AddEntry(fixture.Playlist, 0, track: service == "youtube" ? candidate : null);
        var snapshot = fixture.AddSnapshot(4);
        fixture.AddOccurrence(3, entry, externalId, issue, candidate);
        fixture.AddOccurrence(0, entry, externalId, issue, candidate);
        fixture.AddOccurrence(2, entry, externalId, issue, candidate, available: false);
        fixture.AddOccurrence(1, entry, externalId, issue: null);
        await fixture.Db.SaveChangesAsync();

        var status = await fixture.GetLinkAsync();

        Assert.Equal(4, status.SourceCount);
        Assert.Equal(snapshot.CompletedAt, status.SourceObservedAt);
        Assert.Equal(2, status.TotalCount);
        Assert.Equal(1, status.UnresolvedCount);
        Assert.Equal(1, status.ResolvedCount);
        Assert.Equal(new[] { 0, 3 }, status.HeldSongs!.Select(song => song.Position));
        Assert.All(status.HeldSongs!, song => Assert.Equal(new PlaylistHeldSong(song.Position, entry.Id, issue,
            service == "spotify" ? "Saved version" : "Video version",
            service == "spotify" ? "Saved artist" : "Video artist",
            urlPrefix + externalId, 1, "Alternate version", "Alternate artist", service == "youtube" ? 0 : null,
            service == "youtube" ? other.Id : null), song));
    }

    [Theory]
    [InlineData("snapshot owner")]
    [InlineData("snapshot playlist")]
    [InlineData("snapshot service")]
    [InlineData("snapshot remote playlist")]
    [InlineData("snapshot account")]
    [InlineData("snapshot external account")]
    [InlineData("account external account")]
    [InlineData("account token version")]
    [InlineData("account connection state")]
    [InlineData("link state")]
    public async Task SuppressesSnapshotOutsideCurrentLinkScope(string change)
    {
        await using var fixture = await Fixture.CreateAsync("youtube");
        var entry = fixture.AddEntry(fixture.Playlist, 0, privateTitle: "Owner-only title");
        var snapshot = fixture.AddSnapshot(1);
        fixture.AddOccurrence(0, entry, YouTubeVideoId, PlaylistSyncIssue.DuplicateMatch);
        await fixture.Db.SaveChangesAsync();
        Assert.Single((await fixture.GetLinkAsync()).HeldSongs!);

        switch (change)
        {
            case "snapshot owner": snapshot.UserId = OtherUserId; break;
            case "snapshot playlist": snapshot.PlaylistId = Guid.NewGuid(); break;
            case "snapshot service": snapshot.Service = "spotify"; break;
            case "snapshot remote playlist": snapshot.ServicePlaylistId = "old-playlist"; break;
            case "snapshot account": snapshot.ConnectedServiceAccountId++; break;
            case "snapshot external account": snapshot.ExternalAccountId = "old-account"; break;
            case "account external account": fixture.Account.ExternalAccountId = "new-account"; break;
            case "account token version": fixture.Account.TokenVersion++; break;
            case "account connection state": fixture.Account.ConnectionState = "reconnect_required"; break;
            case "link state": fixture.Link.State = "paused"; break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        await fixture.Db.SaveChangesAsync();

        AssertNoSnapshot(await fixture.GetLinkAsync());
        var error = await Assert.ThrowsAsync<PlatformApiException>(() => fixture.Lifecycle.GetStatusAsync(
            OtherUserId, fixture.Playlist.Id, default));
        Assert.Equal("playlist_not_found", error.Code);
    }

    [Fact]
    public async Task SuppressesForeignEntriesAndWithdrawnMetadataAndBuildsOnlyProviderTrackLinks()
    {
        await using var fixture = await Fixture.CreateAsync("youtube");
        var candidate = fixture.AddTrackWithPublicFacts("Withdrawn alternative", "Withdrawn artist", CatalogVisibility.Withdrawn);
        var foreignPlaylist = fixture.AddPlaylist(OtherUserId);
        var anotherPlaylist = fixture.AddPlaylist(UserId);
        var foreign = fixture.AddEntry(foreignPlaylist, 0, candidate, "Foreign private track", "Foreign private artist");
        fixture.AddEntry(anotherPlaylist, 0, candidate, "Private track elsewhere", "Private artist elsewhere");
        var withdrawn = fixture.AddEntry(fixture.Playlist, 0, privateTitle: "Withdrawn source title",
            privateArtist: "Withdrawn source artist", externalId: YouTubeVideoId);
        fixture.AddTrackWithPublicFacts("Withdrawn public title", "Withdrawn public artist", CatalogVisibility.Withdrawn,
            "youtube", YouTubeVideoId);
        var local = fixture.AddEntry(fixture.Playlist, 1, privateTitle: "Owner's track");
        fixture.AddSnapshot(3);
        fixture.AddOccurrence(0, foreign, YouTubeVideoId, PlaylistSyncIssue.DuplicateMatch, candidate);
        fixture.AddOccurrence(1, withdrawn, YouTubeVideoId, PlaylistSyncIssue.DuplicateMatch, candidate);
        var invalid = fixture.AddOccurrence(2, local, "x&redirect=other", PlaylistSyncIssue.DuplicateMatch, candidate);
        invalid.RemoteItemId = "https://example.com/private-playlist-item";
        await fixture.Db.SaveChangesAsync();

        var link = await fixture.GetLinkAsync();

        Assert.Equal(3, link.SourceCount);
        Assert.Equal(new PlaylistHeldSong(1, withdrawn.Id, PlaylistSyncIssue.DuplicateMatch,
            "Unknown song", null, null, 0, null, null, null), link.HeldSongs![0]);
        Assert.Equal(new PlaylistHeldSong(2, local.Id, PlaylistSyncIssue.DuplicateMatch,
            "Owner's track", null, null, 1, null, null, null), link.HeldSongs![1]);
        Assert.Equal(2, link.HeldSongs!.Count);
    }

    [Fact]
    public async Task CanNameAlternativeFromAnOwnedEntryInThisPlaylist()
    {
        await using var fixture = await Fixture.CreateAsync("youtube");
        var candidate = new Track { Id = Guid.NewGuid() };
        fixture.Db.Tracks.Add(candidate);
        var other = fixture.AddEntry(fixture.Playlist, 0, candidate, "Owned alternative", "Owned artist");
        var entry = fixture.AddEntry(fixture.Playlist, 1, privateTitle: "Held video");
        fixture.AddSnapshot(1);
        fixture.AddOccurrence(0, entry, YouTubeVideoId, PlaylistSyncIssue.DuplicateMatch, candidate);
        await fixture.Db.SaveChangesAsync();

        var song = Assert.Single((await fixture.GetLinkAsync()).HeldSongs!);

        Assert.Equal("Owned alternative", song.OtherTitle);
        Assert.Equal("Owned artist", song.OtherArtist);
        Assert.Equal(0, song.OtherPosition);
        Assert.Equal(other.Id, song.OtherEntryId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReturnsExistingStatusBeforeFirstSnapshotAndCountWhenThereAreNoHeldSongs(bool sqlite)
    {
        await using var fixture = await Fixture.CreateAsync("spotify", sqlite);
        var entry = fixture.AddEntry(fixture.Playlist, 0);
        await fixture.Db.SaveChangesAsync();

        var before = await fixture.GetLinkAsync();
        AssertNoSnapshot(before);

        var snapshot = fixture.AddSnapshot(1);
        fixture.AddOccurrence(0, entry, SpotifyTrackId, issue: null);
        await fixture.Db.SaveChangesAsync();

        Assert.Equal(before with { SourceCount = 1, SourceObservedAt = snapshot.CompletedAt }, await fixture.GetLinkAsync());
    }

    [Fact]
    public async Task ComparesSharedRanksAndReportsAbsolutePositionsForDifferentEntries()
    {
        await using var fixture = await Fixture.CreateAsync("spotify");
        fixture.Link.LastSyncStatus = "order_conflict";
        var first = fixture.AddEntry(fixture.Playlist, 0);
        fixture.AddEntry(fixture.Playlist, 1);
        var sameRank = fixture.AddEntry(fixture.Playlist, 2);
        var ambiguous = fixture.AddEntry(fixture.Playlist, 3);
        var unavailable = fixture.AddEntry(fixture.Playlist, 4);
        var last = fixture.AddEntry(fixture.Playlist, 5);
        var foreign = fixture.AddEntry(fixture.AddPlaylist(OtherUserId), 0);
        var otherPlaylistEntry = fixture.AddEntry(fixture.AddPlaylist(UserId), 0);
        fixture.AddSnapshot(9);
        fixture.AddOccurrence(0, null, null, issue: null, available: false);
        var platformFirst = fixture.AddOccurrence(1, last, "1123456789abcdefghijAB", issue: null);
        fixture.AddOccurrence(2, ambiguous, "2123456789abcdefghijAB", issue: null);
        fixture.AddOccurrence(3, sameRank, "3123456789abcdefghijAB", issue: null);
        fixture.AddOccurrence(4, foreign, "4123456789abcdefghijAB", issue: null);
        var platformLast = fixture.AddOccurrence(5, first, SpotifyTrackId, issue: null);
        fixture.AddOccurrence(6, ambiguous, "2123456789abcdefghijAB", issue: null);
        fixture.AddOccurrence(7, unavailable, "5123456789abcdefghijAB", issue: null, available: false);
        fixture.AddOccurrence(8, otherPlaylistEntry, "6123456789abcdefghijAB", issue: null);
        await fixture.Db.SaveChangesAsync();

        var comparison = Assert.IsType<PlaylistOrderComparison>((await fixture.GetLinkAsync()).OrderComparison);

        Assert.Equal(new[]
        {
            new PlaylistOrderDifference(first.Id, 0, last.Id, 1),
            new PlaylistOrderDifference(last.Id, 5, first.Id, 5)
        }, comparison.Differences);

        (platformFirst.EntryId, platformLast.EntryId) = (platformLast.EntryId, platformFirst.EntryId);
        (platformFirst.ExternalId, platformLast.ExternalId) = (platformLast.ExternalId, platformFirst.ExternalId);
        await fixture.Db.SaveChangesAsync();

        var aligned = Assert.IsType<PlaylistOrderComparison>((await fixture.GetLinkAsync()).OrderComparison);
        Assert.Empty(aligned.Differences);
        Assert.NotEqual(comparison.PreviewToken, aligned.PreviewToken);
    }

    [Theory]
    [InlineData("sync status")]
    [InlineData("link state")]
    [InlineData("account connection state")]
    [InlineData("snapshot owner")]
    [InlineData("snapshot account")]
    [InlineData("snapshot token version")]
    [InlineData("incomplete snapshot")]
    [InlineData("unclassified snapshot")]
    [InlineData(PlaylistSyncIssue.UnavailableItems)]
    [InlineData(PlaylistSyncIssue.VerificationPending)]
    public async Task SuppressesOrderComparisonWithoutAnActiveScopedConflictSnapshot(string change)
    {
        await using var fixture = await Fixture.CreateAsync("spotify");
        fixture.Link.LastSyncStatus = "order_conflict";
        var first = fixture.AddEntry(fixture.Playlist, 0);
        var second = fixture.AddEntry(fixture.Playlist, 1);
        var snapshot = fixture.AddSnapshot(2);
        fixture.AddOccurrence(0, second, "1123456789abcdefghijAB", issue: null);
        fixture.AddOccurrence(1, first, SpotifyTrackId, issue: null);
        await fixture.Db.SaveChangesAsync();
        Assert.NotNull((await fixture.GetLinkAsync()).OrderComparison);

        switch (change)
        {
            case "sync status": fixture.Link.LastSyncStatus = "success"; break;
            case "link state": fixture.Link.State = "paused"; break;
            case "account connection state": fixture.Account.ConnectionState = "reconnect_required"; break;
            case "snapshot owner": snapshot.UserId = OtherUserId; break;
            case "snapshot account": snapshot.ConnectedServiceAccountId++; break;
            case "snapshot token version": snapshot.TokenVersion++; break;
            case "incomplete snapshot": snapshot.OccurrenceCount++; break;
            case "unclassified snapshot": snapshot.IsClassified = false; break;
            case PlaylistSyncIssue.UnavailableItems: fixture.Link.LastSyncIssueCode = PlaylistSyncIssue.UnavailableItems; break;
            case PlaylistSyncIssue.VerificationPending: fixture.Link.LastSyncIssueCode = PlaylistSyncIssue.VerificationPending; break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        await fixture.Db.SaveChangesAsync();

        Assert.Null((await fixture.GetLinkAsync()).OrderComparison);
    }

    [Fact]
    public async Task PollingReusesComparisonUntilEitherOrderChangesAndActionsAlwaysReadAgain()
    {
        await using var fixture = await Fixture.CreateAsync("spotify");
        fixture.Link.LastSyncStatus = "order_conflict";
        var first = fixture.AddEntry(fixture.Playlist, 0);
        var second = fixture.AddEntry(fixture.Playlist, 1);
        var snapshot = fixture.AddSnapshot(2);
        var a = fixture.AddOccurrence(0, second, "2123456789abcdefghijAB", issue: null);
        var b = fixture.AddOccurrence(1, first, SpotifyTrackId, issue: null);
        await fixture.Db.SaveChangesAsync();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var lifecycle = new PlaylistLinkLifecycleService(fixture.Db, new PlatformRegistry([]), [],
            new PlaylistSyncCoordinator(fixture.Db, [], [], TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance),
            new EphemeralDataProtectionProvider(), cache: cache);
        async Task<PlaylistOrderComparison> PollAsync()
            => Assert.IsType<PlaylistOrderComparison>(Assert.Single((await lifecycle.GetStatusAsync(
                UserId, fixture.Playlist.Id, default)).Links).OrderComparison);

        var initial = await PollAsync();
        Assert.Same(initial, await PollAsync());
        fixture.Playlist.SyncRevision++;
        await fixture.Db.SaveChangesAsync();
        var changed = await PollAsync();
        Assert.NotEqual(initial.PreviewToken, changed.PreviewToken);
        Assert.Same(changed, await PollAsync());

        (a.EntryId, b.EntryId) = (b.EntryId, a.EntryId);
        await fixture.Db.SaveChangesAsync();
        var direct = await PlaylistOrderComparison.LoadAsync(fixture.Db, fixture.Link, snapshot.Generation, default);
        Assert.NotNull(direct);
        Assert.Empty(direct.Differences);
        Assert.NotEqual(changed.PreviewToken, direct.PreviewToken);

        snapshot.Generation = Guid.NewGuid();
        await fixture.Db.SaveChangesAsync();
        var aligned = await PollAsync();
        Assert.Equal(direct.PreviewToken, aligned.PreviewToken);
        Assert.Same(aligned, await PollAsync());
    }

    [PostgresFact]
    public async Task EmptyClassifiedPlaylistCanResolveOrderWithoutTreatingMissingSlotsAsAnEmptyPlaylist()
    {
        await using var fixture = await Fixture.CreateAsync("youtube", postgres: true);
        fixture.Link.LastSyncStatus = "order_conflict";
        var snapshot = fixture.AddSnapshot(0);
        snapshot.ProviderRevision = "cleared";
        await fixture.Db.SaveChangesAsync();

        var empty = Assert.IsType<PlaylistOrderComparison>((await fixture.GetLinkAsync()).OrderComparison);
        Assert.Empty(empty.Differences);
        Assert.False(string.IsNullOrWhiteSpace(empty.PreviewToken));
        snapshot.Generation = Guid.NewGuid();
        await fixture.Db.SaveChangesAsync();
        Assert.Equal(empty.PreviewToken, (await PlaylistOrderComparison.LoadAsync(
            fixture.Db, fixture.Link, snapshot.Generation, default))?.PreviewToken);

        snapshot.ProviderRevision = "changed";
        await fixture.Db.SaveChangesAsync();
        var changed = Assert.IsType<PlaylistOrderComparison>((await fixture.GetLinkAsync()).OrderComparison);
        Assert.NotEqual(empty.PreviewToken, changed.PreviewToken);
        snapshot.OccurrenceCount = 1;
        await fixture.Db.SaveChangesAsync();
        Assert.Null((await fixture.GetLinkAsync()).OrderComparison);
    }

    [Fact]
    public async Task OrderComparisonTokenTracksPlatformOrderAndAccountIdentity()
    {
        await using var fixture = await Fixture.CreateAsync("spotify");
        fixture.Link.LastSyncStatus = "order_conflict";
        var first = fixture.AddEntry(fixture.Playlist, 0);
        var second = fixture.AddEntry(fixture.Playlist, 1);
        var third = fixture.AddEntry(fixture.Playlist, 2);
        var snapshot = fixture.AddSnapshot(3);
        fixture.AddOccurrence(0, third, "2123456789abcdefghijAB", issue: null);
        var platformSecond = fixture.AddOccurrence(1, first, SpotifyTrackId, issue: null);
        var platformThird = fixture.AddOccurrence(2, second, "1123456789abcdefghijAB", issue: null);
        await fixture.Db.SaveChangesAsync();

        var original = Assert.IsType<PlaylistOrderComparison>((await fixture.GetLinkAsync()).OrderComparison);
        Assert.False(string.IsNullOrWhiteSpace(original.PreviewToken));
        Assert.Equal(original.PreviewToken, (await fixture.GetLinkAsync()).OrderComparison?.PreviewToken);

        (platformSecond.EntryId, platformThird.EntryId) = (platformThird.EntryId, platformSecond.EntryId);
        (platformSecond.ExternalId, platformThird.ExternalId) = (platformThird.ExternalId, platformSecond.ExternalId);
        await fixture.Db.SaveChangesAsync();

        var edited = Assert.IsType<PlaylistOrderComparison>((await fixture.GetLinkAsync()).OrderComparison);
        Assert.NotEqual(original.PreviewToken, edited.PreviewToken);

        fixture.Account.ExternalAccountId = "new-account";
        await fixture.Db.SaveChangesAsync();
        Assert.Null((await fixture.GetLinkAsync()).OrderComparison);

        fixture.Link.ExternalAccountId = fixture.Account.ExternalAccountId;
        snapshot.ExternalAccountId = fixture.Account.ExternalAccountId;
        await fixture.Db.SaveChangesAsync();

        var rebound = Assert.IsType<PlaylistOrderComparison>((await fixture.GetLinkAsync()).OrderComparison);
        Assert.NotEqual(edited.PreviewToken, rebound.PreviewToken);
    }

    private static void AssertNoSnapshot(PlaylistLinkStatus status)
    {
        Assert.Null(status.SourceCount);
        Assert.Null(status.SourceObservedAt);
        Assert.Null(status.HeldSongs);
    }

    private sealed class SqlitePlaylistDbContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            builder.Entity<Playlist>().Property(item => item.SyncLeaseExpiresAt)
                .HasConversion(value => value.HasValue ? (long?)value.Value.UtcTicks : null,
                    value => value.HasValue ? new DateTimeOffset(value.Value, TimeSpan.Zero) : null);
        }
    }

    private sealed class Fixture(ApplicationDbContext db, SqliteConnection? connection, PostgresTestSchema? schema) : IAsyncDisposable
    {
        public ApplicationDbContext Db => db;
        public Playlist Playlist { get; private set; } = null!;
        public ConnectedServiceAccount Account { get; private set; } = null!;
        public ServicePlaylistMapping Link { get; private set; } = null!;
        public PlaylistLinkLifecycleService Lifecycle { get; } = new(db, new PlatformRegistry([]), [],
            new PlaylistSyncCoordinator(db, [], [], TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance),
            new EphemeralDataProtectionProvider());

        public static async Task<Fixture> CreateAsync(string service, bool sqlite = true, bool postgres = false)
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>();
            SqliteConnection? connection = null;
            var schema = postgres ? await PostgresTestSchema.CreateAsync(createTables: false) : null;
            if (schema is null && sqlite)
            {
                connection = new SqliteConnection("Data Source=:memory:");
                await connection.OpenAsync();
                options.UseSqlite(connection);
            }
            else if (schema is null)
            {
                options.UseInMemoryDatabase(Guid.NewGuid().ToString());
            }

            var db = schema?.Db ?? (sqlite ? new SqlitePlaylistDbContext(options.Options) : new ApplicationDbContext(options.Options));
            if (schema is null) await db.Database.EnsureCreatedAsync();
            else
            {
                try { await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync(); }
                catch
                {
                    await schema.DisposeAsync();
                    throw;
                }
            }
            db.Users.AddRange(new User { Id = UserId }, new User { Id = OtherUserId });
            var fixture = new Fixture(db, connection, schema);
            fixture.Playlist = fixture.AddPlaylist(UserId);
            fixture.Account = new ConnectedServiceAccount
            {
                Id = 300, UserId = UserId, Service = service, ExternalAccountId = "remote-account", TokenVersion = 2
            };
            fixture.Link = new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(), PlaylistId = fixture.Playlist.Id, UserId = UserId, Service = service,
                ConnectedServiceAccountId = fixture.Account.Id, ExternalAccountId = fixture.Account.ExternalAccountId,
                ServicePlaylistId = "remote-playlist", SyncMode = "bidirectional", UnresolvedCount = 1,
                BaselineJson = "{}", LastSyncedAt = DateTimeOffset.UtcNow, LastSyncStatus = "partial_failure"
            };
            db.AddRange(fixture.Account, fixture.Link);
            return fixture;
        }

        public Playlist AddPlaylist(int ownerId)
        {
            var playlist = new Playlist { Id = Guid.NewGuid(), UserId = ownerId, Name = "Playlist" };
            Db.Playlists.Add(playlist);
            return playlist;
        }

        public PlaylistEntry AddEntry(Playlist playlist, int position, Track? track = null, string? privateTitle = null,
            string? privateArtist = null, string? externalId = null)
        {
            var entry = new PlaylistEntry
            {
                Id = Guid.NewGuid(), PlaylistId = playlist.Id, OwnerUserId = playlist.UserId, Position = position,
                TrackId = track?.Id
            };
            if (privateTitle is not null)
            {
                var observation = new TrackObservation
                {
                    Id = Guid.NewGuid(), OwnerUserId = playlist.UserId, SourceType = Link.Service,
                    ExternalId = externalId ?? Guid.NewGuid().ToString(), InputKind = ObservationInputKind.Private,
                    Title = privateTitle, Artist = privateArtist, MatchStatus = TrackMatchingStatuses.Pending, TrackId = track?.Id
                };
                entry.TrackObservationId = observation.Id;
                Db.TrackObservations.Add(observation);
            }
            Db.PlaylistEntries.Add(entry);
            return entry;
        }

        public Track AddTrackWithPublicFacts(string title, string artist, CatalogVisibility visibility = CatalogVisibility.Public,
            string service = "spotify", string? externalId = null)
        {
            var track = new Track { Id = Guid.NewGuid() };
            var item = new ProviderCatalogItem
            {
                Id = Guid.NewGuid(), SourceType = service, ExternalId = externalId ?? Guid.NewGuid().ToString(),
                FactsJson = "{}", TrackId = track.Id
            };
            CatalogFixture.Verify(item, new ProviderCatalogFacts
            {
                Title = title, Artist = artist, ProviderUrl = "https://example.com/catalog-url"
            });
            item.VisibilityState = visibility;
            Db.AddRange(track, item);
            return track;
        }

        public PlaylistSourceSnapshot AddSnapshot(int count)
        {
            var snapshot = new PlaylistSourceSnapshot
            {
                MappingId = Link.Id, Generation = Guid.NewGuid(), PlaylistId = Playlist.Id, UserId = UserId,
                ConnectedServiceAccountId = Account.Id, ExternalAccountId = Link.ExternalAccountId, Service = Link.Service,
                ServicePlaylistId = Link.ServicePlaylistId, TokenVersion = Account.TokenVersion,
                CompletedAt = DateTimeOffset.UtcNow, OccurrenceCount = count, IsClassified = true
            };
            Db.PlaylistSourceSnapshots.Add(snapshot);
            return snapshot;
        }

        public PlaylistSourceOccurrence AddOccurrence(int position, PlaylistEntry? entry, string? externalId,
            string? issue, Track? candidate = null, bool available = true)
        {
            var occurrence = new PlaylistSourceOccurrence
            {
                MappingId = Link.Id, Position = position, EntryId = entry?.Id, ExternalId = externalId,
                IsAvailable = available, IssueCode = issue, CandidateTrackId = candidate?.Id
            };
            Db.PlaylistSourceOccurrences.Add(occurrence);
            return occurrence;
        }

        public async Task<PlaylistLinkStatus> GetLinkAsync() =>
            Assert.Single((await Lifecycle.GetStatusAsync(UserId, Playlist.Id, default)).Links);

        public async ValueTask DisposeAsync()
        {
            if (schema is null) await Db.DisposeAsync();
            if (connection is not null) await connection.DisposeAsync();
            if (schema is not null) await schema.DisposeAsync();
        }
    }
}
