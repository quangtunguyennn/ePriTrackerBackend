using ePriTrackerBackend.Scraping.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using System.Text.Json;

namespace ePriTrackerBackend.Scraping.Tiki
{
    public interface ITikiBrowserService
    {
        Task<JsonElement> FetchTikiApiAsync(string apiPath);
        Task<JsonElement> ScrapeEventPageAsync(string eventUrl);
    }

    public class TikiBrowserService : ITikiBrowserService, IAsyncDisposable
    {
        private readonly ILogger<TikiBrowserService> _logger;
        private readonly IScraperMetrics _metrics;
        private IPlaywright _playwright;
        private IBrowser _browser;
        private IBrowserContext _context;

        // Only ASSIGNED inside _lock. Outside the lock, read it into a local variable and use that.
        private volatile IPage _sharedPage;
        private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);
        private const string TikiBaseUrl = "https://tiki.vn";

        // Scrolls and clicks "Xem thêm" (load more) so the page loads more products. Tiki loads its list slowly and unevenly (the same page
        // once gave 387 and once 40 products when stopping as soon as the page height stopped changing) → wait for the first product (~6 s),
        // stop when the PRODUCT COUNT does not grow for 2 consecutive rounds, at most 8 rounds.
        // Only clicks the "Xem thêm" <button> (loads in place), never a link with the same label – links navigate away and break the read.
        private const string ScrollAndExpandScript = @"async () => {
            const sleep = (ms) => new Promise(resolve => setTimeout(resolve, ms));
            const count = () => document.querySelectorAll('[data-view-id=""product_list_item""], a.product-item, div.product-item, a[href*=""-p""]').length;

            for (let w = 0; w < 20 && count() === 0; w++) await sleep(300);

            let lastCount = count(), idle = 0;
            for (let i = 0; i < 8 && idle < 2; i++) {
                window.scrollBy(0, 1500);
                await sleep(700);

                let clicked = false;
                const loadMoreBtns = document.querySelectorAll('button[data-brick-id=""see_more_product_button""], button[data-brick-label=""Xem thêm""]');
                for (const btn of loadMoreBtns) {
                    const rect = btn.getBoundingClientRect();
                    if (rect.width > 0 && rect.height > 0) {
                        try { btn.scrollIntoView({ block: 'center' }); btn.click(); clicked = true; } catch (e) {}
                    }
                }
                if (clicked) await sleep(1200);

                const c = count();
                if (c > lastCount) { lastCount = c; idle = 0; } else { idle++; }
            }
        }";

        /// <summary>
        /// Reads products on an event page → API-like JSON { data: [{ id, name, price, original_price, thumbnail_url, url_path }] }.
        /// 1) Classic product cards (data-view-id="product_list_item", .product-item) – current /khuyen-mai/ pages.
        /// 2) No cards found → fallback: every link to a Tiki product page (…-p123) that contains a "₫" price
        ///    (/bo-suu-tap/ pages use generated &lt;a class="sc-…"&gt; cards whose links have no ".html").
        /// Public so tests can run the script on sample HTML in a real browser.
        /// </summary>
        public const string EventProductsScript = @"
            () => {
                const items = [];
                const toAbs = (u) => u.startsWith('//') ? 'https:' + u : (u.startsWith('/') ? 'https://tiki.vn' + u : u);
                const parsePrice = (t) => parseInt((t || '').replace(/[^\d]/g, ''), 10) || 0;
                const isStrike = (el) => { try { return getComputedStyle(el).textDecorationLine.includes('line-through'); } catch (e) { return false; } };
                const idFromUrl = (u) => { const m = (u || '').match(/-p(\d+)(?:\.html)?(?:[?#/]|$)/); return m ? parseInt(m[1], 10) : 0; };
                // url_path always ends with .html and has no query – so TikiUrlParser can read the product ID
                const toPath = (u) => { let p = u.split('?')[0].split('#')[0].replace('https://tiki.vn/', ''); if (!p.endsWith('.html')) p += '.html'; return p; };
                // Product image: Top 10 cards put a rank medal image (alt=""sale_rank"", /ts/upload/) BEFORE the product image
                // → prefer /product/ images and skip medals/labels; otherwise take the first image that is not a label
                const badgeAlts = ['sale_rank', 'product_image_badge', 'badge', 'icon'];
                const srcOf = (el) => ((el.tagName === 'SOURCE' ? el.getAttribute('srcset') : (el.getAttribute('data-src') || el.getAttribute('src') || el.getAttribute('srcset'))) || '').split(' ')[0];
                const imageOf = (node) => {
                    const candidates = Array.from(node.querySelectorAll('picture source, img'))
                        .filter(el => !badgeAlts.includes((el.getAttribute('alt') || '').toLowerCase()))
                        .map(srcOf)
                        .filter(src => src && !src.startsWith('data:image'));
                    return candidates.find(src => src.includes('/product/')) || candidates.find(src => !src.includes('/ts/upload/')) || candidates[0] || '';
                };

                // 1) CLASSIC PRODUCT CARDS
                document.querySelectorAll('[data-view-id=""product_list_item""], a.product-item, div.product-item').forEach(node => {
                    try {
                        const linkEl = node.tagName === 'A' ? node : node.querySelector('a');
                        if (!linkEl) return;
                        let url = linkEl.getAttribute('href') || '';
                        if (!url) return;
                        url = toAbs(url);

                        let id = 0;
                        const trackingData = node.getAttribute('data-view-content') || linkEl.getAttribute('data-view-content');
                        if (trackingData) { try { id = JSON.parse(trackingData).click_data.id; } catch (e) {} }
                        if (!id) id = idFromUrl(url);
                        if (!id || items.find(x => x.id === id)) return;

                        let name = '';
                        const h3El = node.querySelector('h3');
                        if (h3El) name = h3El.textContent.trim();
                        const imgEl = node.querySelector('img');
                        if (!name && imgEl) name = imgEl.getAttribute('alt') || '';
                        if (!name || name === 'product_image_badge') {
                            const lines = node.innerText.split('\n').map(x => x.trim()).filter(x => x !== '');
                            if (lines.length > 0) name = lines[0];
                        }

                        let price = 0, originalPrice = 0;
                        const priceEl = node.querySelector('.price-discount__price') || node.querySelector('[class*=""price""]:not([class*=""original""])');
                        if (priceEl && priceEl.textContent.includes('₫')) price = parsePrice(priceEl.textContent);
                        const origPriceEl = node.querySelector('.price-discount__original-price') || node.querySelector('[class*=""original""]');
                        if (origPriceEl && origPriceEl.textContent.includes('₫')) originalPrice = parsePrice(origPriceEl.textContent);
                        if (price === 0) {
                            const all = Array.from(node.querySelectorAll('*'))
                                .filter(el => el.children.length <= 1 && el.textContent.includes('₫'))
                                .map(el => parsePrice(el.textContent)).filter(v => v > 0);
                            if (all.length > 0) { price = all[0]; originalPrice = all.length > 1 ? all[1] : price; }
                        }
                        if (originalPrice === 0) originalPrice = price;

                        // Sponsored products (Tiki Ads) link to a tracking URL //tka.tiki.vn/pixel/... instead of the product → rebuild it from the ID
                        const urlPath = idFromUrl(url) === id ? toPath(url) : 'product-p' + id + '.html';
                        if (id > 0 && name) items.push({ id, name, price, original_price: originalPrice, thumbnail_url: imageOf(node), url_path: urlPath });
                    } catch (e) { }
                });

                // 2) FALLBACK: product links that show a price
                if (items.length === 0) {
                    document.querySelectorAll('a[href]').forEach(a => {
                        try {
                            const url = toAbs(a.getAttribute('href') || '');
                            const id = idFromUrl(url);
                            if (!id || items.find(x => x.id === id) || !a.innerText.includes('₫')) return;

                            // Price: a leaf element containing '₫'; struck-through text = original price
                            const priceEls = Array.from(a.querySelectorAll('*')).filter(el => el.children.length === 0 && el.textContent.includes('₫'));
                            const current = priceEls.filter(el => !isStrike(el)).map(el => parsePrice(el.textContent)).filter(v => v > 0);
                            const struck = priceEls.filter(isStrike).map(el => parsePrice(el.textContent)).filter(v => v > 0);
                            const price = current[0] || struck[0] || 0;
                            if (!price) return;
                            const originalPrice = struck.find(v => v > price) || price;

                            // Name: h3 / title / image alt / first text line that is not a price, discount % or short label
                            let name = (a.querySelector('h3')?.textContent || a.getAttribute('title') || '').trim();
                            if (!name) {
                                const lines = a.innerText.split('\n').map(x => x.trim())
                                    .filter(x => x.length >= 6 && !x.includes('₫') && !/^-?\d+%$/.test(x));
                                name = lines[0] || a.querySelector('img')?.getAttribute('alt') || '';
                            }
                            if (!name) return;

                            items.push({ id, name, price, original_price: originalPrice, thumbnail_url: imageOf(a), url_path: toPath(url) });
                        } catch (e) { }
                    });
                }

                return { data: items };
            }
        ";

        private static bool IsNavigationError(PlaywrightException ex)
            => ex.Message.Contains("Execution context was destroyed", StringComparison.OrdinalIgnoreCase)
               || ex.Message.Contains("navigation", StringComparison.OrdinalIgnoreCase);

        private static async Task WaitForPageSettledAsync(IPage page)
        {
            try { await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new PageWaitForLoadStateOptions { Timeout = 10000 }); }
            catch (Exception ex) when (ex is PlaywrightException or System.TimeoutException) { /* read whatever is available */ }
            await page.WaitForTimeoutAsync(1500); // let the page finish rendering the list after a reload
        }


        // Stealth script: hides common automation fingerprints
        private const string StealthScript = @"
            Object.defineProperty(navigator, 'webdriver', { get: () => undefined });
            window.navigator.chrome = { runtime: {} };
            Object.defineProperty(navigator, 'plugins', { get: () => [1, 2, 3, 4, 5] });
            Object.defineProperty(navigator, 'languages', { get: () => ['vi-VN', 'vi', 'en-US', 'en'] });
            const originalQuery = window.navigator.permissions.query;
            window.navigator.permissions.query = (parameters) => (
                parameters.name === 'notifications' ? 
                Promise.resolve({ state: Notification.permission }) : 
                originalQuery(parameters)
            );
        ";

        public TikiBrowserService(ILogger<TikiBrowserService> logger, IScraperMetrics metrics)
        {
            _logger = logger;
            _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        }

        /// <summary>
        /// Returns the shared page once it is ready (Tiki loaded, cookies set).
        /// The page is only "published" to the _sharedPage field AFTER initialization completes,
        /// so other threads never see a half-initialized page or one being set to null.
        /// </summary>
        private async Task<IPage> GetReadyPageAsync()
        {
            var page = _sharedPage;
            if (page != null && !page.IsClosed) return page;

            await _lock.WaitAsync();
            try
            {
                page = _sharedPage;
                if (page != null && !page.IsClosed) return page;

                _logger.LogInformation("[TikiBrowserService] Starting Playwright singleton...");
                _playwright ??= await Playwright.CreateAsync();

                if (_browser == null || !_browser.IsConnected)
                {
                    if (_browser != null)
                    {
                        try { await _browser.CloseAsync(); } catch { /* browser already dead */ }
                    }

                    _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
                    {
                        Headless = true,
                        Args = new[]
                        {
                            "--disable-blink-features=AutomationControlled",
                            "--no-sandbox",
                            "--disable-infobars",
                            "--disable-dev-shm-usage",
                            "--disable-extensions",
                            "--mute-audio",
                            "--disable-gpu"
                        }
                    });
                    _context = null;
                }

                // Close the previous context (if any) so every re-initialization does not leak memory
                if (_context != null)
                {
                    try { await _context.CloseAsync(); } catch { /* ignore */ }
                    _context = null;
                }

                var context = await _browser.NewContextAsync(new BrowserNewContextOptions
                {
                    UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36",
                    ViewportSize = new ViewportSize { Width = 1920, Height = 1080 },
                    Locale = "vi-VN",
                    TimezoneId = "Asia/Ho_Chi_Minh",
                    BypassCSP = true
                });

                await context.AddInitScriptAsync(StealthScript);

                // Use LOCAL variables during the whole initialization
                var newPage = await context.NewPageAsync();

                _logger.LogInformation("[TikiBrowserService] Getting a Tiki session...");
                await newPage.GotoAsync(TikiBaseUrl, new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 30000
                });

                await Task.Delay(2000);

                // Publish only when fully ready
                _context = context;
                _sharedPage = newPage;

                _logger.LogInformation("[TikiBrowserService] Ready to call the API from the browser.");
                return newPage;
            }
            finally
            {
                _lock.Release();
            }
        }

        /// <summary>
        /// Disposes a broken page. Only if the field still points to that page
        /// (another thread may already have created a new page, which must not be removed).
        /// </summary>
        private async Task ResetPageAsync(IPage brokenPage)
        {
            await _lock.WaitAsync();
            try
            {
                if (!ReferenceEquals(_sharedPage, brokenPage)) return;
                _sharedPage = null;

                try { await brokenPage.CloseAsync(); }
                catch (Exception closeEx)
                {
                    _logger.LogDebug(closeEx, "[TikiBrowserService] Ignored an error while closing a broken page.");
                }
            }
            finally
            {
                _lock.Release();
            }
        }

        public async Task<JsonElement> FetchTikiApiAsync(string apiPath)
        {
            var page = await GetReadyPageAsync();

            try
            {
                var jsCode = $@"
            async () => {{
                const response = await fetch('{apiPath}', {{
                    method: 'GET',
                    headers: {{
                        'Accept': 'application/json, text/plain, */*'
                    }}
                }});
                if (!response.ok) throw new Error('HTTP ' + response.status);
                return await response.json();
            }}
        ";

                return await page.EvaluateAsync<JsonElement>(jsCode);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[TikiBrowserService] Error while fetching {Path}.", apiPath);

                // Reset the session only when the page is really broken or blocked by Tiki.
                // A 404/400 for ONE product must not kill the page shared by the whole batch.
                var msg = ex.Message ?? string.Empty;
                bool sessionBroken = page.IsClosed
                    || msg.Contains("HTTP 403")
                    || msg.Contains("HTTP 429")
                    || msg.Contains("Target closed", StringComparison.OrdinalIgnoreCase)
                    || msg.Contains("has been closed", StringComparison.OrdinalIgnoreCase);

                if (sessionBroken)
                {
                    _logger.LogWarning("[TikiBrowserService] Session broken or blocked; it will be re-initialized on the next call.");
                    await ResetPageAsync(page);
                }

                throw new Exception("Failed to fetch Tiki data.", ex);
            }
        }


        // ==============================================================
        // Event pages: read the rendered DOM with the browser
        // ==============================================================
        public async Task<JsonElement> ScrapeEventPageAsync(string eventUrl)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var sharedPage = await GetReadyPageAsync();
            IPage eventPage = null;

            try
            {
                // Open a separate tab (same context/cookies) so the main tab's API session is not disturbed
                eventPage = await sharedPage.Context.NewPageAsync();


                // Block images/media/CSS to make the DOM scan as fast as possible
                await eventPage.RouteAsync("**/*", async route =>
                {
                    var type = route.Request.ResourceType;
                    if (type == "image" || type == "stylesheet" || type == "font" || type == "media" || type == "websocket")
                        await route.AbortAsync();
                    else
                        await route.ContinueAsync();
                });

                _logger.LogInformation("[TikiBrowserService] Opening event page: {Url}", eventUrl);

                // Open the event page
                await eventPage.GotoAsync(eventUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30000 });

                // Scroll and click "Xem thêm" to load more products. Some pages reload / navigate mid-way
                // ("Execution context was destroyed") → wait for the page to settle and still read the products shown, instead of dropping the run.
                try
                {
                    await eventPage.EvaluateAsync(ScrollAndExpandScript);
                }
                catch (PlaywrightException ex) when (IsNavigationError(ex))
                {
                    _logger.LogWarning("[TikiBrowserService] Page reloaded or navigated while scrolling, reading the products shown: {Url}", eventUrl);
                    await WaitForPageSettledAsync(eventPage);
                }

                JsonElement jsonResult;
                try
                {
                    jsonResult = await eventPage.EvaluateAsync<JsonElement>(EventProductsScript);
                }
                catch (PlaywrightException ex) when (IsNavigationError(ex))
                {
                    await WaitForPageSettledAsync(eventPage);
                    jsonResult = await eventPage.EvaluateAsync<JsonElement>(EventProductsScript);
                }

                int count = jsonResult.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array ? data.GetArrayLength() : 0;
                _logger.LogInformation("[TikiBrowserService] DOM scan done: {Count} products ({Url})", count, eventUrl);
                _metrics.RecordSuccess(FetchStrategyNames.Playwright);
                _metrics.Record(new ScrapeRecord
                {
                    Platform = TikiScraper.PlatformName, Operation = ScrapeOperations.Events, Success = true,
                    Strategy = FetchStrategyNames.Playwright, Duration = stopwatch.Elapsed, Target = eventUrl
                });
                return jsonResult;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[TikiBrowserService] DOM extraction failed: {Url}", eventUrl);
                _metrics.RecordFailure();
                _metrics.Record(new ScrapeRecord
                {
                    Platform = TikiScraper.PlatformName, Operation = ScrapeOperations.Events, Success = false,
                    Duration = stopwatch.Elapsed, Target = eventUrl, Error = ex.Message
                });
                // Return a safe empty result so callers keep working
                using var doc = JsonDocument.Parse("{ \"data\": [] }");
                return doc.RootElement.Clone();
            }
            finally
            {
                if (eventPage != null)
                {
                    try { await eventPage.CloseAsync(); } catch { /* page already closed */ } // close the tab to free memory
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { if (_context != null) await _context.CloseAsync(); } catch { }
            try { if (_browser != null) await _browser.CloseAsync(); } catch { }
            _playwright?.Dispose();
            _lock.Dispose();
        }
    }
}
