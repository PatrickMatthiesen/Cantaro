using System.Collections.Concurrent;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
    private static readonly ConcurrentDictionary<string, Pool> Pools = new();

    private readonly string _adminConnectionString;
    private readonly Schema _schema;
    private readonly Pool? _pool;
    private int _disposed;

    private PostgresTestSchema(
        string adminConnectionString, Schema schema, Pool? pool, DbContextOptions<ApplicationDbContext> options,
        ApplicationDbContext db)
    {
        _adminConnectionString = adminConnectionString;
        _schema = schema;
        _pool = pool;
        Options = options;
        Db = db;
    }

    public ApplicationDbContext Db { get; }
    public DbContextOptions<ApplicationDbContext> Options { get; }

    internal static string ValidateConnectionString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) throw new InvalidOperationException("CANTARO_TEST_POSTGRES is required.");
        var admin = new NpgsqlConnectionStringBuilder(raw);
        if (admin.Host is not ("localhost" or "127.0.0.1" or "::1"))
            throw new InvalidOperationException("CANTARO_TEST_POSTGRES must point to a loopback PostgreSQL server.");
        if (string.IsNullOrWhiteSpace(admin.Database)
            || !admin.Database.Contains("test", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("CANTARO_TEST_POSTGRES must use a database whose name contains 'test'.");

        return admin.ConnectionString;
    }

    private static string GetAdminConnectionString()
        => ValidateConnectionString(Environment.GetEnvironmentVariable("CANTARO_TEST_POSTGRES"));

    // Use reusable: false for tests that change database definitions.
    public static Task<PostgresTestSchema> CreateAsync(
        bool createTables = true, bool reusable = true, IInterceptor? interceptor = null)
    {
        var connectionString = GetAdminConnectionString();
        return createTables && reusable
            ? Pools.GetOrAdd(connectionString, static key => new Pool(key)).CreateAsync(interceptor)
            : CreateAsync(connectionString, pool: null, createTables, interceptor);
    }

    internal sealed class Pool : IAsyncDisposable
    {
        private readonly string _connectionString;
        private readonly ConcurrentStack<Schema> _idle = new();

        public Pool() : this(GetAdminConnectionString()) { }

        internal Pool(string connectionString) => _connectionString = connectionString;

        public Task<PostgresTestSchema> CreateAsync(IInterceptor? interceptor = null) =>
            PostgresTestSchema.CreateAsync(_connectionString, this, createTables: true, interceptor);

        internal bool TryRent(out Schema? schema) => _idle.TryPop(out schema);

        internal void Return(Schema schema) => _idle.Push(schema);

        public async ValueTask DisposeAsync()
        {
            // Drop migrated schemas one at a time to limit PostgreSQL's concurrent DDL locks.
            var failures = new List<Exception>();
            while (_idle.TryPop(out var schema))
            {
                try
                {
                    await DropAsync(_connectionString, schema);
                }
                catch (Exception exception)
                {
                    failures.Add(exception);
                }
            }

            if (failures.Count > 0)
                throw new AggregateException("PostgreSQL test schema cleanup failed.", failures);
        }
    }

    private static async Task<PostgresTestSchema> CreateAsync(
        string adminConnectionString, Pool? pool, bool createTables, IInterceptor? interceptor)
    {
        Schema? schema = null;
        pool?.TryRent(out schema);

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

            var builder = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql(schema.ConnectionString, npgsql => npgsql.EnableRetryOnFailure(maxRetryCount: 1));
            db = new ApplicationDbContext(builder.Options);

            if (isNew && createTables)
            {
                await db.Database.MigrateAsync();
                if (pool is not null)
                    schema = schema with { ResetSql = await CreateResetSqlAsync(db, schema.Name) };
            }

            if (interceptor is not null)
            {
                await db.DisposeAsync();
                builder.AddInterceptors(interceptor);
                db = new ApplicationDbContext(builder.Options);
            }

            return new PostgresTestSchema(adminConnectionString, schema, pool, builder.Options, db);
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

    private static async Task<string> CreateResetSqlAsync(ApplicationDbContext db, string schema)
    {
        var model = db.GetService<IDesignTimeModel>().Model;
        var relationalModel = model.GetRelationalModel();
        var sql = db.GetService<ISqlGenerationHelper>();
        var tables = await db.Database.SqlQuery<string>($"""
            SELECT tablename AS "Value" FROM pg_tables
            WHERE schemaname = {schema} AND tablename <> '__EFMigrationsHistory'
            ORDER BY tablename
            """).ToListAsync();

        // Keep migration history and restore model seed data after truncating the migrated tables.
        var seeds = db.GetService<IMigrationsModelDiffer>().GetDifferences(null, relationalModel)
            .OfType<InsertDataOperation>()
            .ToArray();
        var seedCommands = db.GetService<IMigrationsSqlGenerator>().Generate(seeds, model);

        return $"""
            SET LOCAL search_path TO {sql.DelimitIdentifier(schema)};
            TRUNCATE TABLE {string.Join(", ", tables.Select(table => sql.DelimitIdentifier(table, schema)))} RESTART IDENTITY;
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
            if (_pool is not null && _schema.ResetSql is { } resetSql)
            {
                ClearPool(_schema);
                await ResetAsync(_adminConnectionString, resetSql);
                _pool.Return(_schema);
                returned = true;
            }
        }
        finally
        {
            if (!returned)
                await DropAsync(_adminConnectionString, _schema);
        }
    }

    internal static Task DropIdleSchemasAsync() =>
        Task.WhenAll(Pools.Values.Select(pool => pool.DisposeAsync().AsTask()));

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

    internal sealed record Schema(string Name, string ConnectionString, string? ResetSql = null);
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
