using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class YouTubePlaylistWriterTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Coordinator_RetainsReadableSameIdWithoutAuthorizingAnotherExport(bool unavailableHasTrack)
    {
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var (playlist, link, tracks) = await SeedCoordinatorAsync(db, ["a", "b", "a"], ["a"]);
        var client = new FakeClient("a", "a");
        client.SetUnavailableAt(0);
        var provider = new CoordinatorProvider(client, tracks, unavailableHasTrack);
        var coordinator = new PlaylistSyncCoordinator(db, [provider], [new YouTubePlaylistWriter(client)],
            TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance);

        await coordinator.RunAsync(Account.UserId, playlist.Id, "youtube", CancellationToken.None);
        await coordinator.RunAsync(Account.UserId, playlist.Id, "youtube", CancellationToken.None);

        Assert.Equal("success", link.LastSyncStatus);
        Assert.Equal(["item-0", "item-1", "item-2"], client.ItemIds);
        Assert.Equal(["b"], client.InsertedVideoIds);
        Assert.Equal(1, client.WriteCount);
        Assert.Equal("b", Assert.Single(await db.PlaylistExportAttempts.ToListAsync()).ExternalTrackId);
        Assert.Equal(["a", "b"], (await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items.Select(item => item.ExternalId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Coordinator_RecoversCompletedWriteWithReadableAndUnavailableCopies(bool removeReadableCopy)
    {
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var (playlist, link, tracks) = await SeedCoordinatorAsync(db, ["a", "a", "b"], ["a", "a"]);
        link.DesiredName = "Renamed";
        await db.SaveChangesAsync();
        var client = new FakeClient("a", "a");
        client.SetUnavailableAt(0);
        var provider = new CoordinatorProvider(client, tracks, unavailableHasTrack: false);
        var coordinator = new PlaylistSyncCoordinator(db, [provider], [new YouTubePlaylistWriter(client)],
            TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance);

        // The fake provider rejects the rename after the verified track write.
        await coordinator.RunAsync(Account.UserId, playlist.Id, "youtube", CancellationToken.None);
        db.ChangeTracker.Clear();
        var savedLink = await db.ServicePlaylistMappings.SingleAsync();
        var receipt = PlaylistSyncBaseline.Parse(savedLink.PendingWriteJson)?.TrackWrite;
        Assert.NotNull(receipt);
        Assert.True(receipt.Completed);
        Assert.Equal(["a"], receipt.Before);
        Assert.Equal(["a", "b"], receipt.Target);
        Assert.Equal(["a"], receipt.Unavailable);

        if (removeReadableCopy)
            await client.DeletePlaylistItemAsync(Account, "item-1", CancellationToken.None);
        var writesBeforeRecovery = client.WriteCount;
        savedLink.DesiredName = null;
        await db.SaveChangesAsync();
        await coordinator.RunAsync(Account.UserId, playlist.Id, "youtube", CancellationToken.None);

        Assert.Equal("success", savedLink.LastSyncStatus);
        Assert.Null(savedLink.PendingWriteJson);
        Assert.Equal(writesBeforeRecovery, client.WriteCount);
        Assert.Equal(["b"], client.InsertedVideoIds);
        Assert.Equal("b", Assert.Single(await db.PlaylistExportAttempts.ToListAsync()).ExternalTrackId);
        string[] expected = removeReadableCopy ? ["a", "b"] : ["a", "a", "b"];
        Assert.Equal(expected, (await PlaylistReceiptStore.ReadAsync(db, savedLink, default))!.Items.Select(item => item.ExternalId));
        Assert.Equal(expected.Select(id => tracks[id]), await db.PlaylistEntries.OrderBy(item => item.Position)
            .Select(item => item.TrackId!.Value).ToListAsync());
    }

    private static async Task<(Playlist Playlist, ServicePlaylistMapping Link, Dictionary<string, Guid> Tracks)>
        SeedCoordinatorAsync(ApplicationDbContext db, string[] desired, string[] baseline)
    {
        var playlist = new Playlist { Id = Guid.NewGuid(), UserId = Account.UserId, Name = "Owned",
            SyncEnabled = true, AllowDuplicateTracks = true };
        db.Playlists.Add(playlist);
        var tracks = new Dictionary<string, Guid> { ["a"] = Guid.NewGuid(), ["b"] = Guid.NewGuid() };
        db.Tracks.AddRange(tracks.Values.Select(id => new Track { Id = id }));
        db.PlaylistEntries.AddRange(desired.Select((id, position) => new PlaylistEntry
        {
            Id = Guid.NewGuid(), PlaylistId = playlist.Id, OwnerUserId = Account.UserId,
            TrackId = tracks[id], Position = position
        }));
        db.ConnectedServiceAccounts.Add(new ConnectedServiceAccount
        {
            Id = Account.ConnectedServiceAccountId, UserId = Account.UserId, Service = "youtube",
            ExternalAccountId = Account.ExpectedExternalAccountId!, ConnectionState = "connected"
        });
        var link = new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = Account.UserId,
            ConnectedServiceAccountId = Account.ConnectedServiceAccountId,
            ExternalAccountId = Account.ExpectedExternalAccountId!, Service = "youtube", ServicePlaylistId = "owned",
            SyncMode = "bidirectional", State = "active", BaselineName = playlist.Name,
            BaselineJson = new PlaylistSyncBaseline(baseline.Select(id =>
                new PlaylistSyncItem(tracks[id], null, id, "youtube")).ToList()).Serialize()
        };
        db.ServicePlaylistMappings.Add(link);
        await db.SaveChangesAsync();
        return (playlist, link, tracks);
    }

    private sealed class CoordinatorProvider(FakeClient client, Dictionary<string, Guid> tracks, bool unavailableHasTrack)
        : IPlaylistSyncProvider
    {
        public string PlatformId => "youtube";
        public Func<PlaylistRemoteTrack, PlaylistRemoteTrack>? ChangeReadItem { get; set; }
        public ApplicationDbContext? ReadBindingDb { get; set; }
        public bool UseExportReadGuard { get; set; }
        public List<Guid> ResolvedEntryIds { get; } = [];

        public async Task<PlaylistRemoteSnapshot> ReadAsync(
            PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
        {
            var snapshot = client.Snapshot(playlistId);
            var raw = snapshot.Tracks;
            if (ReadBindingDb is { } db)
            {
                raw = await PlaylistDestinationReadBindings.BindReadAsync(db, account, PlatformId, playlistId,
                    raw, cancellationToken, UseExportReadGuard ? new HashSet<int>() : null);
                if (UseExportReadGuard)
                {
                    var readAccount = await PlaylistReadAccount.CaptureAsync(db, account, PlatformId, cancellationToken);
                    await PlaylistExportAttemptStore.GuardReadAsync(db, readAccount, playlistId, raw, cancellationToken);
                }
            }
            return snapshot with
            {
                CapturedAccount = new(account, PlatformId, account.ExpectedExternalAccountId!, 0),
                Tracks = raw.Select(item => item.ReadScope is not null ? item : item with
                {
                    TrackId = item.IsAvailable || unavailableHasTrack ? tracks[item.ExternalId] : null
                }).Select(item => ChangeReadItem?.Invoke(item) ?? item).ToArray()
            };
        }

        public Task<string?> ResolveAsync(
            PlatformAccountContext account, PlaylistEntry entry, CancellationToken cancellationToken)
        {
            ResolvedEntryIds.Add(entry.Id);
            return Task.FromResult<string?>(tracks.Single(item => item.Value == entry.TrackId).Key);
        }

        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(
            PlatformAccountContext account, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task RenameAsync(PlatformAccountContext account, string playlistId, string name, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task DeleteAsync(PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
