using System.Net;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Cantaro.Api.Data;
using Cantaro.Api.Services;
using Cantaro.Api.Services.Spotify;
using Garage.Client;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class ApiStartupTests
{
    private const string ApiOrigin = "https://cantaro.test";
    private const string FrontendOrigin = "https://frontend.cantaro.test";
    private const string AvatarConnectionString =
        "ServiceUrl=http://127.0.0.1:1;AccessKeyId=test;SecretAccessKey=test;Region=garage;ForcePathStyle=true;BucketName=cantaro-avatars";

    [PostgresFact]
    public async Task ProductionPipeline_FiltersHostsAndChallengesProtectedRoutesWithCors()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        await using var factory = new ApiFactory(schema.Db.Database.GetConnectionString()!);
        using var client = CreateClient(factory);

        await AssertProfileMiddlewareAsync(client);
    }

    [PostgresFact]
    public async Task ProductionPipeline_RateLimitsLoginBeforeEndpointExecution()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        await using var factory = new ApiFactory(schema.Db.Database.GetConnectionString()!);
        using var client = CreateClient(factory);

        for (var attempt = 0; attempt < 11; attempt++)
        {
            using var invalidJson = new StringContent("{", Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("/api/login", invalidJson);
            Assert.Equal(attempt < 10 ? HttpStatusCode.BadRequest : HttpStatusCode.TooManyRequests,
                response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                Assert.NotNull(response.Headers.RetryAfter);
        }
    }

    [Fact]
    public async Task ProductionPipeline_ResolvesCoreServicesAndRunsMiddlewareWithPortableDatabase()
    {
        var connectionString = $"Data Source=cantaro-startup-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var sentinel = new SqliteConnection(connectionString);
        await sentinel.OpenAsync();
        await using var factory = new PortableApiFactory(options => options.UseSqlite(connectionString));
        using var client = CreateClient(factory);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            Assert.IsType<S3AvatarStore>(services.GetRequiredService<IAvatarStore>());
            var avatars = services.GetRequiredKeyedService<GarageBucket>("avatars");
            Assert.Equal("cantaro-avatars", avatars.BucketName);
            var config = Assert.IsType<AmazonS3Config>(avatars.Client.Config);
            Assert.True(config.ForcePathStyle);
            Assert.Equal(RequestChecksumCalculation.WHEN_REQUIRED, config.RequestChecksumCalculation);
            Assert.NotNull(services.GetRequiredService<OutboundPlaylistSyncService>());
            Assert.NotNull(services.GetRequiredService<PlaylistSyncCoordinator>());
            Assert.NotNull(services.GetRequiredService<MusicSyncJobProcessor>());
            Assert.NotNull(services.GetRequiredService<SpotifyCooldown>());
            Assert.Equal(["spotify", "youtube"], services.GetServices<IPlaylistWriter>()
                .Select(writer => writer.PlatformId).Order(StringComparer.Ordinal).ToArray());
            Assert.NotNull(services.GetRequiredService<IPlatformRegistry>().GetRequired("youtube"));
            Assert.NotNull(services.GetRequiredService<IPlatformRegistry>().GetRequired("spotify"));
        }

        await AssertProfileMiddlewareAsync(client);
    }

    private static async Task AssertProfileMiddlewareAsync(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/profile");
        request.Headers.Add("Origin", FrontendOrigin);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(FrontendOrigin, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal("true", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Credentials")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));

        using var wrongHost = new HttpRequestMessage(HttpMethod.Get, "/api/profile");
        wrongHost.Headers.Host = "other.test";
        using var rejected = await client.SendAsync(wrongHost);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) => factory.CreateClient(new()
    {
        BaseAddress = new Uri(ApiOrigin),
        AllowAutoRedirect = false,
        HandleCookies = false
    });

    private sealed class ApiFactory(string connectionString) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:cantaro-db"] = connectionString,
                    ["ConnectionStrings:avatars"] = AvatarConnectionString,
                    ["Frontend:HttpsBaseUrl"] = ApiOrigin,
                    ["Frontend:BaseUrl"] = FrontendOrigin,
                    ["Frontend:TrustedOrigins:0"] = FrontendOrigin,
                    ["Authentication:Mode"] = "Local",
                    ["ExtensionAuth:JwtSigningKey"] = "cantaro-startup-fixture-key-32-bytes",
                    ["Turnstile:Mode"] = "Disabled"
                }));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Production);
            builder.ConfigureServices(services => services.RemoveAll<IHostedService>());
        }
    }

    private sealed class PortableApiFactory(
        Action<DbContextOptionsBuilder> configureDatabase,
        string authenticationMode = "Local",
        Action<IServiceCollection>? configureServices = null) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:cantaro-db"] = "Host=127.0.0.1;Database=cantaro_test;Username=postgres;Password=unused",
                    ["ConnectionStrings:avatars"] = AvatarConnectionString,
                    ["Frontend:HttpsBaseUrl"] = ApiOrigin,
                    ["Frontend:BaseUrl"] = FrontendOrigin,
                    ["Frontend:TrustedOrigins:0"] = FrontendOrigin,
                    ["Authentication:Mode"] = authenticationMode,
                    ["Authentication:Google:ClientId"] = "test-client",
                    ["Authentication:Google:ClientSecret"] = "test-secret",
                    ["ExtensionAuth:JwtSigningKey"] = "cantaro-startup-fixture-key-32-bytes",
                    ["Turnstile:Mode"] = "Disabled"
                }));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Production);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<IDbContextOptionsConfiguration<ApplicationDbContext>>();
                services.RemoveAll<DbContextOptions<ApplicationDbContext>>();
                services.RemoveAll<ApplicationDbContext>();
                services.AddDbContext<ApplicationDbContext>(configureDatabase);
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
                configureServices?.Invoke(services);
            });
        }
    }
}
