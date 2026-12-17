using System.Diagnostics;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

using OpenTelemetry.Trace;

namespace Cantaro.MigrationService;

public class Worker(
    IServiceProvider serviceProvider,
    IHostApplicationLifetime hostApplicationLifetime,
    IHostEnvironment hostEnvironment,
    IConfiguration configuration,
    ILogger<Worker> logger) : BackgroundService
{
    public const string ActivitySourceName = "Migrations";
    private static readonly ActivitySource s_activitySource = new(ActivitySourceName);

    protected override async Task ExecuteAsync(
        CancellationToken cancellationToken)
    {
        using var activity = s_activitySource.StartActivity(
            "Migrating database", ActivityKind.Client);

        try
        {
            using var scope = serviceProvider.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();

            await RunMigrationAsync(dbContext, cancellationToken);
            await DevelopmentUserSeeder.SeedAsync(userManager, hostEnvironment, configuration, logger);
        }
        catch (Exception ex)
        {
            activity?.AddException(ex);
            throw;
        }

        hostApplicationLifetime.StopApplication();
    }

    private static async Task RunMigrationAsync(
        ApplicationDbContext dbContext, CancellationToken cancellationToken)
    {
        var strategy = dbContext.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await EnsureDatabaseExistsAsync(dbContext, cancellationToken);

            // Run migration in a transaction to avoid partial migration if it fails.
            await CatalogReductionMigrator.ApplyAsync(dbContext, cancellationToken);
        });
    }

    private static async Task EnsureDatabaseExistsAsync(
        ApplicationDbContext dbContext, CancellationToken cancellationToken)
    {
        var connectionString = dbContext.Database.GetDbConnection().ConnectionString;
        var connectionStringBuilder = new NpgsqlConnectionStringBuilder(connectionString);
        var databaseName = connectionStringBuilder.Database;
        if (string.IsNullOrWhiteSpace(databaseName))
        {
            return;
        }

        connectionStringBuilder.Database = "postgres";
        await using var connection = new NpgsqlConnection(connectionStringBuilder.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        await using (var checkCommand = new NpgsqlCommand(
            "SELECT 1 FROM pg_database WHERE datname = @databaseName",
            connection))
        {
            checkCommand.Parameters.AddWithValue("databaseName", databaseName);
            var exists = await checkCommand.ExecuteScalarAsync(cancellationToken) is not null;
            if (exists)
            {
                return;
            }
        }

        var escapedDatabaseName = databaseName.Replace("\"", "\"\"");
        await using var createCommand = new NpgsqlCommand(
            $"""CREATE DATABASE "{escapedDatabaseName}" """,
            connection);
        await createCommand.ExecuteNonQueryAsync(cancellationToken);
    }
}
