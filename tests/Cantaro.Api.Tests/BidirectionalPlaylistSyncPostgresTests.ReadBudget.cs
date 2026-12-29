using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.RegularExpressions;
using Cantaro.Api.Data;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class BidirectionalPlaylistSyncPostgresTests
{
    private static void AssertSharedEntryGraph(SqlCommand[] commands)
    {
        // EF can load the collection in a separate statement. Count only the
        // statement materializing entry rows as a new graph load. Binding can
        // fetch proof for specific changed entries without reloading the playlist.
        // The scheduler's first read uses the same context as its coordinator.
        var coordinator = commands[0].Context;
        var fullPlaylistLoads = commands.Where(command => !command.IsEntryIdLookup).ToArray();
        Assert.DoesNotContain(fullPlaylistLoads, command => command.Context != coordinator && command.IsEntryGraphRoot);
        Assert.DoesNotContain(fullPlaylistLoads, command => command.Context != coordinator && command.IsEntryGraphCollection);
        Assert.Equal(1, fullPlaylistLoads.Count(command => command.Context == coordinator && command.IsEntryGraphRoot));
        Assert.Equal(2, commands.Count(command => command.IsReceiptRead));
        Assert.DoesNotContain(commands, command => command.Context != coordinator && command.IsReceiptRead);
        Assert.DoesNotContain(commands, command => command.IsSelect && !command.IsReceiptRead
            && command.Mentions("AcceptedExternalId"));
        Assert.DoesNotContain(commands, command => command.IsSingleProviderCatalogLookup);
        Assert.DoesNotContain(commands, command => command.IsSingleTrackGraphLookup);
    }

    private async Task AssertCheapStatusAndQueueAsync(ServiceProvider services, IDataProtectionProvider protection,
        IConfiguration configuration, SyncCommands commands, Guid playlistId, DateTimeOffset now)
    {
        await using var scope = services.CreateAsyncScope();
        var coordinator = scope.ServiceProvider.GetRequiredService<PlaylistSyncCoordinator>();
        var lifecycle = new PlaylistLinkLifecycleService(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(),
            new PlatformRegistry([]), scope.ServiceProvider.GetServices<IPlaylistSyncProvider>(), coordinator,
            protection, configuration);

        commands.Start();
        var status = await lifecycle.GetStatusAsync(UserId, playlistId, default);
        var statusCommands = commands.Stop();
        WriteReadCounts("Status", statusCommands);
        Assert.Equal(2, status.Links.Count);
        Assert.All(status.Links, link =>
        {
            Assert.Equal("success", link.LastSyncStatus);
            Assert.Equal(4, link.SourceCount);
            Assert.Null(link.HeldSongs);
        });
        // Status may inspect live occurrences for held songs. Every access
        // must exclude receipt-only rows, including inside the comparison subquery.
        Assert.All(statusCommands.Where(command => command.Mentions("PlaylistSourceOccurrences")), command =>
        {
            var aliases = SqlCommand.OccurrenceAliases.Matches(command.Sql);
            Assert.NotEmpty(aliases);
            Assert.All(aliases, match => Assert.Matches($"NOT \\(?{match.Groups[1].Value}\\.\"ReceiptOnly\"", command.Sql));
        });
        Assert.DoesNotContain(statusCommands, command => command.IsReceiptRead || command.Mentions("AcceptedExternalId"));
        Assert.DoesNotContain(statusCommands, command => command.IsEntryGraphRoot || command.IsEntryGraphCollection);

        commands.Start();
        await coordinator.RequestLinkSyncAsync(UserId, playlistId, "spotify", default);
        var queueCommands = commands.Stop();
        WriteReadCounts("Queue Spotify", queueCommands);
        Assert.DoesNotContain(queueCommands, command => command.Mentions("PlaylistSourceOccurrences")
            || command.IsEntryGraphRoot || command.IsEntryGraphCollection);
        var queued = await lifecycle.GetStatusAsync(UserId, playlistId, default);
        var spotify = Assert.Single(queued.Links, link => link.Service == "spotify");
        Assert.Equal("pending", spotify.LastSyncStatus);
        Assert.Equal(now, spotify.NextAttemptAt);
    }

    private void WriteReadCounts(string operation, SqlCommand[] commands)
    {
        Assert.NotEmpty(commands);
        var coordinator = commands[0].Context;
        foreach (var group in commands.GroupBy(command => command.Context == coordinator ? "request" : "isolated"))
        {
            var reads = group.Where(command => command.IsSelect).ToArray();
            output.WriteLine($"{operation} {group.Key} ({group.Select(command => command.Context).Distinct().Count()} contexts): "
                + $"{reads.Length} SELECTs, {reads.Count(command => command.IsEntryGraphRoot && !command.IsEntryIdLookup)} full graph roots, "
                + $"{reads.Count(command => command.IsEntryGraphCollection)} graph collection statements, "
                + $"{reads.Count(command => command.IsEntryGraphRoot && command.IsEntryIdLookup)} ID-scoped graph roots, "
                + $"{reads.Count(command => command.IsEntryObservationRead)} entry/observation reads, "
                + $"{reads.Count(command => command.IsReceiptRead)} receipt lookups, "
                + $"{reads.Count(command => command.IsObservationLookup)} observation lookups, "
                + $"{reads.Count(command => command.Mentions("PlaylistSourceOccurrences") && !command.IsReceiptRead)} other occurrence reads, "
                + $"{reads.Count(command => command.IsLockRead)} lock reads, "
                + $"{group.Count(command => command.IsOccurrenceCte)} occurrence CTEs.");
        }
    }

    private sealed record SqlCommand(Guid Context, string Sql)
    {
        public static readonly Regex OccurrenceAliases = new(@"(?:FROM|JOIN) ""PlaylistSourceOccurrences"" AS (\w+)");

        public bool IsSelect => Sql.StartsWith("SELECT ", StringComparison.Ordinal);
        public bool IsReceiptRead => IsSelect && Mentions("PlaylistSourceOccurrences")
            && Sql.Contains("FROM \"PlaylistSourceOccurrences\"", StringComparison.Ordinal)
            && Regex.IsMatch(Sql, @"\bAND \w+\.""HasReceipt""");
        public bool IsEntryGraphRoot => IsSelect && Mentions("PlaylistEntries") && Mentions("Tracks")
            && Mentions("TrackObservations") && Sql.Split('\n', 2)[0].Contains(".\"PlaylistId\"", StringComparison.Ordinal);
        public bool IsEntryGraphCollection => IsSelect && !IsEntryGraphRoot
            && Mentions("PlaylistEntries") && Mentions("Tracks") && Mentions("ProviderCatalogItems");
        public bool IsEntryIdLookup => Regex.IsMatch(Sql, @"(?s)FROM ""PlaylistEntries"" AS (\w+).*?\b\1\.""Id"" = (?:ANY \()?@");
        public bool IsEntryObservationRead => IsSelect && Mentions("PlaylistEntries") && Mentions("TrackObservations") && !Mentions("Tracks");
        public bool IsObservationLookup => IsSelect && Sql.Contains("FROM \"TrackObservations\"", StringComparison.Ordinal);
        public bool IsSingleProviderCatalogLookup => IsSelect
            && Regex.IsMatch(Sql, @"FROM ""ProviderCatalogItems"" AS (\w+)\s+WHERE \1\.""SourceType"" = (?:@\w+|'spotify') AND \1\.""ExternalId"" = @");
        public bool IsSingleTrackGraphLookup => IsSelect && Mentions("ProviderCatalogItems") && Mentions("TrackArtistCredits")
            && Regex.IsMatch(Sql, @"FROM ""Tracks"" AS (\w+)\s+WHERE \1\.""Id"" = @");
        public bool IsLockRead => Sql.Contains("FOR UPDATE", StringComparison.Ordinal) || Sql.Contains("FOR NO KEY UPDATE", StringComparison.Ordinal);
        public bool IsOccurrenceCte => Sql.StartsWith("WITH ", StringComparison.Ordinal) && Mentions("PlaylistSourceOccurrences");

        public bool Mentions(string table) => Sql.Contains($"\"{table}\"", StringComparison.Ordinal);
    }

    private sealed class SyncCommands : DbCommandInterceptor
    {
        private ConcurrentQueue<SqlCommand>? commands;

        public void Start() => Volatile.Write(ref commands, new());

        public SqlCommand[] Stop() => Interlocked.Exchange(ref commands, null)!.ToArray();

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            if (eventData.Context is { } context)
                Volatile.Read(ref commands)?.Enqueue(new(context.ContextId.InstanceId, command.CommandText));
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ReaderExecuting(command, eventData, result));
    }
}
