using Cantaro.Api.Configuration;
using Microsoft.Extensions.Options;

namespace Cantaro.Api.Services;

public sealed class MusicSyncJobWorker(
    IServiceScopeFactory serviceScopeFactory,
    IOptions<MusicSyncJobWorkerOptions> options,
    IConfiguration configuration,
    ILogger<MusicSyncJobWorker> logger) : BackgroundService
{
    private readonly IServiceScopeFactory _serviceScopeFactory = serviceScopeFactory;
    private readonly MusicSyncJobWorkerOptions _options = options.Value;
    private readonly ILogger<MusicSyncJobWorker> _logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (configuration.GetValue("MusicPlaylistSync:Enabled", true))
                {
                    using var scope = _serviceScopeFactory.CreateScope();
                    var processor = scope.ServiceProvider.GetRequiredService<MusicSyncJobProcessor>();
                    if (await processor.ProcessNextAsync(stoppingToken)) continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Music sync job worker failed while checking queued work.");
            }

            await Task.Delay(_options.IdleDelay, stoppingToken);
        }
    }
}
