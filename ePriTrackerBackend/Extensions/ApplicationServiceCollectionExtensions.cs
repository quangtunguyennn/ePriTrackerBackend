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

namespace ePriTrackerBackend.Extensions
{
    public static class ApplicationServiceCollectionExtensions
    {
        /// <summary>
        /// Repositories: chỉ truy cập DB, dùng chung DbContext (scoped) → <see cref="IUnitOfWork"/> lưu một lần.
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
            services.AddScoped<IAdminRepository, AdminRepository>(); // chỉ-đọc cho trang Admin
            services.AddScoped<INotificationRepository, NotificationRepository>();
            return services;
        }

        /// <summary>
        /// Services nghiệp vụ và điểm vào của các job Hangfire.
        /// </summary>
        public static IServiceCollection AddApplicationServices(this IServiceCollection services)
        {
            // Auth
            services.AddSingleton<IPasswordService, PasswordService>();
            services.AddSingleton<IJwtTokenService, JwtTokenService>();
            services.AddScoped<IAuthService, AuthService>();
            services.AddScoped<IEmailVerificationService, EmailVerificationService>();
            services.AddScoped<IGoogleLoginService, GoogleLoginService>();
            services.AddScoped<IPasswordSetupService, PasswordSetupService>();
            services.AddScoped<IPasswordChangeService, PasswordChangeService>();
            services.AddSingleton<IGoogleCredentialValidator, GoogleCredentialValidator>();

            // Sản phẩm & gợi ý
            services.AddScoped<IProductTrackingService, ProductTrackingService>();
            services.AddSingleton<ISuggestionMatcher, SuggestionMatcher>(); // Thuật toán gợi ý, không có trạng thái
            services.AddSingleton<ISuggestionFinder, SuggestionFinder>();   // Tìm + lọc gợi ý, dùng chung lazy-load và job
            services.AddScoped<ISuggestionService, SuggestionService>();

            // Biểu đồ giá, video review (YouTube Data API – cần "YouTubeApiKey")
            services.AddScoped<IPriceHistoryService, PriceHistoryService>();
            services.AddScoped<IYouTubeService, YouTubeService>();

            // Sự kiện
            services.AddScoped<IEventService, EventService>();
            services.AddSingleton<IAutoEventSyncStatusStore, AutoEventSyncStatusStore>(); // kết quả đồng bộ gần nhất cho trang Admin
            services.AddScoped<IAutoEventSyncService, AutoEventSyncService>(); // sàn tự đăng (CellphoneS) – cũng là job "sync-auto-events-job"

            // Thông báo giá mục tiêu (chuông + email SMTP – cần "SmtpSettings")
            services.AddScoped<INotificationService, NotificationService>();
            services.AddScoped<INotificationInboxService, NotificationInboxService>(); // chuông thông báo của người dùng
            services.AddTransient<IEmailService, EmailService>();
            services.AddTransient<IVerificationEmailSender, EmailService>();
            services.AddTransient<IPasswordSetupEmailSender, EmailService>();
            services.AddTransient<IPasswordChangeEmailSender, EmailService>();

            // Job Hangfire (giữ nguyên tên interface – Hangfire lưu tên kiểu dưới DB)
            services.AddScoped<IPriceCrawlerWorker, PriceCrawlerWorker>(); // "adaptive-price-crawler-job" – cào theo Tier
            services.AddScoped<IEventCacheService, EventCacheService>();

            // Trang Admin
            services.AddSingleton<IJobStatusReader, HangfireJobStatusReader>();
            services.AddScoped<IAdminMonitoringService, AdminMonitoringService>();
            services.AddScoped<IAdminStatsService, AdminStatsService>();
            services.AddScoped<IAdminEventService, AdminEventService>();
            services.AddScoped<IAdminUserService, AdminUserService>();
            services.AddSingleton<NotificationConnectionRegistry>();
            services.AddScoped<IBlogService, BlogService>();

            return services;
        }
    }
}
