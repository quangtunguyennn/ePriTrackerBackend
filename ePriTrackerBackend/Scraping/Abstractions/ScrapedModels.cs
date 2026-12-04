namespace ePriTrackerBackend.Scraping.Abstractions
{
    /// <summary>
    /// A product read from a platform, not yet tied to the database or an API DTO.
    /// Fields the platform does not return stay null – the caller decides the default value.
    /// </summary>
    public sealed class ScrapedProduct
    {
        /// <summary>Product ID on the platform (Tiki: the number in "-p123.html").</summary>
        public string ExternalId { get; init; }
        public string Name { get; init; }
        /// <summary>Current selling price. Null when the platform returns no numeric price.</summary>
        public decimal? Price { get; init; }
        /// <summary>Original price before discount. Null when absent.</summary>
        public decimal? OriginalPrice { get; init; }
        public string ImageUrl { get; init; }

        /// <summary>Gallery images (normalized by ProductGallery). Empty when the source has none – the caller keeps the stored ones.</summary>
        public IReadOnlyList<string> ImageUrls { get; init; } = Array.Empty<string>();

        /// <summary>"Key features" (normalized). Empty when the platform has none.</summary>
        public IReadOnlyList<string> Highlights { get; init; } = Array.Empty<string>();

        public string Description { get; init; }
        /// <summary>Full link to the product page. Empty string when absent.</summary>
        public string Url { get; init; }
        /// <summary>Platform says in stock (true) / out of stock (false). Null when the platform does not say.</summary>
        public bool? IsAvailable { get; init; }

        /// <summary>
        /// The platform reports the product as DISCONTINUED (Tiki inventory_status "discontinue") – Tiki keeps the page, so this is how it "removes" products.
        /// Still counted as out of stock (IsAvailable = false); the price job treats it as one "no longer on the platform" check.
        /// </summary>
        public bool IsDiscontinued { get; init; }

        /// <summary>
        /// Can be bought now: has a price AND the platform does not report it out of stock. No price (0 / missing) also counts as out of stock.
        /// </summary>
        public bool IsInStock => Price > 0 && IsAvailable != false;
    }

    /// <summary>A product whose price should be fetched in a batch.</summary>
    public sealed class BatchPriceRequest
    {
        /// <summary>Normalized link (key of the returned results).</summary>
        public string ProductUrl { get; init; }
        /// <summary>Platform product ID stored from an earlier run (null → the platform looks it up from the link).</summary>
        public string PlatformProductId { get; init; }
    }

    public sealed class BatchPriceResult
    {
        public ScrapedProduct Product { get; init; }
        /// <summary>Platform product ID – the caller stores it to skip the lookup next time.</summary>
        public string PlatformProductId { get; init; }
    }

    /// <summary>
    /// A promotional event currently running on the platform.
    /// </summary>
    public sealed class ScrapedEvent
    {
        public int ExternalId { get; init; }
        public string Title { get; init; }
        public string Url { get; init; }
        public string ImageUrl { get; init; }

        /// <summary>End time when the platform provides it (e.g. a flash sale slot).</summary>
        public DateTimeOffset? EndsAt { get; init; }

        /// <summary>
        /// <see cref="ImageUrl"/> is the campaign's own banner (GearVN) → show the banner. False (default): ImageUrl is just one product
        /// image (CellphoneS) → the FE builds a grid of product images (Event.PreviewImageUrls) to show what the event sells.
        /// </summary>
        public bool ImageIsBanner { get; init; }

        /// <summary>Products read together with the event (auto-published sources). Empty when each event page must be scraped separately (Tiki).</summary>
        public IReadOnlyList<ScrapedProduct> Products { get; init; } = Array.Empty<ScrapedProduct>();
    }
}
