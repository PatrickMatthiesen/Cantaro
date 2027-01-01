using System.Net;
using System.Net.Http.Json;
using Cantaro.Api.Controllers;
using Cantaro.Api.Models;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Net.Http.Headers;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class ApiStartupTests
{
    private const string GoogleEmail = "google-session@example.com";
    private const string GoogleSubject = "google-session-subject";
    private const string LocalPassword = "TestPassphraseForGoogleSession";
    private static readonly string ApplicationCookieName = ".AspNetCore." + IdentityConstants.ApplicationScheme;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GoogleLogin_IssuesPersistentCookieAndSlidesAfterHalfOfThirtyDays(bool returningUser)
    {
        var clock = CreateSessionClock();
        await using var factory = CreateGoogleSessionFactory(clock);
        using var client = CreateClient(factory);
        if (returningUser)
        {
            await CreateLinkedGoogleUserAsync(factory);
        }

        using var callback = await CompleteGoogleCallbackAsync(client, "/api/auth/google/login");
        Assert.Equal(FrontendOrigin + "/?authSuccess=login", callback.Headers.Location?.AbsoluteUri);
        var cookie = ReadCookie(callback, ApplicationCookieName);
        Assert.Equal(clock.GetUtcNow().AddDays(30), cookie.Expires);

        clock.Advance(TimeSpan.FromDays(16));
        using var activeSession = await SendAsync(client, HttpMethod.Get, "/api/auth/google/status", CookiePair(cookie));
        Assert.Equal(HttpStatusCode.OK, activeSession.StatusCode);
        Assert.True((await activeSession.Content.ReadFromJsonAsync<GoogleAuthStatusResponse>())!.Linked);
        var renewedCookie = ReadCookie(activeSession, ApplicationCookieName);
        Assert.Equal(clock.GetUtcNow().AddDays(30), renewedCookie.Expires);

        clock.Advance(TimeSpan.FromDays(15));
        using var pastOriginalExpiry = await SendAsync(client, HttpMethod.Get, "/api/auth/google/status", CookiePair(renewedCookie));
        Assert.Equal(HttpStatusCode.OK, pastOriginalExpiry.StatusCode);

        clock.Advance(TimeSpan.FromDays(16));
        using var expired = await SendAsync(client, HttpMethod.Get, "/api/auth/google/status", CookiePair(renewedCookie));
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GoogleReauthentication_PreservesCookiePersistenceAndExpiresProofAfterFiveMinutes(bool persistent)
    {
        var clock = CreateSessionClock();
        await using var factory = CreateGoogleSessionFactory(clock);
        using var client = CreateClient(factory);
        await CreateLinkedGoogleUserAsync(factory);
        var loginUrl = persistent ? "/api/login?useCookies=true" : "/api/login?useSessionCookies=true";
        using var login = await client.PostAsJsonAsync(loginUrl, new { email = GoogleEmail, password = LocalPassword });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var cookie = ReadCookie(login, ApplicationCookieName);
        Assert.Equal(persistent, cookie.Expires.HasValue);

        using var start = await SendAsync(client, HttpMethod.Post, "/api/auth/google/reauth", CookiePair(cookie),
            JsonContent.Create(new GoogleReauthRequest { ReturnUrl = "/settings" }));
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var reauth = await start.Content.ReadFromJsonAsync<GoogleAuthorizationUrlResponse>();
        using var callback = await CompleteGoogleCallbackAsync(client, reauth!.AuthorizationUrl, CookiePair(cookie));
        Assert.Equal(FrontendOrigin + "/settings?authSuccess=reauthenticate", callback.Headers.Location?.AbsoluteUri);
        var refreshedCookie = ReadCookie(callback, ApplicationCookieName);
        Assert.Equal(persistent, refreshedCookie.Expires.HasValue);

        using var fresh = await SendAsync(client, HttpMethod.Get, "/api/auth/google/status", CookiePair(refreshedCookie));
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        Assert.True((await fresh.Content.ReadFromJsonAsync<GoogleAuthStatusResponse>())!.Reauthenticated);

        clock.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        using var stale = await SendAsync(client, HttpMethod.Get, "/api/auth/google/status", CookiePair(refreshedCookie));
        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
        Assert.False((await stale.Content.ReadFromJsonAsync<GoogleAuthStatusResponse>())!.Reauthenticated);
    }

    private static FakeTimeProvider CreateSessionClock() =>
        new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

    private static PortableApiFactory CreateGoogleSessionFactory(FakeTimeProvider clock)
    {
        var databaseName = $"google-sessions-{Guid.NewGuid():N}";
        return new PortableApiFactory(options => options.UseInMemoryDatabase(databaseName), "Both", services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.Configure<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme, options => options.TimeProvider = clock);
            // Measure cookie renewal independently of security stamp validation.
            services.Configure<SecurityStampValidatorOptions>(options =>
            {
                options.TimeProvider = clock;
                options.ValidationInterval = TimeSpan.FromDays(30);
            });
            services.Configure<GoogleOptions>(GoogleDefaults.AuthenticationScheme, options =>
                options.Backchannel = new HttpClient(new SessionGoogleBackchannel()));
        });
    }

    private static async Task CreateLinkedGoogleUserAsync(PortableApiFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var user = new User { UserName = GoogleEmail, Email = GoogleEmail, EmailConfirmed = true };
        var created = await users.CreateAsync(user, LocalPassword);
        Assert.True(created.Succeeded, string.Join(", ", created.Errors.Select(error => error.Description)));
        var linked = await users.AddLoginAsync(user, new UserLoginInfo(GoogleDefaults.AuthenticationScheme, GoogleSubject, "Google"));
        Assert.True(linked.Succeeded, string.Join(", ", linked.Errors.Select(error => error.Description)));
    }

    private static async Task<HttpResponseMessage> CompleteGoogleCallbackAsync(HttpClient client, string challengeUrl, string? applicationCookie = null)
    {
        using var challenge = await SendAsync(client, HttpMethod.Get, challengeUrl, applicationCookie);
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        var authorize = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query);
        var callbackUrl = QueryHelpers.AddQueryString(authorize["redirect_uri"].ToString(), new Dictionary<string, string?>
        {
            ["code"] = "test-code",
            ["state"] = authorize["state"].ToString()
        });
        var correlation = Assert.Single(SetCookieHeaderValue.ParseList(challenge.Headers.GetValues("Set-Cookie").ToList()));
        using var external = await SendAsync(client, HttpMethod.Get, callbackUrl, CookiePair(correlation));
        Assert.Equal(HttpStatusCode.Redirect, external.StatusCode);
        Assert.Equal("/api/auth/google/callback", external.Headers.Location?.OriginalString);

        var externalCookie = CookiePair(ReadCookie(external, IdentityConstants.ExternalScheme));
        var cookies = applicationCookie is null ? externalCookie : $"{applicationCookie}; {externalCookie}";
        var callback = await SendAsync(client, HttpMethod.Get, "/api/auth/google/callback", cookies);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        return callback;
    }

    private static SetCookieHeaderValue ReadCookie(HttpResponseMessage response, string name) =>
        Assert.Single(SetCookieHeaderValue.ParseList(response.Headers.GetValues("Set-Cookie").ToList()),
            cookie => cookie.Name == name);

    private static string CookiePair(SetCookieHeaderValue cookie) => $"{cookie.Name}={cookie.Value}";

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, string? cookies,
        HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        if (cookies is not null)
        {
            request.Headers.Add("Cookie", cookies);
        }

        return await client.SendAsync(request);
    }

    private sealed class SessionGoogleBackchannel : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = request.Method == HttpMethod.Post
                ? """{"access_token":"test-token","token_type":"Bearer"}"""
                : $$"""{"id":"{{GoogleSubject}}","email":"{{GoogleEmail}}","verified_email":true}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
