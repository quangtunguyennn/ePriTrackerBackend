using System.Text.Json;

namespace ePriTrackerBackend.Tests.Scraping
{
    /// <summary>
    /// Per-platform rate limits in appsettings.json (Scraping:Platforms:{Platform}:MinIntervalMs) – without them requests are sent in bursts
    /// and the platform blocks them (HACOM once returned 403 for every product page before there was a limit).
    /// </summary>
    public class PlatformRateLimitConfigTests
    {
        private static JsonElement Platforms()
        {
            string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "ePriTrackerBackend", "appsettings.json"));
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return doc.RootElement.GetProperty("Scraping").GetProperty("Platforms").Clone();
        }

        [Theory]
        [InlineData("HACOM", 3000)]
        [InlineData("CellphoneS", 1000)]
        [InlineData("GearVN", 1000)]
        public void ScrapedPlatforms_HaveMinInterval(string platform, int expectedMs)
        {
            // Key names must match the scraper's PlatformName (AddPlatformHttpClient reads by that name)
            Assert.Equal(expectedMs, Platforms().GetProperty(platform).GetProperty("MinIntervalMs").GetInt32());
        }

        [Fact]
        public void HacomKey_MatchesScraperPlatformName()
        {
            Assert.True(Platforms().TryGetProperty(ePriTrackerBackend.Scraping.Hacom.HacomScraper.PlatformName, out _));
        }
    }
}
