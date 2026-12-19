using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class TrackObservationProvenanceMigrationTests
{
    [PostgresFact]
    public async Task UpgradeBackfillsLegacyReviewsAndLeavesAutomaticMatchesUnclassified()
    {
        await using var schema = await PostgresTestSchema.CreateAsync(createTables: false, reusable: false);
        var db = schema.Db;
        const string previous = "20261129120100_AddMediaTitleAliasWords";
        await CatalogReductionMigrator.ApplyAsync(db);
        await db.GetService<IMigrator>().MigrateAsync(previous);

        var user = TestUserFactory.Create(42, "legacy-reviews@example.test");
        var track = new Track { Id = Guid.NewGuid() };
        db.AddRange(user, track);
        await db.SaveChangesAsync();

        var decisions = new (string Notes, bool HasCandidate, bool Manual)[]
        {
            ("Created canonical track from observation during manual review.", false, true),
            ("Confirmed recording during playlist review.", false, true),
            ("Linked to an existing recording during playlist review.", false, true),
            ("Resolved by manual candidate selection.", true, true),
            ("Created a live version Track under the selected candidate's Song.", true, true),
            ("Resolved by manual candidate selection.", false, false),
            ("Automatically resolved from stored provider evidence.", true, false)
        };
        var expected = new Dictionary<Guid, bool>();
        foreach (var decision in decisions)
        {
            var id = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "TrackObservations" ("Id", "OwnerUserId", "SourceType", "ExternalId", "InputKind",
                    "Title", "MatchStatus", "TrackId", "MatchAttemptCount", "ResolutionNotes")
                VALUES ({id}, {user.Id}, 'youtube', {id.ToString()}, 2, 'Source', 'matched', {track.Id}, 1, {decision.Notes});
                """);
            if (decision.HasCandidate)
            {
                var candidateId = Guid.NewGuid();
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "TrackResolutionCandidates" ("Id", "TrackObservationId", "CandidateSource",
                        "ExternalId", "Title", "Score", "IsAccepted", "CreatedAt")
                    VALUES ({candidateId}, {id}, 'spotify', 'candidate', 'Candidate', 1, true, CURRENT_TIMESTAMP);
                    UPDATE "TrackObservations" SET "AcceptedCandidateId" = {candidateId} WHERE "Id" = {id};
                    """);
            }
            expected.Add(id, decision.Manual);
        }

        await db.Database.MigrateAsync();
        foreach (var observation in await db.TrackObservations.AsNoTracking().ToListAsync())
            Assert.Equal(expected[observation.Id], ObservationInput.HasReviewedResult(observation));
    }
}
