using System.Data.Common;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class SongGroupingSuggestionBatchTests
{
    [Fact]
    public Task GenerateAsync_PagesSourcesAndScopesSecondaryReadsOnSqlite() =>
        WithSqliteAsync(CheckGroupingAsync);

    [PostgresFact]
    public async Task GenerateAsync_PagesSourcesAndScopesSecondaryReadsOnPostgres()
    {
        var reads = new GroupingReads();
        await using var schema = await PostgresTestSchema.CreateAsync(reusable: false, interceptor: reads);

        await CheckGroupingAsync(schema.Db, reads);
    }

    [Fact]
    public Task GenerateAsync_BatchesSongStatesAndExactHistoryForManyTargets() => WithSqliteAsync(async (db, reads) =>
    {
        for (var index = 1; index <= 129; index++)
        {
            var title = $"Composition {index}";
            var candidate = AddTrack(db, index, $"{title} (Live)");
            var anchor = AddTrack(db, index + 129, title);
            AddHistory(db, candidate, anchor, SongGroupingSuggestionStatuses.Rejected);
        }

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        reads.Commands.Clear();

        Assert.Empty(await new SongGroupingSuggestionService(db).GenerateAsync(CancellationToken.None));
        Assert.Equal(new[] { 256, 2 }, reads.RowsFor("Songs"));
        Assert.Equal(new[] { 128, 1 }, reads.RowsFor("SongGroupingSuggestions"));
    });

    [Fact]
    public Task GenerateAsync_ExcludesGroupedAnchorWithWithdrawnMember() => WithSqliteAsync(async (db, _) =>
    {
        var incompleteAnchor = AddTrack(db, 1, "Signal");
        var eligibleAnchor = AddTrack(db, 2, "Signal");
        var candidate = AddTrack(db, 3, "Signal (Live)");
        AddTrack(db, 4, "Signal (Acoustic)", incompleteAnchor.SongId);
        var withdrawn = db.ProviderCatalogItems.Local.Single(source => source.Id == OrderedId(4));
        withdrawn.VisibilityState = CatalogVisibility.Withdrawn;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var suggestions = await new SongGroupingSuggestionService(db).GenerateAsync(CancellationToken.None);

        var suggestion = Assert.Single(suggestions);
        Assert.Equal(candidate.Id, suggestion.CandidateTrackId);
        Assert.Equal(eligibleAnchor.Id, suggestion.AnchorTrackId);
    });

    private static async Task WithSqliteAsync(Func<ApplicationDbContext, GroupingReads, Task> test)
    {
        var reads = new GroupingReads();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).AddInterceptors(reads).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await test(db, reads);
    }

    private static async Task CheckGroupingAsync(ApplicationDbContext db, GroupingReads reads)
    {
        var rejected = AddTrack(db, 1, "Signal (Live)");
        var remaster = AddTrack(db, 2, "Signal (2026 Remaster)");
        AddTrack(db, 3, "Signal (Acoustic)");
        var credited = AddTrack(db, 4, "Signal (Live)");
        var otherLive = AddTrack(db, 5, "Channel (Live)");
        var otherStudio = AddTrack(db, 6, "Channel");
        AddTrack(db, 7, "Signal");
        var accepted = AddTrack(db, 8, "Signal (Live)");
        var studio = AddTrack(db, 260, "Signal");

        var artist = new Artist { Id = Guid.NewGuid(), Name = "The Artist" };
        db.Artists.Add(artist);
        db.SongCredits.Add(new SongCredit
        {
            Id = Guid.NewGuid(), SongId = credited.SongId, ArtistId = artist.Id, CreditedName = artist.Name
        });

        for (var index = 9; index < 256; index++)
        {
            var filler = AddTrack(db, index, $"Unrelated {index}");
            AddHistory(db, filler, studio, SongGroupingSuggestionStatuses.Rejected);
        }

        // The preferred source is row 257. Row 256 describes a different composition.
        var acoustic = AddTrack(db, 256, "Wrong title", studio.SongId, externalId: "z-last");
        AddSource(db, acoustic.Id, "Signal (Acoustic)", 261, "a-first");
        for (var index = 257; index <= 259; index++)
        {
            AddTrack(db, index, $"Unrelated {index}");
        }

        var expired = AddSource(db, studio.Id, "Expired title", 262, "0-expired");
        expired.RevalidateAfter = expired.VerifiedAt!.Value.AddMinutes(1);
        AddHistory(db, rejected, studio, SongGroupingSuggestionStatuses.Rejected);
        AddHistory(db, accepted, studio, SongGroupingSuggestionStatuses.Accepted);
        AddHistory(db, remaster, otherStudio, SongGroupingSuggestionStatuses.Rejected);
        AddHistory(db, otherLive, studio, SongGroupingSuggestionStatuses.Rejected);

        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        reads.Commands.Clear();

        var suggestions = await new SongGroupingSuggestionService(db).GenerateAsync(CancellationToken.None);

        Assert.Equal(2, suggestions.Count);
        var signal = Assert.Single(suggestions, suggestion => suggestion.CandidateTrackId == remaster.Id);
        Assert.Equal(studio.SongId, signal.TargetSongId);
        Assert.Equal(studio.Id, signal.AnchorTrackId);
        var channel = Assert.Single(suggestions, suggestion => suggestion.CandidateTrackId == otherLive.Id);
        Assert.Equal(otherStudio.SongId, channel.TargetSongId);
        Assert.Equal(new[] { 256, 5 }, reads.RowsFor("ProviderCatalogItems"));
        Assert.Equal(new[] { 9 }, reads.RowsFor("Songs"));
        Assert.Equal(new[] { 2 }, reads.RowsFor("SongGroupingSuggestions"));
        Assert.DoesNotContain(reads.Commands, command => command.Sql.Contains("\"TrackObservations\""));
    }

    private static (Guid Id, Guid SongId) AddTrack(
        ApplicationDbContext db, int number, string title, Guid? songId = null, string? externalId = null)
    {
        var trackId = OrderedId(number);
        if (songId == null)
        {
            songId = Guid.NewGuid();
            db.Songs.Add(new Song { Id = songId.Value });
        }

        var date = new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(number);
        db.Tracks.Add(new Track { Id = trackId, CreatedAt = date, UpdatedAt = date });
        db.SongTracks.Add(new SongTrack { TrackId = trackId, SongId = songId.Value });
        AddSource(db, trackId, title, number, externalId ?? $"source-{number}");
        return (trackId, songId.Value);
    }

    private static ProviderCatalogItem AddSource(
        ApplicationDbContext db, Guid trackId, string title, int number, string externalId)
    {
        var item = new ProviderCatalogItem
        {
            Id = OrderedId(number),
            SourceType = "musicbrainz",
            ExternalId = externalId,
            TrackId = trackId,
            FactsJson = ""
        };
        CatalogFixture.Verify(item, new ProviderCatalogFacts
        {
            Title = title,
            Artist = "The Artist",
            ArtistCredits = [new ArtistCreditMetadata { Name = "The Artist" }],
            MusicBrainzRecordingId = Guid.NewGuid().ToString()
        });
        db.ProviderCatalogItems.Add(item);
        return item;
    }

    private static void AddHistory(
        ApplicationDbContext db, (Guid Id, Guid SongId) candidate, (Guid Id, Guid SongId) anchor, string status)
    {
        db.SongGroupingSuggestions.Add(new SongGroupingSuggestion
        {
            Id = Guid.NewGuid(),
            CandidateTrackId = candidate.Id,
            SourceSongId = candidate.SongId,
            TargetSongId = anchor.SongId,
            AnchorTrackId = anchor.Id,
            Status = status,
            Kind = SongGroupingSuggestionKinds.SameComposition,
            EvidenceJson = "{}"
        });
    }

    private static Guid OrderedId(int number) => new(number, 0, 0, new byte[8]);

    private sealed class GroupingReads : DbCommandInterceptor
    {
        public List<(string Sql, int Rows)> Commands { get; } = [];

        public int[] RowsFor(string table) => Commands
            .Where(command => command.Sql.Contains($"FROM \"{table}\"", StringComparison.Ordinal))
            .Select(command => command.Rows)
            .ToArray();

        public override InterceptionResult DataReaderDisposing(
            DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            if (command.CommandText.StartsWith("SELECT", StringComparison.Ordinal))
            {
                // EF includes the final read that discovers the end of the result set.
                Commands.Add((command.CommandText, eventData.ReadCount - 1));
            }

            return result;
        }
    }
}
