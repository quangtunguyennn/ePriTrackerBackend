using System.Text.Json;
using ePriTrackerBackend.Scraping.Abstractions;

namespace ePriTrackerBackend.Scraping.Tiki
{
    /// <summary>
    /// Layer 2: calls the Tiki API from inside a Playwright browser (real cookies/session, passes the WAF). Slower than layer 1.
    /// </summary>
    public class TikiPlaywrightFetchStrategy : IFetchStrategy
    {
        private readonly ITikiBrowserService _browser;

        public TikiPlaywrightFetchStrategy(ITikiBrowserService browser)
        {
            _browser = browser ?? throw new ArgumentNullException(nameof(browser));
        }

        public string Name => FetchStrategyNames.Playwright;

        // Timeout/CancellationToken are not supported by TikiBrowserService yet – keeps the previous behaviour
        public Task<JsonElement> FetchJsonAsync(string path, FetchOptions options, CancellationToken cancellationToken = default)
            => _browser.FetchTikiApiAsync(path);
    }
}
