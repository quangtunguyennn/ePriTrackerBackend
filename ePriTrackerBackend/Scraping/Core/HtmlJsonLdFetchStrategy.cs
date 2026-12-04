using System.Text.Json;
using System.Text.Json.Nodes;
using ePriTrackerBackend.Scraping.Abstractions;
using HtmlAgilityPack;

namespace ePriTrackerBackend.Scraping.Core
{
    /// <summary>
    /// Loads a product page with HttpClient and returns its JSON-LD "Product" block (see <see cref="JsonLdProductReader"/>).
    /// Shared by every platform that publishes schema.org data in its HTML.
    /// </summary>
    /// <summary>
    /// A list read from HTML: every node matching <paramref name="XPath"/> gives one value – its <paramref name="Attribute"/>,
    /// or the node's inner text when Attribute is null.
    /// </summary>
    public sealed record HtmlListField(string XPath, string Attribute = null);

    public class HtmlJsonLdFetchStrategy : IFetchStrategy
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly string _httpClientName;
        private readonly IReadOnlyDictionary<string, string> _htmlFields;
        private readonly IReadOnlyDictionary<string, HtmlListField> _listFields;

        /// <param name="htmlFields">
        /// Extra HTML outside the JSON-LD (e.g. the full description): JSON property name → XPath (multiple nodes are concatenated).
        /// </param>
        /// <param name="listFields">
        /// Extra lists (e.g. gallery images, key features): JSON property name → how to read it; added to the JSON as string arrays.
        /// </param>
        public HtmlJsonLdFetchStrategy(IHttpClientFactory httpClientFactory, string httpClientName,
            IReadOnlyDictionary<string, string> htmlFields = null, IReadOnlyDictionary<string, HtmlListField> listFields = null)
        {
            _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
            _httpClientName = string.IsNullOrWhiteSpace(httpClientName)
                ? throw new ArgumentException("HttpClient name is required.", nameof(httpClientName))
                : httpClientName;
            _htmlFields = htmlFields ?? new Dictionary<string, string>();
            _listFields = listFields ?? new Dictionary<string, HtmlListField>();
        }

        public string Name => FetchStrategyNames.HttpClient;

        /// <param name="path">Absolute URL of the product page.</param>
        public async Task<JsonElement> FetchJsonAsync(string path, FetchOptions options, CancellationToken cancellationToken = default)
        {
            if (!Uri.TryCreate(path, UriKind.Absolute, out var url))
                throw new ArgumentException("An absolute product page URL is required.", nameof(path));

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (options?.Timeout is TimeSpan timeout)
                timeoutCts.CancelAfter(timeout);

            var client = _httpClientFactory.CreateClient(_httpClientName);
            using var response = await client.GetAsync(url, timeoutCts.Token);
            response.EnsureSuccessStatusCode(); // 404 (wrong link / removed product), 403, 429 → HttpRequestException

            string html = await response.Content.ReadAsStringAsync(timeoutCts.Token);
            var document = new HtmlDocument();
            document.LoadHtml(html);

            var product = JsonLdProductReader.FindProduct(document)
                ?? throw new InvalidOperationException("Could not read product information from this page.");

            return _htmlFields.Count == 0 && _listFields.Count == 0 ? product : AddHtmlFields(product, document);
        }

        private JsonElement AddHtmlFields(JsonElement product, HtmlDocument document)
        {
            var json = JsonNode.Parse(product.GetRawText()).AsObject();
            foreach (var (property, xpath) in _htmlFields)
            {
                var nodes = document.DocumentNode.SelectNodes(xpath);
                if (nodes == null) continue; // block not on this page → the scraper falls back to the JSON-LD data

                json[property] = string.Concat(nodes.Select(n => n.OuterHtml));
            }

            foreach (var (property, field) in _listFields)
            {
                var nodes = document.DocumentNode.SelectNodes(field.XPath);
                if (nodes == null) continue;

                var values = nodes
                    .Select(n => field.Attribute == null ? n.InnerText : n.GetAttributeValue(field.Attribute, ""))
                    .Where(v => !string.IsNullOrWhiteSpace(v));
                json[property] = new JsonArray(values.Select(v => (JsonNode)JsonValue.Create(v)).ToArray());
            }
            return JsonSerializer.SerializeToElement(json);
        }
    }
}
