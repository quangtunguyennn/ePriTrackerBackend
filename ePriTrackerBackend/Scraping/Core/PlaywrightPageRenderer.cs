using Microsoft.Playwright;

namespace ePriTrackerBackend.Scraping.Core
{
    /// <summary>Options for rendering one page. <see cref="Default"/> keeps the original behaviour (full page load, 10 scrolls); <see cref="Search"/> is for search result pages (fast).</summary>
    public sealed record PageRenderOptions
    {
        public int NavigationTimeoutMs { get; init; } = 45000;
        public int ScrollSteps { get; init; } = 10;
        public int ScrollStepPx { get; init; } = 1200;
        public int ScrollPauseMs { get; init; } = 700;
        public int SettleMs { get; init; } = 1500;

        /// <summary>
        /// Waits until a price string (e.g. "26.990.000đ") or a "no results" message appears on the page instead of a fixed delay;
        /// on timeout the current HTML is still returned.
        /// </summary>
        public bool WaitForPrice { get; init; }
        public int WaitForPriceTimeoutMs { get; init; } = 8000;

        /// <summary>Block CSS – it does not affect the data and the page loads faster.</summary>
        public bool BlockStylesheets { get; init; }

        public static PageRenderOptions Default { get; } = new();

        public static PageRenderOptions Search { get; } = new()
        {
            NavigationTimeoutMs = 20000,
            ScrollSteps = 1,
            ScrollPauseMs = 500,
            SettleMs = 300,
            WaitForPrice = true,
            WaitForPriceTimeoutMs = 8000,
            BlockStylesheets = true
        };
    }

    /// <summary>Opens the page in a real browser (JavaScript enabled) and returns the HTML after rendering.</summary>
    public interface IPageRenderer
    {
        Task<string> RenderAsync(string url, CancellationToken cancellationToken = default);

        Task<string> RenderAsync(string url, PageRenderOptions options, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Opens the page in a real browser and returns the BODY of a response the page itself loads (e.g. JSON from the page's internal API) –
    /// a fallback when calling the API directly fails: the browser sends the same headers/cookies as a user opening the page.
    /// </summary>
    public interface IPageResponseCapture
    {
        /// <param name="responseUrlContains">Part of the response URL to capture (the first matching 200 response).</param>
        /// <exception cref="TimeoutException">The page did not load that response within <paramref name="timeout"/>.</exception>
        Task<string> CaptureResponseAsync(string pageUrl, string responseUrlContains, TimeSpan timeout, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Shared headless Chromium browser, at most <see cref="MaxConcurrentPages"/> pages at a time (each page has its own context,
    /// so cookies never mix). Real images are not downloaded (a 1×1 image is served), fonts/videos are blocked for speed – &lt;img src&gt; still keeps the real link.
    /// Separate from TikiBrowserService (Tiki pages need their own session/cookies).
    /// </summary>
    public sealed class PlaywrightPageRenderer : IPageRenderer, IPageResponseCapture, IAsyncDisposable
    {
        // 2 parallel pages: enough for CellphoneS and HACOM to search at the same time while staying light on the machine
        private const int MaxConcurrentPages = 2;

        // Is there a price string in the visible text yet – or has the page said there are no results (HACOM: "Không có kết quả phù hợp"),
        // so we do not wait for the timeout for nothing (previously a page without results always cost the full WaitForPriceTimeoutMs)
        private const string PricePresentScript =
            @"() => { const t = document.body ? document.body.innerText : '';
                      return /\d{1,3}([.,]\d{3})+\s*(đ|₫|vnđ|vnd)/i.test(t) || /không có kết quả|không tìm thấy (sản phẩm|kết quả)/i.test(t); }";

        // Transparent 1×1 GIF (43 bytes)
        private static readonly byte[] TransparentGif = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");

        private readonly SemaphoreSlim _slots = new(MaxConcurrentPages, MaxConcurrentPages);
        private readonly SemaphoreSlim _browserLock = new(1, 1);
        private readonly ILogger<PlaywrightPageRenderer> _logger;
        private IPlaywright _playwright;
        private IBrowser _browser;

        public PlaywrightPageRenderer(ILogger<PlaywrightPageRenderer> logger)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public Task<string> RenderAsync(string url, CancellationToken cancellationToken = default)
            => RenderAsync(url, PageRenderOptions.Default, cancellationToken);

        public async Task<string> RenderAsync(string url, PageRenderOptions options, CancellationToken cancellationToken = default)
        {
            options ??= PageRenderOptions.Default;

            await _slots.WaitAsync(cancellationToken);
            IBrowserContext context = null;
            try
            {
                context = await NewContextAsync(options.BlockStylesheets, cancellationToken);
                var page = await context.NewPageAsync();
                await page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = options.NavigationTimeoutMs });

                if (options.WaitForPrice)
                {
                    try
                    {
                        await page.WaitForFunctionAsync(PricePresentScript, null,
                            new PageWaitForFunctionOptions { Timeout = options.WaitForPriceTimeoutMs, PollingInterval = 250 });
                    }
                    catch (Exception ex) when (ex is PlaywrightException or System.TimeoutException && !cancellationToken.IsCancellationRequested)
                    {
                        // Timed out waiting for a price: the page may have no results → still return the current HTML and let the caller decide
                        _logger.LogDebug(ex, "No price found on the page after {Ms}ms: {Url}", options.WaitForPriceTimeoutMs, url);
                    }
                }

                for (int i = 0; i < options.ScrollSteps; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await page.Mouse.WheelAsync(0, options.ScrollStepPx);
                    await page.WaitForTimeoutAsync(options.ScrollPauseMs);
                }

                if (options.SettleMs > 0)
                    await page.WaitForTimeoutAsync(options.SettleMs);

                return await page.ContentAsync();
            }
            finally
            {
                if (context != null)
                {
                    try { await context.CloseAsync(); } catch (Exception ex) { _logger.LogDebug(ex, "Failed to close the Playwright context."); }
                }
                _slots.Release();
            }
        }

        public async Task<string> CaptureResponseAsync(string pageUrl, string responseUrlContains, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            await _slots.WaitAsync(cancellationToken);
            IBrowserContext context = null;
            try
            {
                context = await NewContextAsync(blockStylesheets: true, cancellationToken);
                var page = await context.NewPageAsync();

                // Register the wait BEFORE opening the page so an early response is not missed
                var waitForResponse = page.WaitForResponseAsync(
                    r => r.Status == 200 && r.Url.Contains(responseUrlContains, StringComparison.OrdinalIgnoreCase),
                    new PageWaitForResponseOptions { Timeout = (float)timeout.TotalMilliseconds });

                await page.GotoAsync(pageUrl, new PageGotoOptions { WaitUntil = WaitUntilState.Commit, Timeout = (float)timeout.TotalMilliseconds });
                var response = await waitForResponse;
                return await response.TextAsync();
            }
            finally
            {
                if (context != null)
                {
                    try { await context.CloseAsync(); } catch (Exception ex) { _logger.LogDebug(ex, "Failed to close the Playwright context."); }
                }
                _slots.Release();
            }
        }

        private async Task<IBrowserContext> NewContextAsync(bool blockStylesheets, CancellationToken cancellationToken)
        {
            var browser = await GetBrowserAsync(cancellationToken);
            var context = await browser.NewContextAsync(new BrowserNewContextOptions
            {
                UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36",
                Locale = "vi-VN",
                ViewportSize = new ViewportSize { Width = 1366, Height = 900 }
            });

            // Images: serve a 1×1 image instead of blocking – aborting makes the page think the image failed and replace the real link with a placeholder
            // (CellphoneS switches src to "placehoder.png"). Fonts/videos do not affect the data → block them for speed.
            await context.RouteAsync("**/*", route => route.Request.ResourceType switch
            {
                "image" => route.FulfillAsync(new RouteFulfillOptions { Status = 200, ContentType = "image/gif", BodyBytes = TransparentGif }),
                "media" or "font" => route.AbortAsync(),
                "stylesheet" when blockStylesheets => route.AbortAsync(),
                _ => route.ContinueAsync()
            });
            return context;
        }

        // Several pages run in parallel, so launching the browser needs its own lock. If the browser crashed → launch it again.
        private async Task<IBrowser> GetBrowserAsync(CancellationToken cancellationToken)
        {
            if (_browser is { IsConnected: true }) return _browser;

            await _browserLock.WaitAsync(cancellationToken);
            try
            {
                if (_browser is { IsConnected: true }) return _browser;

                _playwright ??= await Playwright.CreateAsync();
                _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
                return _browser;
            }
            finally
            {
                _browserLock.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { if (_browser != null) await _browser.CloseAsync(); } catch { /* server shutting down */ }
            _playwright?.Dispose();
            _slots.Dispose();
            _browserLock.Dispose();
        }
    }
}