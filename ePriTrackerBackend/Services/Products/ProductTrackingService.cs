using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.Core;
using ePriTrackerBackend.Services.PriceCronJob;
using ePriTrackerBackend.Services.Suggestions;

namespace ePriTrackerBackend.Services.Products
{
    public enum TrackDealResult
    {
        Added,
        AlreadyTracking
    }

    /// <summary>Result of <see cref="IProductTrackingService.CheckAddProductAsync"/>.</summary>
    /// <param name="NormalizedLink">The link as stored in the database.</param>
    /// <param name="NeedsFetch">true when adding has to read the platform first (new product, or one flagged "gone from the platform").</param>
    public sealed record AddProductCheck(string NormalizedLink, bool NeedsFetch);

    public interface IProductTrackingService
    {
        /// <returns>The tracked product's id.</returns>
        Task<Guid> AddProductAsync(string productLink, string userEmail, decimal? targetPrice = null);

        /// <summary>
        /// Validates the link without reading the platform. Throws the same errors as <see cref="AddProductAsync"/> for an empty
        /// or unsupported link, so the caller can answer at once and queue only the slow part.
        /// </summary>
        Task<AddProductCheck> CheckAddProductAsync(string productLink);
        Task<TrackDealResult> TrackDealAsync(Guid userId, TrackDealDto deal);
        Task<List<TrackedProductDTO>> GetTrackedProductsAsync(string userEmail, string search = null);
        Task<PagedTrackedProductsResponse> GetTrackedProductsPageAsync(
            string userEmail, string search, string store, string priceStatus, string availability,
            string sort, int page, int pageSize);
        Task<TrackedProductDTO> GetTrackedProductAsync(Guid productId, string userEmail);
        Task<Product> GetProductAsync(Guid productId);
        Task<bool> UntrackProductAsync(Guid productId, string userEmail);
        Task<bool> CanAccessProductAsync(Guid productId, string userEmail, bool isAdmin);
    }

    public class ProductTrackingService : IProductTrackingService
    {
        public const string InvalidLinkMessage = "Invalid product link or unsupported platform.";
        public const string DelistedMessage = "This product is no longer sold on the platform.";
        private static readonly Regex CampaignCodeRegex = new Regex(@"itm_campaign=([^&]+)", RegexOptions.Compiled);

        private readonly IUserRepository _users;
        private readonly IProductRepository _products;
        private readonly ITrackedItemRepository _trackedItems;
        private readonly IEventRepository _events;
        private readonly IPriceHistoryRepository _priceHistories;
        private readonly IPlatformScraperResolver _scrapers;
        private readonly IUnitOfWork _unitOfWork;
        private readonly NewProductGate _newProducts;
        private readonly ILogger<ProductTrackingService> _logger;

        private static readonly TimeZoneInfo VietnamTz = GetVietnamTimeZone();

        private static TimeZoneInfo GetVietnamTimeZone()
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Ho_Chi_Minh"); }
            catch { return TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time"); }
        }

        private static DateTimeOffset GetNowVn() => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, VietnamTz);

        public ProductTrackingService(
            IUserRepository users,
            IProductRepository products,
            ITrackedItemRepository trackedItems,
            IEventRepository events,
            IPriceHistoryRepository priceHistories,
            IPlatformScraperResolver scrapers,
            IUnitOfWork unitOfWork,
            NewProductGate newProducts,
            ILogger<ProductTrackingService> logger)
        {
            _users = users ?? throw new ArgumentNullException(nameof(users));
            _products = products ?? throw new ArgumentNullException(nameof(products));
            _trackedItems = trackedItems ?? throw new ArgumentNullException(nameof(trackedItems));
            _events = events ?? throw new ArgumentNullException(nameof(events));
            _priceHistories = priceHistories ?? throw new ArgumentNullException(nameof(priceHistories));
            _scrapers = scrapers ?? throw new ArgumentNullException(nameof(scrapers));
            _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
            _newProducts = newProducts ?? throw new ArgumentNullException(nameof(newProducts));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task<AddProductCheck> CheckAddProductAsync(string productLink)
        {
            if (string.IsNullOrWhiteSpace(productLink)) throw new ArgumentException("Product link is required.", nameof(productLink));
            if (!TryResolveLink(productLink, out _, out var normalizedLink))
                throw new Exception(InvalidLinkMessage);

            var product = await _products.FindByLinkAsync(normalizedLink);
            return new AddProductCheck(normalizedLink, product == null || product.IsDelisted);
        }

        public async Task<Guid> AddProductAsync(string productLink, string userEmail, decimal? targetPrice = null)
        {
            using var priority = ScrapePriority.UserFacing(); // user-initiated (request or track queue): platform requests go before background jobs'
            if (string.IsNullOrWhiteSpace(productLink)) throw new ArgumentException("Product link is required.", nameof(productLink));
            if (string.IsNullOrWhiteSpace(userEmail)) throw new ArgumentException("User email is required.", nameof(userEmail));

            var user = await _users.FindByEmailAsync(userEmail);
            if (user == null) throw new Exception("User not found.");

            if (!TryResolveLink(productLink, out var scraper, out var normalizedLink))
                throw new Exception(InvalidLinkMessage);

            var product = await _products.FindByLinkAsync(normalizedLink);
            if (product == null)
            {
                product = await CreateProductOnceAsync(normalizedLink, () => ScrapeNewProductAsync(scraper, normalizedLink));
            }
            else if (product.IsDelisted)
            {
                // Already flagged "gone from the platform": check again now – still removed → error, page is back → scraped normally again
                await EnsureBackOnPlatformAsync(scraper, product);
                await _unitOfWork.SaveChangesAsync();
            }

            if (await _trackedItems.ExistsAsync(user.UserId, product.ProductId)) return product.ProductId;

            bool added = await SaveTrackerAsync(new Item
            {
                UserId = user.UserId,
                ProductId = product.ProductId,
                InitialPrice = CurrentPriceOrNull(product),
                TargetPrice = targetPrice
            });
            if (!added) return product.ProductId; // double click: the other request saved the tracking row a moment earlier

            await AfterTrackerAddedAsync(product.ProductId);
            await LinkToCampaignEventAsync(productLink, product.ProductId);
            return product.ProductId;
        }

        /// <summary>Supported platform + normalized link short enough for the unique column (<see cref="Product.ProductLinkMaxLength"/>).</summary>
        private bool TryResolveLink(string productLink, out IPlatformScraper scraper, out string normalizedLink)
        {
            normalizedLink = null;
            return _scrapers.TryResolve(productLink, out scraper)
                && scraper.TryNormalizeProductUrl(productLink, out normalizedLink)
                && normalizedLink.Length <= Product.ProductLinkMaxLength;
        }

        /// <summary>
        /// Creates a product that is not in the database yet – once per link even when many users add it at the same moment
        /// (<see cref="NewProductGate"/>): the first request scrapes and saves, the others wait and load the saved row.
        /// </summary>
        private async Task<Product> CreateProductOnceAsync(string normalizedLink, Func<Task<Product>> build)
        {
            await _newProducts.RunAsync(normalizedLink, () => SaveNewProductAsync(normalizedLink, build));
            return await _products.FindByLinkAsync(normalizedLink)
                ?? throw new InvalidOperationException("The new product was not saved.");
        }

        private async Task<Guid> SaveNewProductAsync(string normalizedLink, Func<Task<Product>> build)
        {
            // Saved by another request just before this creation started
            var existing = await _products.FindByLinkAsync(normalizedLink);
            if (existing != null) return existing.ProductId;

            var product = await build();
            _products.Add(product);
            AddInitialPriceHistory(product);
            try
            {
                await _unitOfWork.SaveChangesAsync();
                return product.ProductId;
            }
            catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
            {
                // Another server instance saved the same link first → use its row
                _unitOfWork.DiscardPendingChanges();
                var winner = await _products.FindByLinkAsync(normalizedLink);
                if (winner == null) throw;
                return winner.ProductId;
            }
        }

        /// <summary>Saves a tracking row; false when the user already tracks the product (unique index hit by a simultaneous request).</summary>
        private async Task<bool> SaveTrackerAsync(Item item)
        {
            _trackedItems.Add(item);
            try
            {
                await _unitOfWork.SaveChangesAsync();
                return true;
            }
            catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
            {
                _unitOfWork.DiscardPendingChanges();
                return false;
            }
        }

        /// <summary>
        /// Counter, highest target and crawl schedule after a tracking row was saved – each step one UPDATE statement, so users adding
        /// the same product at the same moment cannot overwrite each other (see <see cref="IProductRepository.RecountTrackersAsync"/>).
        /// </summary>
        private async Task AfterTrackerAddedAsync(Guid productId)
        {
            await _products.RecountTrackersAsync(productId);
            await _products.RefreshMaxTargetPriceAsync(productId);
            await RescheduleAsync(productId, trackerAdded: true);
        }

        /// <summary>
        /// Applies the tier the product has now that its trackers changed, without waiting for its next crawl:
        /// planned = last successful check + the new interval (now when that time has passed).
        /// A new tracker that made the product more urgent (shorter interval) can only move the next crawl EARLIER – e.g. a target set
        /// close to the price of a product checked twice a day is checked within the hour, not 12 hours later. A removed tracker that
        /// made it less urgent can only move it LATER, so a check or retry already planned is never pulled forward. Otherwise the
        /// planned time is kept as it is (no reshuffling each time someone adds or removes the product). A product just scraped while
        /// being added is not crawled again right away; one nobody tracked for days is crawled in the next run.
        /// </summary>
        private async Task RescheduleAsync(Guid productId, bool trackerAdded)
        {
            var product = await _products.FindByIdAsync(productId); // read-only: the values the UPDATE statements above just wrote
            if (product == null || product.IsDelisted || product.ActiveTrackersCount <= 0) return;

            var now = GetNowVn(); // Vietnam time
            var (tier, interval) = CrawlSchedule.For(product, now);
            var planned = product.LastCheckedAt is { } lastChecked
                ? CrawlSchedule.PlanNext(CrawlSchedule.ToVietnamTime(lastChecked), interval)
                : now;
            if (planned < now) planned = now;

            var current = product.NextCrawlAt;
            int previousInterval = product.CurrentTier == CrawlSchedule.UntrackedTier ? int.MaxValue : product.CrawlIntervalMinutes;
            DateTimeOffset next;
            if (current == null) next = planned;
            else if (trackerAdded && interval < previousInterval) next = planned < current ? planned : current.Value;
            else if (!trackerAdded && interval > previousInterval) next = planned > current ? planned : current.Value;
            else next = current.Value;

            await _products.SetScheduleAsync(productId, tier, interval, next);
        }

        public async Task<TrackDealResult> TrackDealAsync(Guid userId, TrackDealDto deal)
        {
            using var priority = ScrapePriority.UserFacing(); // a user is waiting: platform requests go before background jobs'
            if (!TryResolveLink(deal.ProductLink, out var scraper, out var normalizedLink))
                throw new Exception(InvalidLinkMessage);

            var product = await _products.FindByLinkAsync(normalizedLink);

            if (product == null)
            {
                // Product page scraped for the regular price; scrape error → the deal's own information
                async Task<Product> Build() => await TryScrapeNewProductAsync(scraper, normalizedLink) ?? ProductFromDeal(deal, normalizedLink);
                try
                {
                    product = await CreateProductOnceAsync(normalizedLink, Build);
                }
                catch (Exception ex) when (ex is not DbUpdateException)
                {
                    // Joined a creation started by "add product", whose scrape failed – that path has no fallback, this one does
                    product = await CreateProductOnceAsync(normalizedLink, Build);
                }
            }
            else if (product.IsDelisted)
            {
                // A deal running on the platform = the product is on sale again → remove the flag, the price job crawls it right away
                Reactivate(product);
                await _unitOfWork.SaveChangesAsync();
            }

            if (await _trackedItems.ExistsAsync(userId, product.ProductId))
                return TrackDealResult.AlreadyTracking;

            bool added = await SaveTrackerAsync(new Item
            {
                ItemId = Guid.NewGuid(),
                UserId = userId,
                ProductId = product.ProductId,
                InitialPrice = CurrentPriceOrNull(product)
            });
            if (!added) return TrackDealResult.AlreadyTracking;

            await AfterTrackerAddedAsync(product.ProductId);
            return TrackDealResult.Added;
        }

        public async Task<bool> UntrackProductAsync(Guid productId, string userEmail)
        {
            var user = await _users.FindByEmailAsync(userEmail);
            if (user == null) throw new Exception("User not found.");

            var item = await _trackedItems.FindAsync(user.UserId, productId);
            if (item == null) throw new Exception("This product is not in your tracking list.");

            _trackedItems.Remove(item);
            await _unitOfWork.SaveChangesAsync();

            // Counter, highest target and schedule in single UPDATE statements (see AfterTrackerAddedAsync)
            int remaining = await _products.RecountTrackersAsync(productId);
            if (remaining == 0)
            {
                await _products.StopCrawlingIfUntrackedAsync(productId); // nobody needs its price any more: tier 4, not crawled
            }
            else
            {
                await _products.RefreshMaxTargetPriceAsync(productId); // the highest target may have just left
                await RescheduleAsync(productId, trackerAdded: false);
            }

            return true;
        }

        public async Task<List<TrackedProductDTO>> GetTrackedProductsAsync(string userEmail, string search = null)
        {
            var user = await _users.FindByEmailAsync(userEmail);
            if (user == null) return new List<TrackedProductDTO>();

            var items = (await _trackedItems.GetByUserForListAsync(user.UserId))
                .Where(i => i.Product != null);

            if (!string.IsNullOrWhiteSpace(search))
            {
                var normalizedSearch = VietnameseText.RemoveDiacritics(search.Trim());
                items = items.Where(i => normalizedSearch.Length > 0
                    && i.Product.ProductName != null
                    && VietnameseText.RemoveDiacritics(i.Product.ProductName)
                        .Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase));
            }

            return items
                .Select(i => TrackedProductDTO.ForList(i.Product, i))
                .ToList();
        }

        public async Task<PagedTrackedProductsResponse> GetTrackedProductsPageAsync(
            string userEmail, string search, string store, string priceStatus, string availability,
            string sort, int page, int pageSize)
        {
            var user = await _users.FindByEmailAsync(userEmail);
            var trackedItems = user == null
                ? new List<Item>()
                : (await _trackedItems.GetByUserForListAsync(user.UserId))
                    .Where(i => i.Product != null)
                    .ToList();
            bool hasTrackedProducts = trackedItems.Count > 0;
            IEnumerable<Item> results = trackedItems;

            if (!string.IsNullOrWhiteSpace(search))
            {
                var normalizedSearch = VietnameseText.RemoveDiacritics(search.Trim());
                results = results.Where(i => normalizedSearch.Length > 0
                    && i.Product.ProductName != null
                    && VietnameseText.RemoveDiacritics(i.Product.ProductName)
                        .Contains(normalizedSearch, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.Equals(store, "all", StringComparison.OrdinalIgnoreCase))
            {
                results = results.Where(i =>
                    _scrapers.TryResolve(i.Product.ProductLink, out var scraper)
                    && string.Equals(scraper.Platform, store, StringComparison.OrdinalIgnoreCase));
            }

            results = priceStatus.ToLowerInvariant() switch
            {
                "target-reached" => results.Where(i => IsValidPrice(i.Product.LatestPrice)
                    && IsValidPrice(i.TargetPrice) && i.Product.LatestPrice <= i.TargetPrice),
                "below-initial" => results.Where(i => IsValidPrice(i.Product.LatestPrice)
                    && IsValidPrice(i.InitialPrice) && i.Product.LatestPrice < i.InitialPrice),
                "above-initial" => results.Where(i => IsValidPrice(i.Product.LatestPrice)
                    && IsValidPrice(i.InitialPrice) && i.Product.LatestPrice > i.InitialPrice),
                "target-set" => results.Where(i => IsValidPrice(i.TargetPrice)),
                "target-unset" => results.Where(i => !IsValidPrice(i.TargetPrice)),
                _ => results
            };

            results = availability.ToLowerInvariant() switch
            {
                "delisted" => results.Where(i => i.Product.IsDelisted),
                "in-stock" => results.Where(i => !i.Product.IsDelisted && i.Product.IsInStock),
                "out-of-stock" => results.Where(i => !i.Product.IsDelisted && !i.Product.IsInStock),
                _ => results
            };

            var ordered = sort.ToLowerInvariant() switch
            {
                "price-asc" => results
                    .OrderBy(i => IsValidPrice(i.Product.LatestPrice) ? 0 : 1)
                    .ThenBy(i => IsValidPrice(i.Product.LatestPrice) ? i.Product.LatestPrice : 0)
                    .ThenBy(i => i.Product.ProductId),
                "price-desc" => results
                    .OrderBy(i => IsValidPrice(i.Product.LatestPrice) ? 0 : 1)
                    .ThenByDescending(i => IsValidPrice(i.Product.LatestPrice) ? i.Product.LatestPrice : 0)
                    .ThenBy(i => i.Product.ProductId),
                "updated" => results
                    .OrderBy(i => i.Product.LastUpdatedAt.HasValue ? 0 : 1)
                    .ThenByDescending(i => i.Product.LastUpdatedAt)
                    .ThenBy(i => i.Product.ProductId),
                "biggest-drop" => results
                    .OrderBy(i => HasValidPriceDrop(i) ? 0 : 1)
                    .ThenByDescending(i => HasValidPriceDrop(i)
                        ? i.InitialPrice.Value - i.Product.LatestPrice.Value
                        : 0)
                    .ThenBy(i => i.Product.ProductId),
                _ => results
                    .OrderByDescending(i => i.Product.AddedAt)
                    .ThenBy(i => i.Product.ProductId)
            };

            var matchingItems = ordered.ToList();
            var total = matchingItems.Count;
            var offset = (long)(page - 1) * pageSize;
            var pageItems = offset > int.MaxValue
                ? new List<TrackedProductDTO>()
                : matchingItems.Skip((int)offset).Take(pageSize)
                    .Select(i => TrackedProductDTO.ForList(i.Product, i))
                    .ToList();

            return new PagedTrackedProductsResponse(pageItems, page, pageSize, total, hasTrackedProducts);
        }

        private static bool IsValidPrice(decimal? price) => price.HasValue && price.Value > 0;

        private static bool HasValidPriceDrop(Item item)
            => IsValidPrice(item.InitialPrice)
                && IsValidPrice(item.Product.LatestPrice)
                && item.Product.LatestPrice < item.InitialPrice;

        public async Task<TrackedProductDTO> GetTrackedProductAsync(Guid productId, string userEmail)
        {
            var product = await _products.FindByIdAsync(productId);
            if (product == null) return null;
            var user = await _users.FindByEmailAsync(userEmail);
            var item = user == null ? null : await _trackedItems.FindAsync(user.UserId, productId);
            return TrackedProductDTO.From(product, item);
        }

        public Task<Product> GetProductAsync(Guid productId) => _products.FindByIdAsync(productId);

        public async Task<bool> CanAccessProductAsync(Guid productId, string userEmail, bool isAdmin)
        {
            if (isAdmin) return true;
            var user = await _users.FindByEmailAsync(userEmail);
            return user != null && await _trackedItems.ExistsAsync(user.UserId, productId);
        }

        private async Task<Product> TryScrapeNewProductAsync(IPlatformScraper scraper, string normalizedLink)
        {
            try { return await ScrapeNewProductAsync(scraper, normalizedLink); }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not scrape {Url} while tracking a deal: {Message}", normalizedLink, ex.Message);
                return null;
            }
        }

        private static Product ProductFromDeal(TrackDealDto deal, string normalizedLink)
        {
            var nowVn = GetNowVn();
            return new Product
            {
                ProductId = Guid.NewGuid(),
                ProductName = deal.ProductName,
                ProductLink = normalizedLink,
                ImageURL = deal.ImageURL,
                LatestPrice = deal.CurrentPrice,
                AddedAt = nowVn.DateTime, // Vietnam time
                LastUpdatedAt = nowVn,    // Vietnam time
                NextCrawlAt = nowVn,      // Vietnam time – not read from the platform yet: crawled in the next run
                CurrentTier = 3,
                CrawlIntervalMinutes = CrawlSchedule.FarMinutes
            };
        }

        private static decimal? CurrentPriceOrNull(Product product) => product.LatestPrice > 0 ? product.LatestPrice : null;

        private void AddInitialPriceHistory(Product product)
        {
            if (CurrentPriceOrNull(product) is not decimal price) return;
            _priceHistories.Add(new PriceHistory
            {
                ProductId = product.ProductId,
                Price = price,
                CheckedAt = product.LastUpdatedAt ?? GetNowVn() // Vietnam time
            });
        }

        /// <summary>
        /// A product flagged "gone from the platform" that someone adds again: try scraping now. Still 404 / Tiki discontinued → throws
        /// <see cref="DelistedMessage"/>; scraped → remove the flag so the price job updates it; other errors (network, blocked) → rethrow like adding a new product.
        /// </summary>
        private async Task EnsureBackOnPlatformAsync(IPlatformScraper scraper, Product product)
        {
            ScrapedProduct scraped;
            try
            {
                scraped = await scraper.GetProductAsync(product.ProductLink);
            }
            catch (Exception ex) when (ScrapeErrors.IsNotFound(ex))
            {
                throw new Exception(DelistedMessage);
            }

            if (scraped.IsDiscontinued) throw new Exception(DelistedMessage);

            _logger.LogInformation("A previously removed product is back on the platform, removing the flag: {Url}", product.ProductLink);
            Reactivate(product);
        }

        /// <summary>Removes the "gone from the platform" flag; the price job crawls it again on the next run.</summary>
        private static void Reactivate(Product product)
        {
            product.IsDelisted = false;
            product.DelistedAt = null;
            product.NotFoundCount = 0;
            product.FirstNotFoundAt = null;
            product.NextCrawlAt = GetNowVn();
        }

        private static async Task<Product> ScrapeNewProductAsync(IPlatformScraper scraper, string normalizedLink)
        {
            var scraped = await scraper.GetProductAsync(normalizedLink);
            decimal price = scraped.Price ?? 0;
            var nowVn = GetNowVn();

            return new Product
            {
                ProductId = Guid.NewGuid(),
                ProductLink = normalizedLink,
                ProductName = scraped.Name ?? "Unknown product",
                ImageURL = scraped.ImageUrl ?? "",
                ImageUrls = scraped.ImageUrls.ToList(),
                Highlights = scraped.Highlights.ToList(),
                Description = ProductDescription.Sanitize(scraped.Description),
                AddedAt = nowVn.DateTime, // Vietnam time
                LatestPrice = price,
                LastUpdatedAt = nowVn,    // Vietnam time
                LastCheckedAt = nowVn,    // just scraped from the platform
                IsInStock = scraped.IsInStock,
                OutOfStockSince = scraped.IsInStock ? null : nowVn, // Vietnam time

                ActiveTrackersCount = 0,
                CurrentTier = 3,
                CrawlIntervalMinutes = CrawlSchedule.FarMinutes,
                NextCrawlAt = null        // scheduled from its tier once the tracking row is saved (RescheduleAsync)
            };
        }

        private async Task LinkToCampaignEventAsync(string productLink, Guid productId)
        {
            var campaignMatch = CampaignCodeRegex.Match(productLink);
            if (!campaignMatch.Success) return;
            string campaignCode = campaignMatch.Groups[1].Value.ToLower();
            var matchedEvent = await _events.FindByLinkContainingAsync(campaignCode);
            if (matchedEvent == null) return;
            if (await _events.HasProductAsync(matchedEvent.EventId, productId)) return;

            _events.AddProduct(new EventProduct { EventId = matchedEvent.EventId, ProductId = productId });
            await _unitOfWork.SaveChangesAsync();
        }
    }
}