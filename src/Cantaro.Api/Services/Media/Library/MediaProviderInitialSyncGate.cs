namespace Cantaro.Api.Services;

public sealed class MediaProviderInitialSyncGate
{
    private readonly MediaKeyedGate<int> _gate = new();
    public Task<IDisposable> AcquireAsync(int userId, CancellationToken cancellationToken) =>
        _gate.AcquireAsync(userId, cancellationToken);
}
