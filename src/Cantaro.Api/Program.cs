using Amazon.Runtime;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Middleware;
using Cantaro.Api.Services;
using Cantaro.Api.Services.Lyrics;
using Cantaro.Api.Services.Spotify;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);
var authenticationOptions = builder.Configuration.GetSection(AuthenticationOptions.SectionName)
    .Get<AuthenticationOptions>() ?? new AuthenticationOptions();
builder.Services.AddOptions<AuthenticationOptions>()
    .Bind(builder.Configuration.GetSection(AuthenticationOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<AuthenticationOptions>, AuthenticationOptionsValidator>();
builder.Services.AddScoped<GoogleAuthService>();
ProductionHostFilteringConfiguration.Configure(builder.Configuration, builder.Environment.IsProduction());
var extensionAuthOptions = builder.Configuration
    .GetSection(ExtensionAuthOptions.SectionName)
    .Get<ExtensionAuthOptions>() ?? new ExtensionAuthOptions();
var extensionJwtSigningKey = ExtensionAuthSigningKeyResolver.ResolveSigningKey(extensionAuthOptions);

// Add service defaults & Aspire client integrations.
builder.AddServiceDefaults();
builder.Services.PostConfigure<OpenTelemetry.Instrumentation.AspNetCore.AspNetCoreTraceInstrumentationOptions>(options =>
{
    var existingFilter = options.Filter;
    options.Filter = context =>
        !context.Request.Path.StartsWithSegments(AioStreamsWatchState.Route)
        && (existingFilter?.Invoke(context) ?? true);
});

// Add PostgreSQL database context via Aspire defaults.
builder.Configuration.ConfigurePostgresConnection("cantaro-db");
builder.AddNpgsqlDbContext<ApplicationDbContext>(connectionName: "cantaro-db");
builder.AddGarageBucket("avatars", configureClient: config =>
    config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED);

// Add Data Protection for auth cookies and token encryption.
builder.Services
    .AddDataProtection()
    .SetApplicationName("Cantaro")
    .PersistKeysToDbContext<ApplicationDbContext>();

builder.Services.AddHttpContextAccessor();
builder.Services.Configure<FrontendUrlOptions>(builder.Configuration.GetSection(FrontendUrlOptions.SectionName));
builder.Services
    .AddOptions<SpotifyOptions>()
    .Bind(builder.Configuration.GetSection(SpotifyOptions.SectionName));
builder.Services
    .AddOptions<ExtensionAuthOptions>()
    .Bind(builder.Configuration.GetSection(ExtensionAuthOptions.SectionName))
    .ValidateDataAnnotations();
builder.Services
    .AddOptions<TrackMatchingOptions>()
    .Bind(builder.Configuration.GetSection(TrackMatchingOptions.SectionName))
    .ValidateDataAnnotations();
builder.Services
    .AddOptions<MusicSyncJobWorkerOptions>()
    .Bind(builder.Configuration.GetSection(MusicSyncJobWorkerOptions.SectionName))
    .ValidateDataAnnotations();
builder.Services
    .AddOptions<AniListOptions>()
    .Bind(builder.Configuration.GetSection(AniListOptions.SectionName));
builder.Services
    .AddOptions<MyAnimeListOptions>()
    .Bind(builder.Configuration.GetSection(MyAnimeListOptions.SectionName));
builder.Services
    .AddOptions<SimklOptions>()
    .Bind(builder.Configuration.GetSection(SimklOptions.SectionName));
builder.Services
    .AddOptions<AnimeScheduleOptions>()
    .Bind(builder.Configuration.GetSection(AnimeScheduleOptions.SectionName));
builder.Services
    .AddOptions<AioStreamsOptions>()
    .Bind(builder.Configuration.GetSection(AioStreamsOptions.SectionName))
    .Validate(AioStreamsOptions.HasValidBaseUrl,
        "AioStreams:BaseUrl must be empty or an absolute HTTPS URL without credentials, a query, or a fragment.")
    .ValidateOnStart();
builder.Services
    .AddOptions<LyricsOptions>()
    .Bind(builder.Configuration.GetSection(LyricsOptions.SectionName))
    .ValidateDataAnnotations();

// Register custom services
builder.Services.AddScoped<TokenEncryptionService>();
builder.Services.AddScoped<YouTubeService>();
builder.Services.AddScoped<YouTubePlaylistSyncService>();
builder.Services.AddScoped<PlaylistCanonicalReconciliationService>();
builder.Services.AddScoped<IPlatformService, YouTubePlatformService>();
builder.Services.AddSpotifyApiClient();
builder.Services.AddSingleton<ISpotifyRetryDelay, SpotifyRetryDelay>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<SpotifyTokenManager>();
builder.Services.AddSingleton<SpotifyCatalogTokenCache>();
builder.Services.AddScoped<SpotifyCatalogTokenProvider>();
builder.Services.AddSingleton<SpotifySearchCache>();
builder.Services.AddScoped<SpotifyService>();
builder.Services.AddScoped<SpotifyPlaylistSyncService>();
builder.Services.AddScoped<TrackIdentityResolver>();
builder.Services.AddScoped<SpotifyTrackResolver>();
builder.Services.AddScoped<IPlatformService, SpotifyPlatformService>();
builder.Services.AddScoped<IPlatformRegistry, PlatformRegistry>();
builder.Services.AddScoped<IMediaProviderRegistry, MediaProviderRegistry>();
builder.Services.AddScoped<IFrontendUrlResolver, FrontendUrlResolver>();
builder.Services.AddMusicBrainzQueryClient();
builder.Services.AddAniListApiClient();
builder.Services.AddScoped<IAniListAvailabilityEnricher, AniListAvailabilityEnricher>();
builder.Services.AddMyAnimeListApiClient();
builder.Services.AddSimklApiClient();
builder.Services.AddMemoryCache();
var aioStreamsHttpClient = builder.Services.AddHttpClient(AioStreamsAnimeEnricher.HttpClientName, client =>
{
    client.Timeout = AioStreamsAnimeEnricher.RequestTimeout;
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Cantaro/1.0 (+https://github.com/PatrickMatthiesen/Cantaro)");
});
#pragma warning disable EXTEXP0001 // Use the enricher's shared deadline without the default retries.
aioStreamsHttpClient.RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
builder.Services.AddSingleton<AioStreamsAnimeEnricher>();
builder.Services.AddSingleton<IAioStreamsAnimeEnricher>(services => services.GetRequiredService<AioStreamsAnimeEnricher>());
builder.Services.AddHttpClient<AnimeScheduleApiClient>();
builder.Services.AddHttpClient("lrclib", (serviceProvider, client) =>
{
    var options = serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<LyricsOptions>>().Value;
    client.BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/");
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Cantaro/1.0 (+https://github.com/PatrickMatthiesen/Cantaro)");
});
builder.Services.AddSingleton<LyricsProviderCache>();
builder.Services.AddSingleton<ILyricsProvider, LrclibLyricsProvider>();
builder.Services.AddScoped<LyricsService>();
builder.Services.AddScoped<IMediaProvider, AniListMediaProvider>();
builder.Services.AddScoped<IMediaProvider, MyAnimeListMediaProvider>();
builder.Services.AddScoped<IMediaProvider, SimklMediaProvider>();
builder.Services.AddScoped<MediaLibraryImportService>();
builder.Services.AddScoped<MediaProviderInitialSyncService>();
builder.Services.AddSingleton<MediaProviderInitialSyncGate>();
builder.Services.AddSingleton<MediaProviderLinkMutationTracker>();
builder.Services.AddScoped<MediaTitleRelationSyncService>();
builder.Services.AddScoped<MediaFranchiseGraphService>();
builder.Services.AddSingleton<MediaRelationGraphRefreshQueue>();
builder.Services.AddScoped<AnimeScheduleAvailabilitySyncService>();
builder.Services.AddSingleton<MediaLibraryImportQueue>();
builder.Services.AddSingleton<MediaLibraryEventHub>();
builder.Services.AddScoped<MediaLibraryQueryService>();
builder.Services.AddScoped<MediaLibraryLinkService>();
builder.Services.AddScoped<MusicLibraryQueryService>();
builder.Services.AddScoped<CantaroSearchService>();
builder.Services.AddScoped<MediaCatalogCanonicalizationService>();
builder.Services.AddSingleton<MediaProviderSearchCache>();
builder.Services.AddScoped<MediaProviderOperationProcessor>();
builder.Services.AddScoped<MediaObservationMatchingService>();
builder.Services.AddScoped<MediaObservationRetentionService>();
builder.Services.AddScoped<MediaObservationLifecycleService>();
builder.Services.AddScoped<MediaProviderSeasonMappingService>();
builder.Services.AddScoped<MediaObservationProgressService>();
builder.Services.AddScoped<MediaEpisodeIdentityService>();
builder.Services.AddScoped<ITrackMetadataSearchProvider, SpotifySearchProvider>();
builder.Services.AddScoped<ITrackMetadataSearchProvider, MusicBrainzSearchProvider>();
builder.Services.AddScoped<ProviderCatalogStore>();
builder.Services.AddScoped<ProviderCatalogAcquisition>();
builder.Services.AddScoped<TrackMatchingService>();
builder.Services.AddScoped<SongGroupingSuggestionService>();
builder.Services.AddScoped<TrackMatchQueue>();
builder.Services.AddSingleton<MusicSyncThrottleService>();
builder.Services.AddScoped<MusicSyncJobProcessor>();
builder.Services.AddSingleton<MusicSyncJobEvents>();
builder.Services.AddSingleton<MusicSyncJobWakeup>();
builder.Services.AddScoped<OutboundPlaylistSyncService>();
builder.Services.AddScoped<PlaylistSyncCoordinator>();
builder.Services.AddScoped<PlaylistLinkLifecycleService>();
builder.Services.AddScoped<PlaylistUnmatchedReviewService>();
builder.Services.AddScoped<IPlaylistSyncProvider, YouTubePlaylistSyncProvider>();
builder.Services.AddScoped<IPlaylistSyncProvider, SpotifyPlaylistSyncProvider>();
builder.Services.AddSingleton<PlaylistSyncWakeup>();
builder.Services.AddHostedService<PlaylistSyncScheduler>();
builder.Services.AddScoped<IPlaylistWriter, YouTubePlaylistWriter>();
builder.Services.AddScoped<IPlaylistWriter, SpotifyPlaylistWriter>();
builder.Services.AddHostedService<MusicSyncJobWorker>();
if (builder.Configuration.GetValue("TrackMatching:WorkerEnabled", true))
    builder.Services.AddHostedService<TrackMatchingWorker>();
builder.Services.AddHostedService<MediaProviderOperationWorker>();
builder.Services.AddHostedService<MediaObservationRetentionWorker>();
builder.Services.AddHostedService<MediaLibraryImportWorker>();
builder.Services.AddHostedService<MediaRelationGraphRefreshWorker>();
builder.Services.AddHostedService<AnimeScheduleAvailabilityRefreshWorker>();
builder.Services.AddScoped<ExtensionAuthorizationCodeStore>();
builder.Services.AddScoped<ExtensionAuthService>();
builder.Services.AddSingleton<IAvatarStore, S3AvatarStore>();
builder.Services.AddTurnstile(builder.Configuration);
TrustedProxyConfiguration.Configure(builder.Services, builder.Configuration);
builder.Services.AddRateLimiter(ApiRateLimitingConfiguration.Configure);

builder.Services.AddIdentityApiEndpoints<User>(c =>
{
    // Allow passphrases without composition rules; keep short seeded passwords development-only.
    c.Password.RequireDigit = false;
    c.Password.RequireLowercase = false;
    c.Password.RequireUppercase = false;
    c.Password.RequireNonAlphanumeric = false;
    c.Password.RequiredLength = builder.Environment.IsDevelopment() ? 6 : 15;
    c.Password.RequiredUniqueChars = 1;

    // User settings
    c.User.RequireUniqueEmail = true;

    // Sign in settings
    c.SignIn.RequireConfirmedEmail = false;
    c.SignIn.RequireConfirmedAccount = false;
}).AddEntityFrameworkStores<ApplicationDbContext>();

builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultScheme = "CantaroApi";
        options.DefaultAuthenticateScheme = "CantaroApi";
        options.DefaultChallengeScheme = "CantaroApi";
    })
    .AddCantaroGoogle(authenticationOptions)
    .AddPolicyScheme("CantaroApi", "Cantaro API authentication", options =>
    {
        options.ForwardDefaultSelector = context =>
        {
            var authorization = context.Request.Headers.Authorization.ToString();
            var hasSseAccessToken = context.Request.Path.StartsWithSegments("/api/media/providers")
                && context.Request.Path.Value?.EndsWith("/import/events", StringComparison.OrdinalIgnoreCase) == true
                && context.Request.Query.ContainsKey("access_token");

            return authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || hasSseAccessToken
                ? JwtBearerDefaults.AuthenticationScheme
                : IdentityConstants.ApplicationScheme;
        };
    })
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = extensionAuthOptions.JwtIssuer,
            ValidateAudience = true,
            ValidAudience = extensionAuthOptions.JwtAudience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(extensionJwtSigningKey)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
            NameClaimType = System.Security.Claims.ClaimTypes.Name,
            RoleClaimType = System.Security.Claims.ClaimTypes.Role
        };
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                if (context.Request.Path.StartsWithSegments("/api/media/providers")
                    && context.Request.Path.Value?.EndsWith("/import/events", StringComparison.OrdinalIgnoreCase) == true
                    && context.Request.Query.TryGetValue("access_token", out var accessToken))
                {
                    context.Token = accessToken;
                }

                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization();

builder.Services.ConfigureApplicationCookie(options =>
{
    // Makes the cookie last 14 days
    options.ExpireTimeSpan = TimeSpan.FromDays(14);
    options.SlidingExpiration = true;

    // options.LoginPath = "/api/identity/login";
    // options.LogoutPath = "/api/identity/logout";
    // options.SessionStore = 
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    if (builder.Environment.IsProduction())
    {
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    }

    options.Events.OnRedirectToLogin = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    };

    options.Events.OnRedirectToAccessDenied = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }

        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    };
});

// Add controllers
builder.Services.AddControllers();

// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

// Add CORS for frontend communication
builder.Services.AddCors(options =>
{
    options.AddPolicy(AioStreamsWatchState.ManifestCorsPolicy, policy => policy.AllowAnyOrigin().WithMethods("GET"));
    options.AddDefaultPolicy(policy =>
    {
        var frontendOptions = builder.Configuration
            .GetSection(FrontendUrlOptions.SectionName)
            .Get<FrontendUrlOptions>() ?? new FrontendUrlOptions();
        var allowedOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var frontendUrl = builder.Configuration["services:web:http:0"]
            ?? builder.Configuration["services:web:https:0"]
            ?? builder.Configuration["services:web:0"]
            ?? builder.Configuration[$"{FrontendUrlOptions.SectionName}:BaseUrl"];

        if (!string.IsNullOrWhiteSpace(frontendUrl))
        {
            allowedOrigins.Add(frontendUrl.TrimEnd('/'));
        }

        foreach (var trustedOrigin in frontendOptions.TrustedOrigins)
        {
            if (!string.IsNullOrWhiteSpace(trustedOrigin))
            {
                allowedOrigins.Add(trustedOrigin.TrimEnd('/'));
            }
        }

        if (allowedOrigins.Count > 0 || frontendOptions.TrustLoopbackOrigins
            || frontendOptions.TrustedHostSuffixes.Any(suffix => !string.IsNullOrWhiteSpace(suffix)))
        {
            policy.SetIsOriginAllowed(origin => IsTrustedFrontendOrigin(origin, allowedOrigins, frontendOptions))
                .AllowAnyMethod()
                .AllowAnyHeader()
                .AllowCredentials();
            return;
        }

        if (!builder.Environment.IsDevelopment())
        {
            Console.WriteLine("WARNING: No trusted frontend origin configured. Same-origin requests will still work, but cross-origin frontend access requires Aspire service references or Frontend:BaseUrl.");
        }

        policy.AllowAnyMethod()
            .AllowAnyHeader();
    });
});

var app = builder.Build();

// Configure the HTTP request pipeline.
app.MapDefaultEndpoints();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseForwardedHeaders();
app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseHttpsRedirection();
var hasWebRoot = Directory.Exists(app.Environment.WebRootPath);
if (hasWebRoot)
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
}

app.UseRouting();
app.UseCors();
app.UseAuthentication();
app.UseRateLimiter();
app.UseMiddleware<AuthenticationModeGuardMiddleware>();
app.UseTurnstileProtection();
app.UseAuthorization();

app.MapControllers();

// Prefix all Identity API endpoints with /api to hit the vite proxy
app.MapGroup("/api").MapIdentityApi<User>();
if (hasWebRoot)
{
    app.MapFallbackToFile("index.html");
}

if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
    await DevelopmentUserSeeder.SeedAsync(userManager, app.Environment, app.Configuration, app.Logger);
}

app.Run();

static bool IsTrustedFrontendOrigin(string origin, IReadOnlySet<string> allowedOrigins, FrontendUrlOptions options)
{
    if (string.IsNullOrWhiteSpace(origin) || !Uri.TryCreate(origin, UriKind.Absolute, out var uri))
    {
        return false;
    }

    if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
    {
        return false;
    }

    if (allowedOrigins.Contains(origin) || (options.TrustLoopbackOrigins && uri.IsLoopback))
    {
        return true;
    }

    foreach (var trustedOrigin in options.TrustedOrigins)
    {
        if (!Uri.TryCreate(trustedOrigin, UriKind.Absolute, out var trustedUri))
        {
            continue;
        }

        if (Uri.Compare(uri, trustedUri, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0)
        {
            return true;
        }
    }

    foreach (var suffix in options.TrustedHostSuffixes)
    {
        var normalizedSuffix = suffix.Trim();
        if (normalizedSuffix.StartsWith('.')
            ? uri.Host.EndsWith(normalizedSuffix, StringComparison.OrdinalIgnoreCase)
            : normalizedSuffix.Length > 0 && (uri.Host.Equals(normalizedSuffix, StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith($".{normalizedSuffix}", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
    }

    return false;
}
