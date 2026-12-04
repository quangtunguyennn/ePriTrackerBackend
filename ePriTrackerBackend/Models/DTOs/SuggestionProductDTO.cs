namespace ePriTrackerBackend.Models.DTOs
{
    public class SuggestionProductDTO
    {
        public string ProductName { get; set; }
        public decimal Price { get; set; }
        public string ImageURL { get; set; }
        public string ProductLink { get; set; }
        public DateTimeOffset LastUpdatedAt { get; set; }

        /// <summary>Platform selling the suggested product (e.g. "Tiki"), derived from the link. Null if the platform is not recognised.</summary>
        public string Platform { get; set; }
    }
}
