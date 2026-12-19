using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class PostgresTestSchemaReuseTests
{
    [PostgresFact]
    public async Task ReturningLease_ResetsItsSchemaAndLeavesActiveLeaseIntact()
    {
        await using var pool = new PostgresTestSchema.Pool();
        await using var active = await pool.CreateAsync();
        var activeSearchPath = new NpgsqlConnectionStringBuilder(active.Db.Database.GetConnectionString()).SearchPath;
        active.Db.DataProtectionKeys.Add(new DataProtectionKey { FriendlyName = "active lease" });
        await active.Db.SaveChangesAsync();

        string? returnedSearchPath;
        int returnedBackend;
        await using (var returned = await pool.CreateAsync())
        {
            returnedSearchPath = new NpgsqlConnectionStringBuilder(returned.Db.Database.GetConnectionString()).SearchPath;
            await returned.Db.Database.OpenConnectionAsync();
            returnedBackend = ((NpgsqlConnection)returned.Db.Database.GetDbConnection()).ProcessID;
            Assert.NotEqual(activeSearchPath, returnedSearchPath);
            Assert.False(await returned.Db.DataProtectionKeys.AnyAsync());

            returned.Db.DataProtectionKeys.Add(new DataProtectionKey { FriendlyName = "returned lease" });
            var gate = await returned.Db.SpotifyApiGateStates.SingleAsync();
            gate.NotBefore = DateTimeOffset.UnixEpoch;
            gate.Version = 1;
            await returned.Db.SaveChangesAsync();
        }

        await using var reused = await pool.CreateAsync();
        var reset = reused.Db;
        Assert.Equal(returnedSearchPath, new NpgsqlConnectionStringBuilder(reset.Database.GetConnectionString()).SearchPath);
        await reset.Database.OpenConnectionAsync();
        Assert.NotEqual(returnedBackend, ((NpgsqlConnection)reset.Database.GetDbConnection()).ProcessID);
        Assert.Equal(reset.Database.GetMigrations(), await reset.Database.GetAppliedMigrationsAsync());
        var triggers = await reset.Database.SqlQueryRaw<string>("""
            SELECT t.tgname AS "Value"
            FROM pg_trigger t
            JOIN pg_class c ON c.oid = t.tgrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = current_schema() AND NOT t.tgisinternal
            ORDER BY t.tgname
            """).ToListAsync();
        Assert.Contains("MarkAioStreamsExternalCompletion", triggers);
        Assert.Contains("MarkAioStreamsProgressReset", triggers);
        var retryDefault = await reset.Database.SqlQueryRaw<string>("""
            SELECT COALESCE(column_default, '') AS "Value"
            FROM information_schema.columns
            WHERE table_schema = current_schema()
              AND table_name = 'TrackMatchQueueItems'
              AND column_name = 'RetryCount'
            """).SingleAsync();
        Assert.Equal("0", retryDefault);
        Assert.False(await reset.DataProtectionKeys.AnyAsync());

        var seed = await reset.SpotifyApiGateStates.SingleAsync();
        Assert.Equal(1, seed.Id);
        Assert.Equal(DateTimeOffset.MinValue, seed.NotBefore);
        Assert.Equal(0L, seed.Version);

        // Read the sequence without advancing it after the schema is reset.
        Assert.True(await reset.Database.SqlQueryRaw<bool>("""
            SELECT last_value = 1 AND NOT is_called AS "Value" FROM "DataProtectionKeys_Id_seq"
            """).SingleAsync());

        var activeKey = await active.Db.DataProtectionKeys.AsNoTracking().SingleAsync();
        Assert.Equal("active lease", activeKey.FriendlyName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Host=db.example.com;Database=cantaro_test;Username=postgres")]
    [InlineData("Host=127.0.0.1;Database=cantaro;Username=postgres")]
    public void ValidateConnectionString_RejectsNonLoopbackOrNonTestDatabases(string? raw)
    {
        Assert.Throws<InvalidOperationException>(() => PostgresTestSchema.ValidateConnectionString(raw));
    }

    [Theory]
    [InlineData("Host=127.0.0.1;Database=cantaro_test;Username=postgres")]
    [InlineData("Host=localhost;Database=MyTestDb;Username=postgres")]
    [InlineData("Host=::1;Database=test;Username=postgres")]
    public void ValidateConnectionString_AcceptsLoopbackTestDatabases(string raw)
    {
        var validated = PostgresTestSchema.ValidateConnectionString(raw);
        Assert.False(string.IsNullOrWhiteSpace(validated));
    }
}
