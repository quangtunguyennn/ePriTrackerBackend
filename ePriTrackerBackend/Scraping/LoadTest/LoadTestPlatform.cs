using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ePriTrackerBackend.Scraping.Abstractions;

namespace ePriTrackerBackend.Scraping.LoadTest
{
    /// <summary>
    /// FAKE platform for load tests only – lets k6 exercise "track a new link" (scrape, queue, notification) without sending a
    /// single request to a real store. Registered only when "LoadTest:FakePlatform" is true (off by default, never set in appsettings).
    /// Links: https://shop.loadtest.test/product-{n}.html (the reserved .test domain used by loadtest/seed.js).
    /// The request goes through the normal platform HttpClient pipeline (per-platform rate gate, traffic counter), and the
    /// "store" is an in-process handler that answers after "LoadTest:FakeLatencyMs" (default 1000 ms, about a Tiki API call).
    /// </summary>
    public static class LoadTestPlatform
    {
        public const string PlatformName = "LoadTest";
        public const string Host = "shop.loadtest.test";

        public static IServiceCollection AddLoadTestPlatform(this IServiceCollection services, IConfiguration configuration)
        {
            if (!configuration.GetValue<bool>("LoadTest:FakePlatform")) return services;

            int latencyMs = Math.Max(0, configuration.GetValue<int?>("LoadTest:FakeLatencyMs") ?? 1000);
            services.AddPlatformHttpClient(PlatformName, PlatformName, _ => { })
                .ConfigurePrimaryHttpMessageHandler(sp => new FakeStoreHandler(TimeSpan.FromMilliseconds(latencyMs), sp.GetService<ILogger<FakeStoreHandler>>()));
            services.AddSingleton<IPlatformScraper>(sp => new LoadTestScraper(sp.GetRequiredService<IHttpClientFactory>()));
            return services;
        }
    }

    public sealed class LoadTestScraper : IPlatformScraper
    {
        private static readonly Regex IdRegex = new(@"/product-(\d+)\.html", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private readonly IHttpClientFactory _http;

        public LoadTestScraper(IHttpClientFactory http) => _http = http;

        public string Platform => LoadTestPlatform.PlatformName;

        public bool CanHandle(string productUrl)
            => Uri.TryCreate(productUrl, UriKind.Absolute, out var uri) && uri.Host.Equals(LoadTestPlatform.Host, StringComparison.OrdinalIgnoreCase);

        public bool TryNormalizeProductUrl(string productUrl, out string normalizedUrl)
        {
            normalizedUrl = null;
            if (!CanHandle(productUrl)) return false;
            var match = IdRegex.Match(productUrl);
            if (!match.Success) return false;
            normalizedUrl = $"https://{LoadTestPlatform.Host}/product-{match.Groups[1].Value}.html";
            return true;
        }

        public async Task<ScrapedProduct> GetProductAsync(string productUrl, CancellationToken cancellationToken = default)
        {
            if (!TryNormalizeProductUrl(productUrl, out var url)) throw new ArgumentException("Not a load test product link.", nameof(productUrl));

            using var response = await _http.CreateClient(LoadTestPlatform.PlatformName).GetAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = json.RootElement;
            return new ScrapedProduct
            {
                ExternalId = root.GetProperty("id").GetString(),
                Name = root.GetProperty("name").GetString(),
                Price = root.GetProperty("price").GetDecimal(),
                ImageUrl = $"https://img.example.test/track/{root.GetProperty("id").GetString()}.jpg",
                Url = url,
                IsAvailable = true
            };
        }
    }

    /// <summary>The fake store: waits like a real store, then returns a product as JSON. Never opens a network connection.</summary>
    public sealed class FakeStoreHandler : HttpMessageHandler
    {
        private static long _requests;
        private readonly TimeSpan _latency;
        private readonly ILogger<FakeStoreHandler> _logger;

        /// <summary>Requests answered since the process started – the load test counts scrapes with it (log line "Fake store request #n").</summary>
        public static long RequestCount => Interlocked.Read(ref _requests);

        public FakeStoreHandler(TimeSpan latency, ILogger<FakeStoreHandler> logger = null)
        {
            _latency = latency;
            _logger = logger;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            long n = Interlocked.Increment(ref _requests);
            _logger?.LogInformation("Fake store request #{Count}: {Path}", n, request.RequestUri?.AbsolutePath);
            if (_latency > TimeSpan.Zero) await Task.Delay(_latency, cancellationToken);
            var id = Regex.Match(request.RequestUri?.AbsolutePath ?? "", @"product-(\d+)").Groups[1].Value;
            long number = long.TryParse(id, out var parsed) ? parsed : 0;
            var body = JsonSerializer.Serialize(new { id, name = $"Load test product {id}", price = 1_000_000 + number % 500 * 10_000 });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }
}
