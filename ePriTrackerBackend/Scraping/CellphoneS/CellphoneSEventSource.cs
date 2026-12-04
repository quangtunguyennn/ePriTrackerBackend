using ePriTrackerBackend.Scraping.Abstractions;
using ePriTrackerBackend.Scraping.Core;
using Microsoft.Extensions.Logging;

namespace ePriTrackerBackend.Scraping.CellphoneS
{
    /// <summary>
    /// AUTO-PUBLISHED CellphoneS events:
    /// - Flash sales: through GraphQL (<see cref="ICellphoneSApi"/>) – ~1.5 s, exact start/end times and quotas.
    /// - "Deal sốc mỗi ngày" (daily deals): a list the website BUILDS from many categories (no campaign API) → read from the rendered
    ///   home page (<see cref="IPageRenderer"/>), sparingly (every <see cref="HomeRenderInterval"/>), reusing the last result in between.
    /// - Flash sale API down → render the home page right away and read flash sales from it (HTML parser <see cref="CellphoneSHomeEventParser"/>).
    /// - Hot sales (tabs "BẮT NHỊP SĂN DEAL", "HOT SALE CUỐI TUẦN – Phụ kiện, PC"...): every group in the home page config is one event,
    ///   through GraphQL sale_off_group (hot sale price + exact end time); if the API fails once → reuse the last unexpired result
    ///   (otherwise the sync job would wrongly delete events with exact times because "the platform no longer returns them").
    /// Bank card offers (/uu-dai-doi-tac) are not collected: prices on that page are not discounted.
    /// </summary>
    public sealed class CellphoneSEventSource : IAutoEventSource
    {
        /// <summary>Render the home page (Playwright, ~10–20 s) at most this often while the flash sale API works.</summary>
        public static readonly TimeSpan HomeRenderInterval = TimeSpan.FromHours(2);

        /// <summary>Stop reusing an old render result after this age (rolling deals then expire on their own).</summary>
        public static readonly TimeSpan HomeEventsMaxAge = TimeSpan.FromHours(6);

        private readonly ICellphoneSApi _api;
        private readonly IPageRenderer _renderer;
        private readonly ILogger<CellphoneSEventSource> _logger;
        private readonly TimeProvider _time;

        // Singleton, only called by AutoEventSyncService (already serialized) → no lock needed
        private IReadOnlyList<ScrapedEvent> _homeEvents = Array.Empty<ScrapedEvent>();
        private DateTimeOffset _lastRender = DateTimeOffset.MinValue;        // last SUCCESSFUL render (age of the deals)
        private DateTimeOffset _lastRenderAttempt = DateTimeOffset.MinValue; // a failed render also waits a full interval before retrying
        private IReadOnlyList<ScrapedEvent> _lastHotSales = Array.Empty<ScrapedEvent>(); // fallback when the hot sale API fails

        public CellphoneSEventSource(ICellphoneSApi api, IPageRenderer renderer, ILogger<CellphoneSEventSource> logger, TimeProvider timeProvider = null)
        {
            _api = api ?? throw new ArgumentNullException(nameof(api));
            _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _time = timeProvider ?? TimeProvider.System;
        }

        public string Platform => CellphoneSScraper.PlatformName;

        public async Task<IReadOnlyList<ScrapedEvent>> GetLiveEventsAsync(CancellationToken cancellationToken = default)
        {
            var now = _time.GetUtcNow();

            IReadOnlyList<ScrapedEvent> flashSales = null;
            Exception apiError = null;
            try
            {
                flashSales = await GetFlashSalesFromApiAsync(now, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                apiError = ex;
                _logger.LogWarning(ex, "⚠️ CellphoneS flash sale API failed – reading the home page instead.");
            }

            IReadOnlyList<ScrapedEvent> homeFlashSales = null;
            if (apiError != null || now - _lastRenderAttempt >= HomeRenderInterval)
            {
                _lastRenderAttempt = now;
                try
                {
                    string html = await _renderer.RenderAsync(CellphoneSHomeEventParser.HomeUrl, cancellationToken);
                    var parsed = CellphoneSHomeEventParser.Parse(html, now);

                    // Blocks with an end time = flash sales (only used when the API failed); without = rolling deals
                    homeFlashSales = parsed.Where(e => e.EndsAt != null).ToList();
                    _homeEvents = parsed.Where(e => e.EndsAt == null).ToList();
                    _lastRender = now;
                }
                catch (Exception ex) when (ex is not OperationCanceledException && apiError == null)
                {
                    // API still works → return flash sales; deals reuse the previous result (if not too old)
                    _logger.LogWarning(ex, "⚠️ Could not read the CellphoneS home page, keeping the previous deals.");
                }
                // Both the API and the home page failed → throw (the caller keeps the existing data)
            }

            var deals = now - _lastRender < HomeEventsMaxAge ? _homeEvents : Array.Empty<ScrapedEvent>();
            var hotSales = await GetHotSalesAsync(now, cancellationToken);
            return (flashSales ?? homeFlashSales ?? Array.Empty<ScrapedEvent>()).Concat(hotSales).Concat(deals).ToList();
        }

        private async Task<IReadOnlyList<ScrapedEvent>> GetHotSalesAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            try
            {
                _lastHotSales = await GetHotSalesFromApiAsync(now, cancellationToken);
                return _lastHotSales;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "⚠️ CellphoneS hot sale API failed – reusing the previous result.");
                return _lastHotSales.Where(e => e.EndsAt > now).ToList();
            }
        }

        /// <summary>
        /// Home page config → hot sale groups → groups RUNNING NOW (from_date ≤ now &lt; to_date) → products (name, image, link, original price
        /// looked up in batches) with the group's hot sale price.
        /// </summary>
        private async Task<IReadOnlyList<ScrapedEvent>> GetHotSalesFromApiAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var events = new List<ScrapedEvent>();

            foreach (var groupRef in await _api.GetHomeHotSaleGroupsAsync(cancellationToken))
            {
                string url = $"{CellphoneSHomeEventParser.HomeUrl}#hotsale-{groupRef.GroupUd}";
                try
                {
                    var evt = await GetHotSaleEventAsync(groupRef, url, now, cancellationToken);
                    if (evt != null) events.Add(evt);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One failing group does not affect the others; it keeps its last unexpired result
                    _logger.LogWarning("⚠️ Could not read hot sale {Group}: {Message}", groupRef.GroupUd, ex.Message);
                    var previous = _lastHotSales.FirstOrDefault(e => e.Url == url && e.EndsAt > now);
                    if (previous != null) events.Add(previous);
                }
            }

            return events;
        }

        private async Task<ScrapedEvent> GetHotSaleEventAsync(CellphoneSHotSaleGroupRef groupRef, string url, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var group = await _api.GetSaleOffGroupAsync(groupRef.GroupUd, cancellationToken);
            if (group?.ToDate == null || now >= group.ToDate || (group.FromDate != null && group.FromDate > now) || group.Items.Count == 0) return null;

            var catalog = (await _api.GetProductsByIdsAsync(group.Items.Select(i => i.ProductId).ToList(), cancellationToken))
                .GroupBy(p => p.ProductId)
                .ToDictionary(g => g.Key, g => g.First());

            var products = group.Items
                .Select(i => catalog.TryGetValue(i.ProductId, out var c) ? ToScrapedProduct(i, c) : null)
                .Where(p => p != null)
                .ToList();

            return new ScrapedEvent
            {
                Title = groupRef.Title,
                Url = url,
                ImageUrl = products.FirstOrDefault()?.ImageUrl,
                EndsAt = group.ToDate,
                Products = products
            };
        }

        private static ScrapedProduct ToScrapedProduct(CellphoneSSaleOffItem item, CellphoneSApiProduct catalog)
        {
            var product = CellphoneSScraper.ToScrapedProduct(catalog);
            if (product == null) return null;

            decimal price = item.SalePrice > 0 ? item.SalePrice : product.Price ?? 0;
            decimal original = Math.Max(product.OriginalPrice ?? 0, product.Price ?? 0); // list price / regular selling price

            return new ScrapedProduct
            {
                ExternalId = product.ExternalId,
                Name = product.Name,
                Price = price > 0 ? price : null,
                OriginalPrice = original > price ? original : null,
                ImageUrl = product.ImageUrl,
                Url = product.Url,
                Description = item.Note
            };
        }

        /// <summary>
        /// Home page config → flash sale groups → slot RUNNING NOW → products + prices → links (batch lookup).
        /// Before a slot opens CellphoneS hides the flash price (=0) → use the special price; slots not started yet are not published.
        /// </summary>
        private async Task<IReadOnlyList<ScrapedEvent>> GetFlashSalesFromApiAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var events = new List<ScrapedEvent>();

            foreach (string groupUd in await _api.GetHomeFlashSaleGroupUdsAsync(cancellationToken))
            {
                var group = await _api.GetFlashSaleGroupAsync(groupUd, cancellationToken);
                if (group == null) continue;

                foreach (var program in group.Programs.Where(p => p.IsActive && p.StartsAt <= now && now < p.EndsAt))
                {
                    var slots = (await _api.GetFlashSaleSlotsAsync(program.Id, cancellationToken)).Where(s => s.IsActive).ToList();
                    if (slots.Count == 0) continue;

                    var catalog = (await _api.GetProductsByIdsAsync(slots.Select(s => s.ProductId).ToList(), cancellationToken))
                        .GroupBy(p => p.ProductId)
                        .ToDictionary(g => g.Key, g => g.First());

                    var products = slots
                        .Select(s => catalog.TryGetValue(s.ProductId, out var c) ? ToScrapedProduct(s, c) : null)
                        .Where(p => p != null)
                        .ToList();

                    events.Add(new ScrapedEvent
                    {
                        ExternalId = program.Id,
                        Title = $"{group.Title ?? "Flash sale"} ({program.Title})",
                        Url = $"{CellphoneSHomeEventParser.HomeUrl}#flashsale-{program.Id}",
                        ImageUrl = products.FirstOrDefault()?.ImageUrl,
                        EndsAt = program.EndsAt,
                        Products = products
                    });
                }
            }

            return events;
        }

        private static ScrapedProduct ToScrapedProduct(CellphoneSFlashSaleSlot slot, CellphoneSApiProduct catalog)
        {
            var product = CellphoneSScraper.ToScrapedProduct(catalog);
            if (product == null) return null;

            decimal price = slot.FlashPrice > 0 ? slot.FlashPrice
                : slot.SpecialPrice > 0 ? slot.SpecialPrice
                : product.Price ?? 0;
            decimal original = slot.NormalPrice > 0 ? slot.NormalPrice : product.OriginalPrice ?? 0;

            return new ScrapedProduct
            {
                ExternalId = product.ExternalId,
                Name = string.IsNullOrWhiteSpace(slot.Name) ? product.Name : slot.Name,
                Price = price > 0 ? price : null,
                OriginalPrice = original > price ? original : null,
                ImageUrl = CellphoneSApiParser.ImageUrl(slot.Thumbnail) ?? product.ImageUrl,
                Url = product.Url,
                Description = slot.MaxSlot > 0 ? $"Sold {slot.Sold}/{slot.MaxSlot}" : null
            };
        }
    }
}
