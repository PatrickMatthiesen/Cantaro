using System.Net;
using System.Text;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Services;
using Cantaro.Api.Services.Spotify;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class SpotifyHttpClientRegistrationTests
{
    [PostgresFact]
    public async Task SpotifyCooldown_IsSharedAcrossTypedClients()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var handler = new PlaylistAppendHandler(HttpStatusCode.TooManyRequests);
        await using var provider = CreateProvider(schema, handler);
        var first = provider.GetRequiredService<SpotifyApiClient>();
        await using var scope = provider.CreateAsyncScope();
        var second = scope.ServiceProvider.GetRequiredService<SpotifyApiClient>();
        Assert.NotSame(first, second);

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            first.AddPlaylistItemsAsync("access-token", "playlist1", ["track1"], default));
        Assert.Equal(429, failure.StatusCode);

        // Clear the durable deadline so only the shared in-process cooldown can block the second client.
        var gate = await schema.Db.SpotifyApiGateStates.SingleAsync();
        Assert.True(gate.NotBefore > DateTimeOffset.UtcNow);
        gate.NotBefore = DateTimeOffset.MinValue;
        gate.NextRequestAt = DateTimeOffset.MinValue;
        await schema.Db.SaveChangesAsync();

        var blocked = await Assert.ThrowsAsync<PlatformApiException>(() =>
            second.AddPlaylistItemsAsync("access-token", "playlist1", ["track1"], default));
        Assert.Equal(429, blocked.StatusCode);
        Assert.Equal(1, handler.RequestCount);
    }

    [PostgresFact]
    public async Task SpotifyPlaylistAppend_IsNeverRetriedByDefaultHttpResilience()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var handler = new PlaylistAppendHandler(HttpStatusCode.ServiceUnavailable);
        await using var provider = CreateProvider(schema, handler);
        var apiClient = provider.GetRequiredService<SpotifyApiClient>();

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            apiClient.AddPlaylistItemsAsync(
                "access-token",
                "playlist1",
                ["track1"],
                CancellationToken.None));

        Assert.Equal(503, failure.StatusCode);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(["spotify:track:track1"], handler.AppliedUris);
    }

    [Fact]
    public async Task AddSpotifyApiClient_RegistersSharedCooldownAndDisablesAppendRetries()
    {
        var connectionString = $"Data Source=cantaro-spotify-reg-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var sentinel = new SqliteConnection(connectionString);
        await sentinel.OpenAsync();
        var handler = new PlaylistAppendHandler(HttpStatusCode.ServiceUnavailable);
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connectionString));
        services.AddLogging();
        services.Configure<SpotifyOptions>(_ => { });
        services.ConfigureHttpClientDefaults(client => client.AddStandardResilienceHandler());
        services.AddSingleton<ISpotifyRetryDelay, NoDelay>();
        services.AddSpotifyApiClient().ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var provider = services.BuildServiceProvider();
        await using (var initScope = provider.CreateAsyncScope())
            await initScope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();

        var cooldown = provider.GetRequiredService<SpotifyCooldown>();
        await using var scope = provider.CreateAsyncScope();
        Assert.Same(cooldown, scope.ServiceProvider.GetRequiredService<SpotifyCooldown>());
        var first = provider.GetRequiredService<SpotifyApiClient>();
        var second = scope.ServiceProvider.GetRequiredService<SpotifyApiClient>();
        Assert.NotSame(first, second);

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            first.AddPlaylistItemsAsync("access-token", "playlist1", ["track1"], CancellationToken.None));
        Assert.Equal(503, failure.StatusCode);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(["spotify:track:track1"], handler.AppliedUris);
    }

    [Fact]
    public void AddSpotifyApiClient_ValidatesRequestGateOptions()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Spotify:RequestGate:RequestInterval"] = "00:00:00"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSpotifyApiClient();
        using var provider = services.BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<SpotifyRequestGateOptions>>().Value);
    }

    private static ServiceProvider CreateProvider(PostgresTestSchema schema, HttpMessageHandler handler)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddDbContext<ApplicationDbContext>(options =>
            options.UseNpgsql(schema.Db.Database.GetConnectionString()));
        services.AddLogging();
        services.Configure<SpotifyOptions>(_ => { });
        services.ConfigureHttpClientDefaults(client => client.AddStandardResilienceHandler());
        services.AddSingleton<ISpotifyRetryDelay, NoDelay>();
        services.AddSpotifyApiClient().ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider();
    }

    private sealed class PlaylistAppendHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public List<string> AppliedUris { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/v1/playlists/playlist1/items", request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var json = System.Text.Json.JsonDocument.Parse(body);
            AppliedUris.AddRange(json.RootElement.GetProperty("uris")
                .EnumerateArray()
                .Select(uri => uri.GetString()!));
            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class NoDelay : ISpotifyRetryDelay
    {
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
