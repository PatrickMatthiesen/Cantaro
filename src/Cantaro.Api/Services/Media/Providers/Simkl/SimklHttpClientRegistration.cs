using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;

namespace Cantaro.Api.Services;

public static class SimklHttpClientRegistration
{
    public static IHttpClientBuilder AddSimklApiClient(this IServiceCollection services)
    {
        services.TryAddSingleton<SimklTokenRefreshGate>();
        services.TryAddSingleton<SimklImportGate>();
        services.TryAddSingleton<SimklEpisodeCatalogCache>();
        var builder = services.AddHttpClient<SimklApiClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(60);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Cantaro/1.0 (+https://github.com/PatrickMatthiesen/Cantaro)");
        });
#pragma warning disable EXTEXP0001
        builder.RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
        return builder;
    }
}

public sealed class SimklImportGate
{
    private readonly MediaKeyedGate<int> _gate = new();
    public Task<IDisposable> AcquireAsync(int userId, CancellationToken cancellationToken) =>
        _gate.AcquireAsync(userId, cancellationToken);
}

public sealed class SimklTokenRefreshGate
{
    private readonly MediaKeyedGate<int> _gate = new();
    public Task<IDisposable> AcquireAsync(int accountId, CancellationToken cancellationToken) =>
        _gate.AcquireAsync(accountId, cancellationToken);
}
