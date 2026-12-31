using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class YouTubePlaylistWriterTests
{
    private static readonly PlatformAccountContext Account = new(7, 11, "channel");

    [Fact]
    public async Task ReconcileAsync_PreservesUnavailableItemsAndOrdersReadableItems()
    {
        var client = new FakeClient("b", null, "a", "a", "c");
        var writer = new YouTubePlaylistWriter(client);

        await writer.ReconcileAsync(Account, "owned", ["a", "b", "a"], client.Snapshot(), CancellationToken.None);

        Assert.Equal(new string?[] { "a", "b", null, "a" }.AsEnumerable(), client.VideoIds.AsEnumerable());
        Assert.Equal(1, client.DeleteCount);
        Assert.Equal(0, client.InsertCount);
        Assert.True(client.MoveCount > 0);
        Assert.True(client.ValidateCount > 0);
    }

    [Fact]
    public async Task ReconcileAsync_PreservesKnownUnavailableVideoInsteadOfInsertingIt()
    {
        var client = new FakeClient("private-video", "a");
        client.SetUnavailable("private-video");

        await new YouTubePlaylistWriter(client).ReconcileAsync(
            Account, "owned", ["private-video", "b", "a"], client.Snapshot(), CancellationToken.None);

        Assert.Equal(new string?[] { "private-video", "b", "a" }.AsEnumerable(), client.VideoIds.AsEnumerable());
        Assert.Equal(new[] { "item-0" }.AsEnumerable(), client.ProtectedItemIds.AsEnumerable());
        Assert.Equal(1, client.InsertCount);
        Assert.Equal(0, client.DeleteCount);
        Assert.DoesNotContain("private-video", client.InsertedVideoIds);
        Assert.DoesNotContain("item-0", client.MovedItemIds);
        Assert.DoesNotContain("item-0", client.DeletedItemIds);
    }

    [Fact]
    public async Task ReconcileAsync_CanReorderAndInsertAroundUnavailableItems()
    {
        var client = new FakeClient("a", "private-video", "b");
        client.SetUnavailable("private-video");

        await new YouTubePlaylistWriter(client).ReconcileAsync(
            Account, "owned", ["b", "c", "a"], client.Snapshot(), CancellationToken.None);

        Assert.Equal(new string?[] { "b", "c", "a", "private-video" }.AsEnumerable(), client.VideoIds.AsEnumerable());
        Assert.Equal(new[] { "b", "c", "a" }.AsEnumerable(), client.VideoIds.Where(id => id != "private-video").AsEnumerable());
        Assert.Equal(new[] { "item-1" }.AsEnumerable(), client.ProtectedItemIds.AsEnumerable());
        Assert.DoesNotContain("item-1", client.MovedItemIds);
        Assert.DoesNotContain("item-1", client.DeletedItemIds);
        Assert.Equal(1, client.MoveCount);
        Assert.Equal(1, client.InsertCount);
    }

    [Fact]
    public async Task ReconcileAsync_ReusesReadableSameIdWithoutInsertingAnUnavailableVideo()
    {
        var client = new FakeClient("a", "b", "a");
        client.SetUnavailableAt(0);

        await new YouTubePlaylistWriter(client).ReconcileAsync(
            Account, "owned", ["a", "a", "b"], client.Snapshot(), CancellationToken.None);

        Assert.Equal(["item-0", "item-2", "item-1"], client.ItemIds);
        Assert.Equal(["item-2"], client.MovedItemIds);
        Assert.Empty(client.InsertedVideoIds);
        Assert.Empty(client.DeletedItemIds);
    }

    [Fact]
    public async Task ReconcileAsync_DeletesTheSurplusDuplicateWithoutMovingTheSurvivor()
    {
        var client = new FakeClient("a", "b", "a");

        await new YouTubePlaylistWriter(client).ReconcileAsync(
            Account, "owned", ["a", "b"], client.Snapshot(), CancellationToken.None);

        Assert.Equal(["item-0", "item-1"], client.ItemIds);
        Assert.Equal(["item-2"], client.DeletedItemIds);
        Assert.Empty(client.MovedItemIds);
        Assert.Empty(client.InsertedVideoIds);
    }

    [Fact]
    public async Task ReconcileAsync_HeadToTailMoveKeepsTrailingUnavailableSlotsInPlace()
    {
        var client = new FakeClient("a", null, "b", "c", null, null);

        await new YouTubePlaylistWriter(client).ReconcileAsync(
            Account, "owned", ["b", "c", "a"], client.Snapshot(), CancellationToken.None);

        Assert.Equal(["item-1", "item-2", "item-3", "item-0", "item-4", "item-5"], client.ItemIds);
        Assert.Equal(["item-0"], client.MovedItemIds);
        Assert.Equal(1, client.WriteCount);
    }

    [Fact]
    public async Task ReconcileAsync_UsesLongestIncreasingSubsequenceToMinimizeMoves()
    {
        var initial = Enumerable.Range(0, 200).Select(index => $"video-{index:D3}").ToArray();
        var movedFirstToEnd = initial.Skip(1).Append(initial[0]).ToArray();
        var firstToEndClient = new FakeClient(initial);

        await new YouTubePlaylistWriter(firstToEndClient).ReconcileAsync(
            Account, "owned", movedFirstToEnd, firstToEndClient.Snapshot(), CancellationToken.None);

        Assert.Equal(movedFirstToEnd, firstToEndClient.VideoIds);
        Assert.Equal(1, firstToEndClient.MoveCount);
        Assert.Equal(0, firstToEndClient.InsertCount);
        Assert.Equal(0, firstToEndClient.DeleteCount);

        var movedEndToStart = new[] { initial[^1] }.Concat(initial.Take(199)).ToArray();
        var endToStartClient = new FakeClient(initial);

        await new YouTubePlaylistWriter(endToStartClient).ReconcileAsync(
            Account, "owned", movedEndToStart, endToStartClient.Snapshot(), CancellationToken.None);

        Assert.Equal(movedEndToStart, endToStartClient.VideoIds);
        Assert.Equal(1, endToStartClient.MoveCount);
        Assert.Equal(0, endToStartClient.InsertCount);
        Assert.Equal(0, endToStartClient.DeleteCount);

        var duplicateClient = new FakeClient("x", "a", "private-video", "b", "c", "a");
        duplicateClient.SetUnavailable("private-video");

        await new YouTubePlaylistWriter(duplicateClient).ReconcileAsync(
            Account, "owned", ["a", "b", "c", "a", "x"], duplicateClient.Snapshot(), CancellationToken.None);

        Assert.Equal(new[] { "a", "b", "c", "a", "x" }, duplicateClient.VideoIds.Where(id => id != "private-video"));
        Assert.Equal(new[] { "item-2" }, duplicateClient.ProtectedItemIds);
        Assert.DoesNotContain("item-2", duplicateClient.MovedItemIds);
        Assert.DoesNotContain("item-2", duplicateClient.DeletedItemIds);
        Assert.Equal(1, duplicateClient.MoveCount);
        Assert.Equal(0, duplicateClient.InsertCount);
        Assert.Equal(0, duplicateClient.DeleteCount);
    }

    [Fact]
    public async Task ReconcileAsync_AlreadyEqualDoesNotWrite()
    {
        var client = new FakeClient("a", "a", "b");

        await new YouTubePlaylistWriter(client).ReconcileAsync(
            Account, "owned", ["a", "a", "b"], client.Snapshot(), CancellationToken.None);

        Assert.Equal(0, client.WriteCount);
    }

    [Fact]
    public async Task ReconcileAsync_EmptyDestinationAppendsInOrder()
    {
        var client = new FakeClient();

        await new YouTubePlaylistWriter(client).ReconcileAsync(
            Account, "owned", ["a", "b"], client.Snapshot(), CancellationToken.None);

        Assert.Equal(new string?[] { "a", "b" }.AsEnumerable(), client.VideoIds.AsEnumerable());
        Assert.Equal(2, client.InsertCount);
    }

    [Fact]
    public async Task ReconcileAsync_RetryAfterAppliedInsertDoesNotDuplicateIt()
    {
        var client = new FakeClient("a") { FailAfterFirstWrite = true };
        var writer = new YouTubePlaylistWriter(client);

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => writer.ReconcileAsync(
            Account, "owned", ["a", "b"], client.Snapshot(), CancellationToken.None));
        await writer.ReconcileAsync(Account, "owned", ["a", "b"], client.Snapshot(), CancellationToken.None);

        Assert.Equal("youtube_unavailable", failure.Code);
        Assert.True(MusicSyncFailureClassifier.Classify(failure).Retryable);
        Assert.Equal(new string?[] { "a", "b" }.AsEnumerable(), client.VideoIds.AsEnumerable());
        Assert.Equal(1, client.InsertCount);
    }

    [Fact]
    public async Task ReconcileAsync_FailedOwnershipValidationNeverWrites()
    {
        var client = new FakeClient("a") { IsOwned = false };

        var exception = await Assert.ThrowsAsync<PlatformApiException>(() =>
            new YouTubePlaylistWriter(client).ReconcileAsync(
                Account, "foreign", ["b"], client.Snapshot("foreign"), CancellationToken.None));

        Assert.Equal("destination_unavailable", exception.Code);
        Assert.Equal(0, client.ReadCount);
        Assert.Equal(0, client.WriteCount);
    }

    [Fact]
    public async Task ValidateDestinationAsync_QuotaForbiddenIsRetryableRateLimit()
    {
        var client = new FakeClient()
        {
            ValidationException = new Google.GoogleApiException("youtube", "quotaExceeded")
            {
                HttpStatusCode = System.Net.HttpStatusCode.Forbidden
            }
        };

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            new YouTubePlaylistWriter(client).ValidateDestinationAsync(
                Account, "owned", CancellationToken.None));

        Assert.Equal("youtube_rate_limited", failure.Code);
        Assert.True(MusicSyncFailureClassifier.Classify(failure).Retryable);
        Assert.Equal(0, client.WriteCount);
    }

    [Fact]
    public async Task CreatePlaylistAsync_ReturnsProviderIdOnlyAfterAccountValidation()
    {
        var client = new FakeClient();

        var id = await new YouTubePlaylistWriter(client).CreatePlaylistAsync(
            Account, "Road songs", CancellationToken.None);

        Assert.Equal("new-playlist-1", id);
        Assert.Equal(1, client.CreateCount);
        Assert.Equal("Road songs", Assert.Single(client.CreatedNames));
        Assert.Equal(1, client.CreationValidationCount);
    }

    [Fact]
    public async Task CreatePlaylistAsync_AmbiguousResponseIsTerminalAndNeverRetriesPost()
    {
        var client = new FakeClient { FailCreationAfterApplying = true };

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            new YouTubePlaylistWriter(client).CreatePlaylistAsync(
                Account, "Road songs", CancellationToken.None));

        Assert.Equal("youtube_playlist_creation_unknown", failure.Code);
        Assert.False(MusicSyncFailureClassifier.Classify(failure).Retryable);
        Assert.Equal(1, client.CreateCount);
    }

    [Fact]
    public async Task ValidateCreationAsync_RejectsChangedAccountWithoutCreating()
    {
        var client = new FakeClient { IsOwned = false };

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            new YouTubePlaylistWriter(client).CreatePlaylistAsync(
                Account, "Road songs", CancellationToken.None));

        Assert.Equal("youtube_playlist_creation_rejected", failure.Code);
        Assert.Equal(0, client.CreateCount);
    }

    [Fact]
    public async Task CreatePlaylistAsync_PreflightFailureCannotLeaveCreationUncertain()
    {
        var client = new FakeClient
        {
            CreationValidationException = new HttpRequestException("Channel lookup failed.")
        };

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            new YouTubePlaylistWriter(client).CreatePlaylistAsync(
                Account, "Road songs", CancellationToken.None));

        Assert.Equal("youtube_playlist_creation_rejected", failure.Code);
        Assert.Equal(503, failure.StatusCode);
        Assert.Equal(0, client.CreateCount);
    }

    [Fact]
    public async Task CreatePlaylistAsync_CancellationDuringPreflightCannotLeaveCreationUncertain()
    {
        var client = new FakeClient
        {
            CreationValidationException = new OperationCanceledException()
        };

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            new YouTubePlaylistWriter(client).CreatePlaylistAsync(
                Account, "Road songs", CancellationToken.None));

        Assert.Equal("youtube_playlist_creation_rejected", failure.Code);
        Assert.Equal(0, client.CreateCount);
    }

    [Fact]
    public async Task CreatePlaylistAsync_TimeoutResponseHasUnknownOutcome()
    {
        var client = new FakeClient
        {
            CreationException = new Google.GoogleApiException("youtube", "timeout")
            {
                HttpStatusCode = System.Net.HttpStatusCode.RequestTimeout
            }
        };

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            new YouTubePlaylistWriter(client).CreatePlaylistAsync(
                Account, "Road songs", CancellationToken.None));

        Assert.Equal("youtube_playlist_creation_unknown", failure.Code);
        Assert.Equal(1, client.CreateCount);
    }

    [Fact]
    public async Task CreatePlaylistAsync_ExplicitProviderRejectionIsNotAnUnknownOutcome()
    {
        var client = new FakeClient
        {
            CreationException = new Google.GoogleApiException("youtube", "forbidden")
            {
                HttpStatusCode = System.Net.HttpStatusCode.Forbidden
            }
        };

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            new YouTubePlaylistWriter(client).CreatePlaylistAsync(
                Account, "Road songs", CancellationToken.None));

        Assert.Equal("youtube_playlist_creation_rejected", failure.Code);
        Assert.Equal(403, failure.StatusCode);
        Assert.False(MusicSyncFailureClassifier.Classify(failure).Retryable);
        Assert.Equal(1, client.CreateCount);
    }

    private sealed class FakeClient(params string?[] videoIds) : IYouTubePlaylistClient
    {
        private readonly List<YouTubeWritablePlaylistItem> _items = videoIds.Select((id, index) =>
            new YouTubeWritablePlaylistItem($"item-{index}", id, index, id is not null)).ToList();
        private int _nextId = videoIds.Length;

        public bool IsOwned { get; set; } = true;
        public Exception? ValidationException { get; set; }
        public Exception? CreationException { get; set; }
        public Exception? CreationValidationException { get; set; }
        public bool FailAfterFirstWrite { get; set; }
        public bool FailCreationAfterApplying { get; set; }
        public int CreateCount { get; private set; }
        public int CreationValidationCount { get; private set; }
        public List<string> CreatedNames { get; } = [];
        public int ValidateCount { get; private set; }
        public int ReadCount { get; private set; }
        public int DeleteCount { get; private set; }
        public int InsertCount { get; private set; }
        public int MoveCount { get; private set; }
        public int WriteCount => DeleteCount + InsertCount + MoveCount;
        public string[] ItemIds => _items.Select(item => item.Id).ToArray();
        public string?[] VideoIds => _items.Select(item => item.VideoId).ToArray();
        public string[] ProtectedItemIds => _items.Where(item => !item.IsAvailable).Select(item => item.Id).ToArray();
        public List<string> InsertedVideoIds { get; } = [];
        public List<string> MovedItemIds { get; } = [];
        public List<string> DeletedItemIds { get; } = [];

        public void SetUnavailable(string videoId)
        {
            for (var index = 0; index < _items.Count; index++)
                if (_items[index].VideoId == videoId)
                    SetUnavailableAt(index);
        }

        public void SetUnavailableAt(int index) => _items[index] = _items[index] with { IsAvailable = false };

        public void SetVideoIdAt(int index, string? videoId)
            => _items[index] = _items[index] with { VideoId = videoId, IsAvailable = videoId is not null };

        public Task ValidatePlaylistCreationAsync(
            PlatformAccountContext account, CancellationToken cancellationToken)
        {
            CreationValidationCount++;
            if (CreationValidationException is { } exception) throw exception;
            if (!IsOwned || account != Account)
                throw new InvalidOperationException("The selected channel changed.");
            return Task.CompletedTask;
        }

        public Task<string> CreatePrivatePlaylistAsync(
            PlatformAccountContext account, string name, CancellationToken cancellationToken)
        {
            CreateCount++;
            CreatedNames.Add(name);
            if (CreationException is { } exception) throw exception;
            if (FailCreationAfterApplying)
                throw new HttpRequestException("Response lost after playlist creation.");
            return Task.FromResult($"new-playlist-{CreateCount}");
        }

        public Task ValidateWritablePlaylistAsync(
            PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
        {
            ValidateCount++;
            if (ValidationException is { } exception) throw exception;
            if (!IsOwned || account != Account || playlistId != "owned")
                throw new InvalidOperationException("The selected account does not own the playlist.");
            return Task.CompletedTask;
        }

        public PlaylistRemoteSnapshot Snapshot(string playlistId = "owned")
            => new(playlistId, "Owned", _items.Select((item, index) => new PlaylistRemoteTrack(
                item.VideoId ?? $"!unavailable:{item.Id}", null, null, item.VideoId ?? "Unavailable",
                index, item.IsAvailable, RemoteItemId: item.Id)).ToArray(), "etag",
                UnavailableItemCount: _items.Count(item => !item.IsAvailable));

        public async Task<IReadOnlyList<YouTubeWritablePlaylistItem>> GetPlaylistWritePreflightAsync(
            PlatformAccountContext account, string playlistId, PlaylistRemoteSnapshot expected, CancellationToken cancellationToken)
        {
            await ValidateWritablePlaylistAsync(account, playlistId, cancellationToken);
            ReadCount++;
            return _items.Select((item, index) => item with { Position = index }).ToArray();
        }

        public Task<string> InsertPlaylistItemAsync(
            PlatformAccountContext account, string playlistId, string videoId, long? position,
            CancellationToken cancellationToken)
        {
            var id = $"item-{_nextId++}";
            var insertionIndex = (int)(position ?? _items.Count);
            _items.Insert(insertionIndex, new YouTubeWritablePlaylistItem(id, videoId, insertionIndex));
            InsertedVideoIds.Add(videoId);
            InsertCount++;
            MaybeFail();
            return Task.FromResult(id);
        }

        public Task MovePlaylistItemAsync(
            PlatformAccountContext account, string playlistId, YouTubeWritablePlaylistItem item,
            long position, CancellationToken cancellationToken)
        {
            var currentIndex = _items.FindIndex(candidate => candidate.Id == item.Id);
            var current = _items[currentIndex];
            Assert.True(current.IsAvailable);
            _items.RemoveAt(currentIndex);
            _items.Insert((int)position, current);
            MovedItemIds.Add(item.Id);
            MoveCount++;
            MaybeFail();
            return Task.CompletedTask;
        }

        public Task DeletePlaylistItemAsync(
            PlatformAccountContext account, string itemId, CancellationToken cancellationToken)
        {
            Assert.True(_items.Single(item => item.Id == itemId).IsAvailable);
            _items.RemoveAll(item => item.Id == itemId);
            DeletedItemIds.Add(itemId);
            DeleteCount++;
            MaybeFail();
            return Task.CompletedTask;
        }

        private void MaybeFail()
        {
            if (!FailAfterFirstWrite || WriteCount != 1) return;
            FailAfterFirstWrite = false;
            throw new HttpRequestException("Provider applied the write but the response was lost.");
        }
    }
}
