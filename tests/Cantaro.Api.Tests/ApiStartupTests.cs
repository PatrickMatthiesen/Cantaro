using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class ApiStartupTests
{
    private const string ApiOrigin = "https://cantaro.test";
    private const string FrontendOrigin = "https://frontend.cantaro.test";

    [PostgresFact]
    public async Task ProductionPipeline_FiltersHostsAndChallengesProtectedRoutesWithCors()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        await using var factory = new ApiFactory(schema.Db.Database.GetConnectionString()!);
        using var client = CreateClient(factory);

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

    private static HttpClient CreateClient(ApiFactory factory) => factory.CreateClient(new()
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
                    ["ConnectionStrings:avatars"] =
                        "ServiceUrl=http://127.0.0.1:1;AccessKeyId=test;SecretAccessKey=test;Region=us-east-1;BucketName=test",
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
}
