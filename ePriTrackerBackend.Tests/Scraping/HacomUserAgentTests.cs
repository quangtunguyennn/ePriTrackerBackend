using ePriTrackerBackend.Scraping;
using ePriTrackerBackend.Scraping.Hacom;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ePriTrackerBackend.Tests.Scraping
{
    /// <summary>
    /// The HttpClient loading HACOM product pages identifies itself honestly (no browser impersonation):
    /// HACOM's Cloudflare returned 403 to a "Chrome" UA sent from HttpClient (28/11/2026).
    /// </summary>
    public class HacomUserAgentTests
    {
        [Fact]
        public void ProductPageClient_UsesHonestUserAgent()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddScraping();

            using var provider = services.BuildServiceProvider();
            var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HacomScraper.PlatformName);
            string ua = client.DefaultRequestHeaders.UserAgent.ToString();

            Assert.StartsWith("ePriTracker/", ua);
            Assert.DoesNotContain("Mozilla", ua);
            Assert.DoesNotContain("Chrome", ua);
        }
    }
}
