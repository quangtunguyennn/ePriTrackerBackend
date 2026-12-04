using ePriTrackerBackend.Scraping.CellphoneS;

namespace ePriTrackerBackend.Tests.Helpers
{
    /// <summary>Fake CellphoneS API: preset data, records calls; <see cref="Failure"/> → every method throws.</summary>
    internal sealed class FakeCellphoneSApi : ICellphoneSApi
    {
        public Exception? Failure { get; set; }

        /// <summary>Results for the exact search term; other terms → empty.</summary>
        public Dictionary<string, List<CellphoneSApiProduct>> SearchResults { get; } = new();
        public List<string> SearchedTerms { get; } = new();

        public List<string> HomeGroupUds { get; } = new();
        public Dictionary<string, CellphoneSFlashSaleGroup> Groups { get; } = new();
        public Dictionary<int, List<CellphoneSFlashSaleSlot>> Slots { get; } = new();

        public Dictionary<long, CellphoneSApiProduct> Catalog { get; } = new();
        public List<IReadOnlyCollection<long>> CatalogRequests { get; } = new();
        /// <summary>A batch containing this ID → throws (simulates a broken batch).</summary>
        public HashSet<long> FailingCatalogIds { get; } = new();

        public Dictionary<string, long> IdsByUrl { get; } = new();
        public List<string> UrlLookups { get; } = new();

        public Task<IReadOnlyList<CellphoneSApiProduct>> QuickSearchAsync(string terms, CancellationToken cancellationToken = default)
        {
            ThrowIfFailing();
            SearchedTerms.Add(terms);
            return Task.FromResult<IReadOnlyList<CellphoneSApiProduct>>(SearchResults.TryGetValue(terms, out var r) ? r : new List<CellphoneSApiProduct>());
        }

        public Task<IReadOnlyList<string>> GetHomeFlashSaleGroupUdsAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfFailing();
            return Task.FromResult<IReadOnlyList<string>>(HomeGroupUds);
        }

        public Task<CellphoneSFlashSaleGroup> GetFlashSaleGroupAsync(string groupUd, CancellationToken cancellationToken = default)
        {
            ThrowIfFailing();
            return Task.FromResult(Groups.GetValueOrDefault(groupUd)!);
        }

        public Task<IReadOnlyList<CellphoneSFlashSaleSlot>> GetFlashSaleSlotsAsync(int programId, CancellationToken cancellationToken = default)
        {
            ThrowIfFailing();
            return Task.FromResult<IReadOnlyList<CellphoneSFlashSaleSlot>>(Slots.TryGetValue(programId, out var s) ? s : new List<CellphoneSFlashSaleSlot>());
        }

        public List<CellphoneSHotSaleGroupRef> HotSaleGroups { get; } = new();
        public Dictionary<string, CellphoneSSaleOffGroup> SaleOffGroups { get; } = new();

        /// <summary>Only the hot sale API fails (flash sales still work).</summary>
        public Exception? HotSaleFailure { get; set; }

        public Task<IReadOnlyList<CellphoneSHotSaleGroupRef>> GetHomeHotSaleGroupsAsync(CancellationToken cancellationToken = default)
        {
            ThrowIfFailing();
            if (HotSaleFailure != null) throw HotSaleFailure;
            return Task.FromResult<IReadOnlyList<CellphoneSHotSaleGroupRef>>(HotSaleGroups);
        }

        public Task<CellphoneSSaleOffGroup> GetSaleOffGroupAsync(string groupUd, CancellationToken cancellationToken = default)
        {
            ThrowIfFailing();
            if (HotSaleFailure != null) throw HotSaleFailure;
            return Task.FromResult(SaleOffGroups.GetValueOrDefault(groupUd)!);
        }

        public Task<IReadOnlyList<CellphoneSApiProduct>> GetProductsByIdsAsync(IReadOnlyCollection<long> productIds, CancellationToken cancellationToken = default)
        {
            ThrowIfFailing();
            CatalogRequests.Add(productIds);
            if (productIds.Any(FailingCatalogIds.Contains)) throw new HttpRequestException("Lô lỗi");
            return Task.FromResult<IReadOnlyList<CellphoneSApiProduct>>(productIds.Where(Catalog.ContainsKey).Select(id => Catalog[id]).ToList());
        }

        public Task<long?> GetProductIdByUrlAsync(string productUrl, CancellationToken cancellationToken = default)
        {
            ThrowIfFailing();
            UrlLookups.Add(productUrl);
            return Task.FromResult<long?>(IdsByUrl.TryGetValue(productUrl, out var id) ? id : null);
        }

        public static CellphoneSApiProduct Product(long id, string slug, decimal price, decimal root = 0, string condition = "Mới", string name = null!)
            => new() { ProductId = id, Name = name ?? slug, UrlPath = slug + ".html", DisplayPrice = price, RootPrice = root, Thumbnail = $"/x/{slug}.png", Condition = condition };

        private void ThrowIfFailing()
        {
            if (Failure != null) throw Failure;
        }
    }
}
