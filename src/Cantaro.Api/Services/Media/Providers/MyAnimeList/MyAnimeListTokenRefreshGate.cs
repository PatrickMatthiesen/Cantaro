namespace Cantaro.Api.Services;

public sealed class MyAnimeListTokenRefreshGate
{
    private readonly MediaKeyedGate<int> _gate = new();
    public Task<IDisposable> AcquireAsync(int accountId, CancellationToken cancellationToken) =>
        _gate.AcquireAsync(accountId, cancellationToken);
}
