namespace Cantaro.Api.Services;

internal sealed record YouTubeWritablePlaylistItem(
    string Id, string? VideoId, long? Position, bool IsAvailable = true);

internal interface IYouTubePlaylistWriteSession : IAsyncDisposable
{
    Task<string> InsertPlaylistItemAsync(
        string playlistId, string videoId, long position, CancellationToken cancellationToken);
    Task MovePlaylistItemAsync(
        string playlistId, YouTubeWritablePlaylistItem item, long position, CancellationToken cancellationToken);
    Task DeletePlaylistItemAsync(string itemId, CancellationToken cancellationToken);
}

internal interface IYouTubePlaylistClient
{
    Task ValidatePlaylistCreationAsync(PlatformAccountContext account, CancellationToken cancellationToken);
    Task<string> CreatePrivatePlaylistAsync(PlatformAccountContext account, string name, CancellationToken cancellationToken);
    Task ValidateWritablePlaylistAsync(PlatformAccountContext account, string playlistId, CancellationToken cancellationToken);
    Task<IReadOnlyList<YouTubeWritablePlaylistItem>> GetPlaylistWritePreflightAsync(
        PlatformAccountContext account, string playlistId, PlaylistRemoteSnapshot expected, CancellationToken cancellationToken);
    Task<string> InsertPlaylistItemAsync(
        PlatformAccountContext account, string playlistId, string videoId, long position, CancellationToken cancellationToken);
    Task MovePlaylistItemAsync(
        PlatformAccountContext account, string playlistId, YouTubeWritablePlaylistItem item,
        long position, CancellationToken cancellationToken);
    Task DeletePlaylistItemAsync(PlatformAccountContext account, string itemId, CancellationToken cancellationToken);
    Task<IYouTubePlaylistWriteSession> OpenWriteSessionAsync(
        PlatformAccountContext account, CancellationToken cancellationToken)
        => Task.FromResult<IYouTubePlaylistWriteSession>(new DelegatingWriteSession(this, account));

    private sealed class DelegatingWriteSession(IYouTubePlaylistClient client, PlatformAccountContext account)
        : IYouTubePlaylistWriteSession
    {
        public Task<string> InsertPlaylistItemAsync(string playlistId, string videoId, long position, CancellationToken cancellationToken)
            => client.InsertPlaylistItemAsync(account, playlistId, videoId, position, cancellationToken);
        public Task MovePlaylistItemAsync(string playlistId, YouTubeWritablePlaylistItem item, long position, CancellationToken cancellationToken)
            => client.MovePlaylistItemAsync(account, playlistId, item, position, cancellationToken);
        public Task DeletePlaylistItemAsync(string itemId, CancellationToken cancellationToken)
            => client.DeletePlaylistItemAsync(account, itemId, cancellationToken);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

public sealed class YouTubePlaylistWriter : IPlaylistWriter
{
    private readonly IYouTubePlaylistClient _client;

    public YouTubePlaylistWriter(YouTubeService youtubeService) : this((IYouTubePlaylistClient)youtubeService) { }

    internal YouTubePlaylistWriter(IYouTubePlaylistClient client) => _client = client;

    public string PlatformId => "youtube";

    public async Task ValidateCreationAsync(PlatformAccountContext account, CancellationToken cancellationToken)
    {
        try
        {
            await _client.ValidatePlaylistCreationAsync(account, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            throw new PlatformApiException("youtube_creation_unavailable", ex.Message, 409, innerException: ex);
        }
        catch (Google.GoogleApiException ex)
        {
            throw YouTubeApiErrors.Classify(ex);
        }
        catch (HttpRequestException ex)
        {
            throw YouTubeApiErrors.Unavailable(ex);
        }
        catch (Google.Apis.Auth.OAuth2.Responses.TokenResponseException ex)
        {
            throw new PlatformReconnectRequiredException(
                "The YouTube connection expired. Reconnect YouTube before creating a playlist.", ex);
        }
    }

    public async Task<string> CreatePlaylistAsync(
        PlatformAccountContext account, string name, CancellationToken cancellationToken)
    {
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            await ValidateCreationAsync(account, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (ArgumentException ex)
        {
            throw new PlatformApiException("youtube_playlist_creation_rejected",
                "The Cantaro playlist needs a name before YouTube can create it.",
                400, innerException: ex);
        }
        catch (PlatformApiException ex)
        {
            // No create request has been sent, so the pending reservation can be released.
            throw new PlatformApiException("youtube_playlist_creation_rejected",
                ex.Message, ex.StatusCode, ex.RetryAfter, ex);
        }
        catch (OperationCanceledException ex)
        {
            // Cancellation during preflight cannot have created a playlist.
            throw new PlatformApiException("youtube_playlist_creation_rejected",
                "YouTube playlist creation was cancelled before the request was sent.",
                409, innerException: ex);
        }
        try
        {
            var id = await _client.CreatePrivatePlaylistAsync(account, name, cancellationToken);
            return !string.IsNullOrWhiteSpace(id) ? id : throw CreationOutcomeUnknown();
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw CreationOutcomeUnknown(ex);
        }
        catch (HttpRequestException ex)
        {
            throw CreationOutcomeUnknown(ex);
        }
        catch (Google.GoogleApiException ex)
        {
            var failure = YouTubeApiErrors.Classify(ex);
            if (failure.StatusCode >= 500 || (int)ex.HttpStatusCode < 400)
                throw CreationOutcomeUnknown(failure);
            throw new PlatformApiException("youtube_playlist_creation_rejected",
                failure.Message, failure.StatusCode, failure.RetryAfter, failure);
        }
        catch (InvalidOperationException ex)
        {
            // A successful POST without an ID is still an ambiguous create result.
            throw CreationOutcomeUnknown(ex);
        }
    }

    public async Task ValidateDestinationAsync(
        PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playlistId);
        try
        {
            await _client.ValidateWritablePlaylistAsync(account, playlistId, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            throw new PlatformApiException("destination_unavailable", ex.Message, 409,
                innerException: ex);
        }
        catch (Google.GoogleApiException ex)
        {
            throw YouTubeApiErrors.Classify(ex);
        }
        catch (HttpRequestException ex)
        {
            throw YouTubeApiErrors.Unavailable(ex);
        }
    }

    public Task ReconcileAsync(
        PlatformAccountContext account, string playlistId, IReadOnlyList<string> trackIds,
        PlaylistRemoteSnapshot expected, CancellationToken cancellationToken)
        => ReconcileKeepingOccurrencesAsync(account, playlistId, trackIds, expected, null, cancellationToken);

    internal async Task ReconcileKeepingOccurrencesAsync(
        PlatformAccountContext account, string playlistId, IReadOnlyList<string> trackIds,
        PlaylistRemoteSnapshot expected, IReadOnlyDictionary<string, string>? retainedOccurrences,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        try
        {
            await ReconcileCoreAsync(account, playlistId, trackIds, expected, retainedOccurrences, cancellationToken);
        }
        catch (Google.GoogleApiException ex)
        {
            throw YouTubeApiErrors.Classify(ex);
        }
        catch (HttpRequestException ex)
        {
            throw YouTubeApiErrors.Unavailable(ex);
        }
    }

    private async Task ReconcileCoreAsync(
        PlatformAccountContext account, string playlistId, IReadOnlyList<string> trackIds,
        PlaylistRemoteSnapshot expected, IReadOnlyDictionary<string, string>? retainedOccurrences,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playlistId);
        ArgumentNullException.ThrowIfNull(trackIds);
        if (trackIds.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("YouTube video IDs cannot be empty.", nameof(trackIds));

        if (!expected.IsComplete || expected.Id != playlistId)
            throw PlaylistWritePreflight.RemoteChanged();
        List<YouTubeWritablePlaylistItem> current;
        try
        {
            current = (await _client.GetPlaylistWritePreflightAsync(account, playlistId, expected, cancellationToken)).ToList();
        }
        catch (InvalidOperationException ex)
        {
            throw new PlatformApiException("destination_unavailable", ex.Message, 409, innerException: ex);
        }
        if (current.Count != expected.Tracks.Count)
            throw PlaylistWritePreflight.RemoteChanged();

        for (var index = 0; index < current.Count; index++)
        {
            var item = current[index];
            var track = expected.Tracks[index];
            var externalId = item.VideoId ?? $"!unavailable:{item.Id}";
            var expectedItemId = track.RemoteItemId;
            var hasExpectedItemId = !string.IsNullOrWhiteSpace(expectedItemId)
                && !expectedItemId.StartsWith(YouTubeService.MissingPlaylistItemIdPrefix, StringComparison.Ordinal);
            if (externalId != track.ExternalId || item.IsAvailable != track.IsAvailable
                || item.Position != track.Position || (hasExpectedItemId && item.Id != expectedItemId))
                throw PlaylistWritePreflight.RemoteChanged();
        }

        var protectedItemIds = current.Where(item => !item.IsAvailable).Select(item => item.Id).ToArray();
        var currentReadable = current.Where(item => item.IsAvailable).ToArray();
        var readableByVideo = currentReadable.ToLookup(item => item.VideoId, StringComparer.Ordinal);
        var readableLimits = current.Where(item => !item.IsAvailable).Select(item => item.VideoId)
            .OfType<string>().Distinct(StringComparer.Ordinal)
            .ToDictionary(id => id, id => readableByVideo[id].Count(), StringComparer.Ordinal);
        var desiredVideoIds = new List<string>(trackIds.Count);
        foreach (var videoId in trackIds)
        {
            // A mixed ID can reuse existing readable items. An unavailable item
            // cannot authorize an insert, even if its video ID is known.
            if (readableLimits.TryGetValue(videoId, out var remaining))
            {
                if (remaining == 0) continue;
                readableLimits[videoId] = remaining - 1;
            }
            desiredVideoIds.Add(videoId);
        }
        var changesTracks = !currentReadable.Select(item => item.VideoId).SequenceEqual(desiredVideoIds, StringComparer.Ordinal);

        if (retainedOccurrences is { Count: > 0 })
        {
            var expectedById = expected.Tracks.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
            var currentById = current.ToLookup(item => item.Id, StringComparer.Ordinal);
            var desiredCounts = desiredVideoIds.ToLookup(id => id, StringComparer.Ordinal);
            var retainedByVideo = retainedOccurrences.ToLookup(item => item.Value, StringComparer.Ordinal);
            foreach (var group in retainedByVideo)
                if (group.Count() != desiredCounts[group.Key].Count()
                    || group.Count() >= readableByVideo[group.Key].Count()
                    || group.Any(item => !PlaylistSyncCoordinator.IsStableYouTubeItemId(item.Key)
                        || expectedById[item.Key].Take(2).ToArray() is not [{ IsAvailable: true } expectedItem]
                        || expectedItem.ExternalId != group.Key
                        || currentById[item.Key].Take(2).ToArray() is not [{ IsAvailable: true } currentItem]
                        || currentItem.VideoId != group.Key))
                    throw PlaylistWritePreflight.RemoteChanged();

            // All desired occurrences of these videos have exact IDs. Exclude
            // their surplus siblings before choosing anchors and movable items.
            currentReadable = currentReadable.Where(item => item.VideoId is not { } videoId || !retainedByVideo.Contains(videoId)
                || retainedOccurrences.ContainsKey(item.Id)).ToArray();
        }
        if (!changesTracks) return;

        // Select anchors before choosing surplus duplicates to delete. Every
        // anchor can stay in place, and the remaining matches need at most one move each.
        var anchors = FindAnchors(currentReadable, desiredVideoIds);
        var placed = new YouTubeWritablePlaylistItem?[desiredVideoIds.Count];
        var retainedIds = anchors.OfType<YouTubeWritablePlaylistItem>()
            .Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var movableByVideo = currentReadable.Where(item => item.VideoId is not null && !retainedIds.Contains(item.Id))
            .GroupBy(item => item.VideoId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => new Queue<YouTubeWritablePlaylistItem>(group), StringComparer.Ordinal);
        var nextAnchor = new YouTubeWritablePlaylistItem?[desiredVideoIds.Count];
        YouTubeWritablePlaylistItem? anchor = null;
        for (var index = placed.Length - 1; index >= 0; index--)
        {
            nextAnchor[index] = anchor;
            if (anchors[index] is { } fixedItem)
            {
                placed[index] = fixedItem;
                anchor = fixedItem;
                continue;
            }
            if (movableByVideo.TryGetValue(desiredVideoIds[index], out var queue) && queue.TryDequeue(out var movable))
            {
                placed[index] = movable;
                retainedIds.Add(movable.Id);
            }
        }

        IYouTubePlaylistWriteSession? session = null;
        try
        {
            for (var index = current.Count - 1; index >= 0; index--)
            {
                var item = current[index];
                if (!item.IsAvailable || retainedIds.Contains(item.Id)) continue;

                session ??= await _client.OpenWriteSessionAsync(account, cancellationToken);
                await session.DeletePlaylistItemAsync(item.Id, cancellationToken);
                current.RemoveAt(index);
            }

            for (var desiredIndex = 0; desiredIndex < desiredVideoIds.Count; desiredIndex++)
            {
                if (anchors[desiredIndex] is not null) continue;
                var anchorPhysical = nextAnchor[desiredIndex] is { } next
                    ? current.FindIndex(item => item.Id == next.Id) : current.Count;
                if (placed[desiredIndex] is { } itemToMove)
                {
                    var existingIndex = current.FindIndex(item => item.Id == itemToMove.Id);
                    var previousPhysical = desiredIndex == 0 ? -1
                        : current.FindIndex(item => item.Id == placed[desiredIndex - 1]!.Id);
                    // Any position between the placed prefix and the next anchor
                    // works. Avoid crossing unavailable slots when a closer position works.
                    var firstPosition = existingIndex < previousPhysical ? previousPhysical : previousPhysical + 1;
                    var lastPosition = existingIndex < anchorPhysical ? anchorPhysical - 1 : anchorPhysical;
                    var targetPhysical = Math.Clamp(existingIndex, firstPosition, lastPosition);
                    if (existingIndex != targetPhysical)
                    {
                        session ??= await _client.OpenWriteSessionAsync(account, cancellationToken);
                        await session.MovePlaylistItemAsync(playlistId, itemToMove, targetPhysical, cancellationToken);
                        current.RemoveAt(existingIndex);
                        current.Insert(targetPhysical, itemToMove);
                    }
                }
                else
                {
                    session ??= await _client.OpenWriteSessionAsync(account, cancellationToken);
                    var id = await session.InsertPlaylistItemAsync(
                        playlistId, desiredVideoIds[desiredIndex], anchorPhysical, cancellationToken);
                    var inserted = new YouTubeWritablePlaylistItem(id, desiredVideoIds[desiredIndex], anchorPhysical);
                    current.Insert(anchorPhysical, inserted);
                    placed[desiredIndex] = inserted;
                }
            }
        }
        finally
        {
            if (session is not null) await session.DisposeAsync();
        }

        // Verify both readable order and the presence/order of protected entries.
        if (!current.Where(item => item.IsAvailable).Select(item => item.VideoId)
                .SequenceEqual(desiredVideoIds, StringComparer.Ordinal)
            || !current.Where(item => !item.IsAvailable).Select(item => item.Id)
                .SequenceEqual(protectedItemIds, StringComparer.Ordinal)
            || retainedOccurrences is { Count: > 0 } && current.Count(item => item.IsAvailable
                && retainedOccurrences.TryGetValue(item.Id, out var videoId) && item.VideoId == videoId) != retainedOccurrences.Count)
            throw new InvalidOperationException("The YouTube playlist could not be reconciled.");
    }

    private static YouTubeWritablePlaylistItem?[] FindAnchors(
        IReadOnlyList<YouTubeWritablePlaylistItem> current, IReadOnlyList<string> desired)
    {
        var anchors = new YouTubeWritablePlaylistItem?[desired.Count];
        if (current.Count <= desired.Count)
        {
            var prefixLength = 0;
            while (prefixLength < current.Count && current[prefixLength].VideoId == desired[prefixLength])
                prefixLength++;

            if (prefixLength == current.Count)
            {
                for (var index = 0; index < prefixLength; index++)
                    anchors[index] = current[index];
                return anchors;
            }
        }

        var desiredPositions = Enumerable.Range(0, desired.Count)
            .ToLookup(index => desired[index], StringComparer.Ordinal);
        var matchingPairs = current.Sum(item => item.VideoId is { } id ? (long)desiredPositions[id].Count() : 0L);
        // Keep the sparse search for small or infrequent match sets. The dense
        // search stores two bits per cell regardless of how many pairs match.
        if (matchingPairs > Math.Max(65_536, (long)current.Count * desired.Count / 32))
        {
            FindDenseAnchors(current, desired, anchors);
            return anchors;
        }

        // Walk from the tail so equally long solutions favor placing reordered
        // items toward the front, as the readable-slot reorder did.
        var tails = new List<int>();
        var tailNodes = new List<LcsNode>();
        for (var index = current.Count - 1; index >= 0; index--)
        {
            if (current[index].VideoId is not { } videoId) continue;
            foreach (var desiredIndex in desiredPositions[videoId])
            {
                var position = desired.Count - 1 - desiredIndex;
                var bucket = tails.BinarySearch(position);
                if (bucket >= 0) continue;
                bucket = ~bucket;
                var node = new LcsNode(current[index], desiredIndex,
                    bucket > 0 ? tailNodes[bucket - 1] : null);
                if (bucket == tails.Count)
                {
                    tails.Add(position);
                    tailNodes.Add(node);
                }
                else
                {
                    tails[bucket] = position;
                    tailNodes[bucket] = node;
                }
            }
        }

        for (var node = tailNodes.LastOrDefault(); node is not null; node = node.Previous)
            anchors[node.DesiredIndex] = node.Item;
        return anchors;
    }

    private static void FindDenseAnchors(
        IReadOnlyList<YouTubeWritablePlaylistItem> current, IReadOnlyList<string> desired,
        YouTubeWritablePlaylistItem?[] anchors)
    {
        // Build prefix LCS lengths over both sequences in reverse order. Keep
        // one row of lengths and pack four traceback directions into each byte.
        var lengths = new int[desired.Count + 1];
        var directions = new byte[current.Count][];
        var bytesPerRow = (int)((desired.Count + 3L) / 4);
        for (var index = current.Count - 1; index >= 0; index--)
        {
            var row = directions[index] = new byte[bytesPerRow];
            var videoId = current[index].VideoId;
            var diagonal = 0;
            for (var position = 0; position < desired.Count; position++)
            {
                var left = lengths[position];
                var above = lengths[position + 1];
                var match = videoId == desired[desired.Count - 1 - position] ? diagonal + 1 : 0;
                var length = Math.Max(match, Math.Max(left, above));

                // Match the sparse search on ties. Use the earliest reversed
                // desired position, then the earliest reversed current item.
                var direction = length == left ? LcsDirection.SkipDesired
                    : length == above ? LcsDirection.SkipCurrent : LcsDirection.Match;
                row[position / 4] |= (byte)((int)direction << (2 * (position % 4)));
                lengths[position + 1] = length;
                diagonal = above;
            }
        }

        var currentIndex = 0;
        var desiredPosition = desired.Count - 1;
        while (currentIndex < current.Count && desiredPosition >= 0)
        {
            var direction = (LcsDirection)((directions[currentIndex][desiredPosition / 4]
                >> (2 * (desiredPosition % 4))) & 3);
            if (direction == LcsDirection.Match)
                anchors[desired.Count - 1 - desiredPosition] = current[currentIndex];
            if (direction != LcsDirection.SkipDesired)
                currentIndex++;
            if (direction != LcsDirection.SkipCurrent)
                desiredPosition--;
        }
    }

    private enum LcsDirection : byte
    {
        SkipDesired,
        SkipCurrent,
        Match
    }

    private sealed record LcsNode(YouTubeWritablePlaylistItem Item, int DesiredIndex, LcsNode? Previous);

    private static PlatformApiException CreationOutcomeUnknown(Exception? ex = null) => new(
        "youtube_playlist_creation_unknown",
        "YouTube may have created the playlist, but Cantaro did not receive its ID. Check YouTube before trying again.",
        409, innerException: ex);
}
