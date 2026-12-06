using ePriTrackerBackend.Models.Entities;
using System.Collections.Concurrent;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.Core;
using ePriTrackerBackend.Services.Notification;
using ePriTrackerBackend.Services.Products;
using Hangfire;

namespace ePriTrackerBackend.Services.PriceCronJob
{
    public interface IPriceCrawlerWorker
    {
        /// <summary>
        /// Job "adaptive-price-crawler-job" (every minute): scrapes due products by tier.
        /// The Hangfire filters sit on the interface because the job is registered by interface (Hangfire reads attributes on the registered type's method).
        /// </summary>
        [DisableConcurrentExecution(timeoutInSeconds: 600)] // previous run not finished → the next one waits, no duplicate scraping / notifications
        [AutomaticRetry(Attempts = 0)]                      // on error let the next minute's run handle it, no piled-up retries
        Task ProcessPendingProductsAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Tier-based price crawling: each run takes at most <see cref="BatchSize"/> due products (NextCrawlAt), updates prices with the same rules
    /// as the old job (batch first, keep price when out of stock, description, initial price) then schedules the next crawl by the price–target gap.
    /// </summary>
    public class PriceCrawlerWorker : IPriceCrawlerWorker
    {
        private const int BatchSize = 50;
        private const int SaveEvery = 10; // products applied between two saves (progress and notifications are not held until the end of the run)
        private static readonly TimeSpan RetryAfterError = TimeSpan.FromMinutes(30);

        /// <summary>
        /// Removed products (404/410 or Tiki "discontinued"): checked this many times, every <see cref="NotFoundRecheckInterval"/>
        /// (0 – 6 – 12 – 18 – 24 hours), with the last check at least <see cref="NotFoundWindow"/> after the first → flagged "no longer on the platform",
        /// trackers are notified and scraping STOPS. One normal scrape in between → the count restarts. Other errors (network, blocked) do not count.
        /// </summary>
        public const int NotFoundChecksToDelist = 5;
        public static readonly TimeSpan NotFoundWindow = TimeSpan.FromHours(24);
        public static readonly TimeSpan NotFoundRecheckInterval = TimeSpan.FromHours(6);

        private static readonly TimeZoneInfo VietnamTz = GetVietnamTimeZone();

        private static TimeZoneInfo GetVietnamTimeZone()
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh"); }
            catch { return TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time"); }
        }

        private static DateTimeOffset GetNowVn() => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, VietnamTz);

        private readonly IProductRepository _products;
        private readonly IPriceHistoryRepository _priceHistory;
        private readonly ITrackedItemRepository _trackedItems;
        private readonly IUnitOfWork _unitOfWork;
        private readonly IPlatformScraperResolver _scrapers;
        private readonly INotificationService _notifications;
        private readonly ILogger<PriceCrawlerWorker> _logger;
        private readonly IScraperMetrics _metrics;
        private readonly IPlatformBlockTracker _blocks;

        public PriceCrawlerWorker(
            IProductRepository products,
            IPriceHistoryRepository priceHistory,
            ITrackedItemRepository trackedItems,
            IUnitOfWork unitOfWork,
            IPlatformScraperResolver scrapers,
            INotificationService notifications,
            ILogger<PriceCrawlerWorker> logger,
            IScraperMetrics metrics = null,
            IPlatformBlockTracker blockTracker = null)
        {
            _metrics = metrics ?? NullScraperMetrics.Instance;
            _blocks = blockTracker ?? new PlatformBlockTracker(); // DI passes a singleton – the block state survives between job runs
            _products = products ?? throw new ArgumentNullException(nameof(products));
            _priceHistory = priceHistory ?? throw new ArgumentNullException(nameof(priceHistory));
            _trackedItems = trackedItems ?? throw new ArgumentNullException(nameof(trackedItems));
            _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
            _scrapers = scrapers ?? throw new ArgumentNullException(nameof(scrapers));
            _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task ProcessPendingProductsAsync(CancellationToken cancellationToken = default)
        {
            var startedAt = GetNowVn();
            var products = await _products.GetDueForCrawlAsync(startedAt, BatchSize, cancellationToken);

            if (products.Count == 0)
            {
                _logger.LogDebug("💤 [CRAWLER IDLE] No products due for crawling.");
                return;
            }

            _logger.LogInformation("🚀 [CRAWLER START] {Count} products due for crawling.", products.Count);

            // Platforms with batch price lookup (e.g. CellphoneS via API): a few requests for the whole run.
            // Products missing from the batch result → scraped one by one (JSON-LD / Tiki API) below.
            var batchResults = await FetchBatchPricesAsync(products, cancellationToken);

            int priceChanges = 0, priceDrops = 0, outOfStock = 0, failed = 0, notFound = 0, delisted = 0, paused = 0;

            // Single fetches: one queue per platform. Each platform goes through its products one after another at its own pace
            // (the per-platform rate limit lives in the HttpClient layer), and the platforms run at the same time – a slow platform
            // (e.g. HACOM, 3 s between requests) no longer holds the others back. As soon as a platform is paused for blocking us,
            // its queue stops sending and the remaining products are rescheduled after the pause.
            var pausedUntil = new ConcurrentDictionary<Guid, DateTimeOffset>();
            var fetched = new ConcurrentDictionary<Guid, (ScrapedProduct Product, bool NotFound, bool Blocked)>();
            var queues = products
                .Where(p => !batchResults.ContainsKey(p.ProductId))
                .GroupBy(p => PlatformOf(p.ProductLink) ?? "");
            await Task.WhenAll(queues.Select(async queue =>
            {
                foreach (var product in queue)
                {
                    if (_blocks.IsPaused(queue.Key, out var until))
                    {
                        pausedUntil[product.ProductId] = until;
                        continue;
                    }
                    fetched[product.ProductId] = await FetchCurrentAsync(product.ProductLink, cancellationToken);
                }
            }));

            // Apply the results (one DbContext → sequential), saving every SaveEvery products so progress and notifications are not held back
            _firstPrices.Clear();
            var now = GetNowVn();
            int sinceSave = 0;

            foreach (var product in products)
            {
                if (pausedUntil.TryGetValue(product.ProductId, out var resumeAt))
                {
                    product.NextCrawlAt = ToVietnamTime(resumeAt); // keep the price; counts neither as an error nor as "gone from the platform"
                    paused++;
                }
                else
                {
                    var result = await ApplyOneAsync(product, batchResults, fetched, now);
                    switch (result)
                    {
                        case ApplyResult.NotFound: notFound++; break;
                        case ApplyResult.Delisted: notFound++; delisted++; break;
                        case ApplyResult.Failed: failed++; break;
                        case ApplyResult.PriceChanged: priceChanges++; break;
                        case ApplyResult.PriceDropped: priceChanges++; priceDrops++; break;
                    }
                    if (result is not (ApplyResult.NotFound or ApplyResult.Delisted or ApplyResult.Failed) && !product.IsInStock) outOfStock++;
                }

                if (++sinceSave >= SaveEvery)
                {
                    await SaveProgressAsync();
                    sinceSave = 0;
                }
            }
            if (sinceSave > 0) await SaveProgressAsync();

            _logger.LogInformation(
                "✅ [CRAWLER FINISHED] {Total} products ({Batched} via batch) in {Seconds:F1}s: {Changed} price changes, {Drops} price drops, {OutOfStock} out of stock, {Failed} failed, {NotFound} gone from the platform ({Delisted} just flagged), {Paused} postponed because the platform is blocking.",
                products.Count, batchResults.Count, (GetNowVn() - startedAt).TotalSeconds, priceChanges, priceDrops, outOfStock, failed, notFound, delisted, paused);
        }

        private enum ApplyResult { Unchanged, PriceChanged, PriceDropped, NotFound, Delisted, Failed }

        /// <summary>Applies the batch or single-fetch result of one product (same rules as before the per-platform queues).</summary>
        private async Task<ApplyResult> ApplyOneAsync(
            Product product,
            IReadOnlyDictionary<Guid, BatchPriceResult> batchResults,
            IReadOnlyDictionary<Guid, (ScrapedProduct Product, bool NotFound, bool Blocked)> fetched,
            DateTimeOffset now)
        {
            ScrapedProduct scraped;
            bool pageNotFound = false, blocked = false;
            if (batchResults.TryGetValue(product.ProductId, out var batch))
            {
                scraped = batch.Product;
                if (!string.IsNullOrEmpty(batch.PlatformProductId) && batch.PlatformProductId != product.PlatformProductId)
                    product.PlatformProductId = batch.PlatformProductId; // no lookup needed next time
            }
            else
            {
                (scraped, pageNotFound, blocked) = fetched.GetValueOrDefault(product.ProductId);
            }

            // The platform says the page is gone (404/410) → count one more check, keep the price
            if (pageNotFound)
                return await RegisterNotFoundAsync(product, now) ? ApplyResult.Delisted : ApplyResult.NotFound;

            // Network error / blocked / unsupported platform → keep the price, do not conclude out of stock; reschedule so it does not take a slot every minute
            if (scraped == null)
            {
                // Blocked and the platform was just paused → reschedule exactly when the pause ends instead of 30 minutes
                product.NextCrawlAt = blocked && _blocks.IsPaused(PlatformOf(product.ProductLink), out var blockedUntil)
                    ? ToVietnamTime(blockedUntil)
                    : now.Add(RetryAfterError);
                return ApplyResult.Failed;
            }

            product.LastCheckedAt = now; // data was fetched from the platform (even if the price did not change) – the Admin page uses this to count "not scraped for a long time"
            decimal oldPrice = product.LatestPrice ?? 0;
            var outcome = ApplyScrapeResult(product, scraped, now);
            ApplyDescription(product, scraped); // batch results have no description → keep the old one
            ApplyGallery(product, scraped);     // batch results have no images/key features → keep the old ones

            var result = ApplyResult.Unchanged;
            if (outcome == ScrapeOutcome.PriceChanged)
            {
                result = ApplyResult.PriceChanged;
                if (oldPrice > 0 && product.LatestPrice < oldPrice)
                {
                    result = ApplyResult.PriceDropped;
                    await _notifications.ProcessPriceDropNotificationsAsync(product, product.LatestPrice.Value);
                }
            }

            // Tiki "discontinued": the page still exists (already marked out of stock above) but counts as one "gone from the platform" check
            if (scraped.IsDiscontinued)
                return await RegisterNotFoundAsync(product, now) ? ApplyResult.Delisted : ApplyResult.NotFound;

            ResetNotFound(product);
            ScheduleNextCrawl(product, now);
            return result;
        }

        /// <summary>
        /// Saves the products applied so far, then pushes the realtime signal for new notifications and fills the initial price of
        /// trackers whose product just got its first price (it was added while out of stock).
        /// </summary>
        private async Task SaveProgressAsync()
        {
            // Always save: even if the price did not change, the schedule (NextCrawlAt) did
            await _unitOfWork.SaveChangesAsync();
            // The notification is in the DB → push a realtime signal so the browser bell updates immediately
            await _notifications.PublishPendingAsync();

            foreach (var (productId, price) in _firstPrices)
                await _trackedItems.FillMissingInitialPriceAsync(productId, price);
            _firstPrices.Clear();
        }

        /// <summary>
        /// Records one "gone" report from the platform. After <see cref="NotFoundChecksToDelist"/> reports over at least <see cref="NotFoundWindow"/>
        /// → flag it, stop scraping and notify trackers; otherwise → check again after <see cref="NotFoundRecheckInterval"/>.
        /// </summary>
        /// <returns>true if the product was just flagged "gone from the platform".</returns>
        private async Task<bool> RegisterNotFoundAsync(Product product, DateTimeOffset now)
        {
            if (!MarkNotFound(product, now))
            {
                _logger.LogWarning("🔍 Platform reports the product is gone (check {Count}/{Max}), checking again at {Next}: {Url}",
                    product.NotFoundCount, NotFoundChecksToDelist, product.NextCrawlAt, product.ProductLink);
                return false;
            }

            _logger.LogWarning("🚫 Product gone from the platform after {Count} checks – stopped crawling, notifying trackers: {Url}",
                product.NotFoundCount, product.ProductLink);
            await _notifications.ProcessDelistedNotificationsAsync(product);
            return true;
        }

        /// <summary>Rule for counting "gone from the platform" (pure function for tests).</summary>
        /// <returns>true if this check meets the conditions to flag the product.</returns>
        public static bool MarkNotFound(Product product, DateTimeOffset now)
        {
            if (product.NotFoundCount <= 0 || product.FirstNotFoundAt == null)
            {
                product.NotFoundCount = 0;
                product.FirstNotFoundAt = now;
            }
            product.NotFoundCount++;

            if (product.NotFoundCount >= NotFoundChecksToDelist && now - product.FirstNotFoundAt.Value >= NotFoundWindow)
            {
                product.IsDelisted = true;
                product.DelistedAt = now;
                product.NextCrawlAt = null; // the price job skips it – crawling stops for good
                return true;
            }

            product.NextCrawlAt = now.Add(NotFoundRecheckInterval);
            return false;
        }

        private static void ResetNotFound(Product product)
        {
            product.NotFoundCount = 0;
            product.FirstNotFoundAt = null;
        }

        /// <summary>
        /// Picks the tier from the gap between the current price and the highest target price (of all trackers) and returns the crawl interval.
        /// 0: target reached (30 minutes) · 1: within 5% or > 50 trackers (1 hour) · 2: within 15% or > 20 trackers, or no target set (1–2 hours)
        /// · 3: far from the target (24 hours) · 4: nobody tracks it any more (30 days).
        /// </summary>
        public static (int Tier, int IntervalMinutes) CalculateTier(decimal latestPrice, decimal? maxTargetPrice, int activeTrackers)
        {
            if (activeTrackers <= 0) return (4, 43200);

            if (!maxTargetPrice.HasValue || maxTargetPrice <= 0 || latestPrice <= 0)
                return (2, activeTrackers > 10 ? 60 : 120);

            decimal priceGap = (latestPrice - maxTargetPrice.Value) / latestPrice;

            if (priceGap <= 0) return (0, 30);
            if (priceGap <= 0.05m || activeTrackers > 50) return (1, 60);
            if (priceGap <= 0.15m || activeTrackers > 20) return (2, 240);
            return (3, 1440);
        }

        /// <summary>
        /// Spread of the next crawl time: ±10% of the interval. Products added or crawled together would otherwise stay due in the
        /// same minute forever and hit a platform in bursts; a small random offset spreads them out over time.
        /// </summary>
        public const double ScheduleJitter = 0.10;

        /// <summary>A price unchanged for this long counts as "stable" (see <see cref="AdjustForStability"/>).</summary>
        public static readonly TimeSpan StablePriceAfter = TimeSpan.FromDays(14);

        /// <summary>Crawls at least this far apart are moved into the night window (see <see cref="PlanNextCrawl"/>).</summary>
        public const int OffPeakMinInterval = 1440;
        public const int OffPeakStartHour = 1, OffPeakEndHour = 6;   // 01:00–06:00 Vietnam time

        private static void ScheduleNextCrawl(Product product, DateTimeOffset now)
        {
            var (tier, interval) = CalculateTier(product.LatestPrice ?? 0, product.MaxTargetPrice, product.ActiveTrackersCount);
            DateTimeOffset lastPriceChange = product.LastUpdatedAt
                ?? (product.AddedAt is { } added ? new DateTimeOffset(DateTime.SpecifyKind(added, DateTimeKind.Unspecified), now.Offset) : now);
            interval = AdjustForStability(tier, interval, now - lastPriceChange);

            product.CurrentTier = tier;
            product.CrawlIntervalMinutes = interval;   // the interval actually used (shown on the Admin page)
            product.NextCrawlAt = PlanNextCrawl(now, interval);
        }

        /// <summary>
        /// Products whose price has not moved for <see cref="StablePriceAfter"/> are crawled half as often – but only in tiers 2–3
        /// (not close to anyone's target). Tiers 0–1 keep their pace so a drop to a target price is never noticed late; tier 4 (nobody
        /// tracks it) is already crawled once a month. The price that changes again brings the product back to its normal pace.
        /// </summary>
        public static int AdjustForStability(int tier, int intervalMinutes, TimeSpan sinceLastPriceChange)
            => tier is 2 or 3 && sinceLastPriceChange >= StablePriceAfter ? intervalMinutes * 2 : intervalMinutes;

        /// <summary>
        /// Next crawl time: interval ± <see cref="ScheduleJitter"/>. Long intervals (≥ <see cref="OffPeakMinInterval"/> minutes, low-priority
        /// products) are instead placed at a random time between 01:00 and 06:00 Vietnam time on the day they are due – the platforms'
        /// quietest hours – so they never add to daytime load. <paramref name="now"/> must be in Vietnam time.
        /// </summary>
        public static DateTimeOffset PlanNextCrawl(DateTimeOffset now, int intervalMinutes)
        {
            if (intervalMinutes < OffPeakMinInterval)
                return now.AddMinutes(Jittered(intervalMinutes));

            var due = now.AddMinutes(intervalMinutes);
            var windowStart = new DateTimeOffset(due.Year, due.Month, due.Day, OffPeakStartHour, 0, 0, due.Offset);
            var planned = windowStart.AddMinutes(Random.Shared.NextDouble() * (OffPeakEndHour - OffPeakStartHour) * 60);
            // The window of the due day already passed by more than a few hours (due late in the evening) → next night instead
            return planned < due.AddHours(-12) ? planned.AddDays(1) : planned;
        }

        /// <summary><paramref name="minutes"/> ± <see cref="ScheduleJitter"/> (uniform).</summary>
        public static double Jittered(double minutes)
            => minutes * (1 + (Random.Shared.NextDouble() * 2 - 1) * ScheduleJitter);

        /// <summary>
        /// Groups products by platforms that have <see cref="IBatchPriceScraper"/> and fetches batch prices. A platform failing entirely → skipped (single scrapes as fallback).
        /// </summary>
        /// <returns>Results keyed by ProductId.</returns>
        private async Task<Dictionary<Guid, BatchPriceResult>> FetchBatchPricesAsync(IReadOnlyCollection<Product> products, CancellationToken cancellationToken)
        {
            var results = new Dictionary<Guid, BatchPriceResult>();

            var byPlatform = products
                .Select(p => (Product: p, Scraper: _scrapers.TryResolve(p.ProductLink, out var s) ? s as IBatchPriceScraper : null))
                // No gallery images yet (older products) → scrape the product page once to get images + key features
                .Where(x => x.Scraper != null && x.Product.ImageUrls != null)
                .GroupBy(x => x.Scraper);

            foreach (var group in byPlatform)
            {
                var scraper = group.Key;
                if (_blocks.IsPaused(scraper.Platform, out _)) continue; // platform is blocking → let the single-scrape loop postpone these products
                var requests = new List<BatchPriceRequest>();
                var productsByUrl = new Dictionary<string, List<Product>>(StringComparer.OrdinalIgnoreCase);

                foreach (var (product, _) in group)
                {
                    if (!scraper.TryNormalizeProductUrl(product.ProductLink, out var url)) continue;
                    if (!productsByUrl.TryGetValue(url, out var list))
                    {
                        productsByUrl[url] = list = new List<Product>();
                        requests.Add(new BatchPriceRequest { ProductUrl = url, PlatformProductId = product.PlatformProductId });
                    }
                    list.Add(product);
                }

                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                string target = $"{requests.Count} products";
                try
                {
                    var prices = await scraper.GetCurrentPricesAsync(requests, cancellationToken);
                    foreach (var (url, price) in prices)
                    {
                        if (!productsByUrl.TryGetValue(url, out var list)) continue;
                        foreach (var product in list) results[product.ProductId] = price;
                    }

                    _blocks.RecordSuccess(scraper.Platform);
                    _logger.LogInformation("📦 {Platform}: {Got}/{Total} products priced via batch.", scraper.Platform, prices.Count, requests.Count);
                    _metrics.Record(new ScrapeRecord
                    {
                        Platform = scraper.Platform,
                        Operation = ScrapeOperations.BatchPrice,
                        Success = true,
                        Duration = stopwatch.Elapsed,
                        Target = target
                    });
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    if (ScrapeErrors.IsBlocked(ex)) RegisterBlocked(scraper.Platform, ex);
                    _logger.LogWarning(ex, "⚠️ Batch price lookup on {Platform} failed – falling back to single product scrapes.", scraper.Platform);
                    _metrics.Record(new ScrapeRecord
                    {
                        Platform = scraper.Platform,
                        Operation = ScrapeOperations.BatchPrice,
                        Success = false,
                        Duration = stopwatch.Elapsed,
                        Target = target,
                        Error = ex.Message
                    });
                }
            }

            return results;
        }

        private enum ScrapeOutcome { Unchanged, StockChanged, PriceChanged }

        // Products that got their first price in the group being processed (see ApplyScrapeResult)
        private readonly List<(Guid ProductId, decimal Price)> _firstPrices = new();

        /// <summary>
        /// Applies the agreed rules:
        /// - Out of stock: KEEP the latest price, write no price history, mark out of stock (with timestamp). Never untrack automatically.
        /// - In stock: update the price as before, remove the out-of-stock label. The first real price of a product added without a price → becomes the initial price.
        /// </summary>
        private ScrapeOutcome ApplyScrapeResult(Product product, ScrapedProduct scraped, DateTimeOffset now)
        {
            if (!scraped.IsInStock)
            {
                if (!product.IsInStock) return ScrapeOutcome.Unchanged;

                product.IsInStock = false;
                product.OutOfStockSince = now;
                return ScrapeOutcome.StockChanged;
            }

            decimal price = scraped.Price.Value; // IsInStock guarantees Price > 0
            var outcome = ScrapeOutcome.Unchanged;

            if (!product.IsInStock)
            {
                product.IsInStock = true;
                product.OutOfStockSince = null;
                product.LastUpdatedAt = now;
                outcome = ScrapeOutcome.StockChanged;
            }

            // Added without a price (out of stock) → the first real price is the initial price (stored per user in the Item table)
            if ((product.LatestPrice ?? 0) <= 0)
                _firstPrices.Add((product.ProductId, price));

            if (price != product.LatestPrice)
            {
                product.LatestPrice = price;
                product.LastUpdatedAt = now;
                _priceHistory.Add(new PriceHistory { ProductId = product.ProductId, Price = price, CheckedAt = now });
                outcome = ScrapeOutcome.PriceChanged;
            }

            return outcome;
        }

        /// <summary>
        /// New (sanitized) description differs from the stored one → update it (even when out of stock). Platform returns no description → keep the old one.
        /// No price history is written and LastUpdatedAt is unchanged (that is the price change time).
        /// </summary>
        public static void ApplyDescription(Product product, ScrapedProduct scraped)
        {
            if (string.IsNullOrWhiteSpace(scraped.Description)) return;

            // Sanitizing tens of KB of HTML on every crawl costs CPU for nothing when the page did not change:
            // remember a fingerprint of the RAW description per product and skip the work when it is the same.
            string fingerprint = Fingerprint(scraped.Description);
            if (!string.IsNullOrEmpty(product.Description)
                && DescriptionFingerprints.TryGetValue(product.ProductId, out var previous) && previous == fingerprint)
                return;

            string description = ProductDescription.Sanitize(scraped.Description);
            if (description.Length > 0 && description != product.Description)
                product.Description = description;
            DescriptionFingerprints[product.ProductId] = fingerprint;
        }

        /// <summary>
        /// Raw description fingerprint per product (in memory, ~100 bytes per product; after a restart each description is sanitized
        /// once more and remembered again). Static because the worker is scoped while the job runs every minute.
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> DescriptionFingerprints = new();

        private static string Fingerprint(string text)
            => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

        /// <summary>For tests: forget every remembered fingerprint.</summary>
        public static void ResetDescriptionFingerprints() => DescriptionFingerprints.Clear();

        /// <summary>
        /// Gallery images and key features. Products that never had them (ImageUrls = null – added before this feature) are
        /// scraped one by one (not via batch, see <see cref="FetchBatchPricesAsync"/>) so they take the result, even if empty,
        /// and go back to batch pricing next time. Already present → replaced only when the page returns new data (batch results are always empty → keep the old ones).
        /// </summary>
        public static void ApplyGallery(Product product, ScrapedProduct scraped)
        {
            bool firstTime = product.ImageUrls == null;
            if (firstTime || (scraped.ImageUrls.Count > 0 && !scraped.ImageUrls.SequenceEqual(product.ImageUrls)))
                product.ImageUrls = scraped.ImageUrls.ToList();

            if (firstTime || (scraped.Highlights.Count > 0 && !scraped.Highlights.SequenceEqual(product.Highlights ?? new List<string>())))
                product.Highlights = scraped.Highlights.ToList();
        }

        /// <summary>
        /// Picks the platform from the link and fetches the current data. Link of no known platform / no ID / network error → Product null (skipped);
        /// platform returns 404/410 → NotFound = true (the product may have been removed); 403/429 → Blocked = true (recorded in the per-platform block tracker).
        /// </summary>
        private async Task<(ScrapedProduct Product, bool NotFound, bool Blocked)> FetchCurrentAsync(string productUrl, CancellationToken cancellationToken)
        {
            if (!_scrapers.TryResolve(productUrl, out var scraper) || !scraper.TryNormalizeProductUrl(productUrl, out _))
            {
                _logger.LogWarning("⚠️ Unsupported platform or invalid link: {Url}", productUrl);
                return (null, false, false);
            }

            try
            {
                // Inside the scraper is dual-layer (all strategies fail → throws → the catch below returns null)
                var product = await scraper.GetProductAsync(productUrl, cancellationToken);
                _blocks.RecordSuccess(scraper.Platform);
                return (product, false, false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (ScrapeErrors.IsNotFound(ex))
                {
                    _blocks.RecordSuccess(scraper.Platform); // the platform still answers normally (the page is just gone)
                    return (null, true, false);
                }

                bool blocked = ScrapeErrors.IsBlocked(ex);
                if (blocked) RegisterBlocked(scraper.Platform, ex);
                _logger.LogWarning("⚠️ Could not fetch data from {Platform} for link {Url}: {Message}", scraper.Platform, productUrl, ex.Message);
                return (null, false, blocked);
            }
        }

        private void RegisterBlocked(string platform, Exception ex)
        {
            if (_blocks.RecordBlocked(platform, ex.Message) && _blocks.IsPaused(platform, out var until))
            {
                _logger.LogWarning("⛔ {Platform} keeps blocking requests (403/429) – pausing crawling of this platform until {Until:HH:mm dd/MM} (Vietnam time).",
                    platform, ToVietnamTime(until));
            }
        }

        private string PlatformOf(string productUrl) => _scrapers.TryResolve(productUrl, out var scraper) ? scraper.Platform : null;

        private static DateTimeOffset ToVietnamTime(DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, VietnamTz);
    }
}
