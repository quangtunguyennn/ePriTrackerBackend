using System.ComponentModel.DataAnnotations;

namespace ePriTrackerBackend.Models.Entities
{
    public class Product
    {
        [Key]
        public Guid ProductId { get; set; }

        [Required]
        public string ProductName { get; set; }

        /// <summary>Longest normalized link accepted – the column has a unique index, which needs a bounded length.</summary>
        public const int ProductLinkMaxLength = 800;

        /// <summary>Normalized product link – unique (migration AddUniqueProductLinkAndTracking).</summary>
        [Required]
        public string ProductLink { get; set; }

        [Required]
        public string ImageURL { get; set; }

        public string Description { get; set; }

        /// <summary>
        /// Gallery images of the product page (URLs on the platform's CDN, in the order the platform shows them, at most
        /// <see cref="ePriTrackerBackend.Scraping.Core.ProductGallery.MaxImages"/>). EF stores them as a JSON array in one column. Null = not scraped yet (older products).
        /// </summary>
        public List<string> ImageUrls { get; set; }

        /// <summary>
        /// "Key features" published by the platform (Tiki: highlight; CellphoneS: key selling points), at most
        /// <see cref="ePriTrackerBackend.Scraping.Core.ProductGallery.MaxHighlights"/> lines. Stored as a JSON array. Null/empty = the platform has none.
        /// </summary>
        public List<string> Highlights { get; set; }

        public Decimal? LatestPrice { get; set; }
        public DateTime? AddedAt { get; set; }
        public DateTimeOffset? LastUpdatedAt { get; set; }

        /// <summary>
        /// In stock on the platform. When out of stock the latest price is KEPT and the product is not untracked automatically – the user decides.
        /// (No default declared in the model: EF always sends the real value; the migration filled true for existing rows.)
        /// </summary>
        public bool IsInStock { get; set; } = true;

        /// <summary>When the product was found out of stock; null while in stock.</summary>
        public DateTimeOffset? OutOfStockSince { get; set; }

        /// <summary>
        /// Last time data was fetched from the platform (even if the price did not change). Unlike <see cref="LastUpdatedAt"/> = last time the PRICE CHANGED.
        /// Used by the Admin page to count products "not scraped for a long time". Migration AddLastCheckedAtToProduct (existing rows = LastUpdatedAt).
        /// </summary>
        public DateTimeOffset? LastCheckedAt { get; set; }

        /// <summary>
        /// The platform removed the product (page returns 404/410, or Tiki "discontinued") – confirmed <c>PriceCrawlerWorker.NotFoundChecksToDelist</c>
        /// times over at least 24 hours. Once flagged, scraping STOPS for good, the last price + history are kept; the user removes it from the list.
        /// Migration AddDelistedToProduct.
        /// </summary>
        public bool IsDelisted { get; set; }

        public DateTimeOffset? DelistedAt { get; set; }

        /// <summary>Consecutive times the platform reported "gone" (reset to 0 after a normal scrape).</summary>
        public int NotFoundCount { get; set; }

        /// <summary>First check of the current "gone" streak – used to check whether 24 hours have passed.</summary>
        public DateTimeOffset? FirstNotFoundAt { get; set; }

        /// <summary>
        /// Product ID on the platform used for batch price lookups (e.g. CellphoneS product_id). The price job looks it up and saves it the first time; null for platforms that do not need it.
        /// </summary>
        [MaxLength(50)]
        public string PlatformProductId { get; set; }

        // =======================================================
        // CRON JOB OPTIMISATION FIELDS: PRICE GAP & TIER
        // =======================================================

        /// <summary>
        /// Highest target price among all users tracking this product (null when nobody set one) – the first target the price
        /// reaches when it falls. Recomputed from the Item table whenever a tracker is added or removed.
        /// Used to compute the price gap that decides the crawl tier (see CrawlSchedule).
        /// </summary>
        public decimal? MaxTargetPrice { get; set; }

        /// <summary>
        /// Number of users currently tracking the product.
        /// If 0 -> Tier 4: not crawled until someone tracks it again.
        /// </summary>
        public int ActiveTrackersCount { get; set; } = 0;

        /// <summary>
        /// When the system will pick this product for its next crawl (null: not crawled – nobody tracks it, or removed from the platform).
        /// (Note: needs a composite index on this field and ActiveTrackersCount.)
        /// </summary>
        public DateTimeOffset? NextCrawlAt { get; set; }

        /// <summary>
        /// Current priority tier of the product (see CrawlSchedule).
        /// 0: target reached, 1: within 5% of a target, 2: within 15% / no target, 3: far, 4: nobody tracks it
        /// </summary>
        public int CurrentTier { get; set; } = 3;

        /// <summary>
        /// Current crawl interval in minutes (30, 60, 120, 240, 720, 1440; 0 for tier 4).
        /// Helps the Admin with statistics and debugging without deriving it from NextCrawlAt.
        /// </summary>
        public int CrawlIntervalMinutes { get; set; } = 720;
    }
}