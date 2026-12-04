using ePriTrackerBackend.Models.DTOs;
using ePriTrackerBackend.Models.Entities;
using ePriTrackerBackend.Scraping.Abstractions;

namespace ePriTrackerBackend.Models.Mappings
{
    /// <summary>
    /// Maps platform-independent scraped data to the API's entities/DTOs.
    /// Default values match the old code so responses do not change.
    /// </summary>
    public static class ScrapedModelMappings
    {
        public static Event ToEventEntity(this ScrapedEvent scraped) => new Event
        {
            TikiEventId = scraped.ExternalId,
            Title = scraped.Title,
            EventLink = scraped.Url,
            ImageUrl = scraped.ImageUrl,
            CreatedAt = DateTime.UtcNow
        };

        public static LiveEventProductDTO ToLiveEventProductDto(this ScrapedProduct scraped)
        {
            decimal price = scraped.Price ?? 0;

            return new LiveEventProductDTO
            {
                ProductId = scraped.ExternalId,
                ProductName = scraped.Name ?? "Unknown product",
                Desc = scraped.Description ?? "", // e.g. CellphoneS flash sale: "Đã bán 1/10 suất"
                InitialPrice = scraped.OriginalPrice ?? price, // No original price → treated as not discounted
                LatestPrice = price,
                ImageURL = scraped.ImageUrl ?? "",
                ProductLink = scraped.Url ?? "",
                LastUpdatedAt = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7))
            };
        }
    }
}
