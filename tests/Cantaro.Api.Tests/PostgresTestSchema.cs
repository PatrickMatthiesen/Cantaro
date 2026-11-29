using System.Collections.Concurrent;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Xunit;

namespace Cantaro.Api.Tests;

// Each test owns a private schema in an explicitly configured local test database.
internal sealed class PostgresTestSchema : IAsyncDisposable
{
    private static readonly ConcurrentDictionary<string, ConcurrentStack<Schema>> IdleSchemas = new();

    private readonly string _adminConnectionString;
    private readonly Schema _schema;
    private int _disposed;

    private PostgresTestSchema(string adminConnectionString, Schema schema, ApplicationDbContext db)
    {
        _adminConnectionString = adminConnectionString;
        _schema = schema;
        Db = db;
    }

    public ApplicationDbContext Db { get; }

    // Use a dedicated schema for tests that change database definitions.
    public static async Task<PostgresTestSchema> CreateAsync(bool createTables = true, bool reusable = true)
    {
        var raw = Environment.GetEnvironmentVariable("CANTARO_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(raw)) throw new InvalidOperationException("CANTARO_TEST_POSTGRES is required.");
        var admin = new NpgsqlConnectionStringBuilder(raw);
        if (admin.Host is not ("localhost" or "127.0.0.1" or "::1"))
            throw new InvalidOperationException("CANTARO_TEST_POSTGRES must point to a loopback PostgreSQL server.");
        if (string.IsNullOrWhiteSpace(admin.Database)
            || !admin.Database.Contains("test", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("CANTARO_TEST_POSTGRES must use a database whose name contains 'test'.");

        var adminConnectionString = admin.ConnectionString;
        var idleSchemas = createTables && reusable
            ? IdleSchemas.GetOrAdd(adminConnectionString, static _ => new ConcurrentStack<Schema>())
            : null;
        Schema? schema = null;
        idleSchemas?.TryPop(out schema);

        var isNew = schema is null;
        if (schema is null)
        {
            var name = $"cantaro_sync_test_{Guid.NewGuid():N}";
            var scoped = new NpgsqlConnectionStringBuilder(adminConnectionString) { SearchPath = name };
            schema = new Schema(name, scoped.ConnectionString);
        }

        ApplicationDbContext? db = null;
        try
        {
            if (isNew)
                await ExecuteAdminCommandAsync(adminConnectionString, $"CREATE SCHEMA \"{schema.Name}\"");

            db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql(schema.ConnectionString, options => options.EnableRetryOnFailure(maxRetryCount: 1))
                .Options);

            if (isNew && createTables)
            {
                // CreateTables works even when other test schemas already exist.
                await db.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
                if (idleSchemas is not null)
                    schema = schema with { ResetSql = CreateResetSql(db, schema.Name) };
            }

            return new PostgresTestSchema(adminConnectionString, schema, db);
        }
        catch
        {
            try
            {
                if (db is not null)
                    await db.DisposeAsync();
            }
            finally
            {
                await DropAsync(adminConnectionString, schema);
            }
            throw;
        }
    }

    private static string CreateResetSql(ApplicationDbContext db, string schema)
    {
        var model = db.GetService<IDesignTimeModel>().Model;
        var relationalModel = model.GetRelationalModel();
        var sql = db.GetService<ISqlGenerationHelper>();
        var tables = relationalModel.Tables.Select(table => sql.DelimitIdentifier(table.Name, schema));

        // Restore the same model seed data and identity values that CreateTables installs.
        var seeds = db.GetService<IMigrationsModelDiffer>().GetDifferences(null, relationalModel)
            .OfType<InsertDataOperation>()
            .ToArray();
        var seedCommands = db.GetService<IMigrationsSqlGenerator>().Generate(seeds, model);

        return $"""
            SET LOCAL search_path TO {sql.DelimitIdentifier(schema)};
            TRUNCATE TABLE {string.Join(", ", tables)} RESTART IDENTITY;
            {string.Join(Environment.NewLine, seedCommands.Select(command => command.CommandText))}
            """;
    }

    internal static async Task InsertLegacyMediaTitlesAsync(ApplicationDbContext db, params MediaTitle[] titles)
    {
        // A current EF model also writes aliases, which do not exist on these historical schemas.
        foreach (var title in titles)
        {
            var createdAt = title.CreatedAt == default ? DateTimeOffset.UtcNow : title.CreatedAt;
            var updatedAt = title.UpdatedAt == default ? createdAt : title.UpdatedAt;
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "MediaTitles" ("Id", "CanonicalTitle", "OriginalTitle", "MediaKind", "Format", "EpisodeCount",
                    "PrimaryProgressDimension", "ReleaseStatusDimension", "Synonyms", "IsCompletionOnly",
                    "SupportsChapterProgress", "SupportsEpisodeProgress", "SupportsVolumeProgress", "CreatedAt", "UpdatedAt")
                VALUES ({title.Id}, {title.CanonicalTitle}, {title.OriginalTitle}, {title.MediaKind}, {title.Format},
                    {title.EpisodeCount}, {title.PrimaryProgressDimension}, {title.ReleaseStatusDimension},
                    {title.Synonyms.ToArray()}, {title.IsCompletionOnly}, {title.SupportsChapterProgress},
                    {title.SupportsEpisodeProgress}, {title.SupportsVolumeProgress}, {createdAt}, {updatedAt})
                """);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        var returned = false;
        try
        {
            await Db.DisposeAsync();
            if (_schema.ResetSql is { } resetSql)
            {
                ClearPool(_schema);
                await ResetAsync(_adminConnectionString, resetSql);
                IdleSchemas[_adminConnectionString].Push(_schema);
                returned = true;
            }
        }
        finally
        {
            if (!returned)
                await DropAsync(_adminConnectionString, _schema);
        }
    }

    internal static Task DropIdleSchemasAsync()
    {
        var drops = new List<Task>();
        foreach (var (adminConnectionString, schemas) in IdleSchemas)
        {
            while (schemas.TryPop(out var schema))
                drops.Add(DropAsync(adminConnectionString, schema));
        }

        return Task.WhenAll(drops);
    }

    private static async Task ResetAsync(string adminConnectionString, string resetSql)
    {
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(resetSql, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    private static async Task DropAsync(string adminConnectionString, Schema schema)
    {
        ClearPool(schema);
        await ExecuteAdminCommandAsync(adminConnectionString, $"DROP SCHEMA IF EXISTS \"{schema.Name}\" CASCADE");
    }

    private static void ClearPool(Schema schema)
    {
        // Close idle sessions and discard busy connections when they return to this pool.
        using var connection = new NpgsqlConnection(schema.ConnectionString);
        NpgsqlConnection.ClearPool(connection);
    }

    private static async Task ExecuteAdminCommandAsync(string adminConnectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(adminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed record Schema(string Name, string ConnectionString, string? ResetSql = null);
}

internal sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CANTARO_TEST_POSTGRES")))
            Skip = "Set CANTARO_TEST_POSTGRES to a loopback database whose name contains 'test'.";
    }
}

internal sealed class PostgresTheoryAttribute : TheoryAttribute
{
    public PostgresTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CANTARO_TEST_POSTGRES")))
            Skip = "Set CANTARO_TEST_POSTGRES to a loopback database whose name contains 'test'.";
    }
}
