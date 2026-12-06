using ePriTrackerBackend.Models.Entities;

namespace ePriTrackerBackend.Models.DTOs
{
    /// <summary>
    /// A product in the tracking list of ONE user: the fields of <see cref="Product"/> (same JSON names as before)
    /// + the price when this user started tracking and the target price (stored in the Item table – one initial price per user).
    /// </summary>
    public class TrackedProductDTO
    {
        public Guid ProductId { get; set; }
        public string ProductName { get; set; }
        public string ProductLink { get; set; }
        public string ImageURL { get; set; }

        /// <summary>Gallery images (URLs on the platform's CDN). Empty when not scraped yet – the FE uses ImageURL.</summary>
        public List<string> ImageUrls { get; set; } = new();

        /// <summary>The platform's "key features". Empty when the platform has none.</summary>
        public List<string> Highlights { get; set; } = new();

        public string Description { get; set; }
        public decimal? LatestPrice { get; set; }
        public DateTime? AddedAt { get; set; }
        public DateTimeOffset? LastUpdatedAt { get; set; }
        public bool IsInStock { get; set; }
        public DateTimeOffset? OutOfStockSince { get; set; }
        public string PlatformProductId { get; set; }

        /// <summary>The platform removed the product – price updates stopped (LatestPrice is the last recorded price).</summary>
        public bool IsDelisted { get; set; }
        public DateTimeOffset? DelistedAt { get; set; }

        /// <summary>Price when this user started tracking ("Tracked Price"). Null when the product had no price at that time (out of stock).</summary>
        public decimal? InitialPrice { get; set; }

        /// <summary>The user's desired price (not used yet).</summary>
        public decimal? TargetPrice { get; set; }

        /// <summary>Most images a list card uses (it shows up to 5 thumbnails, the 5th with "+N").</summary>
        public const int ListImageLimit = 6;

        /// <summary>
        /// Lean version for list pages (/api/product/all, /api/product/all/paged): same JSON fields, but <see cref="Description"/> is null,
        /// <see cref="Highlights"/> is empty and <see cref="ImageUrls"/> keeps the first <see cref="ListImageLimit"/> images.
        /// The detail page (/product?id=) still returns everything through <see cref="From"/>.
        /// </summary>
        public static TrackedProductDTO ForList(Product product, Item item)
        {
            var dto = From(product, item);
            dto.Description = null;
            dto.Highlights = new List<string>();
            dto.ImageUrls = dto.ImageUrls.Take(ListImageLimit).ToList();
            return dto;
        }

        /// <param name="item">Null when an Admin views a product they do not track.</param>
        public static TrackedProductDTO From(Product product, Item item) => new TrackedProductDTO
        {
            ProductId = product.ProductId,
            ProductName = product.ProductName,
            ProductLink = product.ProductLink,
            ImageURL = product.ImageURL,
            ImageUrls = product.ImageUrls ?? new List<string>(),
            Highlights = product.Highlights ?? new List<string>(),
            Description = product.Description,
            LatestPrice = product.LatestPrice,
            AddedAt = product.AddedAt,
            LastUpdatedAt = product.LastUpdatedAt,
            IsInStock = product.IsInStock,
            OutOfStockSince = product.OutOfStockSince,
            PlatformProductId = product.PlatformProductId,
            IsDelisted = product.IsDelisted,
            DelistedAt = product.DelistedAt,
            InitialPrice = item?.InitialPrice,
            TargetPrice = item?.TargetPrice
        };
    }
}
