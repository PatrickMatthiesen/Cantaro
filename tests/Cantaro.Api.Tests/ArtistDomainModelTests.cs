using Cantaro.Api.Data;
using Cantaro.Api.Migrations;
using Cantaro.Api.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class ArtistDomainModelTests
{
    [Fact]
    public async Task ArtistCredits_PreserveOrderRolesAndCreditedNames()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var track = NewTrack();
        var primary = NewArtist("Alpha", "0d5f4b04-3be8-427a-8c24-23b1454b2f31");
        var featured = NewArtist("Beta", "82e3e1de-9243-4e58-b2d2-796c64f76c82");
        var remixer = NewArtist("Gamma");
        var producer = NewArtist("Delta");
        track.ArtistCredits =
        [
            Credit(track, remixer, TrackArtistRole.Remixer, 3, "Gamma Remix"),
            Credit(track, primary, TrackArtistRole.Primary, 0, "Alpha"),
            Credit(track, featured, TrackArtistRole.Featured, 1, "feat. Beta"),
            Credit(track, producer, TrackArtistRole.Producer, 2, "Delta")
        ];

        db.Tracks.Add(track);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var credits = await db.TrackArtistCredits
            .Include(credit => credit.Artist).ThenInclude(artist => artist!.ProviderLinks)
            .Where(credit => credit.TrackId == track.Id)
            .OrderBy(credit => credit.Position)
            .ToListAsync();

        Assert.Collection(
            credits,
            credit =>
            {
                Assert.Equal(TrackArtistRole.Primary, credit.Role);
                Assert.Equal("Alpha", credit.CreditedName);
                Assert.Equal(primary.ProviderLinks.Single(link => link.Provider == "musicbrainz").ExternalId, credit.Artist?.ProviderLinks.Single(link => link.Provider == "musicbrainz").ExternalId);
            },
            credit =>
            {
                Assert.Equal(TrackArtistRole.Featured, credit.Role);
                Assert.Equal("feat. Beta", credit.CreditedName);
            },
            credit => Assert.Equal(TrackArtistRole.Producer, credit.Role),
            credit => Assert.Equal(TrackArtistRole.Remixer, credit.Role));
    }

    [Fact]
    public async Task Artists_WithSameNameRemainSeparateWithoutStableIdentity()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();

        db.Artists.AddRange(NewArtist("The Twins"), NewArtist("The Twins"));
        await db.SaveChangesAsync();

        Assert.Equal(2, await db.Artists.CountAsync(artist => artist.Name == "The Twins"));
    }

    [Fact]
    public async Task Artists_CannotDuplicateStableMusicBrainzIdentity()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();

        const string mbid = "0d5f4b04-3be8-427a-8c24-23b1454b2f31";
        db.Artists.Add(NewArtist("First name", mbid));
        await db.SaveChangesAsync();
        db.Artists.Add(NewArtist("Later alias", mbid.ToUpperInvariant()));

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [PostgresFact]
    public async Task AddArtistCreditsMigration_BackfillsOneCreditPerTrackAndPreservesLegacyMetadata()
    {
        await using var schema = await PostgresTestSchema.CreateAsync(createTables: false);
        var db = schema.Db;
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(nameof(AddUniqueCanonicalTrackPerPlaylist));

        var firstTrack = Guid.NewGuid();
        var secondTrack = Guid.NewGuid();
        var invalidTrack = Guid.NewGuid();
        const string firstMetadata = """{"Artist":" A & B "}""";
        const string secondMetadata = """{"artist":"A & B"}""";
        const string invalidMetadata = "malformed JSON";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Tracks" ("Id", "CanonicalMetadata")
            VALUES ({firstTrack}, {firstMetadata}), ({secondTrack}, {secondMetadata}), ({invalidTrack}, {invalidMetadata})
            """);

        await migrator.MigrateAsync(nameof(AddArtistCredits));

        var credits = await db.Database.SqlQuery<LegacyCredit>($"""
            SELECT credit."TrackId", credit."ArtistId", credit."Role", credit."Position",
                   credit."CreditedName", artist."Name" AS "ArtistName"
            FROM "TrackArtistCredits" credit
            JOIN "Artists" artist ON artist."Id" = credit."ArtistId"
            """).ToListAsync();
        Assert.Equal(2, credits.Count);
        Assert.Contains(credits, credit => credit.TrackId == firstTrack);
        Assert.Contains(credits, credit => credit.TrackId == secondTrack);
        Assert.NotEqual(credits[0].ArtistId, credits[1].ArtistId);
        Assert.All(credits, credit =>
        {
            Assert.Equal("A & B", credit.ArtistName);
            Assert.Equal("A & B", credit.CreditedName);
            Assert.Equal("Primary", credit.Role);
            Assert.Equal(0, credit.Position);
        });

        var metadata = await db.Database.SqlQuery<LegacyTrack>($"""
            SELECT "Id", "CanonicalMetadata" FROM "Tracks"
            """).ToDictionaryAsync(track => track.Id, track => track.CanonicalMetadata);
        Assert.Equal(firstMetadata, metadata[firstTrack]);
        Assert.Equal(secondMetadata, metadata[secondTrack]);
        Assert.Equal(invalidMetadata, metadata[invalidTrack]);
    }

    private sealed record LegacyCredit(Guid TrackId, Guid ArtistId, string Role, int Position,
        string CreditedName, string ArtistName);

    private sealed record LegacyTrack(Guid Id, string CanonicalMetadata);

    private static Track NewTrack()
    {
        var now = DateTimeOffset.UtcNow;
        return new Track {  Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now  };
    }

    private static Artist NewArtist(string name, string? mbid = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new Artist
        {
            Id = Guid.NewGuid(), Name = name, ProviderLinks = mbid is null ? [] : [new ArtistProviderLink { Provider = "musicbrainz", ExternalId = mbid.ToLowerInvariant(), Id = Guid.NewGuid() }],
            CreatedAt = now, UpdatedAt = now
        };
    }

    private static TrackArtistCredit Credit(
        Track track,
        Artist artist,
        TrackArtistRole role,
        int position,
        string creditedName) => new()
    {
        Id = Guid.NewGuid(), TrackId = track.Id, Track = track,
        ArtistId = artist.Id, Artist = artist, Role = role,
        Position = position, CreditedName = creditedName
    };
}
