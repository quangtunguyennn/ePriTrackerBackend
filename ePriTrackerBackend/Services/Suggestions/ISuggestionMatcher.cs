namespace ePriTrackerBackend.Services.Suggestions
{
    /// <summary>
    /// Algorithm for picking "cheaper, similar" suggestions: builds the search keyword, filters by name and by price.
    /// Platform-independent – shared by lazy loading (SuggestionService) and the suggestion search.
    /// </summary>
    public interface ISuggestionMatcher
    {
        /// <summary>Shortens the product name into a search keyword (removes marketing words, special characters). Returns "" if none can be built.</summary>
        string ExtractSearchKeyword(string productName);

        /// <summary>Whether the candidate is the same kind of product as the original (accessory type, main keyword match).</summary>
        bool IsSimilarProduct(string originalName, string candidateName);

        /// <summary>Whether the candidate price is within the accepted range compared with the reference price.</summary>
        bool IsPriceAcceptable(decimal candidatePrice, decimal referencePrice);

        /// <summary>Price used for comparison: the initial price, or the latest price if there is none.</summary>
        decimal GetReferencePrice(decimal initialPrice, decimal? latestPrice);
    }
}
