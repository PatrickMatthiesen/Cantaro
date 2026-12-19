using System.Threading.Channels;

namespace Cantaro.Api.Services;

public sealed class MusicSyncJobEvents
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, HashSet<Channel<bool>>> _subscribers = [];

    internal Channel<bool> Subscribe(Guid jobId)
    {
        var channel = Channel.CreateBounded<bool>(1);
        lock (_gate)
        {
            if (!_subscribers.TryGetValue(jobId, out var subscribers))
                _subscribers[jobId] = subscribers = [];
            subscribers.Add(channel);
        }
        return channel;
    }

    internal void Unsubscribe(Guid jobId, Channel<bool> channel)
    {
        lock (_gate)
        {
            var subscribers = _subscribers[jobId];
            subscribers.Remove(channel);
            if (subscribers.Count == 0) _subscribers.Remove(jobId);
        }
    }

    internal void Publish(Guid jobId)
    {
        lock (_gate)
        {
            if (!_subscribers.TryGetValue(jobId, out var subscribers)) return;
            foreach (var channel in subscribers)
                channel.Writer.TryWrite(true);
        }
    }
}
