using Microsoft.Extensions.Caching.Memory;

namespace Cantaro.Api.Services;

public sealed class SimklEpisodeCatalogCache : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 2048 });

    internal MediaProviderEpisodeCatalogSnapshot? Get(SimklIdentity id) =>
        _cache.Get<MediaProviderEpisodeCatalogSnapshot>(id);

    internal void Set(SimklIdentity id, MediaProviderEpisodeCatalogSnapshot snapshot) =>
        _cache.Set(id, snapshot, new MemoryCacheEntryOptions
        {
            Size = 1,
            AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1)
        });

    public void Dispose() => _cache.Dispose();
}
