namespace ePriTrackerBackend.Models.DTOs
{
    /// <summary>A page of results with the total number of matches before pagination.</summary>
    public sealed record PagedResponse<T>(
        IReadOnlyList<T> Items,
        int Page,
        int PageSize,
        int Total);

    /// <summary>A page of products tracked by the authenticated user.</summary>
    public sealed record PagedTrackedProductsResponse(
        IReadOnlyList<TrackedProductDTO> Items,
        int Page,
        int PageSize,
        int Total,
        bool HasTrackedProducts);

    /// <summary>Public event fields used by event-list and event-detail clients.</summary>
    public sealed record PublishedEventResponse(
        Guid EventId,
        string Title,
        string Platform,
        string ImageUrl,
        string EventLink,
        IReadOnlyList<string> PreviewImageUrls,
        DateTimeOffset? EndsAt,
        bool EndsAtIsExact);

    /// <summary>Parses and validates the shared 1-based pagination query parameters.</summary>
    public static class PaginationQuery
    {
        public static bool TryParse(
            string pageValue,
            string pageSizeValue,
            out int page,
            out int pageSize,
            out string message)
        {
            page = 1;
            pageSize = 20;
            message = null;

            if (!int.TryParse(pageValue, out page) || page < 1)
            {
                message = "page must be an integer greater than or equal to 1.";
                return false;
            }

            if (!int.TryParse(pageSizeValue, out pageSize) || pageSize < 1 || pageSize > 100)
            {
                message = "pageSize must be an integer between 1 and 100.";
                return false;
            }

            return true;
        }
    }
}
