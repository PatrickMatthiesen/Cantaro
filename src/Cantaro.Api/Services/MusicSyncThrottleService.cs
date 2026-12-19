using System.Collections.Concurrent;

namespace Cantaro.Api.Services;

public sealed record MusicSyncThrottleStatus(int Usage, int Remaining, bool CanSyncNow, string? Message);

public sealed class MusicSyncThrottleService
{
    public const int SongSyncLimitPerWindow = 2000;
    public const int SyncWindowMinutes = 10;
    private const int MaxSongsCountedPerSyncRun = SongSyncLimitPerWindow * 2;

    private sealed class Bucket
    {
        public object SyncRoot { get; } = new();
        public List<UsageEvent> Events { get; } = [];
        public bool Removed { get; set; }
    }

    private sealed record UsageEvent(DateTimeOffset OccurredAt, int SongsSynced);

    private readonly ConcurrentDictionary<string, Bucket> _usageByUserAndService = new();
    private long _lastSweepTicksUtc;

    internal int ActiveBucketCount => _usageByUserAndService.Count;

    public MusicSyncThrottleStatus GetStatus(int userId, string service, DateTimeOffset now)
    {
        var usage = GetSongsSyncedInWindow(userId, service, now);
        var remaining = Math.Max(0, SongSyncLimitPerWindow - usage);
        var canSyncNow = usage <= 0 || remaining > 0;

        string? message = null;
        if (usage > 0 && remaining <= 0)
        {
            message = $"Song sync limit reached ({SongSyncLimitPerWindow} songs per {SyncWindowMinutes} minutes).";
        }
        else if (usage > 0)
        {
            message = $"You can sync up to {remaining} more songs in the current {SyncWindowMinutes}-minute window.";
        }

        return new MusicSyncThrottleStatus(usage, remaining, canSyncNow, message);
    }

    public void AddUsage(int userId, string service, int songsSynced, DateTimeOffset now)
    {
        songsSynced = Math.Min(songsSynced, MaxSongsCountedPerSyncRun);
        if (songsSynced <= 0) return;

        var key = BuildKey(userId, service);
        var cutoff = now.AddMinutes(-SyncWindowMinutes);
        while (true)
        {
            var bucket = _usageByUserAndService.GetOrAdd(key, _ => new Bucket());
            lock (bucket.SyncRoot)
            {
                if (bucket.Removed)
                {
                    continue;
                }

                bucket.Events.RemoveAll(item => item.OccurredAt < cutoff);
                bucket.Events.Add(new UsageEvent(now, songsSynced));
                break;
            }
        }

        SweepExpiredBucketsIfDue(now, cutoff);
    }

    private int GetSongsSyncedInWindow(int userId, string service, DateTimeOffset now)
    {
        var key = BuildKey(userId, service);
        if (!_usageByUserAndService.TryGetValue(key, out var bucket))
        {
            return 0;
        }

        var cutoff = now.AddMinutes(-SyncWindowMinutes);
        lock (bucket.SyncRoot)
        {
            if (bucket.Removed)
            {
                return 0;
            }

            bucket.Events.RemoveAll(item => item.OccurredAt < cutoff);
            if (bucket.Events.Count == 0)
            {
                bucket.Removed = true;
                _usageByUserAndService.TryRemove(new KeyValuePair<string, Bucket>(key, bucket));
                return 0;
            }

            return bucket.Events.Sum(item => item.SongsSynced);
        }
    }

    private void SweepExpiredBucketsIfDue(DateTimeOffset now, DateTimeOffset cutoff)
    {
        var nowTicks = now.UtcTicks;
        var lastSweep = Interlocked.Read(ref _lastSweepTicksUtc);
        var sweepIntervalTicks = TimeSpan.FromMinutes(SyncWindowMinutes).Ticks;
        if (lastSweep != 0 && nowTicks - lastSweep < sweepIntervalTicks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastSweepTicksUtc, nowTicks, lastSweep) != lastSweep)
        {
            return;
        }

        foreach (var entry in _usageByUserAndService)
        {
            var bucket = entry.Value;
            lock (bucket.SyncRoot)
            {
                if (bucket.Removed)
                {
                    continue;
                }

                bucket.Events.RemoveAll(item => item.OccurredAt < cutoff);
                if (bucket.Events.Count == 0)
                {
                    bucket.Removed = true;
                    _usageByUserAndService.TryRemove(entry);
                }
            }
        }
    }

    private static string BuildKey(int userId, string service) => $"{userId}:{service}";
}

