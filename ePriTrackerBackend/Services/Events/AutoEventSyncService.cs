using System.Collections.Concurrent;
using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Models.Mappings;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Services.PriceCronJob;
using Microsoft.Extensions.Caching.Memory;

namespace ePriTrackerBackend.Services.Events
{
    /// <summary>
    /// Syncs events of AUTO-PUBLISHING platforms (<see cref="IAutoEventSource"/>, e.g. CellphoneS) – not through the Admin:
    /// events running on the platform → published to the user page right away; expired / gone from the platform → deleted.
    /// </summary>
    public interface IAutoEventSyncService
    {
        /// <summary>Syncs every auto-publishing platform (Hangfire job "sync-auto-events-job").</summary>
        Task SyncAllAsync(CancellationToken cancellationToken = default);

        /// <returns>false if the platform has no auto source or the page could not be read (nothing is deleted in that case).</returns>
        Task<bool> SyncPlatformAsync(string platform, CancellationToken cancellationToken = default);
    }

    public class AutoEventSyncService : IAutoEventSyncService
    {
        /// <summary>Events whose end time the platform does not give (e.g. "Deal sốc mỗi ngày") live this long after each time they are seen.
        /// If the job stops / the platform changes its layout → the event expires by itself instead of hanging forever.</summary>
        public static readonly TimeSpan RollingLifetime = TimeSpan.FromHours(6);

        /// <summary>Fewer valid products than this → probably a misread page, not published (the old version is kept if any).</summary>
        public const int MinProducts = 4;

        /// <summary>Number of product images combined into the cover image (2×2 grid).</summary>
        public const int PreviewImageCount = 4;

        // The Hangfire job and a "lazy" sync (server just started) can run at the same time → avoid adding duplicate events.
        // One lock PER PLATFORM: a slow platform (HACOM renders its page in a browser) no longer holds up the others.
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> SyncLocks = new(StringComparer.OrdinalIgnoreCase);

        private readonly IEnumerable<IAutoEventSource> _sources;
        private readonly IEventRepository _events;
        private readonly IUnitOfWork _unitOfWork;
        private readonly IMemoryCache _cache;
        private readonly TimeProvider _time;
        private readonly ILogger<AutoEventSyncService> _logger;
        private readonly IScraperMetrics _metrics;
        private readonly IAutoEventSyncStatusStore _status;
        private readonly ISaleCrawlTrigger _saleTrigger;

        public AutoEventSyncService(
            IEnumerable<IAutoEventSource> sources,
            IEventRepository events,
            IUnitOfWork unitOfWork,
            IMemoryCache cache,
            ILogger<AutoEventSyncService> logger,
            TimeProvider timeProvider = null,
            IScraperMetrics metrics = null,
            IAutoEventSyncStatusStore status = null,
            ISaleCrawlTrigger saleTrigger = null)
        {
            _metrics = metrics ?? NullScraperMetrics.Instance;
            _status = status ?? new AutoEventSyncStatusStore();
            _saleTrigger = saleTrigger;
            _sources = sources ?? throw new ArgumentNullException(nameof(sources));
            _events = events ?? throw new ArgumentNullException(nameof(events));
            _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _time = timeProvider ?? TimeProvider.System;
        }

        public async Task SyncAllAsync(CancellationToken cancellationToken = default)
        {
            foreach (var source in _sources)
            {
                await SyncPlatformAsync(source.Platform, cancellationToken);
            }
        }

        public async Task<bool> SyncPlatformAsync(string platform, CancellationToken cancellationToken = default)
        {
            var source = _sources.FirstOrDefault(s => string.Equals(s.Platform, platform, StringComparison.OrdinalIgnoreCase));
            if (source == null) return false;

            var syncLock = SyncLocks.GetOrAdd(source.Platform, _ => new SemaphoreSlim(1, 1));
            await syncLock.WaitAsync(cancellationToken);
            try
            {
                IReadOnlyList<ScrapedEvent> liveEvents;
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    liveEvents = await source.GetLiveEventsAsync(cancellationToken);
                    _metrics.Record(new ScrapeRecord
                    {
                        Platform = source.Platform, Operation = ScrapeOperations.Events, Success = true,
                        Duration = stopwatch.Elapsed, Target = $"{liveEvents.Count} events"
                    });
                }
                catch (Exception ex)
                {
                    // Network error / page layout changed → keep the DB as is; old events still expire by EndsAt
                    _logger.LogWarning(ex, "⚠️ Could not read {Platform} events, keeping the old data.", source.Platform);
                    _metrics.Record(new ScrapeRecord
                    {
                        Platform = source.Platform, Operation = ScrapeOperations.Events, Success = false,
                        Duration = stopwatch.Elapsed, Target = "Event sync", Error = ex.Message
                    });
                    _status.Set(new AutoEventSyncStatus
                    {
                        Platform = source.Platform, RunAt = _time.GetUtcNow(), Success = false,
                        DurationMs = stopwatch.ElapsedMilliseconds, Error = ex.Message
                    });
                    return false;
                }

                var (published, removed) = await ApplyAsync(source.Platform, liveEvents);
                _status.Set(new AutoEventSyncStatus
                {
                    Platform = source.Platform, RunAt = _time.GetUtcNow(), Success = true, DurationMs = stopwatch.ElapsedMilliseconds,
                    EventsFound = liveEvents.Count, EventsShown = published, EventsRemoved = removed
                });
                return true;
            }
            finally
            {
                syncLock.Release();
            }
        }

        private async Task<(int Published, int Removed)> ApplyAsync(string platform, IReadOnlyList<ScrapedEvent> liveEvents)
        {
            var now = _time.GetUtcNow();
            var stored = await _events.GetByPlatformAsync(platform);
            var seenLinks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var toCache = new List<(Guid EventId, List<LiveEventProductDTO> Products, DateTimeOffset EndsAt)>();
            int published = 0;

            foreach (var scraped in liveEvents.Where(e => !string.IsNullOrWhiteSpace(e.Url)))
            {
                seenLinks.Add(scraped.Url);

                var products = scraped.Products.Where(IsValidProduct).ToList();
                var endsAt = scraped.EndsAt ?? now + RollingLifetime;
                if (string.IsNullOrWhiteSpace(scraped.Title) || products.Count < MinProducts || endsAt <= now)
                {
                    // Suspicious data → not published; a previously published version (if any) is kept until it expires
                    _logger.LogWarning("Skipping {Platform} event \"{Title}\": {Count} valid products, expires at {EndsAt}.",
                        platform, scraped.Title, products.Count, endsAt);
                    continue;
                }

                var evt = stored.FirstOrDefault(e => string.Equals(e.EventLink, scraped.Url, StringComparison.OrdinalIgnoreCase));
                if (evt == null)
                {
                    evt = new Event
                    {
                        EventId = Guid.NewGuid(),
                        Platform = platform,
                        EventLink = scraped.Url,
                        CreatedAt = now.UtcDateTime
                    };
                    _events.Add(evt);
                    stored.Add(evt);
                }

                evt.Title = scraped.Title.Trim();
                evt.ImageUrl = !string.IsNullOrWhiteSpace(scraped.ImageUrl) ? scraped.ImageUrl : products[0].ImageUrl ?? "";
                // No banner of its own → the FE combines the first few product images to show what the event sells; has a banner (GearVN) → use the banner
                evt.PreviewImageUrls = scraped.ImageIsBanner && !string.IsNullOrWhiteSpace(scraped.ImageUrl)
                    ? null
                    : products
                        .Select(p => p.ImageUrl)
                        .Where(url => !string.IsNullOrWhiteSpace(url))
                        .Distinct()
                        .Take(PreviewImageCount)
                        .ToList();
                evt.EndsAt = endsAt;
                evt.EndsAtIsExact = scraped.EndsAt != null;
                evt.IsPublished = !evt.IsHiddenByAdmin; // hidden by the Admin → stays hidden across sync runs

                toCache.Add((evt.EventId, products.Select(p => p.ToLiveEventProductDto()).ToList(), endsAt));
                if (evt.IsPublished) published++;
            }

            // Delete for good: expired, or an event with an exact end time (flash sale) that the platform no longer returns.
            // Rolling-deadline events missing from this run are left to expire: their source may be read less often
            // (e.g. CellphoneS deals read from the home page every 2 hours) – missing one run does not mean it ended.
            var removed = stored.Where(e => (e.EndsAt != null && e.EndsAt <= now)
                                         || (e.EndsAtIsExact && !seenLinks.Contains(e.EventLink))).ToList();
            if (removed.Count > 0) _events.RemoveRange(removed);

            await _unitOfWork.SaveChangesAsync();
            EventService.InvalidatePublishedEvents(_cache);

            foreach (var evt in removed) _cache.Remove(EventService.LiveProductsCacheKey(evt.EventId));
            foreach (var (eventId, products, endsAt) in toCache)
            {
                _cache.Set(EventService.LiveProductsCacheKey(eventId), products,
                    new MemoryCacheEntryOptions().SetAbsoluteExpiration(endsAt));
            }

            _logger.LogInformation("✅ {Platform} event sync: {Published} events visible, {Removed} events deleted.",
                platform, published, removed.Count);

            await CheckTrackedProductsOnSaleAsync(platform, toCache.SelectMany(e =>
                e.Products.Select(p => new SaleListing(e.EventId, e.EndsAt, p.ProductLink, p.LatestPrice))));
            return (published, removed.Count);
        }

        /// <summary>Tracked products listed in a running sale below their stored price → checked by the price job's next run.</summary>
        private async Task CheckTrackedProductsOnSaleAsync(string platform, IEnumerable<SaleListing> listings)
        {
            if (_saleTrigger == null) return;
            try
            {
                await _saleTrigger.CheckListedProductsAsync(listings);
            }
            catch (Exception ex)
            {
                // The events are already saved – a failed sale check only means those products wait for their normal schedule
                _logger.LogWarning(ex, "⚠️ Could not check tracked products on {Platform} sales.", platform);
            }
        }

        // Valid price and link; the original price (if any) must not be lower than the selling price
        private static bool IsValidProduct(ScrapedProduct product)
            => product.Price > 0
               && !string.IsNullOrWhiteSpace(product.Url)
               && (product.OriginalPrice == null || product.OriginalPrice >= product.Price);
    }
}
