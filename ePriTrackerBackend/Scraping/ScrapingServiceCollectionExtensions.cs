using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.CellphoneS;
using ePriTrackerBackend.Scraping.Core;
using ePriTrackerBackend.Scraping.Gearvn;
using ePriTrackerBackend.Scraping.Hacom;
using ePriTrackerBackend.Scraping.Tiki;
using ePriTrackerBackend.Services;
using System.Net;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace ePriTrackerBackend.Scraping
{
    public static class ScrapingServiceCollectionExtensions
    {
        /// <summary>
        /// Registers the whole scraping infrastructure: telemetry, platform strategies and the platform resolver.
        /// </summary>
        public static IServiceCollection AddScraping(this IServiceCollection services)
        {
            // Telemetry: a single instance exposed through two interfaces (writer / reader)
            services.AddSingleton<ScraperMetricsService>();
            services.AddSingleton<IScraperMetrics>(sp => sp.GetRequiredService<ScraperMetricsService>());
            services.AddSingleton<IScraperMetricsReader>(sp => sp.GetRequiredService<ScraperMetricsService>());

            // Platforms that keep blocking (403/429) are paused by the price job; singleton so the state survives between job runs
            services.AddSingleton<IPlatformBlockTracker, PlatformBlockTracker>();

            services.AddTikiScraper();
            services.AddCellphoneSScraper();
            services.AddHacomScraper();
            services.AddGearvnScraper();

            // The resolver receives every IPlatformScraper registered above
            services.AddSingleton<IPlatformScraperResolver, PlatformScraperResolver>();

            return services;
        }

        private static IServiceCollection AddTikiScraper(this IServiceCollection services)
        {
            // Tiki HttpClient via IHttpClientFactory (rate limit from configuration, unlimited by default)
            services.AddPlatformHttpClient(TikiScraper.PlatformName, TikiHttpFetchStrategy.HttpClientName, client =>
            {
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                client.DefaultRequestHeaders.Add("Accept", "application/json");
            });

            services.AddSingleton<ITikiBrowserService, TikiBrowserService>();
            services.AddSingleton<TikiHttpFetchStrategy>();
            services.AddSingleton<TikiPlaywrightFetchStrategy>();

            // Tiki hybrid scraping – array order = fallback order: HttpClient (fast) → Playwright (real browser)
            services.AddKeyedSingleton<IHybridFetcher>(TikiScraper.PlatformName, (sp, _) => new HybridFetcher(
                new IFetchStrategy[]
                {
                    sp.GetRequiredService<TikiHttpFetchStrategy>(),
                    sp.GetRequiredService<TikiPlaywrightFetchStrategy>()
                },
                sp.GetRequiredService<IScraperMetrics>(),
                sp.GetRequiredService<ILogger<HybridFetcher>>(),
                TikiScraper.PlatformName));

            // One TikiScraper instance serves both roles: product strategy and event source
            services.AddSingleton<TikiScraper>();
            services.AddSingleton<IPlatformScraper>(sp => sp.GetRequiredService<TikiScraper>());
            services.AddSingleton<IEventScraper>(sp => sp.GetRequiredService<TikiScraper>());

            return services;
        }

        private static IServiceCollection AddCellphoneSScraper(this IServiceCollection services)
        {
            // HTML pages with JSON-LD – no Playwright needed. Rate limit from "Scraping:Platforms:CellphoneS:MinIntervalMs".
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

            // Internal GraphQL API (search, flash sales, batch prices) – SHARES the rate limit with the CellphoneS website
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

            // Auto-published events from the home page (needs a browser because the data is loaded by JavaScript)
            services.AddPageRenderer();
            services.AddSingleton<IAutoEventSource, CellphoneSEventSource>();

            return services;
        }

        /// <summary>One shared Playwright browser exposed through two interfaces: render HTML and read the page's API responses.</summary>
        private static IServiceCollection AddPageRenderer(this IServiceCollection services)
        {
            services.TryAddSingleton<PlaywrightPageRenderer>();
            services.TryAddSingleton<IPageRenderer>(sp => sp.GetRequiredService<PlaywrightPageRenderer>());
            services.TryAddSingleton<IPageResponseCapture>(sp => sp.GetRequiredService<PlaywrightPageRenderer>());
            return services;
        }

        private static IServiceCollection AddHacomScraper(this IServiceCollection services)
        {
            // HTML pages with JSON-LD – uses HtmlJsonLdFetchStrategy like CellphoneS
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

            // Auto-published events: the /deal page API (called like a browser does; on error the page is opened with Playwright), same rate limit as the HACOM website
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
            // Product pages with JSON-LD (Product + Offer) → HtmlJsonLdFetchStrategy; search reads HTML with the same HttpClient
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

            // Auto-published events: promotions on the /khuyen-mai page (job "sync-auto-events-job", like CellphoneS)
            services.AddSingleton<IAutoEventSource>(sp => new GearvnEventSource(
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<GearvnScraper>(),
                sp.GetRequiredService<ILogger<GearvnEventSource>>()));

            return services;
        }

        /// <summary>
        /// Named HttpClient for one platform plus a rate limit read from "Scraping:Platforms:{platform}:MinIntervalMs"
        /// (missing → 0 = unlimited). The gate is a singleton PER PLATFORM, so every HttpClient of that platform
        /// (e.g. website + API) shares one pace.
        /// </summary>
        private static IHttpClientBuilder AddPlatformHttpClient(this IServiceCollection services, string platform, string httpClientName, Action<HttpClient> configure)
        {
            services.TryAddKeyedSingleton(platform, (sp, _) =>
            {
                int ms = sp.GetService<IConfiguration>()?.GetValue<int?>($"Scraping:Platforms:{platform}:MinIntervalMs") ?? 0;
                return new MinIntervalGate(TimeSpan.FromMilliseconds(Math.Max(0, ms)));
            });

            return services.AddHttpClient(httpClientName, configure)
                // Ask for compressed responses (sends Accept-Encoding, decompresses transparently): product pages of several hundred KB
                // of HTML usually shrink to 15–25%, so fetches are faster and time out less. Rate limits count requests, not bytes.
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
                .AddHttpMessageHandler(sp => new RateLimitingHandler(sp.GetRequiredKeyedService<MinIntervalGate>(platform)));
        }
    }
}