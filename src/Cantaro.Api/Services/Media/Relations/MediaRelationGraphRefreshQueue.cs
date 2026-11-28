using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Cantaro.Api.Services;

public sealed record MediaRelationGraphRefreshWorkItem(
    int UserId,
    string ProviderId,
    string ProviderMediaId,
    bool RepairSnapshot = false,
    Guid? ExpectedSnapshotId = null);

public sealed class MediaRelationGraphRefreshQueue
{
    private readonly Lock _gate = new();
    private readonly Channel<(int UserId, string ProviderId, string ProviderMediaId)> _ready =
        Channel.CreateUnbounded<(int, string, string)>();
    private readonly Dictionary<(int UserId, string ProviderId, string ProviderMediaId), RefreshState> _refreshes = [];

    public bool Enqueue(int userId, string providerId, string providerMediaId,
        bool repairSnapshot = false, Guid? expectedSnapshotId = null)
    {
        var normalizedProvider = providerId.Trim().ToLowerInvariant();
        var normalizedMediaId = providerMediaId.Trim();
        var key = (userId, normalizedProvider, normalizedMediaId);
        var item = new MediaRelationGraphRefreshWorkItem(
            userId, normalizedProvider, normalizedMediaId, repairSnapshot, expectedSnapshotId);

        lock (_gate)
        {
            if (!_refreshes.TryGetValue(key, out var state))
            {
                state = new RefreshState();
                state.Pending.Enqueue(item);
                _refreshes.Add(key, state);
                _ready.Writer.TryWrite(key);
                return true;
            }

            if (!repairSnapshot || state.InFlight == item || state.Pending.Contains(item))
            {
                return false;
            }

            if (state.Pending.TryPeek(out var queued) && !queued.RepairSnapshot)
            {
                state.Pending.Dequeue();
            }

            // Snapshot IDs are unordered. Keep every distinct repair so the worker can check each one.
            state.Pending.Enqueue(item);
            return true;
        }
    }

    public async IAsyncEnumerable<MediaRelationGraphRefreshWorkItem> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var key in _ready.Reader.ReadAllAsync(cancellationToken))
        {
            MediaRelationGraphRefreshWorkItem item;
            lock (_gate)
            {
                var state = _refreshes[key];
                item = state.Pending.Dequeue();
                state.InFlight = item;
            }

            yield return item;
        }
    }

    public void Complete(MediaRelationGraphRefreshWorkItem item)
    {
        var key = (item.UserId, item.ProviderId, item.ProviderMediaId);
        lock (_gate)
        {
            if (!_refreshes.TryGetValue(key, out var state) || !ReferenceEquals(state.InFlight, item))
            {
                return;
            }

            if (state.Pending.Count == 0)
            {
                _refreshes.Remove(key);
                return;
            }

            state.InFlight = null;
            _ready.Writer.TryWrite(key);
        }
    }

    private sealed class RefreshState
    {
        public Queue<MediaRelationGraphRefreshWorkItem> Pending { get; } = new();
        public MediaRelationGraphRefreshWorkItem? InFlight { get; set; }
    }
}
