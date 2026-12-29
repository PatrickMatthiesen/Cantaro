using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class YouTubePlaylistWriterTests
{
    [Fact]
    public async Task Coordinator_KeepsExactOpaqueDuplicateWhenEarlierCopyIsDeleted()
    {
        await using var db = CreateOpaqueMembershipDb();
        var (tracks, client, provider, coordinator, link) = await SeedVerifiedOpaqueDuplicatesAsync(db);
        var ct = CancellationToken.None;
        var entries = await ReadOpaqueEntryIdsAsync(db);
        var receipts = (await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items;
        var survivor = receipts[3].DestinationBinding!;
        var exportsBeforeSync = await ReadOpaqueExportIdsAsync(db);
        provider.ResolvedEntryIds.Clear();

        client.SetVideoIdAt(3, null);
        await client.DeletePlaylistItemAsync(Account, "item-1", ct);
        var writesBeforeSync = client.WriteCount;
        await SyncAndAssertAsync();
        await SyncAndAssertAsync();
        client.SetVideoIdAt(2, "b");
        await SyncAndAssertAsync();

        async Task SyncAndAssertAsync()
        {
            await coordinator.RunAsync(Account.UserId, link.PlaylistId, "youtube", ct);
            Assert.Equal("success", link.LastSyncStatus);
            Assert.Equal([entries[0], entries[2], entries[3]], await ReadOpaqueEntryIdsAsync(db));
            Assert.Equal([tracks["a"], tracks["c"], tracks["b"]], await ReadOpaqueMembershipAsync(db));
            var baseline = (await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items;
            Assert.Equal(["item-0", "item-2", "item-3"], baseline.Select(item => item.RemoteItemId));
            Assert.Equal(survivor, baseline[2].DestinationBinding);
            Assert.Equal(writesBeforeSync, client.WriteCount);
            Assert.Equal(exportsBeforeSync, await ReadOpaqueExportIdsAsync(db));
            Assert.DoesNotContain(survivor.EntryId, provider.ResolvedEntryIds);
        }
    }

    [Fact]
    public async Task Coordinator_KeepsBothExactDuplicatesWhenFirstCopyIsOpaque()
    {
        await using var db = CreateOpaqueMembershipDb();
        var (tracks, client, provider, coordinator, link) = await SeedVerifiedOpaqueDuplicatesAsync(db);
        provider.ReadBindingDb = db;
        var entries = await ReadOpaqueEntryIdsAsync(db);
        var bindingIds = (await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items
            .Select(item => item.DestinationBinding?.EntryId).ToArray();
        var writesBeforeSync = client.WriteCount;
        var insertsBeforeSync = client.InsertCount;
        var ct = CancellationToken.None;
        client.SetVideoIdAt(1, null);

        var firstOpaque = await SyncAsync();
        var repeatedOpaque = await SyncAsync();
        Assert.Contains("item-1", client.ItemIds);
        client.SetVideoIdAt(Array.IndexOf(client.ItemIds, "item-1"), "b");
        var readableAgain = await SyncAsync();

        var runs = new[] { firstOpaque, repeatedOpaque, readableAgain };
        Assert.Multiple(
            () => Assert.All(runs, run => Assert.Equal("success", run.Status)),
            () => Assert.All(runs, run => Assert.Equal([tracks["a"], tracks["b"], tracks["c"], tracks["b"]], run.Tracks)),
            () => Assert.All(runs, run => Assert.Equal(entries, run.Entries)),
            () => Assert.All(runs, run => Assert.Equal(["item-0", "item-1", "item-2", "item-3"],
                run.Baseline.Select(item => item.RemoteItemId))),
            () => Assert.All(runs, run => Assert.Equal(bindingIds, run.Baseline.Select(item => item.DestinationBinding?.EntryId))),
            () => Assert.Equal([writesBeforeSync, writesBeforeSync, writesBeforeSync], runs.Select(run => run.Writes)),
            () => Assert.Empty(client.InsertedVideoIds.Skip(insertsBeforeSync)),
            () => Assert.Equal(["item-0", "item-1", "item-2", "item-3"], client.ItemIds));

        async Task<(string? Status, List<Guid> Entries, List<Guid> Tracks, List<PlaylistSyncItem> Baseline, int Writes)> SyncAsync()
        {
            await coordinator.RunAsync(Account.UserId, link.PlaylistId, "youtube", ct);
            return (link.LastSyncStatus, await ReadOpaqueEntryIdsAsync(db), await ReadOpaqueMembershipAsync(db),
                (await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items, client.WriteCount);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Coordinator_SyncsNewReadableCopyBesideAnOpaqueExportOnRepeatedReads(bool allowDuplicates, bool removeLocal)
    {
        await using var db = CreateOpaqueMembershipDb();
        var (tracks, client, provider, coordinator) = await SeedOpaqueMembershipAsync(db, "a");
        var ct = CancellationToken.None;
        var playlistId = await coordinator.ImportAsync(Account, "youtube", "owned", ct);
        var playlist = await db.Playlists.SingleAsync(ct);
        playlist.AllowDuplicateTracks = allowDuplicates;
        var exportedEntry = new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = Account.UserId, PlaylistId = playlistId,
            TrackId = tracks["b"], Position = 1
        };
        db.PlaylistEntries.Add(exportedEntry);
        await db.SaveChangesAsync(ct);
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(ct);
        Assert.Equal("success", link.LastSyncStatus);
        var baseline = (await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items;
        var receipt = Assert.Single(baseline, item => item.ExternalId == "b");
        Assert.Equal("item-1", receipt.RemoteItemId);
        Assert.Equal(PlaylistDestinationBinding.From(link, exportedEntry), receipt.DestinationBinding);
        Assert.Equal(["b"], client.InsertedVideoIds);
        var exportIds = await ReadOpaqueExportIdsAsync(db);
        Assert.Contains("b", exportIds);
        Assert.Empty(await db.TrackObservations.Where(item => item.SourceType == "youtube").ToListAsync(ct));
        Assert.Empty(await db.ProviderCatalogItems.Where(item => item.SourceType == "youtube").ToListAsync(ct));

        provider.ReadBindingDb = db;
        provider.UseExportReadGuard = true;
        var acknowledged = await provider.ReadAsync(Account, "owned", ct);
        Assert.NotNull(acknowledged.Tracks.Single(item => item.RemoteItemId == "item-1").ReadScope);

        // The original slot retains its playlist-item ID but loses its video ID.
        // Model the user's addition separately from the earlier Cantaro export.
        client.SetVideoIdAt(1, null);
        var newItemId = await client.InsertPlaylistItemAsync(Account, "owned", "b", 2, ct);
        Assert.Equal("item-2", newItemId);
        var writesBeforeSync = client.WriteCount;
        var originalEntries = await ReadOpaqueEntryIdsAsync(db);
        var raw = client.Snapshot("owned").Tracks;
        var duplicateSlot = raw[^1] with { Position = raw.Count };
        var ambiguous = await Assert.ThrowsAsync<PlatformApiException>(() => PlaylistDestinationReadBindings.BindReadAsync(
            db, Account, "youtube", "owned", [.. raw, duplicateSlot], ct));
        Assert.Equal("remote_changed", ambiguous.Code);
        var copyBeforeSync = Assert.Single((await provider.ReadAsync(Account, "owned", ct)).Tracks,
            item => item.RemoteItemId == newItemId);
        Assert.NotNull(copyBeforeSync.ReadScope);
        Assert.Null(copyBeforeSync.DestinationBinding);
        Assert.Equal(exportedEntry.TrackId, copyBeforeSync.TrackId);
        provider.ResolvedEntryIds.Clear();

        var firstCopy = await SyncAsync();
        var secondCopy = await SyncAsync();
        Assert.Equal(firstCopy, secondCopy);

        if (removeLocal)
        {
            var library = new MusicLibraryQueryService(db);
            Assert.True(await library.RemoveEntryFromPlaylistAsync(exportedEntry.Id, playlistId, Account.UserId, ct));

            PlaylistRemoteTrack[][] changedReads =
            [
                [raw[0], raw[1], raw[^1] with { RemoteItemId = "unknown-copy" }],
                [.. raw, duplicateSlot],
                [raw[0], raw[1], raw[^1] with { TrackId = tracks["c"] }],
                [raw[0], raw[1], raw[^1] with { ObservationId = Guid.NewGuid() }],
                [raw[0], raw[1] with { RemoteItemId = "unknown-original" }, raw[^1]]
            ];
            foreach (var changedRead in changedReads)
            {
                var rejected = await Record.ExceptionAsync(() => PlaylistDestinationReadBindings.BindReadAsync(
                    db, Account, "youtube", "owned", changedRead, ct));
                Assert.True(rejected is PlatformApiException { Code: "remote_changed" },
                    $"Expected remote_changed for slots {string.Join(", ", changedRead.Select(item => item.RemoteItemId))}.");
            }

            await SyncAfterLocalRemovalAsync(writesBeforeSync + 1, ["item-0", "item-1"]);
            await SyncAfterLocalRemovalAsync(writesBeforeSync + 1, ["item-0", "item-1"]);
            Assert.Equal([newItemId], client.DeletedItemIds);
            Assert.Equal(["item-1"], client.ProtectedItemIds);

            client.SetVideoIdAt(1, "b");
            await SyncAfterLocalRemovalAsync(writesBeforeSync + 2, ["item-0"]);
            await SyncAfterLocalRemovalAsync(writesBeforeSync + 2, ["item-0"]);
            Assert.Equal([newItemId, "item-1"], client.DeletedItemIds);
            return;
        }

        await client.DeletePlaylistItemAsync(Account, newItemId, ct);
        var writesAfterRemoval = client.WriteCount;
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        await AssertOriginalAsync();
        client.SetVideoIdAt(1, "b");
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        await AssertOriginalAsync();

        async Task<PlaylistSyncItem> SyncAsync()
        {
            await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
            var savedLink = await AssertPreservedAsync(writesBeforeSync, ["item-0", "item-1", newItemId]);
            var entries = await ReadOpaqueEntryIdsAsync(db);
            Assert.Equal(originalEntries, entries.Take(originalEntries.Count));
            Assert.Equal(allowDuplicates ? [tracks["a"], tracks["b"], tracks["b"]] : [tracks["a"], tracks["b"]],
                await ReadOpaqueMembershipAsync(db));
            var copy = Assert.Single((await PlaylistReceiptStore.ReadAsync(db, savedLink, default))!.Items,
                item => item.RemoteItemId == newItemId);
            Assert.Equal(exportedEntry.TrackId, copy.TrackId);
            Assert.Equal(allowDuplicates ? entries[2] : (Guid?)null, copy.DestinationBinding?.EntryId);
            if (allowDuplicates)
                Assert.DoesNotContain(entries[2], PlaylistMatchingProgress.Read(savedLink.MatchingProgressJson).Keys);
            return copy;
        }

        async Task AssertOriginalAsync()
        {
            var savedLink = await AssertPreservedAsync(writesAfterRemoval, ["item-0", "item-1"]);
            Assert.DoesNotContain((await PlaylistReceiptStore.ReadAsync(db, savedLink, default))!.Items, item => item.RemoteItemId == newItemId);
            Assert.Equal(originalEntries, await ReadOpaqueEntryIdsAsync(db));
        }

        async Task SyncAfterLocalRemovalAsync(int writeCount, string[] itemIds)
        {
            await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
            var savedLink = await AssertPreservedAsync(writeCount, itemIds);
            Assert.Equal(itemIds, (await PlaylistReceiptStore.ReadAsync(db, savedLink, default))!.Items.Select(item => item.RemoteItemId));
            Assert.Equal([originalEntries[0]], await ReadOpaqueEntryIdsAsync(db));
        }

        async Task<ServicePlaylistMapping> AssertPreservedAsync(int writeCount, string[] itemIds)
        {
            var savedLink = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(ct);
            Assert.True(savedLink.LastSyncStatus == "success", savedLink.LastError ?? savedLink.LastSyncStatus);
            Assert.Null(savedLink.PendingWriteJson);
            var savedReceipts = (await PlaylistReceiptStore.ReadAsync(db, savedLink, default))!.Items;
            if (itemIds.Contains(receipt.RemoteItemId))
                Assert.Equal(receipt, Assert.Single(savedReceipts, item => item.RemoteItemId == receipt.RemoteItemId));
            else
                Assert.DoesNotContain(savedReceipts, item => item.RemoteItemId == receipt.RemoteItemId);
            Assert.Equal(exportIds, await ReadOpaqueExportIdsAsync(db));
            Assert.Equal(writeCount, client.WriteCount);
            Assert.Equal(itemIds, client.ItemIds);
            Assert.Empty(provider.ResolvedEntryIds);
            Assert.Empty(await db.TrackObservations.Where(item => item.SourceType == "youtube").ToListAsync(ct));
            Assert.Empty(await db.ProviderCatalogItems.Where(item => item.SourceType == "youtube").ToListAsync(ct));
            return savedLink;
        }
    }

    [Fact]
    public async Task Coordinator_KeepsExactOpaqueDuplicateAfterUnchangedSpotifyMerge()
    {
        await using var db = CreateOpaqueMembershipDb();
        var (tracks, client, youtube, _, youtubeLink) = await SeedVerifiedOpaqueDuplicatesAsync(db);
        youtube.ReadBindingDb = db;
        var entries = await db.PlaylistEntries.OrderBy(entry => entry.Position).ToListAsync();
        Assert.All(entries, entry => Assert.Null(entry.TrackObservationId));
        var survivor = (await PlaylistReceiptStore.ReadAsync(db, youtubeLink, default))!.Items[3].DestinationBinding;
        var spotifyAccount = new ConnectedServiceAccount
        {
            Id = 12, UserId = Account.UserId, Service = "spotify", ExternalAccountId = "spotify-user",
            ConnectionState = "connected"
        };
        var spotifyLink = new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), UserId = Account.UserId, PlaylistId = youtubeLink.PlaylistId,
            ConnectedServiceAccountId = spotifyAccount.Id, ExternalAccountId = spotifyAccount.ExternalAccountId,
            Service = "spotify", ServicePlaylistId = "spotify-copy", State = "active", SyncMode = "import_only",
            BaselineName = "Owned"
        };
        // The linked copy already acknowledges these exports, including both instances of the same Spotify track ID.
        string[] spotifyIds = ["spotify-a", "spotify-b", "spotify-c", "spotify-b"];
        var spotifyReceipts = entries.Select((entry, index) => new PlaylistSyncItem(entry.TrackId, null, spotifyIds[index],
            "spotify", PlaylistDestinationBinding.From(spotifyLink, entry))).ToList();
        spotifyLink.BaselineJson = new PlaylistSyncBaseline(spotifyReceipts, "spotify-revision").Serialize();
        db.AddRange(spotifyAccount, spotifyLink);
        await db.SaveChangesAsync();
        var spotifySnapshot = new PlaylistRemoteSnapshot(spotifyLink.ServicePlaylistId, "Owned",
            spotifyIds.Select((id, index) => new PlaylistRemoteTrack(id, null, null, id, index)).ToArray(), "spotify-revision");
        var spotify = new SpotifyOpaqueMembershipProvider(db, spotifySnapshot);
        var coordinator = new PlaylistSyncCoordinator(db, [youtube, spotify], [new YouTubePlaylistWriter(client)],
            TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance);
        var ct = CancellationToken.None;
        client.SetVideoIdAt(3, null);
        await client.DeletePlaylistItemAsync(Account, "item-1", ct);
        var writesBeforeSync = client.WriteCount;
        var insertsBeforeSync = client.InsertCount;

        await coordinator.RunAsync(Account.UserId, youtubeLink.PlaylistId, null, ct);

        Assert.Equal("success", spotifyLink.LastSyncStatus);
        Assert.Equal("success", youtubeLink.LastSyncStatus);
        Assert.Equal(spotifyReceipts, (await PlaylistReceiptStore.ReadAsync(db, spotifyLink, default))!.Items);
        var baseline = (await PlaylistReceiptStore.ReadAsync(db, youtubeLink, default))!.Items;
        var actualTracks = await ReadOpaqueMembershipAsync(db);
        var actualEntries = await ReadOpaqueEntryIdsAsync(db);
        var entryNames = entries.Zip(new[] { "A", "B1", "C", "B2" }).ToDictionary(pair => pair.First.Id, pair => pair.Second);
        Assert.Multiple(
            () => Assert.Equal([tracks["a"], tracks["c"], tracks["b"]], actualTracks),
            () => Assert.Equal(["A", "C", "B2"], actualEntries.Select(id => entryNames.GetValueOrDefault(id, "new row"))),
            () => Assert.Equal(["item-0", "item-2", "item-3"], baseline.Select(item => item.RemoteItemId)),
            () => Assert.Equal(survivor, baseline.Single(item => item.RemoteItemId == "item-3").DestinationBinding),
            () => Assert.Equal(writesBeforeSync, client.WriteCount),
            () => Assert.Empty(client.InsertedVideoIds.Skip(insertsBeforeSync)));
    }

    [Theory]
    [InlineData("stable", true)]
    [InlineData("stable", false)]
    [InlineData("legacy", true)]
    [InlineData("missing", true)]
    [InlineData("duplicate", true)]
    [InlineData("synthetic", true)]
    public async Task Coordinator_DeletesMissingReadableItemBesideOpaqueSlotOnlyWithStableIds(
        string identity, bool opaqueAtImport)
    {
        await using var db = CreateOpaqueMembershipDb();
        var (tracks, client, provider, coordinator) = await SeedOpaqueMembershipAsync(db,
            opaqueAtImport ? ["a", "c", "b"] : ["a", "b"]);
        var ct = CancellationToken.None;
        if (opaqueAtImport) client.SetVideoIdAt(1, null);
        provider.ChangeReadItem = item => !item.IsAvailable ? item with
        {
            RemoteItemId = identity switch
            {
                "missing" => null,
                "duplicate" => "item-0",
                "synthetic" => YouTubeService.MissingPlaylistItemIdPrefix + "1",
                _ => item.RemoteItemId
            }
        } : item;
        var playlistId = await coordinator.ImportAsync(Account, "youtube", "owned", ct);
        var link = await db.ServicePlaylistMappings.SingleAsync();
        Assert.Equal([tracks["a"], tracks["b"]], await ReadOpaqueMembershipAsync(db));
        if (identity == "legacy")
        {
            var baseline = (await PlaylistReceiptStore.ReadAsync(db, link, default))!;
            link.BaselineJson = (baseline with
            {
                Items = baseline.Items.Select(item => item with { RemoteItemId = null }).ToList()
            }).Serialize();
            await db.SaveChangesAsync(ct);
        }

        await client.DeletePlaylistItemAsync(Account, opaqueAtImport ? "item-2" : "item-1", ct);
        if (!opaqueAtImport)
        {
            await client.InsertPlaylistItemAsync(Account, "owned", "c", 1, ct);
            client.SetVideoIdAt(1, null);
        }
        var writesBeforeSync = client.WriteCount;
        for (var run = 0; run < 2; run++)
        {
            await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
            Assert.Equal("success", link.LastSyncStatus);
            Guid[] expected = identity == "stable" ? [tracks["a"]] : [tracks["a"], tracks["b"]];
            Assert.Equal(expected, await ReadOpaqueMembershipAsync(db));
            Assert.Equal(writesBeforeSync, client.WriteCount);
            Assert.DoesNotContain("b", await ReadOpaqueExportIdsAsync(db));
        }
    }

    [Fact]
    public async Task Coordinator_TracksOpaqueCopiesAcrossImportAndWriteVerification()
    {
        await using var db = CreateOpaqueMembershipDb();
        var (tracks, client, _, coordinator) = await SeedOpaqueMembershipAsync(db, "a", "b", "c", "b");
        var ct = CancellationToken.None;
        var playlistId = await coordinator.ImportAsync(Account, "youtube", "owned", ct);
        var playlist = await db.Playlists.SingleAsync();
        playlist.AllowDuplicateTracks = true;
        var link = await db.ServicePlaylistMappings.SingleAsync();
        // The import protects the extra provider occurrence until the next
        // sync reads the new duplicate setting.
        Assert.Equal(("partial", PlaylistSyncIssue.RepeatedItems), (link.LastSyncStatus, link.LastSyncIssueCode));
        Assert.Equal(["item-0", "item-1", "item-2", "item-3"],
            (await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items.Select(item => item.RemoteItemId));

        // The import initially deduplicates the local playlist. Enable and restore the second copy.
        db.PlaylistEntries.Add(new PlaylistEntry { Id = Guid.NewGuid(), OwnerUserId = Account.UserId,
            PlaylistId = playlistId, TrackId = tracks["b"], Position = 3 });
        db.PlaylistEntries.Add(new PlaylistEntry { Id = Guid.NewGuid(), OwnerUserId = Account.UserId,
            PlaylistId = playlistId, TrackId = tracks["d"], Position = 4 });
        await db.SaveChangesAsync();
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        await AssertBaselineAsync("item-0", "item-1", "item-2", "item-3", "item-4");
        var exportIds = await ReadOpaqueExportIdsAsync(db);

        client.SetVideoIdAt(1, null);
        client.SetVideoIdAt(3, null);
        client.SetVideoIdAt(4, null);
        await client.DeletePlaylistItemAsync(Account, "item-2", ct);
        var writesBeforeSync = client.WriteCount;
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        await AssertBaselineAsync("item-0", "item-1", "item-3", "item-4");
        Assert.Equal([tracks["a"], tracks["b"], tracks["b"], tracks["d"]], await ReadOpaqueMembershipAsync(db));
        Assert.Equal(writesBeforeSync, client.WriteCount);
        Assert.Equal(exportIds, await ReadOpaqueExportIdsAsync(db));

        client.SetVideoIdAt(1, "b");
        client.SetVideoIdAt(2, "b");
        client.SetVideoIdAt(3, "d");
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        await AssertBaselineAsync("item-0", "item-1", "item-3", "item-4");
        Assert.Equal([tracks["a"], tracks["b"], tracks["b"], tracks["d"]], await ReadOpaqueMembershipAsync(db));
        Assert.Equal(writesBeforeSync, client.WriteCount);

        client.SetVideoIdAt(1, null);
        await client.DeletePlaylistItemAsync(Account, "item-3", ct);
        writesBeforeSync = client.WriteCount;
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        await AssertBaselineAsync("item-0", "item-1", "item-4");
        Assert.Equal([tracks["a"], tracks["b"], tracks["d"]], await ReadOpaqueMembershipAsync(db));
        Assert.Equal(writesBeforeSync, client.WriteCount);

        async Task AssertBaselineAsync(params string[] ids)
        {
            Assert.Equal("success", link.LastSyncStatus);
            Assert.Equal(ids, (await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items.Select(item => item.RemoteItemId));
        }
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    public async Task Coordinator_DefersMissingMembershipWhenOpaqueItemIdIsUncertain(string uncertainty)
    {
        await using var db = CreateOpaqueMembershipDb();
        var (tracks, client, provider, coordinator) = await SeedOpaqueMembershipAsync(db, "a", "b", "c");
        var ct = CancellationToken.None;
        var playlistId = await coordinator.ImportAsync(Account, "youtube", "owned", ct);
        var link = await db.ServicePlaylistMappings.SingleAsync();
        if (uncertainty == "legacy")
        {
            var baseline = (await PlaylistReceiptStore.ReadAsync(db, link, default))!;
            link.BaselineJson = (baseline with { Items = baseline.Items.Select(item => item with { RemoteItemId = null }).ToList() })
                .Serialize();
            await db.SaveChangesAsync();
        }
        else if (uncertainty == "missing")
            provider.ChangeReadItem = item => item.IsAvailable ? item : item with { RemoteItemId = null };
        else
            provider.ChangeReadItem = item => item with { RemoteItemId = "item-1" };

        client.SetVideoIdAt(1, null);
        await client.DeletePlaylistItemAsync(Account, "item-2", ct);
        var writesBeforeSync = client.WriteCount;
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        Assert.Equal("success", link.LastSyncStatus);
        Assert.Equal([tracks["a"], tracks["b"], tracks["c"]], await ReadOpaqueMembershipAsync(db));
        Assert.Equal(writesBeforeSync, client.WriteCount);
        Assert.Equal(["a"], await ReadOpaqueExportIdsAsync(db));
    }

    private static ApplicationDbContext CreateOpaqueMembershipDb()
        => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<(Dictionary<string, Guid> Tracks, FakeClient Client, CoordinatorProvider Provider,
        PlaylistSyncCoordinator Coordinator, ServicePlaylistMapping Link)> SeedVerifiedOpaqueDuplicatesAsync(ApplicationDbContext db)
    {
        var (tracks, client, provider, coordinator) = await SeedOpaqueMembershipAsync(db, "a", "b", "c", "b");
        var ct = CancellationToken.None;
        var playlistId = await coordinator.ImportAsync(Account, "youtube", "owned", ct);
        var playlist = await db.Playlists.SingleAsync(ct);
        playlist.AllowDuplicateTracks = true;
        db.PlaylistEntries.Add(new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = Account.UserId, PlaylistId = playlistId,
            TrackId = tracks["b"], Position = 3
        });
        await db.SaveChangesAsync(ct);
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        var link = await db.ServicePlaylistMappings.SingleAsync(ct);
        var entries = await ReadOpaqueEntryIdsAsync(db);
        var receipts = (await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items;
        Assert.Equal("success", link.LastSyncStatus);
        Assert.Equal(["item-0", "item-1", "item-2", "item-3"], receipts.Select(item => item.RemoteItemId));
        Assert.Equal(entries[1], receipts[1].DestinationBinding!.EntryId);
        Assert.Equal(entries[3], receipts[3].DestinationBinding!.EntryId);
        Assert.NotEqual(receipts[1].DestinationBinding, receipts[3].DestinationBinding);
        return (tracks, client, provider, coordinator, link);
    }

    private sealed class SpotifyOpaqueMembershipProvider(ApplicationDbContext db, PlaylistRemoteSnapshot snapshot)
        : IPlaylistSyncProvider
    {
        public string PlatformId => "spotify";

        public async Task<PlaylistRemoteSnapshot> ReadAsync(
            PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
            => snapshot with
            {
                Tracks = await PlaylistDestinationReadBindings.BindReadAsync(db, account, PlatformId, playlistId,
                    snapshot.Tracks, cancellationToken)
            };

        public Task<string?> ResolveAsync(PlatformAccountContext account, PlaylistEntry entry, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(
            PlatformAccountContext account, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task RenameAsync(PlatformAccountContext account, string playlistId, string name, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task DeleteAsync(PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private static async Task<(Dictionary<string, Guid> Tracks, FakeClient Client, CoordinatorProvider Provider,
        PlaylistSyncCoordinator Coordinator)> SeedOpaqueMembershipAsync(ApplicationDbContext db, params string[] videoIds)
    {
        var tracks = new[] { "a", "b", "c", "d" }.ToDictionary(id => id, _ => Guid.NewGuid(), StringComparer.Ordinal);
        db.Tracks.AddRange(tracks.Values.Select(id => new Track { Id = id }));
        db.ConnectedServiceAccounts.Add(new ConnectedServiceAccount
        {
            Id = Account.ConnectedServiceAccountId, UserId = Account.UserId, Service = "youtube",
            ExternalAccountId = Account.ExpectedExternalAccountId!, ConnectionState = "connected"
        });
        await db.SaveChangesAsync();
        var client = new FakeClient(videoIds);
        var provider = new CoordinatorProvider(client, tracks, unavailableHasTrack: false);
        var coordinator = new PlaylistSyncCoordinator(db, [provider], [new YouTubePlaylistWriter(client)],
            TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance);
        return (tracks, client, provider, coordinator);
    }

    private static Task<List<Guid>> ReadOpaqueMembershipAsync(ApplicationDbContext db)
        => db.PlaylistEntries.OrderBy(item => item.Position).Select(item => item.TrackId!.Value).ToListAsync();

    private static Task<List<Guid>> ReadOpaqueEntryIdsAsync(ApplicationDbContext db)
        => db.PlaylistEntries.OrderBy(item => item.Position).Select(item => item.Id).ToListAsync();

    private static Task<List<string>> ReadOpaqueExportIdsAsync(ApplicationDbContext db)
        => db.PlaylistExportAttempts.OrderBy(item => item.ExternalTrackId).Select(item => item.ExternalTrackId).ToListAsync();
}
