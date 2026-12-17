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
}
