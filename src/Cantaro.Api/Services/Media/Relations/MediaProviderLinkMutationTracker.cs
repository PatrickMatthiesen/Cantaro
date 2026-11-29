using System.Collections.Concurrent;

namespace Cantaro.Api.Services;

/// <summary>
/// Tracks manual provider identity removals and replacements in memory so
/// in-flight relation graph fetches started before a mutation do not recreate
/// a removed downstream identity on a new catalog title.
/// </summary>
public sealed class MediaProviderLinkMutationTracker
{
    private const int PruneThreshold = 4096;
    private long _version;
    private readonly ConcurrentDictionary<(string Provider, string ExternalId), long> _removedVersions = new();

    public long CurrentVersion => Volatile.Read(ref _version);

    public void RecordRemoval(string provider, string externalId)
    {
        var normalizedProvider = provider.Trim().ToLowerInvariant();
        var normalizedExternalId = externalId.Trim();
        if (normalizedProvider.Length == 0 || normalizedExternalId.Length == 0)
        {
            return;
        }

        var version = Interlocked.Increment(ref _version);
        _removedVersions[(normalizedProvider, normalizedExternalId)] = version;
        if (_removedVersions.Count > PruneThreshold)
        {
            var cutoff = version - PruneThreshold;
            foreach (var entry in _removedVersions)
            {
                if (entry.Value <= cutoff)
                {
                    _removedVersions.TryRemove(entry);
                }
            }
        }
    }

    public bool HasRemovalSince(string provider, IEnumerable<string> externalIds, long version)
    {
        if (CurrentVersion == version)
        {
            return false;
        }

        var normalizedProvider = provider.Trim().ToLowerInvariant();
        foreach (var externalId in externalIds)
        {
            var normalizedExternalId = externalId.Trim();
            if (normalizedExternalId.Length > 0
                && _removedVersions.TryGetValue((normalizedProvider, normalizedExternalId), out var removedAt)
                && removedAt > version)
            {
                return true;
            }
        }

        return false;
    }
}
