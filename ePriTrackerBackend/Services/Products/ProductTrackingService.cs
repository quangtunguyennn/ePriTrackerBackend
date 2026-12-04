using System.Text.RegularExpressions;
using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Repositories;
using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.Core;
using ePriTrackerBackend.Services.Suggestions;

namespace ePriTrackerBackend.Services.Products
{
    public enum TrackDealResult
    {
        Added,
        AlreadyTracking
    }

    public interface IProductTrackingService
    {
        Task AddProductAsync(string productLink, string userEmail, decimal? targetPrice = null);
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
            ILogger<ProductTrackingService> logger)
        {
            _users = users ?? throw new ArgumentNullException(nameof(users));
            _products = products ?? throw new ArgumentNullException(nameof(products));
            _trackedItems = trackedItems ?? throw new ArgumentNullException(nameof(trackedItems));
            _events = events ?? throw new ArgumentNullException(nameof(events));
            _priceHistories = priceHistories ?? throw new ArgumentNullException(nameof(priceHistories));
            _scrapers = scrapers ?? throw new ArgumentNullException(nameof(scrapers));
            _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task AddProductAsync(string productLink, string userEmail, decimal? targetPrice = null)
        {
            if (string.IsNullOrWhiteSpace(productLink)) throw new ArgumentException("Product link is required.", nameof(productLink));
            if (string.IsNullOrWhiteSpace(userEmail)) throw new ArgumentException("User email is required.", nameof(userEmail));

            var user = await _users.FindByEmailAsync(userEmail);
            if (user == null) throw new Exception("User not found.");

            if (!_scrapers.TryResolve(productLink, out var scraper) || !scraper.TryNormalizeProductUrl(productLink, out var normalizedLink))
                throw new Exception(InvalidLinkMessage);

            var product = await _products.FindByLinkAsync(normalizedLink);
            bool isNewProduct = false;

            if (product == null)
            {
                isNewProduct = true;
                product = await ScrapeNewProductAsync(scraper, normalizedLink);
                _products.Add(product);
                AddInitialPriceHistory(product);
            }
            else if (product.IsDelisted)
            {
                // Already flagged "gone from the platform": check again now – still removed → error, page is back → scraped normally again
                await EnsureBackOnPlatformAsync(scraper, product);
            }

            if (await _trackedItems.ExistsAsync(user.UserId, product.ProductId)) return;

            _trackedItems.Add(new Item
            {
                UserId = user.UserId,
                ProductId = product.ProductId,
                InitialPrice = CurrentPriceOrNull(product),
                TargetPrice = targetPrice
            });

            // CRON JOB & TIER UPDATE
            product.ActiveTrackersCount++;

            if (product.ActiveTrackersCount == 1)
            {
                product.NextCrawlAt = GetNowVn(); // Vietnam time
                product.CurrentTier = 3;
                product.CrawlIntervalMinutes = 1440;
            }

            if (targetPrice.HasValue && (!product.MaxTargetPrice.HasValue || targetPrice.Value > product.MaxTargetPrice.Value))
            {
                product.MaxTargetPrice = targetPrice.Value;
            }

            if (!isNewProduct) _products.Update(product);

            await _unitOfWork.SaveChangesAsync();
            await LinkToCampaignEventAsync(productLink, product.ProductId);
        }

        public async Task<TrackDealResult> TrackDealAsync(Guid userId, TrackDealDto deal)
        {
            if (!_scrapers.TryResolve(deal.ProductLink, out var scraper) || !scraper.TryNormalizeProductUrl(deal.ProductLink, out var normalizedLink))
                throw new Exception(InvalidLinkMessage);

            var product = await _products.FindByLinkAsync(normalizedLink);
            bool isNewProduct = false;

            if (product == null)
            {
                isNewProduct = true;
                product = await TryScrapeNewProductAsync(scraper, normalizedLink) ?? ProductFromDeal(deal, normalizedLink);
                _products.Add(product);
                AddInitialPriceHistory(product);
            }
            else if (product.IsDelisted)
            {
                // A deal running on the platform = the product is on sale again → remove the flag, the price job crawls it right away
                Reactivate(product);
            }

            if (await _trackedItems.ExistsAsync(userId, product.ProductId))
                return TrackDealResult.AlreadyTracking;

            _trackedItems.Add(new Item
            {
                ItemId = Guid.NewGuid(),
                UserId = userId,
                ProductId = product.ProductId,
                InitialPrice = CurrentPriceOrNull(product)
            });

            product.ActiveTrackersCount++;
            if (product.ActiveTrackersCount == 1)
            {
                product.NextCrawlAt = GetNowVn(); // Vietnam time
                product.CurrentTier = 3;
                product.CrawlIntervalMinutes = 1440;
            }

            if (!isNewProduct) _products.Update(product);

            await _unitOfWork.SaveChangesAsync();
            return TrackDealResult.Added;
        }

        public async Task<bool> UntrackProductAsync(Guid productId, string userEmail)
        {
            var user = await _users.FindByEmailAsync(userEmail);
            if (user == null) throw new Exception("User not found.");

            var item = await _trackedItems.FindAsync(user.UserId, productId);
            if (item == null) throw new Exception("This product is not in your tracking list.");

            _trackedItems.Remove(item);

            // Tracked version: FindByIdAsync (AsNoTracking) + Update() conflicts when the DbContext already holds this product
            var product = await _products.FindForUpdateAsync(productId);
            if (product != null && product.ActiveTrackersCount > 0)
            {
                product.ActiveTrackersCount--;

                if (product.ActiveTrackersCount == 0)
                {
                    product.CurrentTier = 4;
                    product.CrawlIntervalMinutes = 43200;
                    product.NextCrawlAt = GetNowVn().AddDays(30); // Vietnam time
                    product.MaxTargetPrice = null;
                }
                else if (item.TargetPrice.HasValue && product.MaxTargetPrice == item.TargetPrice.Value)
                {
                    product.NextCrawlAt = GetNowVn(); // Vietnam time
                }
            }

            await _unitOfWork.SaveChangesAsync();
            return true;
        }

        public async Task<List<TrackedProductDTO>> GetTrackedProductsAsync(string userEmail, string search = null)
        {
            var user = await _users.FindByEmailAsync(userEmail);
            if (user == null) return new List<TrackedProductDTO>();

            var items = (await _trackedItems.GetByUserWithProductsAsync(user.UserId))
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
                .Select(i => TrackedProductDTO.From(i.Product, i))
                .ToList();
        }

        public async Task<PagedTrackedProductsResponse> GetTrackedProductsPageAsync(
            string userEmail, string search, string store, string priceStatus, string availability,
            string sort, int page, int pageSize)
        {
            var user = await _users.FindByEmailAsync(userEmail);
            var trackedItems = user == null
                ? new List<Item>()
                : (await _trackedItems.GetByUserWithProductsAsync(user.UserId))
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
                    .Select(i => TrackedProductDTO.From(i.Product, i))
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
                NextCrawlAt = nowVn,      // Vietnam time
                CurrentTier = 3,
                CrawlIntervalMinutes = 1440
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
                CrawlIntervalMinutes = 1440,
                NextCrawlAt = null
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