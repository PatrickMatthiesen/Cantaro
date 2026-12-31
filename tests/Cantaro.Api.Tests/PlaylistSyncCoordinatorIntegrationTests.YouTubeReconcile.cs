using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistSyncCoordinatorIntegrationTests
{
    [Fact]
    public async Task YouTubeFullReconcile_LostInsertReplyDoesNotResendAgainstStaleReads()
    {
        await using var scenario = await CreateYouTubeReconcileScenarioAsync(useCantaroOrder: true);
        var client = new ReconcileYouTubeClient { LoseNextInsertReply = true, StaleReads = true };
        var coordinator = CreateYouTubeReconcileCoordinator(scenario, client);
        var originalEntries = await ConfirmationEntriesAsync(scenario);
        var playlistId = scenario.Playlist.Id;
        var userId = scenario.Playlist.UserId;

        await coordinator.RunAsync(userId, playlistId, "youtube", default);

        Assert.Equal(1, client.PreflightCount);
        Assert.Equal([("X", 1L)], client.Inserts);
        Assert.Equal(["A", "X", "C"], client.AppliedItems.Select(item => item.VideoId));
        Assert.Equal(["A", "C"], client.VisibleItems.Select(item => item.VideoId));
        var firstLink = await ReadOnlyYouTubeLinkAsync(scenario);
        var intent = Assert.IsType<PlaylistTrackWrite>(PlaylistSyncBaseline.Parse(firstLink.PendingWriteJson)?.TrackWrite);
        Assert.Equal(["A", "C"], intent.Before);
        Assert.Equal(["A", "X", "C"], intent.Target);
        Assert.False(intent.Completed);
        Assert.Equal(originalEntries, await ConfirmationEntriesAsync(scenario));

        scenario.Db.ChangeTracker.Clear();
        var readsBeforeRetry = scenario.Provider("youtube").ReadCount;
        await coordinator.RunAsync(userId, playlistId, "youtube", default);

        Assert.True(scenario.Provider("youtube").ReadCount > readsBeforeRetry);
        Assert.Equal([("X", 1L)], client.Inserts);
        Assert.Equal(0, client.OtherWriteCount);
        var staleLink = await ReadOnlyYouTubeLinkAsync(scenario);
        var retained = Assert.IsType<PlaylistTrackWrite>(PlaylistSyncBaseline.Parse(staleLink.PendingWriteJson)?.TrackWrite);
        Assert.Equal(intent.Before, retained.Before);
        Assert.Equal(intent.Target, retained.Target);
        Assert.False(retained.Completed);
        Assert.Equal(originalEntries, await ConfirmationEntriesAsync(scenario));

        client.StaleReads = false;
        scenario.Db.ChangeTracker.Clear();
        await coordinator.RunAsync(userId, playlistId, "youtube", default);

        var confirmed = await ReadOnlyYouTubeLinkAsync(scenario);
        Assert.Equal("success", confirmed.LastSyncStatus);
        Assert.Null(confirmed.PendingWriteJson);
        var receipt = await PlaylistReceiptStore.ReadAsync(scenario.Db, confirmed, default);
        Assert.NotNull(receipt);
        Assert.Equal([("A", "item-A"), ("X", "inserted-1"), ("C", "item-C")],
            receipt.Items.Select(item => (item.ExternalId, item.RemoteItemId)));
        Assert.Equal(originalEntries, await ConfirmationEntriesAsync(scenario));

        scenario.Db.ChangeTracker.Clear();
        await coordinator.RunAsync(userId, playlistId, "youtube", default);
        Assert.Null((await ReadOnlyYouTubeLinkAsync(scenario)).PendingWriteJson);
        Assert.Equal([("X", 1L)], client.Inserts);
        Assert.Equal(0, client.OtherWriteCount);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task YouTubeFullReconcile_ResumesTwoMiddleInsertsWithoutReplay(bool lostFirstReply, bool useCantaroOrder)
    {
        await using var scenario = await CreateYouTubeReconcileScenarioAsync(useCantaroOrder);
        var start = useCantaroOrder ? 1L : 2L;
        var db = scenario.Db;
        var last = await db.PlaylistEntries.SingleAsync(row => row.Position == 2);
        last.Position = 3;
        db.PlaylistEntries.Add(new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = scenario.Playlist.UserId, PlaylistId = scenario.Playlist.Id,
            TrackId = scenario.AddTrack("Y"), Position = 2
        });
        if (!lostFirstReply) scenario.AddTrack("phone-video");
        await scenario.SaveAsync();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var client = new ReconcileYouTubeClient { LoseNextInsertReply = lostFirstReply };
        var coordinator = CreateYouTubeReconcileCoordinator(scenario, client, clock);
        var entries = await ConfirmationEntriesAsync(scenario);
        var source = scenario.Provider("youtube");
        source.AfterRead = _ =>
        {
            if (client.Inserts.Count != 2 || lostFirstReply) return;
            // Both inserts succeeded, but only the first is visible.
            source.Items.Remove("Y");
        };

        await coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);
        if (lostFirstReply) Assert.Equal([("X", start)], client.Inserts);
        else
        {
            var pending = await ReadOnlyYouTubeLinkAsync(scenario);
            Assert.Equal(("pending", "verifying_changes"), (pending.LastSyncStatus, pending.LastSyncIssueCode));
            Assert.Equal(clock.GetUtcNow().AddSeconds(1), pending.NextAttemptAt);
            client.AddPhoneItem("phone-item", "phone-video");
            clock.Advance(TimeSpan.FromSeconds(1));
            db.ChangeTracker.Clear();
            coordinator = CreateYouTubeReconcileCoordinator(scenario, client, clock);
            await coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);
            pending = await ReadOnlyYouTubeLinkAsync(scenario);
            Assert.Equal(("pending", "verifying_changes"), (pending.LastSyncStatus, pending.LastSyncIssueCode));
            Assert.NotNull(pending.PendingWriteJson);
            Assert.Equal([("X", start), ("Y", start + 1)], client.Inserts);
            Assert.Equal(entries, await ConfirmationEntriesAsync(scenario));
            source.AfterRead = null;
            clock.SetUtcNow(Assert.IsType<DateTimeOffset>(pending.NextAttemptAt));
        }
        db.ChangeTracker.Clear();
        await coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);

        var confirmed = await ReadOnlyYouTubeLinkAsync(scenario);
        Assert.True(confirmed.LastSyncStatus == "success", confirmed.LastError);
        Assert.Null(confirmed.PendingWriteJson);
        Assert.Equal([("X", start), ("Y", start + 1)], client.Inserts);
        string[] remote = useCantaroOrder ? ["A", "X", "Y", "C"] : ["A", "C", "X", "Y"];
        Assert.Equal(lostFirstReply ? remote : [.. remote, "phone-video"], client.AppliedItems.Select(item => item.VideoId));
        string[] local = lostFirstReply ? ["A", "X", "Y", "C"] : useCantaroOrder
            ? ["A", "X", "Y", "C", "phone-video"] : ["A", "X", "Y", "phone-video", "C"];
        Assert.Equal(local, await scenario.CanonicalIdsAsync());
        var saved = await ConfirmationEntriesAsync(scenario);
        Assert.Equal(entries.Select(entry => entry.Id), saved.Where(row => entries.Any(e => e.Id == row.Id)).Select(row => row.Id));
        Assert.Equal(0, client.OtherWriteCount);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task YouTubeFullReconcile_LostEditReplyResumesWithOnlyTheRemainingInsert(bool insertFirst, bool remove)
    {
        string[] before = ["A", "B", "C", "D", "E"];
        string[] target = insertFirst ? ["A", "X", "C", "D", "B", "E", "Y"]
            : remove ? ["A", "X", "C", "D", "E"] : ["A", "C", "D", "B", "X", "E"];
        await using var scenario = await Scenario.CreateAsync([]);
        foreach (var video in new[] { "D", "E", "X", "Y" }) scenario.AddTrack(video);
        scenario.Link("youtube", before);
        scenario.Db.PlaylistEntries.AddRange(target.Select((video, position) => new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = scenario.Playlist.UserId, PlaylistId = scenario.Playlist.Id,
            TrackId = scenario.TrackId(video), Position = position
        }));
        await scenario.SaveAsync();
        var client = new ReconcileYouTubeClient(before) { LoseNextEditReply = true };
        var entries = await ConfirmationEntriesAsync(scenario);
        var playlistId = scenario.Playlist.Id;
        var userId = scenario.Playlist.UserId;

        await CreateYouTubeReconcileCoordinator(scenario, client).RunAsync(userId, playlistId, "youtube", default);

        if (insertFirst) Assert.Equal([("X", 2L)], client.Inserts);
        else Assert.Empty(client.Inserts);
        if (remove) Assert.Equal(["item-B"], client.Deletes);
        else Assert.Equal([("item-B", insertFirst ? 4L : 3L)], client.Moves);
        Assert.Equal(target.Where(id => id != (insertFirst ? "Y" : "X")), client.AppliedItems.Select(item => item.VideoId));
        Assert.NotNull((await ReadOnlyYouTubeLinkAsync(scenario)).PendingWriteJson);

        scenario.Db.ChangeTracker.Clear();
        await CreateYouTubeReconcileCoordinator(scenario, client).RunAsync(userId, playlistId, "youtube", default);

        if (insertFirst) Assert.Equal([("X", 2L), ("Y", 6L)], client.Inserts);
        else Assert.Equal([("X", remove ? 4L : 5L)], client.Inserts);
        Assert.Equal(1, client.OtherWriteCount);
        var confirmed = await ReadOnlyYouTubeLinkAsync(scenario);
        Assert.True(confirmed.LastSyncStatus == "success", confirmed.LastError);
        Assert.Null(confirmed.PendingWriteJson);
        var receipt = await PlaylistReceiptStore.ReadAsync(scenario.Db, confirmed, default);
        Assert.NotNull(receipt);
        var remote = insertFirst ? target : target.Where(id => id != "X").Append("X").ToArray();
        Assert.Equal(remote, receipt.Items.Select(item => item.ExternalId));
        Assert.Equal(remote.Select(video => video switch { "X" => "inserted-1", "Y" => "inserted-2", _ => $"item-{video}" }),
            receipt.Items.Select(item => item.RemoteItemId));
        Assert.Equal(entries, await ConfirmationEntriesAsync(scenario));
    }

    [Theory]
    [InlineData(true, false, "phone-video")]
    [InlineData(false, false, "phone-video")]
    [InlineData(false, true, "phone-video")]
    [InlineData(true, false, "C")]
    [InlineData(false, false, "X")]
    [InlineData(true, false, "X")]
    public async Task YouTubeFullReconcile_IndependentPhoneAdditionMergesOnRetry(
        bool interrupted, bool lostReply, string video)
    {
        await using var scenario = await CreateYouTubeReconcileScenarioAsync();
        var repeat = video != "phone-video";
        scenario.Playlist.AllowDuplicateTracks = repeat;
        var phoneTrack = repeat ? scenario.TrackId(video) : scenario.AddTrack(video);
        await scenario.SaveAsync();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var client = new ReconcileYouTubeClient { LoseNextInsertReply = lostReply };
        var coordinator = CreateYouTubeReconcileCoordinator(scenario, client, clock);
        var entries = await ConfirmationEntriesAsync(scenario);
        var source = scenario.Provider("youtube");
        source.AfterRead = _ =>
        {
            if (lostReply || client.Inserts.Count == 0) return;
            source.AfterRead = null;
            client.AddPhoneItem("phone-item", video);
            if (interrupted) throw IncompleteConfirmationPlaylist();
            source.Items.Add(video);
            source.Revision = "revision-4";
        };
        var playlistId = scenario.Playlist.Id;
        var userId = scenario.Playlist.UserId;

        await coordinator.RunAsync(userId, playlistId, "youtube", default);

        if (lostReply) client.AddPhoneItem("phone-item", video);
        Assert.Equal([("X", 2L)], client.Inserts);
        Assert.Equal(["item-A", "item-C", "inserted-1", "phone-item"], client.AppliedItems.Select(item => item.Id));
        var pending = await ReadOnlyYouTubeLinkAsync(scenario);
        if (interrupted || lostReply) Assert.NotNull(pending.PendingWriteJson);
        else Assert.Null(pending.PendingWriteJson);
        if (!lostReply)
        {
            Assert.Equal("pending", pending.LastSyncStatus);
            Assert.Null(pending.LastError);
        }
        Assert.Equal(entries, await ConfirmationEntriesAsync(scenario));
        if (pending.NextAttemptAt is { } retryAt) clock.SetUtcNow(retryAt);

        scenario.Db.ChangeTracker.Clear();
        coordinator = CreateYouTubeReconcileCoordinator(scenario, client, clock);
        await coordinator.RunAsync(userId, playlistId, "youtube", default);

        var confirmed = await ReadOnlyYouTubeLinkAsync(scenario);
        Assert.True(confirmed.LastSyncStatus == "success", confirmed.LastError);
        Assert.Null(confirmed.PendingWriteJson);
        Assert.Equal(["A", "X", video, "C"], await scenario.CanonicalIdsAsync());
        var merged = await ConfirmationEntriesAsync(scenario);
        Assert.Equal(entries.Take(2), merged.Take(2));
        // A second copy keeps the original C as the first occurrence.
        Assert.Equal(entries[2].Id, merged[video == "C" ? 2 : 3].Id);
        Assert.Equal(phoneTrack, merged[video == "C" ? 3 : 2].Track);
        var receipt = await PlaylistReceiptStore.ReadAsync(scenario.Db, confirmed, default);
        Assert.NotNull(receipt);
        Assert.Equal(["item-A", "item-C", "inserted-1", "phone-item"], receipt.Items.Select(item => item.RemoteItemId));

        scenario.Db.ChangeTracker.Clear();
        await coordinator.RunAsync(userId, playlistId, "youtube", default);

        Assert.Equal(merged, await ConfirmationEntriesAsync(scenario));
        Assert.Equal([("X", 2L)], client.Inserts);
        Assert.Equal(0, client.OtherWriteCount);
        Assert.Null((await ReadOnlyYouTubeLinkAsync(scenario)).PendingWriteJson);

        if (video != "C") return;
        // A subsequent ordinary addition must not require manual sorting
        // just because two occurrences of C survived the previous sync.
        scenario.Db.PlaylistEntries.Add(new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = userId, PlaylistId = playlistId,
            TrackId = scenario.AddTrack("Y"), Position = merged.Count
        });
        (await scenario.Db.Playlists.SingleAsync()).SyncRevision++;
        await scenario.SaveAsync();
        scenario.Db.ChangeTracker.Clear();
        await coordinator.RunAsync(userId, playlistId, "youtube", default);
        Assert.Equal([("X", 2L), ("Y", 4L)], client.Inserts);
        Assert.Null(client.RequestedPosition);
        Assert.Equal(0, client.OtherWriteCount);
        Assert.Equal("success", (await ReadOnlyYouTubeLinkAsync(scenario)).LastSyncStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task YouTubeFullReconcile_RemovedVideoReaddedAtSamePositionIsAnIndependentAddition(bool staleFirst)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var scenario = await Scenario.CreateAsync(["A"], clock);
        scenario.Link("youtube", ["A", "C"]);
        await scenario.SaveAsync();
        var client = new ReconcileYouTubeClient { StaleReads = staleFirst };
        var coordinator = CreateYouTubeReconcileCoordinator(scenario, client, clock);
        var source = scenario.Provider("youtube");
        source.AfterRead = _ =>
        {
            if (client.Deletes.Count == 0) return;
            source.AfterRead = null;
            client.AddPhoneItem("phone-item", "C");
            if (!staleFirst) source.Items.Add("C");
        };
        var original = Assert.Single(await ConfirmationEntriesAsync(scenario));
        var playlistId = scenario.Playlist.Id;
        var userId = scenario.Playlist.UserId;

        await coordinator.RunAsync(userId, playlistId, "youtube", default);

        Assert.Equal(["item-C"], client.Deletes);
        var pending = await ReadOnlyYouTubeLinkAsync(scenario);
        Assert.NotNull(PlaylistSyncBaseline.Parse(pending.PendingWriteJson)?.TrackWrite?.YouTubeStep);
        Assert.Equal("pending", pending.LastSyncStatus);
        if (staleFirst)
        {
            Assert.Equal("verifying_changes", pending.LastSyncIssueCode);
            Assert.Equal(clock.GetUtcNow().AddSeconds(1), pending.NextAttemptAt);
            client.StaleReads = false;
        }
        else Assert.Null(pending.LastSyncIssueCode);
        if (pending.NextAttemptAt is { } retryAt) clock.SetUtcNow(retryAt);

        scenario.Db.ChangeTracker.Clear();
        coordinator = CreateYouTubeReconcileCoordinator(scenario, client, clock);
        await coordinator.RunAsync(userId, playlistId, "youtube", default);

        var confirmed = await ReadOnlyYouTubeLinkAsync(scenario);
        Assert.True(confirmed.LastSyncStatus == "success", confirmed.LastSyncIssueCode ?? confirmed.LastError);
        Assert.Null(confirmed.PendingWriteJson);
        Assert.Equal(["A", "C"], await scenario.CanonicalIdsAsync());
        var merged = await ConfirmationEntriesAsync(scenario);
        Assert.Equal(original, merged[0]);
        var receipt = await PlaylistReceiptStore.ReadAsync(scenario.Db, confirmed, default);
        Assert.NotNull(receipt);
        Assert.Equal(["item-A", "phone-item"], receipt.Items.Select(item => item.RemoteItemId));

        scenario.Db.ChangeTracker.Clear();
        await coordinator.RunAsync(userId, playlistId, "youtube", default);
        Assert.Equal(merged, await ConfirmationEntriesAsync(scenario));
        Assert.Empty(client.Inserts);
        Assert.Equal(1, client.OtherWriteCount);
    }

    [Fact]
    public async Task YouTubeFullReconcile_ProviderRejectionCanRetryAfterTheCooldown()
    {
        await using var scenario = await CreateYouTubeReconcileScenarioAsync();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var client = new ReconcileYouTubeClient { RejectNextInsert = true };
        var coordinator = CreateYouTubeReconcileCoordinator(scenario, client, clock);
        await coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);
        var waiting = await ReadOnlyYouTubeLinkAsync(scenario);
        Assert.Equal("rate_limited", waiting.LastSyncStatus);
        Assert.Equal(["A", "C"], client.AppliedItems.Select(item => item.VideoId));
        Assert.NotNull(waiting.NextAttemptAt);
        clock.SetUtcNow(waiting.NextAttemptAt.Value);
        scenario.Db.ChangeTracker.Clear();

        await coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);
        var confirmed = await ReadOnlyYouTubeLinkAsync(scenario);
        Assert.True(confirmed.LastSyncStatus == "success", confirmed.LastError);
        Assert.Null(confirmed.PendingWriteJson);
        Assert.Equal([("X", 2L)], client.Inserts);
    }

    [Fact]
    public async Task YouTubeFullReconcile_LocalRevisionChangeDuringPreflightPreventsWrites()
    {
        await using var scenario = await CreateYouTubeReconcileScenarioAsync();
        var playlistId = scenario.Playlist.Id;
        var insertedTrackId = scenario.TrackId("X");
        var originalRevision = scenario.Playlist.SyncRevision;
        var client = new ReconcileYouTubeClient
        {
            OnPreflight = async ct =>
            {
                var entry = await scenario.Db.PlaylistEntries.SingleAsync(item => item.TrackId == insertedTrackId, ct);
                scenario.Db.PlaylistEntries.Remove(entry);
                scenario.Playlist.SyncRevision++;
                await scenario.Db.SaveChangesAsync(ct);
            }
        };
        var coordinator = CreateYouTubeReconcileCoordinator(scenario, client);

        await coordinator.RunAsync(scenario.Playlist.UserId, playlistId, "youtube", default);

        Assert.Equal(1, client.PreflightCount);
        Assert.Empty(client.Inserts);
        Assert.Equal(0, client.OtherWriteCount);
        Assert.Equal(["A", "C"], client.AppliedItems.Select(item => item.VideoId));
        Assert.Equal(["A", "C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(originalRevision + 1, (await scenario.Db.Playlists.AsNoTracking().SingleAsync()).SyncRevision);
        Assert.Equal("playlist_changed", (await ReadOnlyYouTubeLinkAsync(scenario)).LastSyncIssueCode);
    }

    private static async Task<Scenario> CreateYouTubeReconcileScenarioAsync(bool useCantaroOrder = false)
    {
        var scenario = await Scenario.CreateAsync(["A", "C"]);
        scenario.Link("youtube", ["A", "C"]);
        if (useCantaroOrder)
        {
            // An explicit choice still exercises exact-position recovery.
            var link = scenario.Mapping("youtube");
            link.BaselineJson = (PlaylistReceiptStore.Header(link)! with { YouTubeRecovery = YouTubeRecoveryMode.AllowReorder }).Serialize();
        }
        var last = await scenario.Db.PlaylistEntries.SingleAsync(entry => entry.Position == 1);
        last.Position = 2;
        scenario.Db.PlaylistEntries.Add(new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = scenario.Playlist.UserId, PlaylistId = scenario.Playlist.Id,
            TrackId = scenario.AddTrack("X"), Position = 1
        });
        await scenario.SaveAsync();
        return scenario;
    }

    private static PlaylistSyncCoordinator CreateYouTubeReconcileCoordinator(Scenario scenario, ReconcileYouTubeClient client,
        TimeProvider? clock = null)
    {
        var source = scenario.Provider("youtube");
        source.BeforeRead = (_, _) =>
        {
            var read = new HashSet<string>();
            source.GetRemoteItemId = video => client.VisibleItems.First(item => item.VideoId == video && read.Add(item.Id)).Id;
            source.Items = client.VisibleItems.Select(item => item.VideoId!).ToList();
            source.Revision = $"revision-{source.Items.Count}";
            return Task.CompletedTask;
        };
        return new PlaylistSyncCoordinator(scenario.Db, [new ReconcileYouTubeSource(scenario.Db, source)],
            [new YouTubePlaylistWriter(client)],
            clock ?? TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance);
    }

    private sealed class ReconcileYouTubeSource(ApplicationDbContext db, FakeProvider provider)
        : IPlaylistSyncProvider, IPlaylistSnapshotSource
    {
        public string PlatformId => provider.PlatformId;

        public async Task<PlaylistCapturedRead> CaptureAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
        {
            var capturedAccount = await PlaylistReadAccount.CaptureAsync(db, account, PlatformId, ct);
            var snapshot = await provider.ReadAsync(account, playlistId, ct);
            var membership = snapshot with { Tracks = snapshot.Tracks.Select(item => item with { TrackId = null }).ToArray() };
            return new(capturedAccount, membership, (_, _) => Task.FromResult(snapshot));
        }

        public Task<string?> ResolveAsync(PlatformAccountContext account, PlaylistEntry entry, CancellationToken ct)
            => provider.ResolveAsync(account, entry, ct);

        public Task<PlaylistRemoteSnapshot> ReadAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(PlatformAccountContext account, CancellationToken ct)
            => throw new NotSupportedException();
        public Task RenameAsync(PlatformAccountContext account, string playlistId, string name, CancellationToken ct)
            => throw new NotSupportedException();
        public Task DeleteAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
            => throw new NotSupportedException();
    }

    private sealed class ReconcileYouTubeClient : IYouTubePlaylistClient, IYouTubePlaylistWriteSession
    {
        private readonly YouTubeWritablePlaylistItem[] _originalItems;
        private readonly List<YouTubeWritablePlaylistItem> _appliedItems;

        public ReconcileYouTubeClient() : this(["A", "C"]) { }

        public ReconcileYouTubeClient(string[] originalVideos)
        {
            _originalItems = originalVideos.Select((video, position) => new YouTubeWritablePlaylistItem($"item-{video}", video, position)).ToArray();
            _appliedItems = [.. _originalItems];
        }

        public IReadOnlyList<YouTubeWritablePlaylistItem> AppliedItems => _appliedItems;
        public IReadOnlyList<YouTubeWritablePlaylistItem> VisibleItems => StaleReads ? _originalItems : AppliedItems;
        public bool StaleReads { get; set; }
        public bool LoseNextInsertReply { get; set; }
        public bool LoseNextEditReply { get; set; }
        public bool RejectNextInsert { get; set; }
        public Func<CancellationToken, Task>? OnPreflight { get; init; }
        public List<(string Video, long Position)> Inserts { get; } = [];
        public List<(string ItemId, long Position)> Moves { get; } = [];
        public List<string> Deletes { get; } = [];
        public long? RequestedPosition { get; private set; }
        public int PreflightCount { get; private set; }
        public int OtherWriteCount => Moves.Count + Deletes.Count;

        public void AddPhoneItem(string itemId, string videoId)
            => _appliedItems.Add(new(itemId, videoId, _appliedItems.Count));

        public async Task<IReadOnlyList<YouTubeWritablePlaylistItem>> GetPlaylistWritePreflightAsync(
            PlatformAccountContext account, string playlistId, PlaylistRemoteSnapshot expected, CancellationToken ct)
        {
            PreflightCount++;
            if (OnPreflight is not null) await OnPreflight(ct);
            return VisibleItems.Select((item, index) => item with { Position = index }).ToArray();
        }

        public Task<IYouTubePlaylistWriteSession> OpenWriteSessionAsync(PlatformAccountContext account, CancellationToken ct)
            => Task.FromResult<IYouTubePlaylistWriteSession>(this);

        public Task<string> InsertPlaylistItemAsync(string playlistId, string videoId, long? position, CancellationToken ct)
        {
            if (RejectNextInsert)
            {
                RejectNextInsert = false;
                throw new PlatformApiException("youtube_rate_limited", "Quota exhausted.", 429, TimeSpan.FromMinutes(1));
            }
            RequestedPosition = position;
            var insertionIndex = (int)(position ?? _appliedItems.Count);
            Inserts.Add((videoId, insertionIndex));
            var insertedId = $"inserted-{Inserts.Count}";
            _appliedItems.Insert(insertionIndex, new(insertedId, videoId, insertionIndex));
            if (LoseNextInsertReply)
            {
                LoseNextInsertReply = false;
                throw new HttpRequestException("YouTube applied the insert and the response was lost.");
            }
            return Task.FromResult(insertedId);
        }

        public Task MovePlaylistItemAsync(string playlistId, YouTubeWritablePlaylistItem item, long position, CancellationToken ct)
        {
            Moves.Add((item.Id, position));
            var oldPosition = _appliedItems.FindIndex(slot => slot.Id == item.Id);
            _appliedItems.RemoveAt(oldPosition);
            _appliedItems.Insert((int)position, item with { Position = position });
            ThrowIfReplyLost();
            return Task.CompletedTask;
        }

        public Task DeletePlaylistItemAsync(string itemId, CancellationToken ct)
        {
            Deletes.Add(itemId);
            _appliedItems.RemoveAt(_appliedItems.FindIndex(item => item.Id == itemId));
            ThrowIfReplyLost();
            return Task.CompletedTask;
        }

        private void ThrowIfReplyLost()
        {
            if (!LoseNextEditReply) return;
            LoseNextEditReply = false;
            throw new HttpRequestException("YouTube applied the edit and the response was lost.");
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task ValidatePlaylistCreationAsync(PlatformAccountContext account, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CreatePrivatePlaylistAsync(PlatformAccountContext account, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task ValidateWritablePlaylistAsync(PlatformAccountContext account, string playlistId, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> InsertPlaylistItemAsync(PlatformAccountContext account, string playlistId, string videoId, long? position,
            CancellationToken ct) => throw new NotSupportedException();
        public Task MovePlaylistItemAsync(PlatformAccountContext account, string playlistId, YouTubeWritablePlaylistItem item, long position,
            CancellationToken ct) => throw new NotSupportedException();
        public Task DeletePlaylistItemAsync(PlatformAccountContext account, string itemId, CancellationToken ct) => throw new NotSupportedException();
    }
}
