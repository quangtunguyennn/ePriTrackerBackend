using ePriTrackerBackend.Controllers;
using ePriTrackerBackend.Extensions;
using ePriTrackerBackend.Models.Context;
using ePriTrackerBackend.Scraping;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.CellphoneS;
using ePriTrackerBackend.Scraping.Core;
using ePriTrackerBackend.Scraping.Gearvn;
using ePriTrackerBackend.Scraping.Tiki;
using ePriTrackerBackend.Services;
using ePriTrackerBackend.Services.Events;
using ePriTrackerBackend.Services.Monitoring;
using ePriTrackerBackend.Services.PriceCronJob;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ePriTrackerBackend.Tests
{
    /// <summary>
    /// Builds DI like Program.cs (SQLite instead of SQL Server) and resolves every controller + Hangfire job.
    /// A missing registration or a wrong lifetime (scoped inside singleton) fails here instead of at runtime.
    /// </summary>
    public class AppCompositionTests
    {
        [Fact]
        public async Task AllControllersAndJobs_CanBeConstructed()
        {
            using var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();

            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["JwtSettings:SecretKey"] = "test-secret-key-phai-du-dai-it-nhat-32-byte!!",
                ["JwtSettings:Issuer"] = "ePriTracker",
                ["JwtSettings:Audience"] = "ePriTrackerClient",
                ["YouTubeApiKey"] = "test-key" // YouTubeService requires a key (the API is not called in tests)
            }).Build();

            var services = new ServiceCollection()
                .AddSingleton<IConfiguration>(configuration)
                .AddLogging()
                .AddMemoryCache()
                .AddDbContext<ePriTrackerContext>(o => o.UseSqlite(connection))
                .AddScraping()
                .AddRepositories()
                .AddApplicationServices()
                .AddGoldenSignals(configuration);

            await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
            using var scope = provider.CreateScope();
            var sp = scope.ServiceProvider;

            Assert.NotNull(ActivatorUtilities.CreateInstance<AuthController>(sp));
            Assert.NotNull(ActivatorUtilities.CreateInstance<ProductController>(sp));
            Assert.NotNull(ActivatorUtilities.CreateInstance<EventController>(sp));
            Assert.NotNull(ActivatorUtilities.CreateInstance<MetricsController>(sp));
            Assert.NotNull(ActivatorUtilities.CreateInstance<AdminController>(sp));
            Assert.NotNull(ActivatorUtilities.CreateInstance<NotificationController>(sp));

            Assert.IsType<PriceCrawlerWorker>(sp.GetRequiredService<IPriceCrawlerWorker>());
            Assert.IsType<EventCacheService>(sp.GetRequiredService<IEventCacheService>());
            Assert.IsType<AutoEventSyncService>(sp.GetRequiredService<IAutoEventSyncService>());
            // Both event jobs get the sale check (optional constructor parameter – a missing registration would silently skip it)
            Assert.IsType<SaleCrawlTrigger>(sp.GetRequiredService<ISaleCrawlTrigger>());
            Assert.NotNull(PrivateField<ISaleCrawlTrigger>(sp.GetRequiredService<IAutoEventSyncService>(), "_saleTrigger"));
            Assert.NotNull(PrivateField<ISaleCrawlTrigger>(sp.GetRequiredService<IEventService>(), "_saleTrigger"));

            // Events: Tiki managed by the Admin; CellphoneS, HACOM and GearVN auto-published
            Assert.Equal(TikiScraper.PlatformName, sp.GetRequiredService<IEventScraper>().Platform);
            Assert.Equal(new[] { CellphoneSScraper.PlatformName, ePriTrackerBackend.Scraping.Hacom.HacomScraper.PlatformName, GearvnScraper.PlatformName },
                sp.GetServices<IAutoEventSource>().Select(s => s.Platform));
            // One shared browser for rendering HTML and reading the page's API responses
            Assert.Same(sp.GetRequiredService<IPageRenderer>(), sp.GetRequiredService<IPageResponseCapture>());

            // Adding a platform does not require changing services: the resolver picks the right strategy from the link
            var resolver = sp.GetRequiredService<IPlatformScraperResolver>();
            Assert.True(resolver.TryResolve("https://tiki.vn/a-p1.html", out var tiki));
            Assert.IsType<TikiScraper>(tiki);
            Assert.True(resolver.TryResolve("https://cellphones.com.vn/iphone-17-256gb.html", out var cps));
            Assert.IsType<CellphoneSScraper>(cps);

            Assert.True(resolver.TryResolve("https://gearvn.com/products/logitech-g502-hero", out var gearvn));
            Assert.IsType<GearvnScraper>(gearvn);

            // Suggestions search Tiki (public API), CellphoneS (internal GraphQL), HACOM, GearVN (search page HTML); CellphoneS also has batch prices
            Assert.Equal(new[] { TikiScraper.PlatformName, CellphoneSScraper.PlatformName, ePriTrackerBackend.Scraping.Hacom.HacomScraper.PlatformName, GearvnScraper.PlatformName },
                resolver.SearchablePlatforms.Select(p => p.Platform));
            Assert.IsAssignableFrom<IBatchPriceScraper>(cps);
            Assert.IsType<CellphoneSApi>(sp.GetRequiredService<ICellphoneSApi>());

            // Golden Signals tab: the in-memory metrics, the saturation sampler and the request-timing middleware
            Assert.IsType<GoldenSignalsService>(sp.GetRequiredService<IGoldenSignalsService>());
            Assert.Single(sp.GetServices<IHostedService>().OfType<SaturationSampler>());
            Assert.NotNull(ActivatorUtilities.CreateInstance<RequestMetricsMiddleware>(sp, (RequestDelegate)(_ => Task.CompletedTask)));
        }

        private static T? PrivateField<T>(object instance, string name) where T : class
            => instance.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(instance) as T;

        [Fact]
        public void HangfireJobInterfaces_KeepNamespace()
        {
            // Hangfire stores type names in the DB – renaming the type/namespace makes pending jobs fail with "Could not load type"
            Assert.Equal("ePriTrackerBackend.Services.PriceCronJob.IPriceCrawlerWorker", typeof(IPriceCrawlerWorker).FullName);
            Assert.Equal("ePriTrackerBackend.Services.IEventCacheService", typeof(IEventCacheService).FullName);
            Assert.Equal("ePriTrackerBackend.Services.Events.IAutoEventSyncService", typeof(IAutoEventSyncService).FullName);
        }
    }
}
