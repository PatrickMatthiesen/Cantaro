using System.Threading.Channels;
using Cantaro.Api.Models;
using Microsoft.Extensions.Caching.Memory;

namespace Cantaro.Api.Services;

public sealed record MediaLibraryImportWorkItem(Guid ImportId, int UserId, string ProviderId)
{
    internal int? AccountId { get; set; }
    internal string? ExternalAccountId { get; set; }
}

public sealed class MediaLibraryImportQueue : IDisposable
{
    private readonly object _sync = new();
    private readonly Channel<MediaLibraryImportWorkItem> _queue = Channel.CreateUnbounded<MediaLibraryImportWorkItem>();
    private readonly Dictionary<(int UserId, string ProviderId), ActiveImport> _activeImports = [];
    private readonly MemoryCache _latestEvents = new(new MemoryCacheOptions { SizeLimit = 1024 });
    private readonly Dictionary<int, Dictionary<Guid, Channel<MediaLibraryImportEventDto>>> _subscribers = [];

    public ValueTask<MediaLibraryImportWorkItem> EnqueueAsync(int userId, string providerId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            var key = GetImportKey(userId, providerId);
            if (!_activeImports.TryGetValue(key, out var active))
            {
                active = new ActiveImport(new MediaLibraryImportWorkItem(Guid.NewGuid(), userId, providerId));
                _activeImports.Add(key, active);
                Queue(active.Item);
            }
            else if (active.Paused)
            {
                active.Paused = false;
                Queue(active.Item);
            }
            return ValueTask.FromResult(active.Item);
        }
    }

    private void Queue(MediaLibraryImportWorkItem item)
    {
        PublishCore(item.UserId, CreateEvent(item, "queued"));
        _queue.Writer.TryWrite(item);
    }

    public IAsyncEnumerable<MediaLibraryImportWorkItem> ReadAllAsync(CancellationToken cancellationToken) =>
        _queue.Reader.ReadAllAsync(cancellationToken);

    internal int GetReconnectVersion(MediaLibraryImportWorkItem item)
    {
        lock (_sync)
        {
            return _activeImports[GetImportKey(item.UserId, item.ProviderId)].ReconnectVersion;
        }
    }

    internal void Pause(MediaLibraryImportWorkItem item, int reconnectVersion)
    {
        lock (_sync)
        {
            var active = _activeImports[GetImportKey(item.UserId, item.ProviderId)];
            if (active.ReconnectVersion != reconnectVersion)
            {
                Queue(item);
                return;
            }
            active.Paused = true;
            PublishCore(item.UserId, CreateEvent(item, "reconnect_required"));
        }
    }

    internal void ResumeAfterReconnect(int userId, string providerId)
    {
        lock (_sync)
        {
            if (!_activeImports.TryGetValue(GetImportKey(userId, providerId), out var active)) return;
            active.ReconnectVersion++;
            if (!active.Paused) return;
            active.Paused = false;
            Queue(active.Item);
        }
    }

    internal bool CancelPaused(int userId, string providerId)
    {
        lock (_sync)
        {
            var key = GetImportKey(userId, providerId);
            if (!_activeImports.TryGetValue(key, out var active) || !active.Paused) return false;
            _activeImports.Remove(key);
            PublishCore(userId, new MediaLibraryImportEventDto
            {
                ProviderId = active.Item.ProviderId,
                ImportId = active.Item.ImportId,
                Status = "failed",
                ErrorMessage = $"{active.Item.ProviderId} disconnected.",
                OccurredAt = DateTimeOffset.UtcNow
            });
            return true;
        }
    }

    public ChannelReader<MediaLibraryImportEventDto> Subscribe(int userId, out Guid subscriptionId, Guid? importId = null)
    {
        subscriptionId = Guid.NewGuid();
        var channel = Channel.CreateUnbounded<MediaLibraryImportEventDto>();
        lock (_sync)
        {
            if (!_subscribers.TryGetValue(userId, out var subscribers))
            {
                subscribers = [];
                _subscribers.Add(userId, subscribers);
            }
            subscribers.Add(subscriptionId, channel);
            if (importId is { } id && TryGetLatestEvent(userId, id, out var latest) && latest is not null)
            {
                channel.Writer.TryWrite(latest);
            }
        }
        return channel.Reader;
    }

    public void Unsubscribe(int userId, Guid subscriptionId)
    {
        lock (_sync)
        {
            if (!_subscribers.TryGetValue(userId, out var subscribers)
                || !subscribers.Remove(subscriptionId, out var channel)) return;

            channel.Writer.TryComplete();
            if (subscribers.Count == 0) _subscribers.Remove(userId);
        }
    }

    public void Publish(int userId, MediaLibraryImportEventDto importEvent)
    {
        lock (_sync)
        {
            PublishCore(userId, importEvent);
        }
    }

    private void PublishCore(int userId, MediaLibraryImportEventDto importEvent)
    {
        _latestEvents.Set((userId, importEvent.ImportId), importEvent, new MemoryCacheEntryOptions
        {
            Size = 1,
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30)
        });
        if (!_subscribers.TryGetValue(userId, out var subscribers)) return;
        foreach (var subscriber in subscribers.Values)
        {
            subscriber.Writer.TryWrite(importEvent);
        }
    }

    public bool TryGetLatestEvent(int userId, Guid importId, out MediaLibraryImportEventDto? importEvent) =>
        _latestEvents.TryGetValue((userId, importId), out importEvent);

    public void Complete(MediaLibraryImportWorkItem item)
    {
        lock (_sync)
        {
            var key = GetImportKey(item.UserId, item.ProviderId);
            if (_activeImports.TryGetValue(key, out var active) && active.Item.ImportId == item.ImportId)
            {
                _activeImports.Remove(key);
            }
        }
    }

    public void Dispose() => _latestEvents.Dispose();

    private static MediaLibraryImportEventDto CreateEvent(MediaLibraryImportWorkItem item, string status) => new()
    {
        ProviderId = item.ProviderId,
        ImportId = item.ImportId,
        Status = status,
        OccurredAt = DateTimeOffset.UtcNow
    };

    private static (int, string) GetImportKey(int userId, string providerId) => (userId, providerId.ToLowerInvariant());

    private sealed class ActiveImport(MediaLibraryImportWorkItem item)
    {
        public MediaLibraryImportWorkItem Item { get; } = item;
        public bool Paused { get; set; }
        public int ReconnectVersion { get; set; }
    }
}
