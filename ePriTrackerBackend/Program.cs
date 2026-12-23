using ePriTrackerBackend.Extensions;
using ePriTrackerBackend.Hubs;
using ePriTrackerBackend.Localization;
using ePriTrackerBackend.Services.Notification;
using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping;
using ePriTrackerBackend.Scraping.LoadTest;
using ePriTrackerBackend.Services;
using ePriTrackerBackend.Services.Events;
using ePriTrackerBackend.Services.PriceCronJob;
using ePriTrackerBackend.Services.YouTube;
using ePriTrackerBackend.Services.Auth;
using Hangfire;
using Hangfire.SqlServer;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using System;
using System.Text;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// ==========================================
// 1. DATABASE
// ==========================================
builder.Services.AddDbContext<ePriTrackerContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("DBConnection")));

// ==========================================
// 2. AUTHENTICATION (JWT) & CORS
// ==========================================
// The JWT key comes from User Secrets (dev machine) / environment variables (server) – if missing, stop right away with instructions instead of a confusing login error.
// Dev machine without a key → one is generated and saved to User Secrets (no setup step needed – see SECRETS.md)
SecretsConfiguration.EnsureDevelopmentJwtKey(builder.Configuration, builder.Environment, SecretsConfiguration.UserSecretsPath<Program>());
var jwtSigningKey = SecretsConfiguration.GetJwtSigningKey(builder.Configuration);

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = builder.Configuration["JwtSettings:Issuer"],
        ValidAudience = builder.Configuration["JwtSettings:Audience"],
        IssuerSigningKey = new SymmetricSecurityKey(jwtSigningKey)
    };

    // SignalR (WebSocket) cannot send the Authorization header → the browser sends the JWT in the "access_token" query, accepted only on the hub path
    options.Events = new JwtBearerEvents
    {
        OnTokenValidated = ActiveUserJwtValidation.ValidateAsync,
        OnMessageReceived = context =>
        {
            var accessToken = context.Request.Query["access_token"];
            if (!string.IsNullOrEmpty(accessToken) && context.HttpContext.Request.Path.StartsWithSegments(NotificationHub.Path))
                context.Token = accessToken;
            return Task.CompletedTask;
        }
    };
});

// Only the configured frontend origins may call the API from a browser (see CorsConfiguration)
builder.Services.AddFrontendCors(builder.Configuration, builder.Environment);
// Compressed API responses (Brotli/Gzip, fastest level; not for /api/auth or the hub – see ResponseCompressionConfiguration)
builder.Services.AddApiResponseCompression();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("auth", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    // add product / track deal: 10 a minute per user by default ("Tracking:PermitPerMinute" – raised only by the load test run)
    options.AddTrackPolicy(builder.Configuration.GetValue<int?>("Tracking:PermitPerMinute") ?? TrackRateLimit.PermitPerMinute);
});

// ==========================================
// 3. REPOSITORIES & SERVICES (DI)
// ==========================================
builder.Services.AddScraping();             // Telemetry, e-commerce platforms (Strategy), platform resolver
builder.Services.AddLoadTestPlatform(builder.Configuration); // fake store for k6 – only when "LoadTest:FakePlatform" = true (off by default)
builder.Services.AddRepositories();         // Database access
builder.Services.AddApplicationServices();  // Business logic, notifications + Hangfire job entry points
builder.Services.AddGoldenSignals(builder.Configuration); // Admin "Golden Signals" tab: latency, traffic, errors, saturation of the last hour (in memory)
// Localization: the "message" returned to the FE is translated by Accept-Language (en by default, vi) – translations in Resources/SharedMessages.vi.resx
builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");
builder.Services.AddControllers(options => options.Filters.Add<LocalizeMessageFilter>());

// Realtime notification bell: SignalR hub + signal publisher (NotificationService calls it after saving a notification)
builder.Services.AddSignalR();
builder.Services.AddSingleton<INotificationPublisher, SignalRNotificationPublisher>();

// ==========================================
// 4. HANGFIRE
// ==========================================
builder.Services.AddHangfire(config => config
    .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
    .UseSimpleAssemblyNameTypeSerializer()
    .UseRecommendedSerializerSettings()
    .UseSqlServerStorage(builder.Configuration.GetConnectionString("DBConnection"), new SqlServerStorageOptions
    {
        CommandBatchMaxTimeout = TimeSpan.FromMinutes(5),
        SlidingInvisibilityTimeout = TimeSpan.FromMinutes(5),
        QueuePollInterval = TimeSpan.Zero,
        UseRecommendedIsolationLevel = true,
        DisableGlobalLocks = true
    }));
builder.Services.AddMemoryCache();
builder.Services.AddHangfireServer();

// ==========================================
// 5. SWAGGER
// ==========================================
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo { Title = "ePriTracker API", Version = "v1" });

    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "Bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Enter your JWT token directly below (do not type 'Bearer ')."
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});

var app = builder.Build();

// ==========================================
// 6. PIPELINE & MIDDLEWARE
// ==========================================
app.UseGoldenSignals(); // first, so each request's measured time covers all the middleware below

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}
else
{
    // Browsers remember to use HTTPS only for this site (served behind HTTPS on the server)
    app.UseHsts();
}

app.UseApiResponseCompression();
app.UseHttpsRedirection();
app.UseCors(CorsConfiguration.PolicyName);

// Request text language (UICulture) comes from the Accept-Language header (sent by the FE EN | VI switch); unknown/missing → English.
// ONLY UICulture changes: Culture (number/date formats used while scraping and parsing prices) stays as before, independent of the user.
var serverCulture = System.Globalization.CultureInfo.CurrentCulture;
var uiCultures = new[] { new System.Globalization.CultureInfo("en"), new System.Globalization.CultureInfo("vi") };
app.UseRequestLocalization(new RequestLocalizationOptions
{
    DefaultRequestCulture = new Microsoft.AspNetCore.Localization.RequestCulture(serverCulture, uiCultures[0]),
    SupportedCultures = new[] { serverCulture },
    SupportedUICultures = uiCultures
});

app.UseAuthentication();
// After authentication: the "track" policy is partitioned by the signed-in user ("auth" is per IP, unaffected by the position)
app.UseRateLimiter();
app.UseAuthorization();

// Hangfire dashboard (URL: https://localhost:<port>/hangfire) – dev machines only. Its default filter trusts "local" requests,
// and behind a reverse proxy every request looks local, so it is not exposed on servers (the Admin page shows the job status).
if (app.Environment.IsDevelopment())
    app.UseHangfireDashboard();

// ==========================================
// 7. TIME ZONE & HANGFIRE JOBS
// ==========================================
// Get the Vietnam time zone safely on both Windows and Linux/Docker
TimeZoneInfo vietnamTz;
try
{
    vietnamTz = TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh");
}
catch (TimeZoneNotFoundException)
{
    vietnamTz = TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time");
}

// Convert the current UTC time to Vietnam time
var utcNow = DateTimeOffset.UtcNow;
var startTime = TimeZoneInfo.ConvertTime(utcNow, vietnamTz);

// Job registration goes through the DI services, not the static RecurringJob/BackgroundJob API: the static API only works
// once something has set JobStorage.Current (the dashboard did that), and the dashboard is off on servers.
var recurringJobs = app.Services.GetRequiredService<IRecurringJobManager>();
var backgroundJobs = app.Services.GetRequiredService<IBackgroundJobClient>();

// 1. Adaptive price job by tier (picks the batch of due products every minute)
recurringJobs.AddOrUpdate<IPriceCrawlerWorker>(
    "adaptive-price-crawler-job",
    worker => worker.ProcessPendingProductsAsync(CancellationToken.None),
    Cron.Minutely(),
    new RecurringJobOptions { TimeZone = vietnamTz }
);

// 2. Removed legacy jobs – delete them from the Hangfire DB of any machine that still has them (class deleted → "Could not load type" on every run):
//    prices: replaced by the tier job above; suggestions: scraped when the user opens the detail page (SuggestionService), not in the background
recurringJobs.RemoveIfExists("update-prices-job");
recurringJobs.RemoveIfExists("update-suggestions-job");

// 3. Event cache
recurringJobs.AddOrUpdate<IEventCacheService>(
    "refresh-event-cache-job",
    service => service.RefreshLiveEventProductsCacheAsync(),
    "*/30 * * * *",
    new RecurringJobOptions { TimeZone = vietnamTz }
);
backgroundJobs.Enqueue<IEventCacheService>(service => service.RefreshLiveEventProductsCacheAsync());

// 4. Auto-published event sync
recurringJobs.AddOrUpdate<IAutoEventSyncService>(
    "sync-auto-events-job",
    service => service.SyncAllAsync(CancellationToken.None),
    "*/15 * * * *",
    new RecurringJobOptions { TimeZone = vietnamTz }
);
backgroundJobs.Enqueue<IAutoEventSyncService>(service => service.SyncAllAsync(CancellationToken.None));

app.MapControllers();
app.MapHub<NotificationHub>(NotificationHub.Path);

app.Run();