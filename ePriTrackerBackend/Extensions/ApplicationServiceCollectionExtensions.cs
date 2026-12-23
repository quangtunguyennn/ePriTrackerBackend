using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Hubs;
using ePriTrackerBackend.Services;
using ePriTrackerBackend.Services.Admin;
using ePriTrackerBackend.Services.Blog;
using ePriTrackerBackend.Services.Auth;
using ePriTrackerBackend.Services.Events;
using ePriTrackerBackend.Services.Notification;
using ePriTrackerBackend.Services.PriceCronJob;
using ePriTrackerBackend.Services.Products;
using ePriTrackerBackend.Services.Suggestions;
using ePriTrackerBackend.Services.YouTube;
using Microsoft.Extensions.Caching.Memory;

namespace ePriTrackerBackend.Extensions
{
    public static class ApplicationServiceCollectionExtensions
    {
        /// <summary>
        /// Repositories: database access only, sharing the scoped DbContext → <see cref="IUnitOfWork"/> saves once.
        /// </summary>
        public static IServiceCollection AddRepositories(this IServiceCollection services)
        {
            services.AddScoped<IUnitOfWork, EfUnitOfWork>();
            services.AddScoped<IUserRepository, UserRepository>();
            services.AddScoped<IAdminUserRepository, AdminUserRepository>();
            services.AddScoped<IProductRepository, ProductRepository>();
            services.AddScoped<ITrackedItemRepository, TrackedItemRepository>();
            services.AddScoped<ISuggestionRepository, SuggestionRepository>();
            services.AddScoped<IEventRepository, EventRepository>();
            services.AddScoped<IPriceHistoryRepository, PriceHistoryRepository>();
            services.AddScoped<IAdminRepository, AdminRepository>(); // read-only queries for the Admin page
            services.AddScoped<INotificationRepository, NotificationRepository>();
            return services;
        }

        /// <summary>
        /// Business services and Hangfire job entry points.
        /// </summary>
        public static IServiceCollection AddApplicationServices(this IServiceCollection services)
        {
            // Auth
            services.AddSingleton<IPasswordService, PasswordService>();
            services.AddSingleton<IJwtTokenService, JwtTokenService>();
            services.AddScoped<IAuthService, AuthService>();
            services.AddSingleton<ILoginAttemptTracker>(_ => new LoginAttemptTracker()); // per-account lockout, state shared by every request
            services.AddSingleton<IUserSessionStateCache, UserSessionStateCache>(); // account status checked on every signed-in request, cached 30 s
            services.AddScoped<IEmailVerificationService, EmailVerificationService>();
            services.AddScoped<IGoogleLoginService, GoogleLoginService>();
            services.AddScoped<IPasswordSetupService, PasswordSetupService>();
            services.AddScoped<IPasswordChangeService, PasswordChangeService>();
            services.AddSingleton<IGoogleCredentialValidator, GoogleCredentialValidator>();

            // Products & suggestions
            // One scrape + insert per new product link even when many users add it together (shared by every request)
            services.AddSingleton<NewProductGate>();
            services.AddScoped<IProductTrackingService, ProductTrackingService>();
            // Links that need the platform read first are added in the background (the request answers 202 at once, a bell notification follows)
            services.AddSingleton(sp => new TrackRequestQueue(
                sp.GetService<IConfiguration>()?.GetValue<int?>("Tracking:MaxPendingPerUser") ?? TrackRequestQueue.DefaultMaxPendingPerUser));
            services.AddHostedService<TrackRequestWorker>();
            services.AddSingleton<ISuggestionMatcher, SuggestionMatcher>(); // Suggestion algorithm, stateless
            services.AddSingleton<ISuggestionFinder, SuggestionFinder>();   // Searches + filters suggestions, shared by lazy loading and jobs
            services.AddScoped<ISuggestionService, SuggestionService>();
            // Stale suggestions are refreshed in the background (the user gets the old ones at once)
            services.AddSingleton<SuggestionRefreshQueue>();
            services.AddSingleton<ISuggestionRefreshQueue>(sp => sp.GetRequiredService<SuggestionRefreshQueue>());
            services.AddHostedService<SuggestionRefreshWorker>();

            // Price chart, video reviews (YouTube Data API – needs "YouTubeApiKey")
            services.AddScoped<IPriceHistoryService, PriceHistoryService>();
            services.AddScoped<YouTubeService>();
            services.AddScoped<IYouTubeService>(sp => new CachedYouTubeService(sp.GetRequiredService<YouTubeService>(), sp.GetRequiredService<IMemoryCache>())); // results cached per product: the API quota is ~100 searches/day

            // Events
            services.AddScoped<IEventService, EventService>();
            services.AddSingleton<IAutoEventSyncStatusStore, AutoEventSyncStatusStore>(); // latest sync result for the Admin page
            services.AddScoped<IAutoEventSyncService, AutoEventSyncService>(); // auto-published platforms (CellphoneS...) – also the "sync-auto-events-job" job
            services.AddSingleton<IAutoEventLazySync, AutoEventLazySync>(); // sync started by users: one shared run per platform

            // Target price notifications (bell + SMTP email – needs "SmtpSettings")
            services.AddScoped<INotificationService, NotificationService>();
            services.AddScoped<INotificationInboxService, NotificationInboxService>(); // the user's notification bell
            services.AddTransient<IEmailService, EmailService>();
            services.AddTransient<IVerificationEmailSender, EmailService>();
            services.AddTransient<IPasswordSetupEmailSender, EmailService>();
            services.AddTransient<IPasswordChangeEmailSender, EmailService>();

            // Hangfire jobs (keep the interface names – Hangfire stores type names in the DB)
            services.AddScoped<IPriceCrawlerWorker, PriceCrawlerWorker>(); // "adaptive-price-crawler-job" – tier-based crawling
            services.AddScoped<ISaleCrawlTrigger, SaleCrawlTrigger>();     // tracked products seen on a live sale → crawled in the next run
            services.AddScoped<IEventCacheService, EventCacheService>();

            // Admin page
            services.AddSingleton<IJobStatusReader, HangfireJobStatusReader>();
            services.AddScoped<IAdminMonitoringService, AdminMonitoringService>();
            services.AddScoped<AdminStatsService>();
            services.AddScoped<IAdminStatsService, CachedAdminStatsService>(); // aggregate queries cached 30 s
            services.AddScoped<IAdminEventService, AdminEventService>();
            services.AddScoped<IAdminUserService, AdminUserService>();
            services.AddSingleton<NotificationConnectionRegistry>();
            services.AddScoped<BlogService>();
            services.AddScoped<IBlogService, CachedBlogService>(); // public reads cached 5 min, dropped on every write

            return services;
        }
    }
}
