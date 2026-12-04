using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.CellphoneS;
using ePriTrackerBackend.Scraping.Core;
using ePriTrackerBackend.Scraping.Gearvn;
using ePriTrackerBackend.Scraping.Hacom;
using ePriTrackerBackend.Scraping.Tiki;
using ePriTrackerBackend.Services;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace ePriTrackerBackend.Scraping
{
    public static class ScrapingServiceCollectionExtensions
    {
        /// <summary>
        /// Đăng ký toàn bộ hạ tầng scraping: telemetry, các sàn TMĐT (strategy) và bộ chọn sàn.
        /// </summary>
        public static IServiceCollection AddScraping(this IServiceCollection services)
        {
            // Telemetry: một instance duy nhất, cấp ra qua 2 interface (ghi / đọc)
            services.AddSingleton<ScraperMetricsService>();
            services.AddSingleton<IScraperMetrics>(sp => sp.GetRequiredService<ScraperMetricsService>());
            services.AddSingleton<IScraperMetricsReader>(sp => sp.GetRequiredService<ScraperMetricsService>());

            // Sàn đang chặn (403/429 liên tục) → job giá tạm dừng cào sàn đó; một instance để giữ trạng thái qua các lượt job
            services.AddSingleton<IPlatformBlockTracker, PlatformBlockTracker>();

            services.AddTikiScraper();
            services.AddCellphoneSScraper();
            services.AddHacomScraper();
            services.AddGearvnScraper();

            // Bộ chọn sàn nhận tất cả IPlatformScraper đã đăng ký ở trên
            services.AddSingleton<IPlatformScraperResolver, PlatformScraperResolver>();

            return services;
        }

        private static IServiceCollection AddTikiScraper(this IServiceCollection services)
        {
            // HttpClient cho Tiki qua IHttpClientFactory (kèm giới hạn tốc độ theo cấu hình, mặc định không giới hạn)
            services.AddPlatformHttpClient(TikiScraper.PlatformName, TikiHttpFetchStrategy.HttpClientName, client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                client.DefaultRequestHeaders.Add("Accept", "application/json");
            });

            services.AddSingleton<ITikiBrowserService, TikiBrowserService>();
            services.AddSingleton<TikiHttpFetchStrategy>();
            services.AddSingleton<TikiPlaywrightFetchStrategy>();

            // Hybrid Scraping của Tiki – thứ tự mảng = thứ tự fallback: HttpClient (nhanh) → Playwright (tàng hình)
            services.AddKeyedSingleton<IHybridFetcher>(TikiScraper.PlatformName, (sp, _) => new HybridFetcher(
                new IFetchStrategy[]
                {
                    sp.GetRequiredService<TikiHttpFetchStrategy>(),
                    sp.GetRequiredService<TikiPlaywrightFetchStrategy>()
                },
                sp.GetRequiredService<IScraperMetrics>(),
                sp.GetRequiredService<ILogger<HybridFetcher>>(),
                TikiScraper.PlatformName));

            // Một instance TikiScraper phục vụ cả 2 vai trò: strategy sản phẩm và nguồn sự kiện
            services.AddSingleton<TikiScraper>();
            services.AddSingleton<IPlatformScraper>(sp => sp.GetRequiredService<TikiScraper>());
            services.AddSingleton<IEventScraper>(sp => sp.GetRequiredService<TikiScraper>());

            return services;
        }

        private static IServiceCollection AddCellphoneSScraper(this IServiceCollection services)
        {
            // Trang HTML có JSON-LD – không cần Playwright. Tốc độ theo "Scraping:Platforms:CellphoneS:MinIntervalMs".
            services.AddPlatformHttpClient(CellphoneSScraper.PlatformName, CellphoneSScraper.PlatformName, client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml");
                client.DefaultRequestHeaders.Add("Accept-Language", "vi-VN,vi;q=0.9");
            });

            services.AddKeyedSingleton<IHybridFetcher>(CellphoneSScraper.PlatformName, (sp, _) => new HybridFetcher(
                new IFetchStrategy[]
                {
                    new HtmlJsonLdFetchStrategy(sp.GetRequiredService<IHttpClientFactory>(), CellphoneSScraper.PlatformName,
                        new Dictionary<string, string> { [CellphoneSScraper.DescriptionHtmlField] = CellphoneSScraper.DescriptionXPath },
                        new Dictionary<string, HtmlListField>
                        {
                            [CellphoneSScraper.GalleryField] = CellphoneSScraper.GalleryList,
                            [CellphoneSScraper.HighlightsField] = CellphoneSScraper.HighlightsList
                        })
                },
                sp.GetRequiredService<IScraperMetrics>(),
                sp.GetRequiredService<ILogger<HybridFetcher>>(),
                CellphoneSScraper.PlatformName));

            // GraphQL nội bộ (tìm kiếm, flash sale, giá theo lô) – CHUNG giới hạn tốc độ với trang web CellphoneS
            services.AddPlatformHttpClient(CellphoneSScraper.PlatformName, CellphoneSApi.HttpClientName, client =>
            {
                client.BaseAddress = new Uri(CellphoneSApi.BaseAddress);
                client.Timeout = TimeSpan.FromSeconds(20);
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                client.DefaultRequestHeaders.Add("Accept", "application/json");
                client.DefaultRequestHeaders.Add("Origin", "https://cellphones.com.vn");
                client.DefaultRequestHeaders.Add("Referer", "https://cellphones.com.vn/");
            });
            services.AddSingleton<ICellphoneSApi, CellphoneSApi>();

            services.AddSingleton<CellphoneSScraper>();
            services.AddSingleton<IPlatformScraper>(sp => sp.GetRequiredService<CellphoneSScraper>());

            // Sự kiện tự đăng từ trang chủ (cần trình duyệt vì dữ liệu nạp bằng JavaScript)
            services.AddPageRenderer();
            services.AddSingleton<IAutoEventSource, CellphoneSEventSource>();

            return services;
        }

        /// <summary>Một trình duyệt Playwright dùng chung, cấp qua 2 interface: render HTML và đọc phản hồi API của trang.</summary>
        private static IServiceCollection AddPageRenderer(this IServiceCollection services)
        {
            services.TryAddSingleton<PlaywrightPageRenderer>();
            services.TryAddSingleton<IPageRenderer>(sp => sp.GetRequiredService<PlaywrightPageRenderer>());
            services.TryAddSingleton<IPageResponseCapture>(sp => sp.GetRequiredService<PlaywrightPageRenderer>());
            return services;
        }

        private static IServiceCollection AddHacomScraper(this IServiceCollection services)
        {
            // Trang HTML có JSON-LD – dùng HtmlJsonLdFetchStrategy tương tự CellphoneS
            services.AddPlatformHttpClient(HacomScraper.PlatformName, HacomScraper.PlatformName, client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", HacomScraper.HonestUserAgent);
                client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml");
                client.DefaultRequestHeaders.Add("Accept-Language", "vi-VN,vi;q=0.9");
            });

            services.AddKeyedSingleton<IHybridFetcher>(HacomScraper.PlatformName, (sp, _) => new HybridFetcher(
                new IFetchStrategy[]
                {
                    new HtmlJsonLdFetchStrategy(sp.GetRequiredService<IHttpClientFactory>(), HacomScraper.PlatformName,
                        new Dictionary<string, string> { [HacomScraper.DescriptionHtmlField] = HacomScraper.DescriptionXPath })
                },
                sp.GetRequiredService<IScraperMetrics>(),
                sp.GetRequiredService<ILogger<HybridFetcher>>(),
                HacomScraper.PlatformName));

            services.AddSingleton<HacomScraper>();
            services.AddSingleton<IPlatformScraper>(sp => sp.GetRequiredService<HacomScraper>());

            // Sự kiện tự đăng: API trang /deal (gọi thẳng như trình duyệt; lỗi thì mở trang bằng Playwright), chung nhịp với trang web HACOM
            services.AddPlatformHttpClient(HacomScraper.PlatformName, HacomEventSource.HttpClientName, client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                client.DefaultRequestHeaders.Add("Accept", "application/json, text/plain, */*");
                client.DefaultRequestHeaders.Add("Origin", "https://hacom.vn");
                client.DefaultRequestHeaders.Add("Referer", HacomEventSource.DealPageUrl);
            });
            services.AddPageRenderer();
            services.AddSingleton<IAutoEventSource, HacomEventSource>();

            return services;
        }

        private static IServiceCollection AddGearvnScraper(this IServiceCollection services)
        {
            // Trang sản phẩm có JSON-LD (Product + Offer) → HtmlJsonLdFetchStrategy; tìm kiếm đọc HTML bằng cùng HttpClient này
            services.AddPlatformHttpClient(GearvnScraper.PlatformName, GearvnScraper.PlatformName, client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                client.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml");
                client.DefaultRequestHeaders.Add("Accept-Language", "vi-VN,vi;q=0.9");
            });

            services.AddKeyedSingleton<IHybridFetcher>(GearvnScraper.PlatformName, (sp, _) => new HybridFetcher(
                new IFetchStrategy[] { new HtmlJsonLdFetchStrategy(sp.GetRequiredService<IHttpClientFactory>(), GearvnScraper.PlatformName) },
                sp.GetRequiredService<IScraperMetrics>(),
                sp.GetRequiredService<ILogger<HybridFetcher>>(),
                GearvnScraper.PlatformName));

            services.AddSingleton<GearvnScraper>();
            services.AddSingleton<IPlatformScraper>(sp => sp.GetRequiredService<GearvnScraper>());

            // Sự kiện tự đăng: chương trình khuyến mãi trang /khuyen-mai (job "sync-auto-events-job" như CellphoneS)
            services.AddSingleton<IAutoEventSource>(sp => new GearvnEventSource(
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<GearvnScraper>(),
                sp.GetRequiredService<ILogger<GearvnEventSource>>()));

            return services;
        }

        /// <summary>
        /// Named HttpClient của một sàn + giới hạn tốc độ đọc từ "Scraping:Platforms:{platform}:MinIntervalMs"
        /// (thiếu cấu hình → 0 = không giới hạn). Bộ đếm thời gian là singleton theo SÀN nên mọi HttpClient của cùng sàn
        /// (vd trang web + API) dùng chung một nhịp.
        /// </summary>
        private static IHttpClientBuilder AddPlatformHttpClient(this IServiceCollection services, string platform, string httpClientName, Action<HttpClient> configure)
        {
            services.TryAddKeyedSingleton(platform, (sp, _) =>
            {
                int ms = sp.GetService<IConfiguration>()?.GetValue<int?>($"Scraping:Platforms:{platform}:MinIntervalMs") ?? 0;
                return new MinIntervalGate(TimeSpan.FromMilliseconds(Math.Max(0, ms)));
            });

            return services.AddHttpClient(httpClientName, configure)
                .AddHttpMessageHandler(sp => new RateLimitingHandler(sp.GetRequiredKeyedService<MinIntervalGate>(platform)));
        }
    }
}