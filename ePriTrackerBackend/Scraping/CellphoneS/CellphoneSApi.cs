using System.Text;
using System.Text.Json;

namespace ePriTrackerBackend.Scraping.CellphoneS
{
    /// <summary>
    /// The INTERNAL GraphQL API used by the CellphoneS website (host api.cellphones.com.vn – no robots.txt).
    /// Undocumented, so it can change at any time: every caller has a fallback
    /// (suggestions: skip the platform; events: render the home page; prices: read the product page JSON-LD).
    /// Shares the rate limit with the CellphoneS website (Scraping:Platforms:CellphoneS:MinIntervalMs).
    /// </summary>
    public interface ICellphoneSApi
    {
        /// <summary>The website search box (at most ~5 results, ordered by relevance).</summary>
        Task<IReadOnlyList<CellphoneSApiProduct>> QuickSearchAsync(string terms, CancellationToken cancellationToken = default);

        /// <summary>IDs of the flash sale groups shown on the home page.</summary>
        Task<IReadOnlyList<string>> GetHomeFlashSaleGroupUdsAsync(CancellationToken cancellationToken = default);

        /// <returns>null when the group does not exist.</returns>
        Task<CellphoneSFlashSaleGroup> GetFlashSaleGroupAsync(string groupUd, CancellationToken cancellationToken = default);

        Task<IReadOnlyList<CellphoneSFlashSaleSlot>> GetFlashSaleSlotsAsync(int programId, CancellationToken cancellationToken = default);

        /// <summary>Hot sale groups on the home page (tabs such as "BẮT NHỊP SĂN DEAL", "HOT SALE CUỐI TUẦN").</summary>
        Task<IReadOnlyList<CellphoneSHotSaleGroupRef>> GetHomeHotSaleGroupsAsync(CancellationToken cancellationToken = default);

        /// <returns>null when the group does not exist.</returns>
        Task<CellphoneSSaleOffGroup> GetSaleOffGroupAsync(string groupUd, CancellationToken cancellationToken = default);

        /// <summary>Links, selling prices and original prices of many products in ONE request.</summary>
        Task<IReadOnlyList<CellphoneSApiProduct>> GetProductsByIdsAsync(IReadOnlyCollection<long> productIds, CancellationToken cancellationToken = default);

        /// <summary>CellphoneS product ID of a link. Not a product page → null.</summary>
        Task<long?> GetProductIdByUrlAsync(string productUrl, CancellationToken cancellationToken = default);
    }

    public class CellphoneSApi : ICellphoneSApi
    {
        public const string HttpClientName = "CellphoneS.Api";
        public const string BaseAddress = "https://api.cellphones.com.vn/";

        /// <summary>The website's default province (Ho Chi Minh City) – prices may differ per province.</summary>
        public const int ProvinceId = 30;

        private const string SearchPath = "graphql-search/v2/graphql/query";
        private const string DashboardPath = "graphql-dashboard/graphql/query";
        private const string CatalogPath = "v2/graphql/query";
        private const string UrlPath = "graphql-url/graphql/query";
        private const string FlashSaleConfigKey = "config_hotsale_flashsale";

        private readonly IHttpClientFactory _httpClientFactory;

        public CellphoneSApi(IHttpClientFactory httpClientFactory)
        {
            _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        }

        public async Task<IReadOnlyList<CellphoneSApiProduct>> QuickSearchAsync(string terms, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(terms)) return Array.Empty<CellphoneSApiProduct>();

            string query = $@"query quick_search {{ quick_search(user_query: {{ terms: {Literal(terms.Trim())}, province: {ProvinceId} }}) {{
                products {{ product_id name product_condition url_path thumbnail display_price display_root_price }} }} }}";

            using var json = await PostAsync(SearchPath, query, cancellationToken);
            return CellphoneSApiParser.ParseQuickSearch(json.RootElement);
        }

        public async Task<IReadOnlyList<string>> GetHomeFlashSaleGroupUdsAsync(CancellationToken cancellationToken = default)
        {
            string query = $@"query D {{ dynamic_config(key: {Literal(FlashSaleConfigKey)}) {{ key is_active value_json }} }}";

            using var json = await PostAsync(DashboardPath, query, cancellationToken);
            return CellphoneSApiParser.ParseHomeFlashSaleGroupUds(json.RootElement);
        }

        public async Task<CellphoneSFlashSaleGroup> GetFlashSaleGroupAsync(string groupUd, CancellationToken cancellationToken = default)
        {
            string query = $@"query G {{ flash_sale_groups(group_ud: {Literal(groupUd)}) {{
                ud title_desktop title_mobile list_program {{ id title is_active started_at ended_at }} }} }}";

            using var json = await PostAsync(DashboardPath, query, cancellationToken);
            return CellphoneSApiParser.ParseFlashSaleGroup(json.RootElement);
        }

        public async Task<IReadOnlyList<CellphoneSFlashSaleSlot>> GetFlashSaleSlotsAsync(int programId, CancellationToken cancellationToken = default)
        {
            string query = $@"query F {{ flash_sale_programs(flash_sale_id: {programId} province_id: {ProvinceId}) {{
                id flash_sale_slots {{ product_id max_slot sold is_active product_name product_thumbnail
                    flash_sale_prices {{ province_id product_normal_price product_special_price product_flash_sale_price }} }} }} }}";

            using var json = await PostAsync(DashboardPath, query, cancellationToken);
            return CellphoneSApiParser.ParseFlashSaleSlots(json.RootElement);
        }

        public async Task<IReadOnlyList<CellphoneSHotSaleGroupRef>> GetHomeHotSaleGroupsAsync(CancellationToken cancellationToken = default)
        {
            string query = $@"query D {{ dynamic_config(key: {Literal(FlashSaleConfigKey)}) {{ key is_active value_json }} }}";

            using var json = await PostAsync(DashboardPath, query, cancellationToken);
            return CellphoneSApiParser.ParseHomeHotSaleGroups(json.RootElement);
        }

        // Same home page query used by the hot sale tab (recorded 01/11/2026); v2 host like the product query
        public async Task<CellphoneSSaleOffGroup> GetSaleOffGroupAsync(string groupUd, CancellationToken cancellationToken = default)
        {
            string query = $@"query GetSaleOffGroup {{ sale_off_group(product_group_ud: {Literal(groupUd)}) {{
                group {{ product_group_ud product_group_name from_date to_date }}
                groupDetails {{ product_id sale_price_mien_bac sale_price_mien_nam additional_text gift }} }} }}";

            using var json = await PostAsync(CatalogPath, query, cancellationToken);
            return CellphoneSApiParser.ParseSaleOffGroup(json.RootElement);
        }

        public async Task<IReadOnlyList<CellphoneSApiProduct>> GetProductsByIdsAsync(IReadOnlyCollection<long> productIds, CancellationToken cancellationToken = default)
        {
            if (productIds == null || productIds.Count == 0) return Array.Empty<CellphoneSApiProduct>();

            string ids = string.Join(",", productIds.Distinct().Select(id => Literal(id.ToString())));
            string query = $@"query P {{ products(filter: {{ static: {{ province_id: {ProvinceId}, product_id: [{ids}] }} }}, size: {productIds.Count}) {{
                general {{ product_id name url_path }} filterable {{ display_price display_root_price thumbnail }} }} }}";

            using var json = await PostAsync(CatalogPath, query, cancellationToken);
            return CellphoneSApiParser.ParseCatalogProducts(json.RootElement);
        }

        public async Task<long?> GetProductIdByUrlAsync(string productUrl, CancellationToken cancellationToken = default)
        {
            if (!CellphoneSUrlParser.TryGetSlug(productUrl, out var slug)) return null;

            string query = $@"query U {{ url_info(request_path: {Literal(slug + ".html")}) {{ product_id type }} }}";

            using var json = await PostAsync(UrlPath, query, cancellationToken);
            return CellphoneSApiParser.ParseUrlInfoProductId(json.RootElement);
        }

        private async Task<JsonDocument> PostAsync(string path, string query, CancellationToken cancellationToken)
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var content = new StringContent(JsonSerializer.Serialize(new { query, variables = new { } }), Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(path, content, cancellationToken);

            // 422 = invalid GraphQL (schema changed) → still read the body to report a clear error
            if (!response.IsSuccessStatusCode && (int)response.StatusCode != 422)
                response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        }

        // GraphQL strings use the same escaping rules as JSON → search keywords cannot inject into the query
        private static string Literal(string value) => JsonSerializer.Serialize(value ?? "");
    }
}
