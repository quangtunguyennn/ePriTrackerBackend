using System.Collections.Concurrent;
using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Models.Mappings;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Services.PriceCronJob;
using ePriTrackerBackend.Services.Suggestions;
using Microsoft.Extensions.Caching.Memory;

namespace ePriTrackerBackend.Services.Events
{
    public enum PublishEventResult
    {
        Created,
        Republished
    }

    public enum LiveProductsStatus
    {
        Ok,
        EventNotFound,
        NoProducts,

        /// <summary>Scraping took longer than <see cref="EventService.UserWaitLimit"/> – it keeps running and will be cached for the next visit.</summary>
        StillLoading
    }

    public sealed class LiveProductsResult
    {
        public LiveProductsStatus Status { get; init; }
        public List<LiveEventProductDTO> Products { get; init; } = new List<LiveEventProductDTO>();
    }

    /// <summary>
    /// Promotional event business logic.
    /// - Tiki events: the Admin previews/publishes/unpublishes/deletes them (the "Admin" methods only work with the platform of <see cref="IEventScraper"/>).
    /// - Auto-published events (CellphoneS...): added/removed by <see cref="IAutoEventSyncService"/>, NOT shown on the Admin page.
    /// Users see unexpired events of every platform and their live products (cached).
    /// </summary>
    public interface IEventService
    {
        /// <summary>Events running on the platform, merged with the state saved in the DB, plus expired events (IsExpired).</summary>
        Task<List<Event>> GetPreviewAsync();
        Task<PublishEventResult> PublishAsync(Event evt);
        Task<List<Event>> GetAllForAdminAsync();

        /// <returns>The new IsPublished state, null if not found.</returns>
        Task<bool?> TogglePublishAsync(Guid eventId);

        /// <summary>Visible, unexpired events. Also hard-deletes Admin-published events older than 14 days.</summary>
        Task<List<Event>> GetPublishedAsync();
        /// <summary>Returns a currently public event, or null when it is hidden, expired, or missing.</summary>
        Task<Event> GetPublishedByIdAsync(Guid eventId);

        /// <summary>
        /// Live products of an event: cache first, otherwise scrape now and cache. The user waits at most <see cref="EventService.UserWaitLimit"/>;
        /// an event that just scraped empty is remembered for 10 minutes (returns NoProducts right away instead of scraping on every visit).
        /// <paramref name="allowScrape"/> = false (anonymous visitor): only reads the cache, never calls the platform – empty cache → StillLoading.
        /// </summary>
        Task<LiveProductsResult> GetLiveProductsAsync(Guid eventId, bool allowScrape = true);

        /// <summary>
        /// Just published by the Admin: scrape now to know the product count (and warm the cache). Null = not done within the wait time (keeps running).
        /// </summary>
        Task<int?> CheckLiveProductCountAsync(Guid eventId);

        /// <summary>Re-scrape and cache live products of every Admin-published event (Hangfire job).</summary>
        Task RefreshAllLiveProductsCacheAsync();

        /// <returns>false if not found.</returns>
        Task<bool> DeleteAsync(Guid eventId);
    }

    public class EventService : IEventService
    {
        private static readonly TimeSpan LiveProductsCacheDuration = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan EmptyResultCacheDuration = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan EventRetention = TimeSpan.FromDays(14);

        // Each event is scraped only once at a time (many users opening it together / the 30-minute job overlapping a user visit):
        // they share one Task. Static because EventService is scoped, while a scrape may keep running after the request ends
        // (scraper, browser and IMemoryCache are all singletons).
        private static readonly ConcurrentDictionary<Guid, Lazy<Task<List<LiveEventProductDTO>>>> InFlightScrapes = new();

        /// <summary>Maximum time a user waits for event products to be scraped (Tiki event pages are heavy, some hang for up to 90 seconds).</summary>
        public TimeSpan UserWaitLimit { get; init; } = TimeSpan.FromSeconds(25);

        private readonly IEventRepository _events;
        private readonly IEventScraper _eventScraper;
        private readonly IAutoEventLazySync _autoEvents;
        private readonly IUnitOfWork _unitOfWork;
        private readonly IMemoryCache _cache;
        private readonly ILogger<EventService> _logger;
        private readonly ISaleCrawlTrigger _saleTrigger;

        public EventService(
            IEventRepository events,
            IEventScraper eventScraper,
            IAutoEventLazySync autoEvents,
            IUnitOfWork unitOfWork,
            IMemoryCache cache,
            ILogger<EventService> logger,
            ISaleCrawlTrigger saleTrigger = null)
        {
            _saleTrigger = saleTrigger;
            _events = events ?? throw new ArgumentNullException(nameof(events));
            _eventScraper = eventScraper ?? throw new ArgumentNullException(nameof(eventScraper));
            _autoEvents = autoEvents ?? throw new ArgumentNullException(nameof(autoEvents));
            _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
            _cache = cache ?? throw new ArgumentNullException(nameof(cache));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public static string LiveProductsCacheKey(Guid eventId) => $"EventProducts_{eventId}";

        /// <summary>
        /// Visible events (the public events page – the most visited anonymous endpoint). Kept for <see cref="PublishedEventsCacheDuration"/> (a safety net for changes made outside the app, e.g. directly in the DB)
        /// and removed at once whenever events change (<see cref="InvalidatePublishedEvents"/>); expiry by EndsAt is still applied on every read.
        /// </summary>
        public const string PublishedEventsCacheKey = "PublishedEvents";
        public static readonly TimeSpan PublishedEventsCacheDuration = TimeSpan.FromMinutes(10);

        /// <summary>Call after any change to the Event table (publish, hide, delete, auto sync).</summary>
        public static void InvalidatePublishedEvents(IMemoryCache cache) => cache.Remove(PublishedEventsCacheKey);

        /// <summary>Marks "just scraped empty" – separate from the list key so it never mixes with the real product cache.</summary>
        public static string EmptyLiveProductsCacheKey(Guid eventId) => $"EventProductsEmpty_{eventId}";

        /// <summary>Platform whose events are managed by the Admin (Tiki).</summary>
        private string AdminPlatform => _eventScraper.Platform;

        public async Task<List<Event>> GetPreviewAsync()
        {
            var scrapedEvents = (await _eventScraper.GetCurrentEventsAsync())
                .Select(e => e.ToEventEntity())
                .ToList();

            // Only events of the Admin-managed platform – auto-published events (CellphoneS) must not be treated as "expired on Tiki"
            var dbEvents = await _events.GetByPlatformAsync(AdminPlatform);

            var finalEvents = new List<Event>();
            var activeDbEventIds = new HashSet<Guid>(); // IDs of events that are still running

            // 1. EVENTS STILL ON THE PLATFORM: match the DB by title or link (query string ignored)
            foreach (var scraped in scrapedEvents)
            {
                scraped.Platform = AdminPlatform;
                string scrapedTitle = scraped.Title?.Trim().ToLower() ?? "";
                string scrapedBaseLink = scraped.EventLink?.Split('?')[0] ?? "";

                var existingDbEvent = dbEvents.FirstOrDefault(e =>
                    (e.Title != null && e.Title.Trim().ToLower() == scrapedTitle) ||
                    (e.EventLink != null && e.EventLink.Split('?')[0] == scrapedBaseLink)
                );

                if (existingDbEvent != null)
                {
                    scraped.IsPublished = existingDbEvent.IsPublished;
                    scraped.EventId = existingDbEvent.EventId;
                    scraped.LiveProductCount = CachedProductCount(existingDbEvent.EventId);
                    activeDbEventIds.Add(existingDbEvent.EventId); // mark this event as still running
                }
                else
                {
                    scraped.IsPublished = false;
                    scraped.EventId = Guid.Empty;
                }
                finalEvents.Add(scraped);
            }

            // 2. EVENTS IN THE DB BUT NO LONGER ON THE PLATFORM → mark as expired and merge into the returned list
            foreach (var expired in dbEvents.Where(e => !activeDbEventIds.Contains(e.EventId)))
            {
                expired.IsExpired = true;
                finalEvents.Add(expired);
            }

            return finalEvents;
        }

        public async Task<PublishEventResult> PublishAsync(Event evt)
        {
            // The Admin can only publish events of the platform it manages (Tiki)
            evt.Platform = AdminPlatform;
            evt.EndsAt = null;
            evt.EndsAtIsExact = false;
            evt.PreviewImageUrls = null;

            // Match on the event Title or EventLink
            var existingEvent = await _events.FindByTitleOrLinkAsync(evt.Title, evt.EventLink, AdminPlatform);

            if (existingEvent == null)
            {
                evt.EventId = Guid.NewGuid();
                evt.CreatedAt = DateTime.UtcNow;
                evt.IsPublished = true;

                _events.Add(evt);
                await _unitOfWork.SaveChangesAsync();
                InvalidatePublishedEvents(_cache);
                return PublishEventResult.Created;
            }

            // Already exists: just make it visible again and keep the old ID (returned to the caller, e.g. to check the product count)
            existingEvent.IsPublished = true;
            existingEvent.CreatedAt = DateTime.UtcNow;
            await _unitOfWork.SaveChangesAsync();
            InvalidatePublishedEvents(_cache);
            evt.EventId = existingEvent.EventId;
            return PublishEventResult.Republished;
        }

        public async Task<List<Event>> GetAllForAdminAsync()
        {
            var events = await _events.GetByPlatformNewestFirstAsync(AdminPlatform);
            foreach (var evt in events) evt.LiveProductCount = CachedProductCount(evt.EventId);
            return events;
        }

        public async Task<int?> CheckLiveProductCountAsync(Guid eventId)
        {
            var evt = await FindAdminEventAsync(eventId);
            if (evt == null) return null;

            _cache.Remove(EmptyLiveProductsCacheKey(eventId)); // the Admin is checking on purpose → really scrape again
            var products = await WaitForScrapeAsync(eventId, evt.EventLink);
            return products?.Count;
        }

        /// <summary>Product count from the cache: the real count, 0 = just scraped empty, null = not scraped yet (or the cache expired).</summary>
        private int? CachedProductCount(Guid eventId)
        {
            if (TryGetCachedProducts(eventId, out var products)) return products.Count;
            return _cache.TryGetValue(EmptyLiveProductsCacheKey(eventId), out _) ? 0 : null;
        }

        public async Task<bool?> TogglePublishAsync(Guid eventId)
        {
            var evt = await FindAdminEventAsync(eventId);
            if (evt == null) return null;

            evt.IsPublished = !evt.IsPublished;
            await _unitOfWork.SaveChangesAsync();
            InvalidatePublishedEvents(_cache);
            return evt.IsPublished;
        }

        public async Task<List<Event>> GetPublishedAsync()
        {
            if (!_cache.TryGetValue(PublishedEventsCacheKey, out List<Event> published))
            {
                // AUTO DELETE: Admin-published events older than 14 days are hard-deleted from the DB (auto-published events are deleted by the sync job)
                var expiredEvents = await _events.GetCreatedBeforeAsync(DateTime.UtcNow - EventRetention, AdminPlatform);
                if (expiredEvents.Any())
                {
                    _events.RemoveRange(expiredEvents);
                    await _unitOfWork.SaveChangesAsync();
                }

                published = await _events.GetPublishedNewestFirstAsync();
                _cache.Set(PublishedEventsCacheKey, published, PublishedEventsCacheDuration);
            }

            // Expired (EndsAt) → hidden immediately without waiting for the delete job. Filtered in memory on every read (also for cached lists):
            // the table is small, and SQLite (tests) cannot compare DateTimeOffset.
            var now = DateTimeOffset.UtcNow;
            return published
                .Where(e => e.EndsAt == null || e.EndsAt > now)
                .ToList();
        }

        public async Task<Event> GetPublishedByIdAsync(Guid eventId)
        {
            var evt = await _events.FindByIdAsync(eventId);
            if (evt == null || !evt.IsPublished || (evt.EndsAt.HasValue && evt.EndsAt <= DateTimeOffset.UtcNow))
                return null;

            if (evt.Platform == AdminPlatform && evt.CreatedAt < DateTime.UtcNow - EventRetention)
                return null;

            return evt;
        }

        public async Task<LiveProductsResult> GetLiveProductsAsync(Guid eventId, bool allowScrape = true)
        {
            // STEP 1: cache filled by the Hangfire job → return right away
            if (TryGetCachedProducts(eventId, out var cachedProducts))
            {
                return new LiveProductsResult { Status = LiveProductsStatus.Ok, Products = cachedProducts };
            }

            // STEP 2: empty cache or the job has not run yet → scrape now
            var evt = await _events.FindByIdAsync(eventId);
            if (evt == null) return new LiveProductsResult { Status = LiveProductsStatus.EventNotFound };

            // Anonymous visitor: do not trigger scraping (anyone can call this API) – wait for the job to fill the cache
            if (!allowScrape)
            {
                return _cache.TryGetValue(EmptyLiveProductsCacheKey(eventId), out _)
                    ? new LiveProductsResult { Status = LiveProductsStatus.NoProducts }
                    : new LiveProductsResult { Status = LiveProductsStatus.StillLoading };
            }

            if (evt.Platform != AdminPlatform)
            {
                // Auto-published events: products are available after every sync run (e.g. right after a server restart → sync runs immediately).
                // One shared run per platform however many users ask (IAutoEventLazySync); the user waits at most UserWaitLimit.
                var sync = _autoEvents.EnsureSyncedAsync(evt.Platform);
                if (await Task.WhenAny(sync, Task.Delay(UserWaitLimit)) != sync)
                    return new LiveProductsResult { Status = LiveProductsStatus.StillLoading };
                await sync;
                return TryGetCachedProducts(eventId, out var synced)
                    ? new LiveProductsResult { Status = LiveProductsStatus.Ok, Products = synced }
                    : new LiveProductsResult { Status = LiveProductsStatus.NoProducts };
            }

            // Scraped empty within the last 10 minutes (coupon page, sale not open yet...) → return right away, do not make the user wait for another scrape
            if (_cache.TryGetValue(EmptyLiveProductsCacheKey(eventId), out _))
                return new LiveProductsResult { Status = LiveProductsStatus.NoProducts };

            // STEP 3: scrape (reusing a running scrape if any); the result is cached for later users
            var products = await WaitForScrapeAsync(eventId, evt.EventLink);
            if (products == null) return new LiveProductsResult { Status = LiveProductsStatus.StillLoading };

            return products.Count == 0
                ? new LiveProductsResult { Status = LiveProductsStatus.NoProducts }
                : new LiveProductsResult { Status = LiveProductsStatus.Ok, Products = products };
        }

        public async Task RefreshAllLiveProductsCacheAsync()
        {
            // Auto-published events are refreshed by their own sync job
            var activeEvents = (await _events.GetPublishedNewestFirstAsync()).Where(e => e.Platform == AdminPlatform);

            foreach (var evt in activeEvents)
            {
                try
                {
                    // The job also retries events that were empty (products appear once the sale opens) – waits until done, no limit like for users
                    var products = await StartOrJoinScrape(evt.EventId, evt.EventLink);
                    await CheckTrackedProductsOnSaleAsync(evt.EventId, evt.EndsAt, products);
                }
                catch (Exception ex)
                {
                    // One failing event must not break the whole cache refresh
                    _logger.LogError(ex, "Failed to scrape event {EventId}", evt.EventId);
                }
            }
        }

        /// <summary>Tracked products listed in the sale below their stored price → checked by the price job's next run.</summary>
        private async Task CheckTrackedProductsOnSaleAsync(Guid eventId, DateTimeOffset? endsAt, List<LiveEventProductDTO> products)
        {
            if (_saleTrigger == null || products == null || products.Count == 0) return;
            try
            {
                await _saleTrigger.CheckListedProductsAsync(products.Select(p => new SaleListing(eventId, endsAt, p.ProductLink, p.LatestPrice)));
            }
            catch (Exception ex)
            {
                // The products are cached already – a failed sale check only means they wait for their normal schedule
                _logger.LogWarning(ex, "Could not check tracked products on sale in event {EventId}", eventId);
            }
        }

        /// <summary>Waits for the scrape for at most <see cref="UserWaitLimit"/>. Null = not done (the scrape keeps running, its result goes to the cache).</summary>
        private async Task<List<LiveEventProductDTO>> WaitForScrapeAsync(Guid eventId, string eventLink)
        {
            var scrape = StartOrJoinScrape(eventId, eventLink);
            if (await Task.WhenAny(scrape, Task.Delay(UserWaitLimit)) != scrape)
            {
                _logger.LogWarning("Scraping event {EventId} products took longer than {Seconds}s – returning 'loading' and continuing in the background.", eventId, UserWaitLimit.TotalSeconds);
                return null;
            }
            return await scrape;
        }

        private Task<List<LiveEventProductDTO>> StartOrJoinScrape(Guid eventId, string eventLink)
            => InFlightScrapes.GetOrAdd(eventId, id => new Lazy<Task<List<LiveEventProductDTO>>>(() => ScrapeAndCacheAsync(id, eventLink))).Value;

        // Uses nothing scoped (can keep running after the request ends): scraper + cache + logger are all singletons
        private async Task<List<LiveEventProductDTO>> ScrapeAndCacheAsync(Guid eventId, string eventLink)
        {
            try
            {
                var products = await ScrapeLiveProductsAsync(eventLink);
                if (products.Count > 0)
                {
                    CacheLiveProducts(eventId, products);
                    _cache.Remove(EmptyLiveProductsCacheKey(eventId));
                }
                else
                {
                    _cache.Set(EmptyLiveProductsCacheKey(eventId), true,
                        new MemoryCacheEntryOptions().SetAbsoluteExpiration(EmptyResultCacheDuration));
                }
                return products;
            }
            finally
            {
                InFlightScrapes.TryRemove(eventId, out _);
            }
        }

        public async Task<bool> DeleteAsync(Guid eventId)
        {
            var evt = await FindAdminEventAsync(eventId);
            if (evt == null) return false;

            _events.Remove(evt);
            await _unitOfWork.SaveChangesAsync();
            InvalidatePublishedEvents(_cache);
            return true;
        }

        /// <summary>Auto-published events are not managed by the Admin → treated as not found.</summary>
        private async Task<Event> FindAdminEventAsync(Guid eventId)
        {
            var evt = await _events.FindByIdAsync(eventId);
            return evt != null && evt.Platform == AdminPlatform ? evt : null;
        }

        private bool TryGetCachedProducts(Guid eventId, out List<LiveEventProductDTO> products)
            => _cache.TryGetValue(LiveProductsCacheKey(eventId), out products);

        private async Task<List<LiveEventProductDTO>> ScrapeLiveProductsAsync(string eventLink)
            => (await _eventScraper.GetEventProductsAsync(eventLink))
                .Select(p => p.ToLiveEventProductDto())
                .ToList();

        private void CacheLiveProducts(Guid eventId, List<LiveEventProductDTO> products)
            => _cache.Set(LiveProductsCacheKey(eventId), products,
                new MemoryCacheEntryOptions().SetAbsoluteExpiration(LiveProductsCacheDuration));
    }
}
