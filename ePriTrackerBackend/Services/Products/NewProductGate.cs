namespace ePriTrackerBackend.Services.Products
{
    /// <summary>
    /// One creation per new product link at a time (singleton): when many users add the same not-yet-known link together,
    /// only the first request scrapes the platform and saves the product; the others wait for it and then load the saved row.
    /// Without it every request would scrape (queueing behind the platform's rate limit) and insert its own copy.
    /// The unique index on Product.ProductLink still protects against a second server instance.
    /// </summary>
    public sealed class NewProductGate
    {
        private readonly SingleFlight<string, Guid> _flights = new(StringComparer.Ordinal);

        /// <summary>Links being created right now (for tests / monitoring).</summary>
        public int InProgress => _flights.RunningCount;

        /// <summary>Runs <paramref name="create"/> for <paramref name="normalizedLink"/> unless a creation is already running – then waits for it.</summary>
        public Task<Guid> RunAsync(string normalizedLink, Func<Task<Guid>> create) => _flights.RunAsync(normalizedLink, create);
    }
}
