namespace ePriTrackerBackend.Models.DTOs
{
    public class LiveEventProductDTO
    {
        public string ProductId { get; set; } = string.Empty;
        public string ProductName { get; set; } = string.Empty;
        public string ImageURL { get; set; } = string.Empty; // Matches ProductRepository and React
        public string Desc { get; set; } = string.Empty;
        public decimal InitialPrice { get; set; }             // Original price
        public decimal LatestPrice { get; set; }            // Discounted price
        public string ProductLink { get; set; } = string.Empty;
        public DateTimeOffset LastUpdatedAt { get; set; }     // DateTimeOffset to match the data type
    }
}